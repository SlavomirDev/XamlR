using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;
using XamlR.Protocol;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Tests;

/// <summary>Template hashes, the client template cache and the template endpoint (ARCHITECTURE §10).</summary>
public class TemplateCacheTests
{
    private const string Body = "<VerticalStackLayout><Label x:Name=\"n\" Text=\"{Binding Values[n]}\" /><Button x:Name=\"pay\" Text=\"Pay\" /></VerticalStackLayout>";

    // ----- TemplateCache unit behaviour -----

    [Fact]
    public void Set_then_get_is_a_hit_and_unknown_hashes_miss()
    {
        var (cache, _) = CreateCache();
        var t = Template("a");
        cache.Set(t);

        Assert.True(cache.TryGet(t.Hash, out var hit));
        Assert.Equal(t.SanitizedXaml, hit.SanitizedXaml);
        Assert.False(cache.TryGet(TemplateHash.ComputeContent("other"), out _));
        Assert.False(cache.TryGet("not-a-hash", out _));
    }

    [Fact]
    public void Entries_survive_a_restart_in_lru_order()
    {
        var store = new MemoryFileStore();
        var (cache, _) = CreateCache(store);
        var a = Template("a");
        var b = Template("b");
        cache.Set(a);
        cache.Set(b);
        Assert.True(cache.TryGet(a.Hash, out _));

        var (reloaded, _) = CreateCache(store);

        Assert.Equal([a.Hash, b.Hash], reloaded.RecentHashes(10));
        Assert.True(reloaded.TryGet(b.Hash, out var hit));
        Assert.Equal(b.Rules.Single().Expression, hit.Rules.Single().Expression);
    }

    [Fact]
    public void Corrupted_entries_are_deleted_and_reported_as_misses()
    {
        var store = new MemoryFileStore();
        var (cache, _) = CreateCache(store);
        var a = Template("a");
        var b = Template("b");
        cache.Set(a);
        cache.Set(b);
        store.Files[a.Hash + ".json"] = "{ not json";
        store.Files[b.Hash + ".json"] = store.Files[b.Hash + ".json"].Replace(b.Hash, a.Hash, StringComparison.Ordinal);

        var (reloaded, _) = CreateCache(store);

        Assert.False(reloaded.TryGet(a.Hash, out _));
        Assert.False(reloaded.TryGet(b.Hash, out _));
        Assert.False(store.Files.ContainsKey(a.Hash + ".json"));
        Assert.False(store.Files.ContainsKey(b.Hash + ".json"));
        Assert.Empty(reloaded.RecentHashes(10));
    }

    [Fact]
    public void Least_recently_used_entries_are_evicted_by_count_and_by_bytes()
    {
        var store = new MemoryFileStore();
        var (cache, _) = CreateCache(store, maxEntries: 3);
        var templates = Enumerable.Range(0, 4).Select(i => Template("t" + i)).ToList();
        cache.Set(templates[0]);
        cache.Set(templates[1]);
        cache.Set(templates[2]);
        Assert.True(cache.TryGet(templates[0].Hash, out _));
        cache.Set(templates[3]);

        Assert.Equal(3, cache.Count);
        Assert.False(cache.TryGet(templates[1].Hash, out _));
        Assert.False(store.Files.ContainsKey(templates[1].Hash + ".json"));

        var (small, smallStore) = CreateCache(maxBytes: 1500);
        var big = Template("big", new string('x', 600));
        var big2 = Template("big2", new string('y', 600));
        small.Set(big);
        small.Set(big2);
        Assert.True(small.Bytes <= 1500);
        Assert.Equal([big2.Hash], small.RecentHashes(10));
        small.Set(Template("huge", new string('z', 5000)));
        Assert.Equal([big2.Hash], small.RecentHashes(10));
        Assert.DoesNotContain(smallStore.Files.Keys, k => k.Contains("huge", StringComparison.Ordinal));
    }

