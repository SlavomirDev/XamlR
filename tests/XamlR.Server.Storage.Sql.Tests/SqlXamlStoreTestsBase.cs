using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Server.Storage.Relational;
using XamlR.Server.Storage.Tests;
using Xunit.Abstractions;

namespace XamlR.Server.Storage.Sql.Tests;

/// <summary>Test double of the server builder: just a service collection.</summary>
public sealed class TestServerBuilder(IServiceCollection services) : IXamlRServerBuilder
{
    /// <inheritdoc />
    public IServiceCollection Services { get; } = services;
}

/// <summary>
/// The <see cref="XamlStoreContractTests"/> plus behaviour specific to the relational providers. Every store gets its own
/// table (<c>tn_test_…</c>), dropped when the test ends, so tests are isolated and can run in parallel. When the provider's
/// environment variable is not set, database tests log "SKIPPED" and return.
/// </summary>
public abstract class SqlXamlStoreTestsBase(ITestOutputHelper output) : XamlStoreContractTests(output), IAsyncLifetime
{
    private readonly List<DbXamlStore> _stores = [];
    private readonly HashSet<string> _tables = [];

    /// <summary>Environment variable holding the connection string.</summary>
    protected abstract string EnvironmentVariable { get; }

    /// <summary>A syntactically valid connection string to a server that is never contacted.</summary>
    protected abstract string OfflineConnectionString { get; }

    /// <summary>The provider's store type.</summary>
    protected abstract Type StoreType { get; }

