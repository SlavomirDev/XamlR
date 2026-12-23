using System.Data;
using System.Data.Common;

namespace XamlR.Server.Storage.Relational;

/// <summary>
/// Base class of the relational <see cref="IXamlStore"/> providers (ARCHITECTURE §11). Implements the ADO.NET work using
/// only <see cref="System.Data.Common"/>: connections from a <see cref="DbDataSource"/>, parameterized SQL, optimistic
/// concurrency and table auto-creation. Derived classes supply the dialect: identifier quoting, DDL, upsert and the
/// detection of unique-key violations.
/// </summary>
/// <remarks>
/// <para>
/// Table layout (column names are fixed): <c>key</c> (primary key, binary/ordinal collation), <c>xaml</c> (full Unicode
/// text), <c>etag</c> (<see cref="XamlStoreKeys.ComputeETag"/> of <c>xaml</c>), <c>updated_at</c> (UTC, millisecond
/// precision), <c>updated_by</c> (nullable).
/// </para>
/// <para>
/// Every conditional operation is a single atomic statement: <c>UPDATE … WHERE key = @key AND etag = @expected</c>,
/// <c>DELETE … WHERE key = @key AND etag = @expected</c>, or an <c>INSERT</c> that fails (or does nothing) on the
/// primary key. When such a statement affects no row, the current ETag is read to report the conflict.
/// </para>
/// </remarks>
public abstract class DbXamlStore : IXamlStore, IAsyncDisposable, IDisposable
{
    /// <summary>Maximum key length stored (the key column is 256 characters; screen ids are shorter).</summary>
    public const int MaxKeyLength = 256;

    /// <summary>Maximum length of <c>updated_by</c>; longer values are truncated.</summary>
    public const int MaxUpdatedByLength = 256;

    /// <summary>Length of the <c>etag</c> column.</summary>
    public const int ETagLength = 64;

    /// <summary>Column holding the key.</summary>
    protected const string KeyColumn = "key";

    /// <summary>Column holding the XAML.</summary>
    protected const string XamlColumn = "xaml";

    /// <summary>Column holding the ETag.</summary>
    protected const string ETagColumn = "etag";

    /// <summary>Column holding the last save time (UTC).</summary>
    protected const string UpdatedAtColumn = "updated_at";

    /// <summary>Column holding the last editor.</summary>
    protected const string UpdatedByColumn = "updated_by";

    /// <summary>Parameter carrying the key.</summary>
    protected const string KeyParameter = "@key";

    /// <summary>Parameter carrying the XAML.</summary>
    protected const string XamlParameter = "@xaml";

    /// <summary>Parameter carrying the new ETag.</summary>
    protected const string ETagParameter = "@etag";

    /// <summary>Parameter carrying the save time.</summary>
    protected const string UpdatedAtParameter = "@updated_at";

    /// <summary>Parameter carrying the editor.</summary>
    protected const string UpdatedByParameter = "@updated_by";

    /// <summary>Parameter carrying the expected (current) ETag of a conditional operation.</summary>
    protected const string ExpectedETagParameter = "@expected";

    // A conditional statement that affects no row is retried only when the re-read shows the expected state again
    // (the record was replaced or deleted and re-created in between); this bounds that loop.
    private const int MaxConditionalAttempts = 5;
    private const int MaxCreateAttempts = 3;

    private readonly bool _ownsDataSource;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _createLock = new(1, 1);
    private volatile bool _created;
    private SqlTexts? _sql;

    /// <summary>Creates the store.</summary>
    /// <param name="dataSource">Source of connections.</param>
    /// <param name="ownsDataSource">Whether <see cref="Dispose()"/> disposes <paramref name="dataSource"/>.</param>
    /// <param name="tableName">Table name (validated with <see cref="DbIdentifier.Validate"/>).</param>
    /// <param name="schema">Schema, or <see langword="null"/> for the connection's default (validated when set).</param>
    /// <param name="autoCreate">Create the table on first use when it does not exist.</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    protected DbXamlStore(DbDataSource dataSource, bool ownsDataSource, string tableName, string? schema, bool autoCreate, TimeProvider? time)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        DataSource = dataSource;
        _ownsDataSource = ownsDataSource;
        TableName = DbIdentifier.Validate(tableName, nameof(tableName));
        Schema = schema is null ? null : DbIdentifier.Validate(schema, nameof(schema));
        AutoCreate = autoCreate;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Table name.</summary>
    public string TableName { get; }

    /// <summary>Schema, or <see langword="null"/> for the connection's default.</summary>
    public string? Schema { get; }

    /// <summary>Whether the table is created on first use.</summary>
    public bool AutoCreate { get; }

    /// <summary>Source of connections.</summary>
    protected DbDataSource DataSource { get; }