    [Fact]
    public void A_namespace_change_keeps_the_entries_they_are_sanitized_again_when_used()
    {
        var store = new MemoryFileStore();
        var (cache, _) = CreateCache(store);
        cache.EnsureNamespace("1.0|1.0|abc");
        var a = Template("a");
        cache.Set(a);

        var (same, _) = CreateCache(store);
        same.EnsureNamespace("1.0|1.0|abc");
        Assert.True(same.TryGet(a.Hash, out _));

        var (changed, _) = CreateCache(store);
        changed.EnsureNamespace("1.1|1.0|abc");
        Assert.True(changed.TryGet(a.Hash, out _));
        Assert.Equal("1.1|1.0|abc", store.Files["namespace.txt"]);
    }

    [Fact]
    public void Orphan_files_are_removed_on_load()
    {
        var store = new MemoryFileStore();
        store.Files["junk.tmp"] = "x";
        store.Files[TemplateHash.ComputeContent("orphan") + ".json"] = "{}";
        var (cache, _) = CreateCache(store);

        Assert.Equal(0, cache.Count);
        Assert.Empty(store.Files);
    }

    // ----- UiHost integration -----

    [Fact]
    public async Task Full_xaml_is_verified_cached_sanitized_and_announced_in_hello()
    {
        await using var harness = new HostHarness();
        var show = Show("cart", 1, Xaml.Screen(Body), [Rule()]);
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, show);

