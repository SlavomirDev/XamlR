using XamlR.Protocol.Authoring;
using XamlR.Server.Storage;
using Xunit.Abstractions;

namespace XamlR.Server.Storage.Tests;

/// <summary>
/// The behaviour every <see cref="IXamlStore"/> must have. Provider test classes derive from this and implement
/// <see cref="CreateStoreAsync"/>. When the backing service is not configured (environment variable missing), return
/// <see langword="null"/>: the tests then log why and return without asserting.
/// </summary>
public abstract class XamlStoreContractTests(ITestOutputHelper output)
{
    /// <summary>Sample authoring XAML with non-ASCII text.</summary>
    protected const string Xaml1 = """<ContentView xmlns="http://schemas.microsoft.com/dotnet/2021/maui" xmlns:xr="http://schemas.xamlr.dev/xaml/2026" xr:Meta.Title="Café"><Label Text="Hello, 世界 👋" /></ContentView>""";

    /// <summary>A different body.</summary>
    protected const string Xaml2 = """<ContentView xmlns="http://schemas.microsoft.com/dotnet/2021/maui"><Label Text="v2" /></ContentView>""";

    /// <summary>Output for skip messages.</summary>
    protected ITestOutputHelper Output { get; } = output;

    /// <summary>
    /// Creates an empty, isolated store (unique table/collection/prefix per call), or <see langword="null"/> when the backing
    /// service is not configured.
    /// </summary>
    protected abstract Task<IXamlStore?> CreateStoreAsync();

    /// <summary>Why the store is unavailable (shown when <see cref="CreateStoreAsync"/> returns null).</summary>
    protected virtual string UnavailableReason => "backing service not configured";

