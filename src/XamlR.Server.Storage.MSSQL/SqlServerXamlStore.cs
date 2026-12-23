using System.Data.Common;
using Microsoft.Data.SqlClient;
using XamlR.Server.Storage.Relational;

namespace XamlR.Server.Storage.MSSQL;

/// <summary>Options of <see cref="SqlServerXamlStore"/>.</summary>
public sealed class SqlServerXamlStoreOptions : DbXamlStoreOptions
{
    /// <summary>Schema of the table; <see langword="null"/> (default) uses the user's default schema (usually <c>dbo</c>). Created when missing if <see cref="DbXamlStoreOptions.AutoCreate"/>.</summary>
    public string? Schema { get; set; }
}

/// <summary>
/// <see cref="IXamlStore"/> over Microsoft SQL Server / Azure SQL (Microsoft.Data.SqlClient). Table:
/// <c>[key] nvarchar(256) COLLATE Latin1_General_BIN2 PRIMARY KEY, [xaml] nvarchar(max), [etag] nvarchar(64),
/// [updated_at] datetimeoffset(3), [updated_by] nvarchar(256) NULL</c>. Upsert is <c>MERGE … WITH (HOLDLOCK)</c>.
/// </summary>
public sealed class SqlServerXamlStore : DbXamlStore
{
    /// <summary>Binary collation of the key and ETag columns (ordinal comparison and ordering).</summary>
    private const string BinaryCollation = "Latin1_General_BIN2";

    /// <summary>Creates the store with its own data source built from <see cref="DbXamlStoreOptions.ConnectionString"/>.</summary>
    /// <param name="options">Options (connection string required).</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public SqlServerXamlStore(SqlServerXamlStoreOptions options, TimeProvider? time = null)
        : base(CreateDataSource(options), ownsDataSource: true, options.TableName, options.Schema, options.AutoCreate, time)
    {
    }

    /// <summary>Creates the store over an existing data source (not disposed by the store).</summary>
    /// <param name="dataSource">A SQL Server data source, e.g. <c>SqlClientFactory.Instance.CreateDataSource(connectionString)</c>.</param>
    /// <param name="options">Options (the connection string is ignored); defaults when <see langword="null"/>.</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public SqlServerXamlStore(DbDataSource dataSource, SqlServerXamlStoreOptions? options = null, TimeProvider? time = null)
        : base(dataSource, ownsDataSource: false, (options ??= new()).TableName, options.Schema, options.AutoCreate, time)
    {
    }

    /// <inheritdoc />
    protected override string QuoteIdentifier(string identifier) => "[" + identifier + "]";

    /// <inheritdoc />
    protected override IEnumerable<string> GetCreateTableSql()
    {
        // Identifiers are validated ([A-Za-z0-9_]) so they can be embedded in the string literals below.
        if (Schema is not null)
        {
            yield return $"IF SCHEMA_ID(N'{Schema}') IS NULL EXEC(N'CREATE SCHEMA {QuoteIdentifier(Schema)}')";
        }

        yield return $"""
            IF OBJECT_ID(N'{QualifiedTableName}', N'U') IS NULL
            CREATE TABLE {QualifiedTableName} (
                [key] nvarchar({MaxKeyLength}) COLLATE {BinaryCollation} NOT NULL PRIMARY KEY,
                [xaml] nvarchar(max) NOT NULL,
                [etag] nvarchar({ETagLength}) COLLATE {BinaryCollation} NOT NULL,
                [updated_at] datetimeoffset(3) NOT NULL,
                [updated_by] nvarchar({MaxUpdatedByLength}) NULL)
            """;
    }

    /// <inheritdoc />
    protected override string GetUpsertSql() => $"""
        MERGE {QualifiedTableName} WITH (HOLDLOCK) AS target
        USING (SELECT {KeyParameter} AS [key]) AS source ON target.[key] = source.[key]
        WHEN MATCHED THEN UPDATE SET [xaml] = {XamlParameter}, [etag] = {ETagParameter}, [updated_at] = {UpdatedAtParameter}, [updated_by] = {UpdatedByParameter}
        WHEN NOT MATCHED THEN INSERT ({ColumnList}) VALUES ({KeyParameter}, {XamlParameter}, {ETagParameter}, {UpdatedAtParameter}, {UpdatedByParameter});
        """;

    /// <inheritdoc />
    protected override string GetSelectAllSql() => base.GetSelectAllSql() + " COLLATE " + BinaryCollation;

    /// <inheritdoc />
    protected override bool IsUniqueViolation(DbException exception) =>
        exception is SqlException { Number: 2627 or 2601 };

    private static DbDataSource CreateDataSource(SqlServerXamlStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConnectionString, nameof(options) + "." + nameof(options.ConnectionString));
        DbIdentifier.Validate(options.TableName, nameof(options) + "." + nameof(options.TableName));
        if (options.Schema is not null)
        {
            DbIdentifier.Validate(options.Schema, nameof(options) + "." + nameof(options.Schema));
        }

        return SqlClientFactory.Instance.CreateDataSource(options.ConnectionString);
    }
}
