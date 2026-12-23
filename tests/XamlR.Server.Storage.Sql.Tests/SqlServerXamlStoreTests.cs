using System.Data.Common;
using Microsoft.Data.SqlClient;
using XamlR.Server.Storage.MSSQL;
using XamlR.Server.Storage.Relational;
using Xunit.Abstractions;

namespace XamlR.Server.Storage.Sql.Tests;

/// <summary>Contract and provider tests for <see cref="SqlServerXamlStore"/> (needs <c>XAMLR_TEST_MSSQL</c>).</summary>
public sealed class SqlServerXamlStoreTests(ITestOutputHelper output) : SqlXamlStoreTestsBase(output)
{
    private string? _schema;

    /// <inheritdoc />
    protected override string EnvironmentVariable => "XAMLR_TEST_MSSQL";

    /// <inheritdoc />
    protected override string OfflineConnectionString => "Server=offline.invalid;User Id=u;Password=p;TrustServerCertificate=True";

    /// <inheritdoc />
    protected override Type StoreType => typeof(SqlServerXamlStore);

    /// <inheritdoc />
    protected override DbXamlStore NewStore(string connectionString, string table, bool autoCreate = true) =>
        new SqlServerXamlStore(new SqlServerXamlStoreOptions { ConnectionString = connectionString, TableName = table, AutoCreate = autoCreate });

    /// <inheritdoc />
    protected override DbXamlStore NewStore(string connectionString, string table, TimeProvider time) =>
        new SqlServerXamlStore(new SqlServerXamlStoreOptions { ConnectionString = connectionString, TableName = table }, time);

    /// <inheritdoc />
    protected override TestServerBuilder Register(TestServerBuilder builder, string connectionString, string table) =>
        builder.AddSqlServerStorage(connectionString, o => o.TableName = table);

    /// <inheritdoc />
    protected override TestServerBuilder Register(TestServerBuilder builder, Func<IServiceProvider, string> connectionString, string table) =>
        builder.AddSqlServerStorage(connectionString, o => o.TableName = table);

    /// <inheritdoc />
    protected override DbConnection CreateRawConnection(string connectionString) => new SqlConnection(connectionString);

    /// <inheritdoc />
    protected override string DropTableSql(string table) => $"DROP TABLE IF EXISTS [{table}]";

    [Theory]
    [InlineData("bad schema")]
    [InlineData("s]x")]
    public void Invalid_schema_names_are_rejected(string schema)
    {
        Assert.Throws<ArgumentException>(() => new SqlServerXamlStore(new SqlServerXamlStoreOptions { ConnectionString = OfflineConnectionString, Schema = schema }));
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
        await using var store = new SqlServerXamlStore(new SqlServerXamlStoreOptions { ConnectionString = cs, Schema = _schema });
        Assert.Equal(DbXamlStoreOptions.DefaultTableName, store.TableName);
        await store.SaveAsync("home", Xaml1, null, null);
        await using var sameTable = new SqlServerXamlStore(new SqlServerXamlStoreOptions { ConnectionString = cs, Schema = _schema, AutoCreate = false });
        Assert.Equal(Xaml1, (await sameTable.GetAsync("home"))!.Xaml);
    }

    /// <inheritdoc />
    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_schema is not null)
        {
            await ExecuteRawAsync($"DROP TABLE IF EXISTS [{_schema}].[{DbXamlStoreOptions.DefaultTableName}]; DROP SCHEMA IF EXISTS [{_schema}]");
        }
    }
}
