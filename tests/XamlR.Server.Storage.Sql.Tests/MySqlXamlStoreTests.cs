using System.Data.Common;
using MySqlConnector;
using XamlR.Server.Storage.MySQL;
using XamlR.Server.Storage.Relational;
using Xunit.Abstractions;

namespace XamlR.Server.Storage.Sql.Tests;

/// <summary>Contract and provider tests for <see cref="MySqlXamlStore"/> (needs <c>XAMLR_TEST_MYSQL</c>).</summary>
public sealed class MySqlXamlStoreTests(ITestOutputHelper output) : SqlXamlStoreTestsBase(output)
{
    /// <inheritdoc />
    protected override string EnvironmentVariable => "XAMLR_TEST_MYSQL";

    /// <inheritdoc />
    protected override string OfflineConnectionString => "Server=offline.invalid;User ID=u;Password=p;Database=d";

    /// <inheritdoc />
    protected override Type StoreType => typeof(MySqlXamlStore);

    /// <inheritdoc />
    protected override DbXamlStore NewStore(string connectionString, string table, bool autoCreate = true) =>
        new MySqlXamlStore(new MySqlXamlStoreOptions { ConnectionString = connectionString, TableName = table, AutoCreate = autoCreate });

    /// <inheritdoc />
    protected override DbXamlStore NewStore(string connectionString, string table, TimeProvider time) =>
        new MySqlXamlStore(new MySqlXamlStoreOptions { ConnectionString = connectionString, TableName = table }, time);

    /// <inheritdoc />
    protected override TestServerBuilder Register(TestServerBuilder builder, string connectionString, string table) =>
        builder.AddMySqlStorage(connectionString, o => o.TableName = table);

    /// <inheritdoc />
    protected override TestServerBuilder Register(TestServerBuilder builder, Func<IServiceProvider, string> connectionString, string table) =>
        builder.AddMySqlStorage(connectionString, o => o.TableName = table);

    /// <inheritdoc />
    protected override DbConnection CreateRawConnection(string connectionString) => new MySqlConnection(connectionString);

    /// <inheritdoc />
    protected override string DropTableSql(string table) => $"DROP TABLE IF EXISTS `{table}`";

    [Fact]
    public void Data_source_reporting_affected_rows_is_rejected()
    {
        using var dataSource = new MySqlDataSource(OfflineConnectionString + ";UseAffectedRows=true");
        Assert.Throws<ArgumentException>(() => new MySqlXamlStore(dataSource));
    }

    [Fact]
    public async Task Affected_rows_setting_in_connection_string_is_overridden()
    {
        if (ConnectionString is not { } cs)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        // With UseAffectedRows=true an UPDATE that changes nothing (same body, editor and time) would report 0 rows and
        // look like a conflict.
        var options = new MySqlXamlStoreOptions { ConnectionString = cs + ";UseAffectedRows=true", TableName = NewTableName() };
        var store = Track(new MySqlXamlStore(options, new FixedTime(DateTimeOffset.UtcNow)));
        var first = await store.SaveAsync("home", Xaml1, null, "same");
        var again = await store.SaveAsync("home", Xaml1, first.ETag, "same");
        Assert.Equal(first.ETag, again.ETag);
    }
}