    /// <summary>The configured connection string, or <see langword="null"/>.</summary>
    protected string? ConnectionString =>
        Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } value ? value : null;

    /// <inheritdoc />
    protected override string UnavailableReason => $"environment variable {EnvironmentVariable} is not set";

    /// <summary>Creates a store (not tracked).</summary>
    protected abstract DbXamlStore NewStore(string connectionString, string table, bool autoCreate = true);

    /// <summary>Creates a store with a fixed clock (not tracked).</summary>
    protected abstract DbXamlStore NewStore(string connectionString, string table, TimeProvider time);

    /// <summary>Registers the provider with the string overload.</summary>
    protected abstract TestServerBuilder Register(TestServerBuilder builder, string connectionString, string table);

    /// <summary>Registers the provider with the factory overload.</summary>
    /// <param name="connectionString">Connection string factory.</param>
    protected abstract TestServerBuilder Register(TestServerBuilder builder, Func<IServiceProvider, string> connectionString, string table);

    /// <summary>Creates (does not open) a raw connection for setup and cleanup.</summary>
    protected abstract DbConnection CreateRawConnection(string connectionString);

    /// <summary>SQL that drops the table if it exists.</summary>
    protected abstract string DropTableSql(string table);

    /// <summary>A new unique table name.</summary>
    protected static string NewTableName() => "tn_test_" + Guid.NewGuid().ToString("N")[..20];

    /// <inheritdoc />
    protected override Task<IXamlStore?> CreateStoreAsync() =>
        Task.FromResult<IXamlStore?>(ConnectionString is { } cs ? Track(NewStore(cs, NewTableName())) : null);

    /// <summary>Tracks a store and its table for cleanup.</summary>
    protected DbXamlStore Track(DbXamlStore store)
    {
        _stores.Add(store);
        _tables.Add(store.TableName);
        return store;
    }

    /// <summary>Tracks a table for cleanup.</summary>
    protected void TrackTable(string table) => _tables.Add(table);

    /// <summary>Runs SQL on a raw connection.</summary>
    protected async Task ExecuteRawAsync(string sql)
    {
        await using var connection = CreateRawConnection(ConnectionString!);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <inheritdoc />
    public Task InitializeAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public virtual async Task DisposeAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        if (ConnectionString is not null)
        {
            foreach (var table in _tables)
            {
                await ExecuteRawAsync(DropTableSql(table));
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("1table")]
    [InlineData("bad name")]
    [InlineData("x; DROP TABLE y")]
    [InlineData("a\"b")]
    [InlineData("a`b")]
    [InlineData("a]b")]
    [InlineData("tablé")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234")]
    public void Invalid_table_names_are_rejected(string table)
    {
        Assert.ThrowsAny<ArgumentException>(() => NewStore(OfflineConnectionString, table));
    }

    [Fact]
    public void Missing_connection_string_is_rejected()
    {
        Assert.ThrowsAny<ArgumentException>(() => Register(new TestServerBuilder(new ServiceCollection()), " ", "t"));
    }

    [Fact]
    public async Task DI_registration_resolves_the_provider_and_keeps_chaining()
    {
        var table = NewTableName();
        var cs = ConnectionString ?? OfflineConnectionString;
        var builder = new TestServerBuilder(new ServiceCollection());
        Assert.Same(builder, Register(builder, cs, table));
        await using (var services = builder.Services.BuildServiceProvider())
        {
            var store = services.GetRequiredService<IXamlStore>();
            Assert.IsType(StoreType, store);
            Assert.Equal(table, ((DbXamlStore)store).TableName);
            Assert.Same(store, services.GetRequiredService<IXamlStore>());
            if (ConnectionString is not null)
            {
                TrackTable(table);
                await store.SaveAsync("home", Xaml1, null, "di");
                Assert.Equal(Xaml1, (await store.GetAsync("home"))!.Xaml);
            }
        }

        var factoryBuilder = new TestServerBuilder(new ServiceCollection());
        factoryBuilder.Services.AddSingleton(new ConnectionStringHolder(cs));
        Assert.Same(factoryBuilder, Register(factoryBuilder, sp => sp.GetRequiredService<ConnectionStringHolder>().Value, table));
        await using (var services = factoryBuilder.Services.BuildServiceProvider())
        {
            var store = services.GetRequiredService<IXamlStore>();
            Assert.IsType(StoreType, store);
            if (ConnectionString is not null)
            {
                Assert.Equal(Xaml1, (await store.GetAsync("home"))!.Xaml);
            }
        }
    }

    [Fact]
    public async Task Auto_create_is_idempotent_across_instances()
    {
        if (ConnectionString is not { } cs)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        var table = NewTableName();
        var stores = Enumerable.Range(0, 6).Select(_ => Track(NewStore(cs, table))).ToArray();
        await Task.WhenAll(stores.Select((s, i) => s.SaveAsync("k" + i, Xaml1, null, null)));
        await Task.WhenAll(stores.Select(s => s.EnsureTableAsync()));

        var again = Track(NewStore(cs, table));
        await again.EnsureTableAsync();
        Assert.Equal(6, (await again.ListAsync()).Count);
    }

    [Fact]
    public async Task Auto_create_off_does_not_create_the_table()
    {
        if (ConnectionString is not { } cs)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        var store = Track(NewStore(cs, NewTableName(), autoCreate: false));
        Assert.False(store.AutoCreate);
        await Assert.ThrowsAnyAsync<DbException>(() => store.GetAsync("home"));

        await store.EnsureTableAsync();
        Assert.Null(await store.GetAsync("home"));
        await store.SaveAsync("home", Xaml1, string.Empty, null);
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task Timestamps_are_utc_with_milliseconds_and_round_trip_exactly()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        var time = new FixedTime(new DateTimeOffset(2026, 3, 4, 5, 6, 7, 891, TimeSpan.FromHours(3)).AddTicks(2345));
        var timed = Track(NewStore(ConnectionString!, ((DbXamlStore)store).TableName, time));
        var saved = await timed.SaveAsync("home", Xaml1, null, "Zoë 🦔");
        Assert.Equal(new DateTimeOffset(2026, 3, 4, 2, 6, 7, 891, TimeSpan.Zero), saved.UpdatedAt);
        Assert.Equal(TimeSpan.Zero, saved.UpdatedAt.Offset);

        var loaded = (await store.GetAsync("home"))!;
        Assert.Equal(saved.UpdatedAt, loaded.UpdatedAt);
        Assert.Equal(TimeSpan.Zero, loaded.UpdatedAt.Offset);
        Assert.Equal("Zoë 🦔", loaded.UpdatedBy);
        Assert.Equal(saved, (await store.ListAsync()).Single());
    }

    [Fact]
    public async Task Unicode_round_trips()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        const string xaml = "<ContentView><Label Text=\"Ünïcödé ✓ 中文 日本語 한국어 עברית 🙂👩‍💻🏳️‍🌈 𝔘𝔫𝔦\" /></ContentView>";
        var saved = await store.SaveAsync("unicode", xaml, null, "用户");
        var loaded = (await store.GetAsync("unicode"))!;
        Assert.Equal(xaml, loaded.Xaml);
        Assert.Equal(saved.ETag, loaded.ETag);
        Assert.Equal(XamlStoreKeys.ComputeETag(xaml), loaded.ETag);
        Assert.Equal("用户", loaded.UpdatedBy);
    }

    [Fact]
    public async Task Concurrent_unconditional_saves_of_a_new_key_all_succeed()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        var bodies = Enumerable.Range(0, 12).Select(i => Xaml2.Replace("v2", "u-" + i)).ToArray();
        await Task.WhenAll(bodies.Select(b => store.SaveAsync("upsert", b, null, null)));
        var loaded = (await store.GetAsync("upsert"))!;
        Assert.Contains(loaded.Xaml, bodies);
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task Concurrent_create_only_saves_let_exactly_one_win()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            try
            {
                await store.SaveAsync("create", Xaml2.Replace("v2", "c-" + i), string.Empty, null);
                return true;
            }
            catch (XamlStoreConflictException ex)
            {
                Assert.NotNull(ex.CurrentETag);
                return false;
            }
        }));

        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task Delete_with_create_only_condition_and_invalid_keys()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        Assert.False(await store.DeleteAsync("home", string.Empty));
        await store.SaveAsync("home", Xaml1, null, null);
        await Assert.ThrowsAsync<XamlStoreConflictException>(() => store.DeleteAsync("home", string.Empty));
        Assert.False(await store.DeleteAsync("Not Valid", null));
        Assert.Null(await store.GetAsync("Not Valid"));
    }

    private sealed record ConnectionStringHolder(string Value);
}

/// <summary>A clock that always returns the same instant.</summary>
public sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
}
