using MongoDB.Bson;
using MongoDB.Driver;

namespace XamlR.Server.Storage.MongoDB;

/// <summary>Options of <see cref="MongoXamlStore"/>.</summary>
public sealed class MongoXamlStoreOptions
{
    /// <summary>The default collection name: <c>xamlr_xaml</c>.</summary>
    public const string DefaultCollectionName = "xamlr_xaml";

    /// <summary>Collection holding one document per key. Created by MongoDB on the first write.</summary>
    public string CollectionName { get; set; } = DefaultCollectionName;
}

/// <summary>
/// <see cref="IXamlStore"/> over a MongoDB collection (ARCHITECTURE §11): one document per key
/// <c>{ _id: key, xaml, etag, updatedAt (UTC date), updatedBy }</c>.
/// </summary>
/// <remarks>
/// Conditions are enforced atomically by single-document operations, so the store works on a standalone server (no replica
/// set, no transactions): create-only is an insert (a duplicate <c>_id</c> is a conflict), an expected ETag is a
/// <c>ReplaceOne</c> / <c>DeleteOne</c> filtered by <c>_id</c> and <c>etag</c> (no match = conflict). Writes must be
/// acknowledged (the default write concern); <c>w: 0</c> is not supported.
/// </remarks>
public sealed class MongoXamlStore : IXamlStore, IDisposable
{
    private const string IdField = "_id";
    private const string XamlField = "xaml";
    private const string ETagField = "etag";
    private const string UpdatedAtField = "updatedAt";
    private const string UpdatedByField = "updatedBy";

    // Bounded retries for benign races (a record deleted or restored between the failed write and the re-read).
    private const int MaxAttempts = 5;

    private static readonly FilterDefinitionBuilder<BsonDocument> Filter = Builders<BsonDocument>.Filter;

    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly TimeProvider _time;
    private readonly IDisposable? _ownedClient;

    /// <summary>Creates the store over <paramref name="database"/>; the caller owns the client.</summary>
    /// <param name="database">Database holding the collection.</param>
    /// <param name="options">Options; defaults when <see langword="null"/>.</param>
    /// <param name="time">Clock for <see cref="XamlRecord.UpdatedAt"/>; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public MongoXamlStore(IMongoDatabase database, MongoXamlStoreOptions? options = null, TimeProvider? time = null)
        : this(database, options, time, ownedClient: null)
    {
    }

