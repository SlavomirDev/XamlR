using System.Globalization;
using System.Net;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;

namespace XamlR.Server.Storage.S3;

/// <summary>
/// <see cref="IXamlStore"/> over an S3 bucket (Amazon S3 or an S3-compatible server) via the AWS SDK (ARCHITECTURE §11):
/// one object per key, <c>{Prefix}{key}.xaml</c>, body = the XAML in UTF-8, <c>Content-Type: application/xml</c>.
/// </summary>
/// <remarks>
/// <para>
/// Object metadata: <c>xamlr-etag</c> (the content-hash ETag, informational), <c>xamlr-updated-at</c> (ISO 8601 UTC
/// save time; <c>LastModified</c> is used when absent) and <c>updated-by</c> (UTF-8 percent-encoded, so any user name is
/// a valid ASCII header value).
/// </para>
/// <para>
/// Concurrency uses S3 conditional requests and is enforced by the server: create-only is a PUT with
/// <c>If-None-Match: *</c>; an expected ETag reads the object (GET: its body gives the content hash, the response gives the
/// S3 ETag of the same version), compares, then PUTs / DELETEs with <c>If-Match: &lt;S3 ETag&gt;</c>. <c>412</c>,
/// <c>409 ConditionalRequestConflict</c> and <c>404</c> on a conditional request become
/// <see cref="XamlStoreConflictException"/> (after re-reading the current state). In addition, conditional operations on
/// the same key are serialized inside the process.
/// </para>
/// <para>
/// Guarantee: within one process, conditional saves and deletes are always atomic (exactly one wins). Across processes or
/// server instances, the guarantee is only as strong as the server's conditional requests: atomic on Amazon S3 (conditional
/// PUT, and conditional DELETE with <c>If-Match</c>). Adobe S3Mock (used by the tests) checks <c>If-Match</c> / <c>If-None-Match</c>
/// correctly for sequential requests but not atomically under concurrency, and a server that ignores the headers gives
/// last-writer-wins. With such servers, run a single instance.
/// </para>
/// </remarks>
public sealed class S3XamlStore : IXamlStore, IDisposable
{
    /// <summary>Metadata key of the content-hash ETag.</summary>
    public const string ETagMetadataKey = "xamlr-etag";

    /// <summary>Metadata key of the save time (ISO 8601, UTC).</summary>
    public const string UpdatedAtMetadataKey = "xamlr-updated-at";

    /// <summary>Metadata key of the editor's name (UTF-8 percent-encoded).</summary>
    public const string UpdatedByMetadataKey = "updated-by";

    /// <summary>Object key suffix.</summary>
    public const string ObjectSuffix = ".xaml";

    /// <summary>Content type of stored objects.</summary>
    public const string ContentType = "application/xml";

    // Bounded retries for benign races (409 ConditionalRequestConflict, record deleted/restored in between).
    private const int MaxAttempts = 5;

    // Conditional operations on the same key are serialized within the process (striped locks). Amazon S3 already makes
    // conditional writes atomic; this also keeps single-instance deployments correct on S3-compatible servers that check
    // the headers non-atomically (Adobe S3Mock does: concurrent If-Match PUTs can all succeed).
    private const int KeyLockStripes = 64;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IAmazonS3 _s3;
    private readonly bool _ownsClient;
    private readonly string _bucket;
    private readonly string _prefix;
    private readonly bool _autoCreateBucket;
    private readonly int _listPageSize;
    private readonly int _maxConcurrentReads;
    private readonly TimeProvider _time;
    private readonly Lock _bucketSync = new();
    private readonly SemaphoreSlim[] _keyLocks = Enumerable.Range(0, KeyLockStripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private Task? _bucketTask;

    /// <summary>Creates the store over <paramref name="client"/> (the caller owns the client).</summary>
    /// <param name="client">S3 client.</param>
    /// <param name="options">Options (<see cref="S3XamlStoreOptions.BucketName"/> is required). Values are copied.</param>
    /// <param name="time">Clock for <see cref="XamlRecord.UpdatedAt"/>; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public S3XamlStore(IAmazonS3 client, S3XamlStoreOptions options, TimeProvider? time = null)
        : this(client, options, time, ownsClient: false)
    {
    }

    private S3XamlStore(IAmazonS3 client, S3XamlStoreOptions options, TimeProvider? time, bool ownsClient)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _s3 = client;
        _ownsClient = ownsClient;
        _bucket = options.BucketName;
        _prefix = options.Prefix ?? string.Empty;
        _autoCreateBucket = options.AutoCreateBucket;
        _listPageSize = options.ListPageSize;
        _maxConcurrentReads = options.MaxConcurrentReads;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Bucket in use.</summary>
    public string BucketName => _bucket;

    /// <summary>Object key prefix in use.</summary>
    public string Prefix => _prefix;

    /// <summary>Creates a store with its own client built from <paramref name="options"/> (disposed with the store).</summary>
    /// <param name="options">Options, including the endpoint and credentials.</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public static S3XamlStore Create(S3XamlStoreOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var client = options.CreateClient();
        return new S3XamlStore(client, options, time, ownsClient: true);
    }