    /// <summary>The quoted, schema-qualified table name for use in SQL.</summary>
    protected string QualifiedTableName =>
        Schema is null ? QuoteIdentifier(TableName) : QuoteIdentifier(Schema) + "." + QuoteIdentifier(TableName);

    /// <summary>The five columns, quoted, in table order: key, xaml, etag, updated_at, updated_by.</summary>
    protected string ColumnList =>
        $"{Q(KeyColumn)}, {Q(XamlColumn)}, {Q(ETagColumn)}, {Q(UpdatedAtColumn)}, {Q(UpdatedByColumn)}";

    private SqlTexts Sql => _sql ??= new SqlTexts(
        [.. GetCreateTableSql()],
        GetSelectOneSql(),
        GetSelectAllSql(),
        GetSelectETagSql(),
        GetUpsertSql(),
        GetInsertSql(),
        GetConditionalUpdateSql(),
        GetDeleteSql(conditional: false),
        GetDeleteSql(conditional: true));

    /// <inheritdoc />
    public async Task<XamlRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!XamlStoreKeys.IsValid(key))
        {
            return null;
        }

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = CreateCommand(connection, Sql.SelectOne);
            await using (command.ConfigureAwait(false))
            {
                AddParameter(command, KeyParameter, key, DbType.String, MaxKeyLength);
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRecord(reader) : null;
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<XamlRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        var records = new List<XamlRecord>();
        var connection = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = CreateCommand(connection, Sql.SelectAll);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        records.Add(ReadRecord(reader));
                    }
                }
            }
        }

        // The SQL already orders by key with a binary collation; sorting again guarantees ordinal order even when the
        // table was created by hand with another collation.
        records.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        return records;
    }

    /// <inheritdoc />
    public async Task<XamlRecord> SaveAsync(string key, string xaml, string? expectedETag, string? updatedBy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(xaml);
        XamlStoreKeys.Validate(key, xaml);
        if (key.Length > MaxKeyLength)
        {
            throw new ArgumentException($"Keys longer than {MaxKeyLength} characters cannot be stored.", nameof(key));
        }

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        var record = new XamlRecord(key, xaml, XamlStoreKeys.ComputeETag(xaml), Now(), TruncateUpdatedBy(updatedBy));
        var connection = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (expectedETag is null)
            {
                await ExecuteWriteAsync(connection, Sql.Upsert, record, null, cancellationToken).ConfigureAwait(false);
                return record;
            }

            string? current = null;
            for (var attempt = 0; attempt < MaxConditionalAttempts; attempt++)
            {
                if (expectedETag.Length == 0)
                {
                    int rows;
                    try
                    {
                        rows = await ExecuteWriteAsync(connection, Sql.Insert, record, null, cancellationToken).ConfigureAwait(false);
                    }
                    catch (DbException ex) when (IsUniqueViolation(ex))
                    {
                        rows = 0;
                    }

                    if (rows > 0)
                    {
                        return record;
                    }

                    current = await ReadETagAsync(connection, key, cancellationToken).ConfigureAwait(false);
                    if (current is not null)
                    {
                        throw new XamlStoreConflictException(key, current);
                    }
                }
                else
                {
                    var rows = await ExecuteWriteAsync(connection, Sql.ConditionalUpdate, record, expectedETag, cancellationToken).ConfigureAwait(false);
                    if (rows > 0)
                    {
                        return record;
                    }

                    current = await ReadETagAsync(connection, key, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(current, expectedETag, StringComparison.Ordinal))
                    {
                        throw new XamlStoreConflictException(key, current);
                    }
                }
            }

            throw new XamlStoreConflictException(key, current);
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string key, string? expectedETag, CancellationToken cancellationToken = default)
    {
        if (!XamlStoreKeys.IsValid(key))
        {
            return false;
        }

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (expectedETag is null)
            {
                return await ExecuteDeleteAsync(connection, Sql.Delete, key, null, cancellationToken).ConfigureAwait(false) > 0;
            }

            string? current = null;
            for (var attempt = 0; attempt < MaxConditionalAttempts; attempt++)
            {
                if (await ExecuteDeleteAsync(connection, Sql.ConditionalDelete, key, expectedETag, cancellationToken).ConfigureAwait(false) > 0)
                {
                    return true;
                }

                current = await ReadETagAsync(connection, key, cancellationToken).ConfigureAwait(false);
                if (current is null)
                {
                    return false;
                }

                if (!string.Equals(current, expectedETag, StringComparison.Ordinal))
                {
                    throw new XamlStoreConflictException(key, current);
                }
            }

            throw new XamlStoreConflictException(key, current);
        }
    }

    /// <summary>
    /// Creates the table (and the schema, where the dialect supports it) when it does not exist, regardless of
    /// <see cref="AutoCreate"/>. Idempotent and safe to call concurrently, also from several processes.
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task EnsureTableAsync(CancellationToken cancellationToken = default)
    {
        if (_created)
        {
            return;
        }

        await _createLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_created)
            {
                return;
            }

            var connection = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        foreach (var statement in Sql.CreateTable)
                        {
                            var command = CreateCommand(connection, statement);
                            await using (command.ConfigureAwait(false))
                            {
                                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                            }
                        }

                        break;
                    }
                    catch (DbException) when (attempt < MaxCreateAttempts)
                    {
                        // Another process may be creating the same table at this moment ("if not exists" is not atomic
                        // in every database); by the next attempt the table exists and the DDL is a no-op.
                        await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            _created = true;
        }
        finally
        {
            _createLock.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases resources asynchronously (the data source when owned).</summary>
    protected virtual async ValueTask DisposeAsyncCore()
    {
        if (_ownsDataSource)
        {
            await DataSource.DisposeAsync().ConfigureAwait(false);
        }

        _createLock.Dispose();
    }

    /// <summary>Releases resources (the data source when owned).</summary>
    /// <param name="disposing"><see langword="true"/> when called from <see cref="Dispose()"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_ownsDataSource)
            {
                DataSource.Dispose();
            }

            _createLock.Dispose();
        }
    }

    /// <summary>Quotes an identifier (already validated with <see cref="DbIdentifier"/>), e.g. <c>"name"</c> or <c>[name]</c>.</summary>
    /// <param name="identifier">Table, schema or column name.</param>
    protected abstract string QuoteIdentifier(string identifier);

    /// <summary>
    /// Statements that create the table (and schema) when missing, executed in order. Each must be a no-op when the
    /// object exists. The key column must use a binary (ordinal) collation; <c>updated_at</c> must keep milliseconds.
    /// </summary>
    protected abstract IEnumerable<string> GetCreateTableSql();

    /// <summary>
    /// An atomic insert-or-replace of all five columns from <see cref="KeyParameter"/>, <see cref="XamlParameter"/>,
    /// <see cref="ETagParameter"/>, <see cref="UpdatedAtParameter"/> and <see cref="UpdatedByParameter"/>.
    /// </summary>
    protected abstract string GetUpsertSql();

    /// <summary>Returns <see langword="true"/> when <paramref name="exception"/> is a primary/unique key violation.</summary>
    /// <param name="exception">Exception raised by an insert.</param>
    protected abstract bool IsUniqueViolation(DbException exception);

    /// <summary>
    /// Create-only insert of all five columns. It must either fail with a unique violation (see
    /// <see cref="IsUniqueViolation"/>) or affect no row when the key exists. Default: a plain <c>INSERT</c>.
    /// </summary>
    protected virtual string GetInsertSql() =>
        $"INSERT INTO {QualifiedTableName} ({ColumnList}) VALUES ({KeyParameter}, {XamlParameter}, {ETagParameter}, {UpdatedAtParameter}, {UpdatedByParameter})";

    /// <summary>
    /// Single-statement conditional update: sets <c>xaml</c>, <c>etag</c>, <c>updated_at</c>, <c>updated_by</c> where
    /// the key is <see cref="KeyParameter"/> and the ETag is <see cref="ExpectedETagParameter"/>; must report the number of
    /// matched rows.
    /// </summary>
    protected virtual string GetConditionalUpdateSql() =>
        $"UPDATE {QualifiedTableName} SET {Q(XamlColumn)} = {XamlParameter}, {Q(ETagColumn)} = {ETagParameter}, "
        + $"{Q(UpdatedAtColumn)} = {UpdatedAtParameter}, {Q(UpdatedByColumn)} = {UpdatedByParameter} "
        + $"WHERE {Q(KeyColumn)} = {KeyParameter} AND {Q(ETagColumn)} = {ExpectedETagParameter}";

    /// <summary>Delete by key, and by ETag (<see cref="ExpectedETagParameter"/>) when <paramref name="conditional"/>.</summary>
    /// <param name="conditional">Whether the ETag must match.</param>
    protected virtual string GetDeleteSql(bool conditional) =>
        $"DELETE FROM {QualifiedTableName} WHERE {Q(KeyColumn)} = {KeyParameter}"
        + (conditional ? $" AND {Q(ETagColumn)} = {ExpectedETagParameter}" : string.Empty);

    /// <summary>Selects the five columns (in table order) of the record with key <see cref="KeyParameter"/>.</summary>
    protected virtual string GetSelectOneSql() =>
        $"SELECT {ColumnList} FROM {QualifiedTableName} WHERE {Q(KeyColumn)} = {KeyParameter}";

    /// <summary>Selects the five columns of every record, ordered by key with a binary (ordinal) collation.</summary>
    protected virtual string GetSelectAllSql() =>
        $"SELECT {ColumnList} FROM {QualifiedTableName} ORDER BY {Q(KeyColumn)}";

    /// <summary>Selects the ETag of the record with key <see cref="KeyParameter"/>.</summary>
    protected virtual string GetSelectETagSql() =>
        $"SELECT {Q(ETagColumn)} FROM {QualifiedTableName} WHERE {Q(KeyColumn)} = {KeyParameter}";

    /// <summary><see cref="DbType"/> of the <see cref="UpdatedAtParameter"/>. Default <see cref="DbType.DateTimeOffset"/>.</summary>
    protected virtual DbType TimestampDbType => DbType.DateTimeOffset;

    /// <summary>Converts a UTC time to the value of <see cref="UpdatedAtParameter"/>. Default: the value itself.</summary>
    /// <param name="utc">Save time (UTC, whole milliseconds).</param>
    protected virtual object ToDbTimestamp(DateTimeOffset utc) => utc;

    /// <summary>Reads <c>updated_at</c> as UTC. Default: <see cref="DbDataReader.GetFieldValue{T}(int)"/> of <see cref="DateTimeOffset"/>.</summary>
    /// <param name="reader">Reader positioned on a row.</param>
    /// <param name="ordinal">Column ordinal.</param>
    protected virtual DateTimeOffset ReadTimestamp(DbDataReader reader, int ordinal) =>
        reader.GetFieldValue<DateTimeOffset>(ordinal).ToUniversalTime();

    private string Q(string identifier) => QuoteIdentifier(identifier);

    private DateTimeOffset Now()
    {
        // Truncated to whole milliseconds so the returned record equals what every supported column type stores.
        var ticks = _time.GetUtcNow().UtcTicks;
        return new DateTimeOffset(ticks - (ticks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
    }

    private static string? TruncateUpdatedBy(string? updatedBy)
    {
        if (updatedBy is null || updatedBy.Length <= MaxUpdatedByLength)
        {
            return updatedBy;
        }

        var length = char.IsHighSurrogate(updatedBy[MaxUpdatedByLength - 1]) ? MaxUpdatedByLength - 1 : MaxUpdatedByLength;
        return updatedBy[..length];
    }

    private async Task EnsureCreatedAsync(CancellationToken cancellationToken)
    {
        if (AutoCreate && !_created)
        {
            await EnsureTableAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<int> ExecuteWriteAsync(DbConnection connection, string sql, XamlRecord record, string? expectedETag, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, sql);
        await using (command.ConfigureAwait(false))
        {
            AddParameter(command, KeyParameter, record.Key, DbType.String, MaxKeyLength);
            AddParameter(command, XamlParameter, record.Xaml, DbType.String, -1);
            AddParameter(command, ETagParameter, record.ETag, DbType.String, ETagLength);
            AddParameter(command, UpdatedAtParameter, ToDbTimestamp(record.UpdatedAt), TimestampDbType, 0);
            AddParameter(command, UpdatedByParameter, record.UpdatedBy, DbType.String, MaxUpdatedByLength);
            if (expectedETag is not null)
            {
                AddParameter(command, ExpectedETagParameter, expectedETag, DbType.String, ETagLength);
            }

            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> ExecuteDeleteAsync(DbConnection connection, string sql, string key, string? expectedETag, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, sql);
        await using (command.ConfigureAwait(false))
        {
            AddParameter(command, KeyParameter, key, DbType.String, MaxKeyLength);
            if (expectedETag is not null)
            {
                AddParameter(command, ExpectedETagParameter, expectedETag, DbType.String, ETagLength);
            }

            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string?> ReadETagAsync(DbConnection connection, string key, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, Sql.SelectETag);
        await using (command.ConfigureAwait(false))
        {
            AddParameter(command, KeyParameter, key, DbType.String, MaxKeyLength);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
    }

    private XamlRecord ReadRecord(DbDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        ReadTimestamp(reader, 3),
        reader.IsDBNull(4) ? null : reader.GetString(4));

    private static DbCommand CreateCommand(DbConnection connection, string sql)
    {
        var command = connection.CreateCommand();
#pragma warning disable CA2100 // SQL is built only from validated, quoted identifiers; all values are parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        return command;
    }

    private static void AddParameter(DbCommand command, string name, object? value, DbType type, int size)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        if (size != 0)
        {
            parameter.Size = size;
        }

        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private sealed record SqlTexts(
        string[] CreateTable,
        string SelectOne,
        string SelectAll,
        string SelectETag,
        string Upsert,
        string Insert,
        string ConditionalUpdate,
        string Delete,
        string ConditionalDelete);
}
