using System.Data.Common;
using Npgsql;
using XamlR.Server.Storage.Relational;

namespace XamlR.Server.Storage.PostgreSQL;

/// <summary>Options of <see cref="PostgreSqlXamlStore"/>.</summary>
public sealed class PostgreSqlXamlStoreOptions : DbXamlStoreOptions
{
    /// <summary>Schema of the table; <see langword="null"/> (default) uses the connection's <c>search_path</c>. Created when missing if <see cref="DbXamlStoreOptions.AutoCreate"/>.</summary>
    public string? Schema { get; set; }
}

/// <summary>
/// <see cref="IXamlStore"/> over PostgreSQL (Npgsql). Table:
/// <c>key varchar(256) COLLATE "C" PRIMARY KEY, xaml text, etag varchar(64), updated_at timestamptz, updated_by varchar(256) NULL</c>.
/// Upsert is <c>INSERT … ON CONFLICT DO UPDATE</c>; create-only is <c>INSERT … ON CONFLICT DO NOTHING</c>.
/// </summary>
public sealed class PostgreSqlXamlStore : DbXamlStore
{
    /// <summary>Creates the store with its own <see cref="NpgsqlDataSource"/> built from <see cref="DbXamlStoreOptions.ConnectionString"/>.</summary>
    /// <param name="options">Options (connection string required).</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public PostgreSqlXamlStore(PostgreSqlXamlStoreOptions options, TimeProvider? time = null)
        : base(CreateDataSource(options), ownsDataSource: true, options.TableName, options.Schema, options.AutoCreate, time)
    {
    }

    /// <summary>Creates the store over an existing data source (not disposed by the store).</summary>
    /// <param name="dataSource">Npgsql data source.</param>
    /// <param name="options">Options (the connection string is ignored); defaults when <see langword="null"/>.</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public PostgreSqlXamlStore(NpgsqlDataSource dataSource, PostgreSqlXamlStoreOptions? options = null, TimeProvider? time = null)
        : base(dataSource, ownsDataSource: false, (options ??= new()).TableName, options.Schema, options.AutoCreate, time)
    {
    }

    /// <inheritdoc />
    protected override string QuoteIdentifier(string identifier) => "\"" + identifier + "\"";

    /// <inheritdoc />
    protected override IEnumerable<string> GetCreateTableSql()
    {
        if (Schema is not null)
        {
            yield return $"CREATE SCHEMA IF NOT EXISTS {QuoteIdentifier(Schema)}";
        }

        yield return $"""
            CREATE TABLE IF NOT EXISTS {QualifiedTableName} (
                "key" varchar({MaxKeyLength}) COLLATE "C" NOT NULL PRIMARY KEY,
                "xaml" text NOT NULL,
                "etag" varchar({ETagLength}) NOT NULL,
                "updated_at" timestamptz NOT NULL,
                "updated_by" varchar({MaxUpdatedByLength}) NULL)
            """;
    }

    /// <inheritdoc />
    protected override string GetUpsertSql() =>
        base.GetInsertSql()
        + " ON CONFLICT (\"key\") DO UPDATE SET \"xaml\" = EXCLUDED.\"xaml\", \"etag\" = EXCLUDED.\"etag\", "
        + "\"updated_at\" = EXCLUDED.\"updated_at\", \"updated_by\" = EXCLUDED.\"updated_by\"";

    /// <inheritdoc />
    protected override string GetInsertSql() => base.GetInsertSql() + " ON CONFLICT (\"key\") DO NOTHING";

    /// <inheritdoc />
    protected override string GetSelectAllSql() => base.GetSelectAllSql() + " COLLATE \"C\"";

    /// <inheritdoc />
    protected override bool IsUniqueViolation(DbException exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private static NpgsqlDataSource CreateDataSource(PostgreSqlXamlStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConnectionString, nameof(options) + "." + nameof(options.ConnectionString));
        DbIdentifier.Validate(options.TableName, nameof(options) + "." + nameof(options.TableName));
        if (options.Schema is not null)
        {
            DbIdentifier.Validate(options.Schema, nameof(options) + "." + nameof(options.Schema));
        }

        return NpgsqlDataSource.Create(options.ConnectionString);
    }
}