    /// <summary>The object key of <paramref name="key"/>: <c>{Prefix}{key}.xaml</c>.</summary>
    /// <param name="key">Screen id or reserved key.</param>
    public string GetObjectKey(string key) => _prefix + key + ObjectSuffix;

    /// <inheritdoc />
    public async Task<XamlRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!XamlStoreKeys.IsValid(key))
        {
            return null;
        }

        await EnsureBucketAsync(cancellationToken).ConfigureAwait(false);
        return (await ReadAsync(key, cancellationToken).ConfigureAwait(false))?.Record;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<XamlRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureBucketAsync(cancellationToken).ConfigureAwait(false);

        var keys = new List<string>();
        string? continuationToken = null;
        do
        {
            var response = await _s3.ListObjectsV2Async(
                new ListObjectsV2Request
                {
                    BucketName = _bucket,
                    Prefix = _prefix,
                    MaxKeys = _listPageSize,
                    ContinuationToken = continuationToken,
                },
                cancellationToken).ConfigureAwait(false);

            foreach (var item in response.S3Objects ?? [])
            {
                if (TryGetKey(item.Key, out var key))
                {
                    keys.Add(key);
                }
            }

            continuationToken = response.IsTruncated == true ? response.NextContinuationToken : null;
        }
        while (!string.IsNullOrEmpty(continuationToken));

        var records = new XamlRecord?[keys.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, keys.Count),
            new ParallelOptions { MaxDegreeOfParallelism = _maxConcurrentReads, CancellationToken = cancellationToken },
            async (i, token) => records[i] = (await ReadAsync(keys[i], token).ConfigureAwait(false))?.Record).ConfigureAwait(false);

        // S3 lists in UTF-8 binary order of object keys ("a-b.xaml" < "a.xaml"), not of store keys: sort by key.
        return records.OfType<XamlRecord>().OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
    }

    /// <inheritdoc />
    public async Task<XamlRecord> SaveAsync(string key, string xaml, string? expectedETag, string? updatedBy, CancellationToken cancellationToken = default)
    {
        XamlStoreKeys.Validate(key, xaml);
        ArgumentNullException.ThrowIfNull(xaml);
        await EnsureBucketAsync(cancellationToken).ConfigureAwait(false);

        var now = _time.GetUtcNow();
        var record = new XamlRecord(key, xaml, XamlStoreKeys.ComputeETag(xaml), now, updatedBy);
        var body = Utf8.GetBytes(xaml);
        if (expectedETag is null)
        {
            await PutAsync(record, body, ifMatch: null, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
            return record;
        }

        var keyLock = KeyLock(key);
        await keyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                string? ifMatch = null;
                string? ifNoneMatch = null;
                if (expectedETag.Length == 0)
                {
                    ifNoneMatch = "*";
                }
                else
                {
                    var current = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
                    XamlStoreKeys.CheckCondition(key, expectedETag, current?.Record.ETag);
                    ifMatch = current!.S3ETag;
                }

                try
                {
                    await PutAsync(record, body, ifMatch, ifNoneMatch, cancellationToken).ConfigureAwait(false);
                    return record;
                }
                catch (AmazonS3Exception ex) when (IsConditionFailure(ex))
                {
                    var current = (await ReadAsync(key, cancellationToken).ConfigureAwait(false))?.Record.ETag;
                    XamlStoreKeys.CheckCondition(key, expectedETag, current);
                    if (attempt >= MaxAttempts)
                    {
                        throw new XamlStoreConflictException(key, current);
                    }
                }
            }
        }
        finally
        {
            keyLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string key, string? expectedETag, CancellationToken cancellationToken = default)
    {
        if (!XamlStoreKeys.IsValid(key))
        {
            return false;
        }

        await EnsureBucketAsync(cancellationToken).ConfigureAwait(false);
        var objectKey = GetObjectKey(key);

        if (expectedETag is null)
        {
            // S3 DELETE succeeds for missing objects, so existence is checked first (HEAD).
            try
            {
                await _s3.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = objectKey }, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }

            await _s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = objectKey }, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var keyLock = KeyLock(key);
        await keyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var current = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
                if (current is null)
                {
                    return false;
                }

                XamlStoreKeys.CheckCondition(key, expectedETag, current.Record.ETag);
                try
                {
                    await _s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = objectKey, IfMatch = current.S3ETag }, cancellationToken).ConfigureAwait(false);
                    return true;
                }
                catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return false;
                }
                catch (AmazonS3Exception ex) when (IsConditionFailure(ex))
                {
                    if (attempt >= MaxAttempts)
                    {
                        throw new XamlStoreConflictException(key, (await ReadAsync(key, cancellationToken).ConfigureAwait(false))?.Record.ETag);
                    }
                }
            }
        }
        finally
        {
            keyLock.Release();
        }
    }

    /// <summary>Disposes the client when the store created it (<see cref="Create"/>).</summary>
    public void Dispose()
    {
        if (_ownsClient)
        {
            _s3.Dispose();
        }

        foreach (var keyLock in _keyLocks)
        {
            keyLock.Dispose();
        }
    }

    /// <summary>Encodes a user name for the <c>updated-by</c> metadata (UTF-8 percent-encoding, ASCII only).</summary>
    /// <param name="value">User name.</param>
    public static string EncodeMetadata(string value) => Uri.EscapeDataString(value);

    /// <summary>Decodes <see cref="EncodeMetadata"/>.</summary>
    /// <param name="value">Encoded value.</param>
    public static string DecodeMetadata(string value) => Uri.UnescapeDataString(value);

    private bool TryGetKey(string? objectKey, out string key)
    {
        key = string.Empty;
        if (objectKey is null
            || !objectKey.StartsWith(_prefix, StringComparison.Ordinal)
            || !objectKey.EndsWith(ObjectSuffix, StringComparison.Ordinal)
            || objectKey.Length < _prefix.Length + ObjectSuffix.Length)
        {
            return false;
        }

        key = objectKey[_prefix.Length..^ObjectSuffix.Length];
        return XamlStoreKeys.IsValid(key);
    }

    private SemaphoreSlim KeyLock(string key) => _keyLocks[(int)((uint)key.GetHashCode(StringComparison.Ordinal) % KeyLockStripes)];

    private static bool IsConditionFailure(AmazonS3Exception ex) =>
        ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.NotFound;

    private async Task PutAsync(XamlRecord record, byte[] body, string? ifMatch, string? ifNoneMatch, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(body, writable: false);
        var request = new PutObjectRequest
        {
            BucketName = _bucket,
            Key = GetObjectKey(record.Key),
            InputStream = stream,
            AutoCloseStream = false,
            ContentType = ContentType,
            IfMatch = ifMatch,
            IfNoneMatch = ifNoneMatch,
        };
        request.Metadata[ETagMetadataKey] = record.ETag;
        request.Metadata[UpdatedAtMetadataKey] = record.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        if (record.UpdatedBy is not null)
        {
            request.Metadata[UpdatedByMetadataKey] = EncodeMetadata(record.UpdatedBy);
        }

        await _s3.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StoredObject?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        GetObjectResponse response;
        try
        {
            response = await _s3.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = GetObjectKey(key) }, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        using (response)
        {
            string xaml;
            using (var reader = new StreamReader(response.ResponseStream, Utf8, detectEncodingFromByteOrderMarks: false))
            {
                xaml = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }

            var updatedAt = TryGetMetadata(response.Metadata, UpdatedAtMetadataKey) is { } at
                && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                    ? parsed
                    : ToUtc(response.LastModified);
            var updatedBy = TryGetMetadata(response.Metadata, UpdatedByMetadataKey) is { } by ? DecodeMetadata(by) : null;

            // The ETag is always computed from the body, so objects edited by other tools stay consistent.
            var record = new XamlRecord(key, xaml, XamlStoreKeys.ComputeETag(xaml), updatedAt, updatedBy);
            return new StoredObject(record, response.ETag);
        }
    }

    private static string? TryGetMetadata(MetadataCollection? metadata, string name)
    {
        if (metadata is null)
        {
            return null;
        }

        foreach (var key in metadata.Keys)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) || string.Equals(key, "x-amz-meta-" + name, StringComparison.OrdinalIgnoreCase))
            {
                return metadata[key];
            }
        }

        return null;
    }

    private static DateTimeOffset ToUtc(DateTime? value) => value switch
    {
        null => DateTimeOffset.UnixEpoch,
        { Kind: DateTimeKind.Unspecified } v => new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)),
        { } v => new DateTimeOffset(v.ToUniversalTime()),
    };

    private async Task EnsureBucketAsync(CancellationToken cancellationToken)
    {
        if (!_autoCreateBucket)
        {
            return;
        }

        Task task;
        lock (_bucketSync)
        {
            task = _bucketTask ??= CreateBucketIfMissingAsync();
        }

        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (task.IsFaulted)
        {
            lock (_bucketSync)
            {
                if (ReferenceEquals(_bucketTask, task))
                {
                    _bucketTask = null; // Retry on the next call.
                }
            }

            throw;
        }
    }

    private async Task CreateBucketIfMissingAsync()
    {
        if (await AmazonS3Util.DoesS3BucketExistV2Async(_s3, _bucket).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await _s3.PutBucketAsync(new PutBucketRequest { BucketName = _bucket, UseClientRegion = true }).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "BucketAlreadyOwnedByYou")
        {
            // Created concurrently by another instance.
        }
    }

    private sealed record StoredObject(XamlRecord Record, string S3ETag);
}
