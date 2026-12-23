using System.Data;
using System.Data.Common;
using MySqlConnector;
using XamlR.Server.Storage.Relational;

namespace XamlR.Server.Storage.MySQL;

/// <summary>Options of <see cref="MySqlXamlStore"/>. The database is the one in the connection string.</summary>
public sealed class MySqlXamlStoreOptions : DbXamlStoreOptions;

/// <summary>
/// <see cref="IXamlStore"/> over MySQL 8+ / MariaDB (MySqlConnector). Table (InnoDB, utf8mb4):
/// <c>`key` varchar(256) utf8mb4_bin PRIMARY KEY, `xaml` longtext utf8mb4, `etag` varchar(64), `updated_at` datetime(6) (UTC),
/// `updated_by` varchar(256) NULL</c>. Upsert is <c>INSERT … ON DUPLICATE KEY UPDATE</c>.
/// </summary>
/// <remarks>
/// Conditional updates rely on the server reporting <em>matched</em> rows, so the connection must not use
/// <c>UseAffectedRows=true</c>; the store forces it off on connection strings it is given and rejects data sources that
/// turn it on.
/// </remarks>
public sealed class MySqlXamlStore : DbXamlStore
{
    private const string Charset = "CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";

    /// <summary>Creates the store with its own <see cref="MySqlDataSource"/> built from <see cref="DbXamlStoreOptions.ConnectionString"/>.</summary>
    /// <param name="options">Options (connection string required).</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public MySqlXamlStore(MySqlXamlStoreOptions options, TimeProvider? time = null)
        : base(CreateDataSource(options), ownsDataSource: true, options.TableName, schema: null, options.AutoCreate, time)
    {
    }

    /// <summary>Creates the store over an existing data source (not disposed by the store).</summary>
    /// <param name="dataSource">MySqlConnector data source; must not use <c>UseAffectedRows=true</c>.</param>
    /// <param name="options">Options (the connection string is ignored); defaults when <see langword="null"/>.</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public MySqlXamlStore(MySqlDataSource dataSource, MySqlXamlStoreOptions? options = null, TimeProvider? time = null)
        : base(CheckDataSource(dataSource), ownsDataSource: false, (options ??= new()).TableName, schema: null, options.AutoCreate, time)
    {
    }

    /// <inheritdoc />
    protected override DbType TimestampDbType => DbType.DateTime;

    /// <inheritdoc />
    protected override string QuoteIdentifier(string identifier) => "`" + identifier + "`";

    /// <inheritdoc />
    protected override IEnumerable<string> GetCreateTableSql()
    {
        yield return $"""
            CREATE TABLE IF NOT EXISTS {QualifiedTableName} (
                `key` varchar({MaxKeyLength}) {Charset} NOT NULL,
                `xaml` longtext {Charset} NOT NULL,
                `etag` varchar({ETagLength}) {Charset} NOT NULL,
                `updated_at` datetime(6) NOT NULL,
                `updated_by` varchar({MaxUpdatedByLength}) {Charset} NULL,
                PRIMARY KEY (`key`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
            """;
    }

    /// <inheritdoc />
    protected override string GetUpsertSql() =>
        GetInsertSql()
        + $" ON DUPLICATE KEY UPDATE `xaml` = {XamlParameter}, `etag` = {ETagParameter}, `updated_at` = {UpdatedAtParameter}, `updated_by` = {UpdatedByParameter}";

    /// <inheritdoc />
    protected override string GetSelectAllSql() => base.GetSelectAllSql() + " COLLATE utf8mb4_bin";

    /// <inheritdoc />
    protected override bool IsUniqueViolation(DbException exception) =>
        exception is MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyEntry };

    /// <inheritdoc />
    protected override object ToDbTimestamp(DateTimeOffset utc) => DateTime.SpecifyKind(utc.UtcDateTime, DateTimeKind.Unspecified);

    /// <inheritdoc />
    protected override DateTimeOffset ReadTimestamp(DbDataReader reader, int ordinal) =>
        new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));

    private static MySqlDataSource CreateDataSource(MySqlXamlStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConnectionString, nameof(options) + "." + nameof(options.ConnectionString));
        DbIdentifier.Validate(options.TableName, nameof(options) + "." + nameof(options.TableName));
        var builder = new MySqlConnectionStringBuilder(options.ConnectionString) { UseAffectedRows = false };
        return new MySqlDataSource(builder.ConnectionString);
    }

    private static MySqlDataSource CheckDataSource(MySqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        if (new MySqlConnectionStringBuilder(dataSource.ConnectionString).UseAffectedRows)
        {
            throw new ArgumentException("The MySQL data source must not use 'UseAffectedRows=true' (conditional saves need matched-row counts).", nameof(dataSource));
        }

        return dataSource;
    }
}