    [Fact]
    public async Task Get_returns_null_for_missing_key()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        Assert.Null(await store.GetAsync("missing"));
    }

    [Fact]
    public async Task Save_creates_and_get_returns_verbatim_record()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var saved = await store.SaveAsync("home", Xaml1, null, "alice");
        Assert.Equal("home", saved.Key);
        Assert.Equal(Xaml1, saved.Xaml);
        Assert.Equal(XamlStoreKeys.ComputeETag(Xaml1), saved.ETag);
        Assert.Equal("alice", saved.UpdatedBy);
        Assert.InRange(saved.UpdatedAt, before, DateTimeOffset.UtcNow.AddMinutes(1));

        var loaded = await store.GetAsync("home");
        Assert.NotNull(loaded);
        Assert.Equal(Xaml1, loaded!.Xaml);
        Assert.Equal(saved.ETag, loaded.ETag);
        Assert.Equal("alice", loaded.UpdatedBy);
        Assert.True((loaded.UpdatedAt - saved.UpdatedAt).Duration() < TimeSpan.FromSeconds(1), "UpdatedAt must round-trip (to within a second).");
    }

    [Fact]
    public async Task Save_replaces_existing_record()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        await store.SaveAsync("home", Xaml1, null, "alice");
        var second = await store.SaveAsync("home", Xaml2, null, null);
        Assert.Equal(XamlStoreKeys.ComputeETag(Xaml2), second.ETag);
        Assert.Null(second.UpdatedBy);
        Assert.Equal(Xaml2, (await store.GetAsync("home"))!.Xaml);
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task Create_only_condition()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        await store.SaveAsync("home", Xaml1, string.Empty, null);
        var ex = await Assert.ThrowsAsync<XamlStoreConflictException>(() => store.SaveAsync("home", Xaml2, string.Empty, null));
        Assert.Equal(XamlStoreKeys.ComputeETag(Xaml1), ex.CurrentETag);
        Assert.Equal(Xaml1, (await store.GetAsync("home"))!.Xaml);
    }

    [Fact]
    public async Task Expected_etag_condition()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        var first = await store.SaveAsync("home", Xaml1, null, null);
        var second = await store.SaveAsync("home", Xaml2, first.ETag, null);
        var ex = await Assert.ThrowsAsync<XamlStoreConflictException>(() => store.SaveAsync("home", Xaml1, first.ETag, null));
        Assert.Equal(second.ETag, ex.CurrentETag);

        var missing = await Assert.ThrowsAsync<XamlStoreConflictException>(() => store.SaveAsync("other", Xaml1, first.ETag, null));
        Assert.Null(missing.CurrentETag);
        Assert.Null(await store.GetAsync("other"));
    }

    [Fact]
    public async Task Delete_honours_conditions()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        Assert.False(await store.DeleteAsync("home", null));
        var saved = await store.SaveAsync("home", Xaml1, null, null);
        await Assert.ThrowsAsync<XamlStoreConflictException>(() => store.DeleteAsync("home", XamlStoreKeys.ComputeETag(Xaml2)));
        Assert.True(await store.DeleteAsync("home", saved.ETag));
        Assert.Null(await store.GetAsync("home"));
        Assert.False(await store.DeleteAsync("home", null));
    }

    [Fact]
    public async Task List_is_ordered_and_supports_nested_and_reserved_keys()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        foreach (var key in new[] { "settings/profile", "home", ScreenIds.ResourcePackKey, "a-b", "settings" })
        {
            await store.SaveAsync(key, Xaml1, null, null);
        }

        var keys = (await store.ListAsync()).Select(r => r.Key).ToArray();
        Assert.Equal(new[] { ScreenIds.ResourcePackKey, "a-b", "home", "settings", "settings/profile" }.OrderBy(k => k, StringComparer.Ordinal), keys);
        Assert.All(await store.ListAsync(), r => Assert.Equal(Xaml1, r.Xaml));
    }

    [Fact]
    public async Task Invalid_keys_are_rejected()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        foreach (var key in new[] { "", "Home", "../etc", "a b", "a//b", "-a", "x?y" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(key, Xaml1, null, null));
        }
    }

    [Fact]
    public async Task Large_documents_round_trip()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        var body = "<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\"><VerticalStackLayout>"
            + string.Concat(Enumerable.Range(0, 4000).Select(i => $"<Label Text=\"Line {i} — ✓\" />"))
            + "</VerticalStackLayout></ContentView>";
        await store.SaveAsync("big", body, null, null);
        Assert.Equal(body, (await store.GetAsync("big"))!.Xaml);
    }

    [Fact]
    public async Task Concurrent_conditional_saves_let_exactly_one_win()
    {
        if (await StoreOrSkip() is not { } store)
        {
            return;
        }

        var first = await store.SaveAsync("race", Xaml1, null, null);
        var attempts = Enumerable.Range(0, 8).Select(async i =>
        {
            try
            {
                await store.SaveAsync("race", Xaml2.Replace("v2", "v2-" + i), first.ETag, null);
                return true;
            }
            catch (XamlStoreConflictException)
            {
                return false;
            }
        });

        var results = await Task.WhenAll(attempts);
        Assert.Equal(1, results.Count(r => r));
    }

    /// <summary>Creates the store or logs why the test does not run.</summary>
    protected async Task<IXamlStore?> StoreOrSkip()
    {
        var store = await CreateStoreAsync();
        if (store is null)
        {
            Output.WriteLine($"SKIPPED ({GetType().Name}): {UnavailableReason}.");
        }

        return store;
    }
}

/// <summary>Contract for <see cref="InMemoryXamlStore"/>.</summary>
public sealed class InMemoryXamlStoreTests(ITestOutputHelper output) : XamlStoreContractTests(output)
{
    /// <inheritdoc />
    protected override Task<IXamlStore?> CreateStoreAsync() => Task.FromResult<IXamlStore?>(new InMemoryXamlStore());
}

/// <summary>Contract for <see cref="FileSystemXamlStore"/>.</summary>
public sealed class FileSystemXamlStoreTests(ITestOutputHelper output) : XamlStoreContractTests(output), IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xamlr-store-tests", Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    protected override Task<IXamlStore?> CreateStoreAsync() => Task.FromResult<IXamlStore?>(new FileSystemXamlStore(Path.Combine(_root, Guid.NewGuid().ToString("N"))));

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
