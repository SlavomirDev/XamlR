using System.Data.Common;
using Npgsql;
using XamlR.Server.Storage.PostgreSQL;
using XamlR.Server.Storage.Relational;
using Xunit.Abstractions;

namespace XamlR.Server.Storage.Sql.Tests;

/// <summary>Contract and provider tests for <see cref="PostgreSqlXamlStore"/> (needs <c>XAMLR_TEST_POSTGRES</c>).</summary>
public sealed class PostgreSqlXamlStoreTests(ITestOutputHelper output) : SqlXamlStoreTestsBase(output)
{
    private string? _schema;

    /// <inheritdoc />
    protected override string EnvironmentVariable => "XAMLR_TEST_POSTGRES";

    /// <inheritdoc />
    protected override string OfflineConnectionString => "Host=offline.invalid;Username=u;Password=p;Database=d";

    /// <inheritdoc />
    protected override Type StoreType => typeof(PostgreSqlXamlStore);

    /// <inheritdoc />
    protected override DbXamlStore NewStore(string connectionString, string table, bool autoCreate = true) =>
        new PostgreSqlXamlStore(new PostgreSqlXamlStoreOptions { ConnectionString = connectionString, TableName = table, AutoCreate = autoCreate });

    /// <inheritdoc />
    protected override DbXamlStore NewStore(string connectionString, string table, TimeProvider time) =>
        new PostgreSqlXamlStore(new PostgreSqlXamlStoreOptions { ConnectionString = connectionString, TableName = table }, time);

    /// <inheritdoc />
    protected override TestServerBuilder Register(TestServerBuilder builder, string connectionString, string table) =>
        builder.AddPostgreSqlStorage(connectionString, o => o.TableName = table);

    /// <inheritdoc />
    protected override TestServerBuilder Register(TestServerBuilder builder, Func<IServiceProvider, string> connectionString, string table) =>
        builder.AddPostgreSqlStorage(connectionString, o => o.TableName = table);

    /// <inheritdoc />
    protected override DbConnection CreateRawConnection(string connectionString) => new NpgsqlConnection(connectionString);

    /// <inheritdoc />
    protected override string DropTableSql(string table) => $"DROP TABLE IF EXISTS \"{table}\"";

    [Theory]
    [InlineData("bad schema")]
    [InlineData("s\"x")]
    public void Invalid_schema_names_are_rejected(string schema)
    {
        Assert.Throws<ArgumentException>(() => new PostgreSqlXamlStore(new PostgreSqlXamlStoreOptions { ConnectionString = OfflineConnectionString, Schema = schema }));
    }

    [Fact]
    public async Task Schema_is_created_and_used()
    {
        if (ConnectionString is not { } cs)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        _schema = "tn_schema_" + Guid.NewGuid().ToString("N")[..16];
        await using var store = new PostgreSqlXamlStore(new PostgreSqlXamlStoreOptions { ConnectionString = cs, Schema = _schema });
        Assert.Equal(DbXamlStoreOptions.DefaultTableName, store.TableName);
        await store.SaveAsync("home", Xaml1, null, null);
        await using var sameTable = new PostgreSqlXamlStore(new PostgreSqlXamlStoreOptions { ConnectionString = cs, Schema = _schema, AutoCreate = false });
        Assert.Equal(Xaml1, (await sameTable.GetAsync("home"))!.Xaml);
    }

    [Fact]
    public async Task Works_over_an_external_data_source_without_disposing_it()
    {
        if (ConnectionString is not { } cs)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        await using var dataSource = NpgsqlDataSource.Create(cs);
        var table = NewTableName();
        TrackTable(table);
        await using (var store = new PostgreSqlXamlStore(dataSource, new PostgreSqlXamlStoreOptions { TableName = table }))
        {
            await store.SaveAsync("home", Xaml1, null, null);
        }

        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM \"{table}\"";
        Assert.Equal(1L, await command.ExecuteScalarAsync());
    }

    /// <inheritdoc />
    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_schema is not null)
        {
            await ExecuteRawAsync($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE");
        }
    }
}