    private MongoXamlStore(IMongoDatabase database, MongoXamlStoreOptions? options, TimeProvider? time, IDisposable? ownedClient)
    {
        ArgumentNullException.ThrowIfNull(database);
        var collectionName = (options ?? new MongoXamlStoreOptions()).CollectionName;
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName, nameof(MongoXamlStoreOptions.CollectionName));
        _collection = database.GetCollection<BsonDocument>(collectionName);
        _time = time ?? TimeProvider.System;
        _ownedClient = ownedClient;
    }

    /// <summary>Name of the collection in use.</summary>
    public string CollectionName => _collection.CollectionNamespace.CollectionName;

    /// <summary>Name of the database in use.</summary>
    public string DatabaseName => _collection.CollectionNamespace.DatabaseNamespace.DatabaseName;

    /// <summary>
    /// Creates a store with its own <see cref="MongoClient"/> (disposed with the store). Creating the client does not
    /// connect; the first operation does.
    /// </summary>
    /// <param name="connectionString">MongoDB connection string (<c>mongodb://…</c> or <c>mongodb+srv://…</c>).</param>
    /// <param name="databaseName">Database name.</param>
    /// <param name="options">Options; defaults when <see langword="null"/>.</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public static MongoXamlStore Create(string connectionString, string databaseName, MongoXamlStoreOptions? options = null, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        var client = new MongoClient(connectionString);
        try
        {
            return new MongoXamlStore(client.GetDatabase(databaseName), options, time, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<XamlRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!XamlStoreKeys.IsValid(key))
        {
            return null;
        }

        var document = await _collection.Find(IdFilter(key)).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return document is null ? null : ToRecord(document);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<XamlRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        var documents = await _collection.Find(Filter.Empty)
            .Sort(Builders<BsonDocument>.Sort.Ascending(IdField))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // The server sorts strings by binary comparison (no collation); the final ordinal sort keeps the contract even for a
        // collection created with a collation by someone else.
        return documents
            .Where(d => d.TryGetValue(IdField, out var id) && id.IsString && XamlStoreKeys.IsValid(id.AsString))
            .Select(ToRecord)
            .OrderBy(r => r.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<XamlRecord> SaveAsync(string key, string xaml, string? expectedETag, string? updatedBy, CancellationToken cancellationToken = default)
    {
        XamlStoreKeys.Validate(key, xaml);
        ArgumentNullException.ThrowIfNull(xaml);

        // BSON dates have millisecond precision: truncate so the returned record equals what a later read returns.
        var now = _time.GetUtcNow();
        var record = new XamlRecord(key, xaml, XamlStoreKeys.ComputeETag(xaml), now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond)), updatedBy);
        var document = ToDocument(record);
        var condition = expectedETag is { Length: > 0 } ? ETagCondition(key, expectedETag, current: null) : IdFilter(key);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (expectedETag is null)
                {
                    await _collection.ReplaceOneAsync(IdFilter(key), document, new ReplaceOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false);
                    return record;
                }

                if (expectedETag.Length == 0)
                {
                    await _collection.InsertOneAsync(document, options: null, cancellationToken).ConfigureAwait(false);
                    return record;
                }

                var result = await _collection.ReplaceOneAsync(condition, document, new ReplaceOptions { IsUpsert = false }, cancellationToken).ConfigureAwait(false);
                if (result.MatchedCount > 0)
                {
                    return record;
                }
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                // Create-only: the key exists. Unconditional upsert: two upserts of a new key raced; the retry replaces.
                if (expectedETag is null && attempt < MaxAttempts)
                {
                    continue;
                }
            }

            // The condition failed on the server; report the current state, or retry when the condition holds again
            // (the record was deleted / restored in between, or the document has no etag field).
            var current = await FindAsync(key, cancellationToken).ConfigureAwait(false);
            var currentETag = current is null ? null : ToRecord(current).ETag;
            if (attempt >= MaxAttempts)
            {
                throw new XamlStoreConflictException(key, currentETag);
            }

            XamlStoreKeys.CheckCondition(key, expectedETag, currentETag);
            if (expectedETag is { Length: > 0 })
            {
                condition = ETagCondition(key, expectedETag, current);
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string key, string? expectedETag, CancellationToken cancellationToken = default)
    {
        if (!XamlStoreKeys.IsValid(key))
        {
            return false;
        }

        if (expectedETag is null)
        {
            var result = await _collection.DeleteOneAsync(IdFilter(key), cancellationToken).ConfigureAwait(false);
            return result.DeletedCount > 0;
        }

        var condition = ETagCondition(key, expectedETag, current: null);
        for (var attempt = 1; ; attempt++)
        {
            var result = await _collection.DeleteOneAsync(condition, cancellationToken).ConfigureAwait(false);
            if (result.DeletedCount > 0)
            {
                return true;
            }

            var current = await FindAsync(key, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return false;
            }

            var currentETag = ToRecord(current).ETag;
            if (attempt >= MaxAttempts)
            {
                throw new XamlStoreConflictException(key, currentETag);
            }

            XamlStoreKeys.CheckCondition(key, expectedETag, currentETag);
            condition = ETagCondition(key, expectedETag, current);
        }
    }

    /// <summary>Disposes the client when the store created it (<see cref="Create"/>).</summary>
    public void Dispose() => _ownedClient?.Dispose();

    private static FilterDefinition<BsonDocument> IdFilter(string key) => Filter.Eq(IdField, key);

    // Matches the record only while it still has the expected ETag. A document written by another tool may lack the etag
    // field (its ETag is then computed from the body): it is matched by its exact body instead.
    private static FilterDefinition<BsonDocument> ETagCondition(string key, string expectedETag, BsonDocument? current) =>
        current is not null && !current.Contains(ETagField) && current.TryGetValue(XamlField, out var xaml)
            ? Filter.And(IdFilter(key), Filter.Exists(ETagField, exists: false), Filter.Eq(XamlField, xaml))
            : Filter.And(IdFilter(key), Filter.Eq(ETagField, expectedETag));

    private Task<BsonDocument?> FindAsync(string key, CancellationToken cancellationToken) =>
        _collection.Find(IdFilter(key)).FirstOrDefaultAsync(cancellationToken)!;

    private static BsonDocument ToDocument(XamlRecord record)
    {
        var document = new BsonDocument
        {
            { IdField, record.Key },
            { XamlField, record.Xaml },
            { ETagField, record.ETag },
            { UpdatedAtField, new BsonDateTime(record.UpdatedAt.UtcDateTime) },
        };
        if (record.UpdatedBy is not null)
        {
            document.Add(UpdatedByField, record.UpdatedBy);
        }

        return document;
    }

    private static XamlRecord ToRecord(BsonDocument document)
    {
        var xaml = document.TryGetValue(XamlField, out var x) && x.IsString ? x.AsString : string.Empty;
        var etag = document.TryGetValue(ETagField, out var e) && e.IsString ? e.AsString : XamlStoreKeys.ComputeETag(xaml);
        var updatedAt = document.TryGetValue(UpdatedAtField, out var t) && t.IsValidDateTime
            ? new DateTimeOffset(t.ToUniversalTime(), TimeSpan.Zero)
            : DateTimeOffset.UnixEpoch;
        var updatedBy = document.TryGetValue(UpdatedByField, out var b) && b.IsString ? b.AsString : null;
        return new XamlRecord(document[IdField].AsString, xaml, etag, updatedAt, updatedBy);
    }
}