        Assert.Equal("cart", harness.Host.CurrentScreenId);
        Assert.True(harness.TemplateCache.TryGet(show.XamlHash!, out var cached));
        Assert.DoesNotContain("\n", cached.SanitizedXaml, StringComparison.Ordinal);
        Assert.Equal("Values.a + 1", cached.Rules.Single().Expression);
        Assert.Equal([show.XamlHash!], harness.Host.CreateHello().CachedTemplateHashes);
    }

    [Fact]
    public async Task Empty_xaml_with_a_known_hash_is_served_from_the_cache_with_its_rules()
    {
        await using var harness = new HostHarness();
        var full = Show("cart", 1, Xaml.Screen(Body), [Rule()], new() { ["a"] = 1 });
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, full);

        await harness.ApplyAsync(new ShowScreen { ScreenId = "cart", Rev = 2, RenderMode = RenderMode.InteractiveClient, XamlHash = full.XamlHash, Values = JsonValues.FromDictionary([new("a", 41), new("n", "hello")]) });

        Assert.Empty(harness.Http.TemplateRequests);
        Assert.Equal("hello", ((Label)harness.Host.Current!.FindByName("n")!).Text);
        Assert.Equal(42m, harness.Host.CurrentViewModel!.Values["b"]);
    }

    [Fact]
    public async Task A_planted_cache_entry_is_sanitized_again_and_never_shown()
    {
        await using var harness = new HostHarness();
        var hash = TemplateHash.Compute(Xaml.Screen(Body), null);

        // Someone with write access to app data replaces the cached (normally sanitized) XAML with markup the sanitizer rejects.
        harness.TemplateCache.Set(new CachedTemplate(hash, Xaml.Screen("<Label x:Name=\"evil\" Text=\"planted\" ClassId=\"x\" />"), []));

        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, new ShowScreen { ScreenId = "cart", Rev = 1, XamlHash = hash });

        Assert.Null(harness.Host.Current?.FindByName("evil"));
        Assert.False(harness.TemplateCache.TryGet(hash, out _));
        Assert.Equal([hash], harness.Http.TemplateRequests);
    }

    [Fact]
    public async Task Xaml_that_does_not_match_its_hash_is_rejected_and_never_cached()
    {
        await using var harness = new HostHarness();
        var surface = new FakeSurface("cart");
        await harness.Host.AttachAsync(surface);
        var forged = Show("cart", 1, Xaml.Screen(Body), []);
        forged.XamlHash = TemplateHash.Compute(Xaml.Screen("<Label Text=\"other\" />"), null);

        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, forged);

        Assert.Null(harness.Host.CurrentScreenId);
        Assert.NotNull(surface.Error);
        Assert.Equal(0, harness.TemplateCache.Count);
    }

    [Fact]
    public async Task A_cache_miss_fetches_the_template_endpoint_verifies_and_caches()
    {
        await using var harness = new HostHarness();
        var xaml = Xaml.Screen(Body);
        var hash = TemplateHash.Compute(xaml, null);
        harness.Http.OnTemplate = h => new TemplateFetchResult(TemplateFetchStatus.Ok, new TemplateContent { Hash = h, Xaml = xaml });

        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, new ShowScreen { ScreenId = "cart", Rev = 1, XamlHash = hash });

        Assert.Equal([hash], harness.Http.TemplateRequests);
        Assert.Equal("cart", harness.Host.CurrentScreenId);
        Assert.True(harness.TemplateCache.TryGet(hash, out _));
        Assert.Empty(harness.Http.CacheMissRequests);
    }

    [Theory]
    [InlineData(TemplateFetchStatus.NotFound, false)]
    [InlineData(TemplateFetchStatus.Failed, false)]
    [InlineData(TemplateFetchStatus.Ok, true)]
    public async Task When_the_endpoint_cannot_provide_verified_content_the_screen_is_rerequested_with_the_miss_header(TemplateFetchStatus status, bool tampered)
    {
        await using var harness = new HostHarness();
        var xaml = Xaml.Screen(Body);
        var hash = TemplateHash.Compute(xaml, null);
        harness.Http.OnTemplate = h => new TemplateFetchResult(status, tampered ? new TemplateContent { Hash = h, Xaml = Xaml.Screen("<Label Text=\"evil\" />") } : null);
        harness.Http.OnScreen = (id, _) => [Show(id, 2, xaml, [])];
        var surface = new FakeSurface("cart");
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => harness.Http.ScreenRequests.Count == 1 && surface.PresentCount == 1);

        harness.Http.Push([new ShowScreen { ScreenId = "cart", Rev = 3, XamlHash = TemplateHash.Compute(Xaml.Screen("<Label Text=\"lost\" />"), null) }]);

        await Wait.UntilAsync(() => harness.Http.CacheMissRequests.Count == 1);
        Assert.Equal("cart", harness.Http.CacheMissRequests.Single());
        Assert.DoesNotContain(harness.TemplateCache.RecentHashes(10), h => h != hash);
    }

    [Fact]
    public async Task ReplaceNode_fragments_use_the_cache_too()
    {
        await using var harness = new HostHarness();
        var fragment = Xaml.Screen("<Label x:Name=\"inner\" Text=\"cached fragment\" />");
        var fragmentHash = TemplateHash.Compute(fragment, null);
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("cart", 1, Xaml.Screen(Body), []));
        await harness.ApplyAsync(new ReplaceNode { ScreenId = "cart", Rev = 2, NodeName = "pay", Xaml = fragment, XamlHash = fragmentHash });

        await harness.ApplyAsync(new ReplaceNode { ScreenId = "cart", Rev = 3, NodeName = "n", XamlHash = fragmentHash });

        Assert.Empty(harness.Http.TemplateRequests);
        Assert.IsType<ContentView>(harness.Host.Current!.FindByName("n"));
    }

    [Fact]
    public async Task The_cache_namespace_follows_app_version_and_registered_controls()
    {
        var store = new MemoryFileStore();
        string? ns1;
        await using (var first = new HostHarness(configure: o => o.AppVersion = "1.0.0"))
        {
            await first.Host.StartAsync();
            ns1 = first.TemplateStore.ReadText("namespace.txt");
        }

        await using var second = new HostHarness(configure: o => o.AppVersion = "1.1.0");
        await second.Host.StartAsync();
        var ns2 = second.TemplateStore.ReadText("namespace.txt");

        await using var third = new HostHarness(configure: o => o.AppVersion = "1.1.0", controls: [ControlRegistration.Create<Controls.XamlRCard>("card")]);
        await third.Host.StartAsync();
        var ns3 = third.TemplateStore.ReadText("namespace.txt");

        Assert.NotNull(ns1);
        Assert.NotEqual(ns1, ns2);
        Assert.NotEqual(ns2, ns3);
        Assert.Contains(XamlDialectVersion, ns2!, StringComparison.Ordinal);
    }

    // ----- HTTP template endpoint and miss header -----

    [Fact]
    public async Task Http_template_fetch_sends_if_none_match_and_maps_statuses()
    {
        var hash = TemplateHash.ComputeContent("x");
        var requests = new List<HttpRequestMessage>();
        var responses = new Queue<HttpResponseMessage>(
        [
            new(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new TemplateContent { Hash = hash, Xaml = "<x/>" }, XamlRJsonContext.Default.TemplateContent)) },
            new(HttpStatusCode.NotModified),
            new(HttpStatusCode.NotFound),
            new(HttpStatusCode.InternalServerError),
        ]);
        var transport = CreateTransport(new LambdaHandler(r =>
        {
            requests.Add(r);
            return responses.Dequeue();
        }));

        var ok = await transport.FetchTemplateAsync(hash, null, CancellationToken.None);
        var notModified = await transport.FetchTemplateAsync(hash, hash, CancellationToken.None);
        var notFound = await transport.FetchTemplateAsync(hash, null, CancellationToken.None);
        var failed = await transport.FetchTemplateAsync(hash, null, CancellationToken.None);
        var invalid = await transport.FetchTemplateAsync("../etc/passwd", null, CancellationToken.None);

        Assert.Equal(TemplateFetchStatus.Ok, ok.Status);
        Assert.Equal(hash, ok.Content!.Hash);
        Assert.Equal(TemplateFetchStatus.NotModified, notModified.Status);
        Assert.Equal(TemplateFetchStatus.NotFound, notFound.Status);
        Assert.Equal(TemplateFetchStatus.Failed, failed.Status);
        Assert.Equal(TemplateFetchStatus.Failed, invalid.Status);
        Assert.Equal(4, requests.Count);
        Assert.Equal($"https://bff.example.com/_xamlr/template/{hash}", requests[0].RequestUri!.AbsoluteUri);
        Assert.False(requests[0].Headers.Contains("If-None-Match"));
        Assert.Equal($"\"{hash}\"", requests[1].Headers.GetValues("If-None-Match").Single());
    }

    [Fact]
    public async Task Screen_requests_can_carry_the_cache_miss_header()
    {
        var requests = new List<HttpRequestMessage>();
        var transport = CreateTransport(new LambdaHandler(r =>
        {
            requests.Add(r);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        }));

        await transport.RequestScreenAsync("cart", null, templateCacheMiss: false, CancellationToken.None);
        await transport.RequestScreenAsync("cart", null, templateCacheMiss: true, CancellationToken.None);

        Assert.False(requests[0].Headers.Contains(XamlRConstants.TemplateCacheHeader));
        Assert.Equal("miss", requests[1].Headers.GetValues(XamlRConstants.TemplateCacheHeader).Single());
    }

    private const string XamlDialectVersion = Protocol.Xaml.XamlDialect.Version;

    private static (TemplateCache Cache, MemoryFileStore Store) CreateCache(MemoryFileStore? store = null, int maxEntries = 200, long maxBytes = 8L * 1024 * 1024)
    {
        store ??= new MemoryFileStore();
        var options = new XamlRClientOptions { TemplateCacheMaxEntries = maxEntries, TemplateCacheMaxBytes = maxBytes };
        return (new TemplateCache(store, options, NullLogger<TemplateCache>.Instance), store);
    }

    private static CachedTemplate Template(string name, string padding = "") =>
        new(TemplateHash.ComputeContent(name), $"<ContentView><Label Text=\"{name}{padding}\" /></ContentView>", [Rule()]);

    private static ScreenRule Rule() => new() { Kind = RuleKind.Calc, Target = "b", Expression = "Values.a + 1" };

    private static ShowScreen Show(string id, long rev, string xaml, List<ScreenRule> rules, Dictionary<string, object?>? values = null) => new()
    {
        ScreenId = id,
        Rev = rev,
        RenderMode = RenderMode.InteractiveClient,
        Xaml = xaml,
        Rules = rules,
        XamlHash = TemplateHash.Compute(xaml, rules),
        Values = values is null ? [] : JsonValues.FromDictionary(values),
    };

    private static HttpTransport CreateTransport(HttpMessageHandler handler) => new(
        new XamlRClientOptions { BaseAddress = new Uri("https://bff.example.com"), HttpMessageHandlerFactory = () => handler },
        new XamlRSession(),
        new IncomingChannel(),
        new ServiceCollection().BuildServiceProvider(),
        NullLogger<HttpTransport>.Instance);

    private sealed class LambdaHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
