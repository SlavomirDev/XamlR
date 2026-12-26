using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using static XamlR.Client.Tests.UiHostTests;

namespace XamlR.Client.Tests;

/// <summary>Shared data sources (ARCHITECTURE §28): each source value is cached once, by address, for every screen that shows it.</summary>
public class SourceCacheTests
{
    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    /// <summary>A screen with the given values. Each entry of <paramref name="sources"/> is "valueKey=sourceName" for a shared source.</summary>
    private static ShowScreen Screen(string id, long rev, Dictionary<string, object?> values, params string[] sources)
    {
        var show = Show(id, rev, values: values);
        show.XamlHash = TemplateHash.Compute(show.Xaml!, show.Rules);
        show.DataSources = [.. sources.Select(static s => s.Split('=')).Select(static s => new DataSourceRef { Key = s[0], Name = s[1], Shared = true })];
        show.Tags = show.DataSources.ToDictionary(static d => d.Key, d => SourceTags.Of(show.Values[d.Key]), StringComparer.Ordinal);
        show.Tag = SourceTags.OfScreen(show, show.DataSources.Select(static d => d.Key).ToHashSet());
        return show;
    }

    private static ShowScreen Offline(ShowScreen show, params string[] actions)
    {
        show.OfflineActions = [.. actions];
        return show;
    }

    private static async Task<FakeSurface> OpenAsync(HostHarness h, string screen)
    {
        var surface = new FakeSurface(screen);
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        return surface;
    }

    private static HostHarness Restarted(IOfflineStore store, MemoryFileStore templates)
    {
        var h = new HostHarness(configure: o => o.OfflineFirst = true);
        h.Host.Offline = store;
        foreach (var file in templates.Files)
        {
            h.TemplateStore.Files[file.Key] = file.Value;
        }

        return h;
    }

    private static object? Value(HostHarness h, string key) => h.Host.CurrentViewModel!.Values.TryGetValue(key, out var value) ? value : null;

    [Fact]
    public async Task The_newest_value_of_a_source_is_on_every_screen_that_shows_it_even_without_the_line()
    {
        var store = new MemoryOfflineStore();
        MemoryFileStore templates;
        await using (var h = new HostHarness(configure: o => o.KeepScreens = 3))
        {
            h.Host.Offline = store;
            h.Http.OnScreen = (id, p) => id == "tasks"
                ? [Screen("tasks", 1, new() { ["n"] = 1, ["tasks"] = "bread,milk" }, "tasks=shop.tasks")]
                : [Screen("today", 1, new() { ["n"] = 1, ["todo"] = "bread,milk" }, "todo=shop.tasks")];
            h.Http.OnSend = m => m switch
            {
                ClientHello => [new HelloAck { SessionId = "s1" }],
                ClientEvent e => [new UpdateValues { ScreenId = e.ScreenId, Rev = 9, Values = new() { ["tasks"] = Json("milk") }, Tags = new() { ["tasks"] = SourceTags.Of(Json("milk")) } }],
                _ => null,
            };
            var today = await OpenAsync(h, "today");
            await OpenAsync(h, "tasks");
            await h.Host.InvokeActionAsync("task.delete", "bread");
            await Wait.UntilAsync(() => Equals(Value(h, "tasks"), "milk"));
            await Wait.UntilAsync(() => h.Host.Sources.Find(SourceCache.IdOf(new DataSourceRef { Name = "shop.tasks" }, null))?.GetString() == "milk");

            // The kept screen shows the new value when the user returns, before any response.
            h.Http.Hang = true;
            h.Host.Detach(today);
            var again = new FakeSurface("today");
            _ = h.Host.AttachAsync(again);
            await Wait.UntilAsync(() => again.PresentCount == 1);
            await Wait.UntilAsync(() => Equals(Value(h, "todo"), "milk"));
            templates = h.TemplateStore;
        }

        // So does the saved screen after a restart, although its own snapshot does not hold the value.
        Assert.False(store.LoadSnapshot("today", null)!.Values.ContainsKey("todo"));
        await using var offline = Restarted(store, templates);
        offline.Http.Hang = true;
        var shown = new FakeSurface("today");
        _ = offline.Host.AttachAsync(shown);
        await Wait.UntilAsync(() => shown.PresentCount == 1, 2000);
        Assert.Equal("milk", Value(offline, "todo"));
    }

    [Fact]
    public async Task What_an_action_made_stale_is_asked_for_again_and_shown_where_it_stands()
    {
        var store = new MemoryOfflineStore();
        MemoryFileStore templates;
        await using (var h = new HostHarness(configure: o => o.KeepScreens = 3))
        {
            h.Host.Offline = store;
            h.Host.RevalidateAfter = TimeSpan.FromMilliseconds(20);
            h.Http.OnScreen = (id, p) => id == "tasks"
                ? [Screen("tasks", 1, new() { ["n"] = 1, ["tasks"] = "bread" }, "tasks=shop.tasks")]
                : [Screen("calendar", 1, new() { ["n"] = 1, ["agenda"] = "bread", ["names"] = "a" }, "agenda=shop.agenda", "names=shop.names")];
            h.Http.OnSend = m => m switch
            {
                ClientHello => [new HelloAck { SessionId = "s1" }],
                ClientEvent e => [new StaleSources { Names = ["shop.tasks", "shop.ag*", "shop.names"] }, new UpdateValues { ScreenId = e.ScreenId, Rev = 9, Values = new() { ["tasks"] = Json("") } }],
                _ => null,
            };
            h.Http.OnSources = r => new SourceValues
            {
                Items = [.. r.Items.Select(i => i.Key == "agenda" ? new SourceValue { Value = Json("nothing"), Tag = "t2" } : new SourceValue { Same = true, Tag = i.Tag })],
            };
            await OpenAsync(h, "calendar");
            await OpenAsync(h, "tasks");
            await h.Host.InvokeActionAsync("task.delete", "bread");
            await Wait.UntilAsync(() => !h.Host.Sources.AnyStale && h.Http.SourceRequests.Count == 1);

            // Sources the response already carried are not refetched; the others are requested with their current tags.
            var asked = h.Http.SourceRequests.Single().Items;
            Assert.Equal(["agenda", "names"], asked.Select(static i => i.Key).Order());
            Assert.All(asked, i => Assert.Equal("calendar", i.ScreenId));
            Assert.Equal(SourceTags.Of(Json("a")), asked.Single(static i => i.Key == "names").Tag);

            h.Http.Hang = true;
            var again = new FakeSurface("calendar");
            _ = h.Host.AttachAsync(again);
            await Wait.UntilAsync(() => again.PresentCount == 1);
            Assert.Equal("nothing", Value(h, "agenda"));
            templates = h.TemplateStore;
        }

        await using var offline = Restarted(store, templates);
        offline.Http.Hang = true;
        var shown = new FakeSurface("calendar");
        _ = offline.Host.AttachAsync(shown);
        await Wait.UntilAsync(() => shown.PresentCount == 1, 2000);
        Assert.Equal("nothing", Value(offline, "agenda"));
        Assert.Equal("a", Value(offline, "names"));
    }

    [Fact]
    public async Task What_could_not_be_asked_for_again_is_asked_for_after_the_next_start()
    {
        var store = new MemoryOfflineStore();
        MemoryFileStore templates;
        await using (var h = new HostHarness())
        {
            h.Host.Offline = store;
            h.Host.RevalidateAfter = TimeSpan.Zero;
            h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1, ["agenda"] = "bread" }, "agenda=shop.agenda")];
            await OpenAsync(h, "calendar");
            await h.ApplyAsync(new StaleSources { Names = ["shop.*"] });
            await Wait.UntilAsync(() => h.Http.SourceRequests.Count == 1);
            Assert.True(h.Host.Sources.AnyStale);
            templates = h.TemplateStore;
        }

        await using var again = Restarted(store, templates);
        again.Host.RevalidateAfter = TimeSpan.Zero;
        again.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        again.Http.OnSources = r => new SourceValues { Items = [.. r.Items.Select(static _ => new SourceValue { Value = Json("milk"), Tag = "t" })] };
        await OpenAsync(again, "other");
        await Wait.UntilAsync(() => !again.Host.Sources.AnyStale && again.Http.SourceRequests.Count == 1);
        Assert.Equal("milk", again.Host.Sources.Find(SourceCache.IdOf(new DataSourceRef { Name = "shop.agenda" }, null))!.Value.GetString());
    }

    [Fact]
    public async Task What_waits_for_the_line_is_on_every_screen_with_the_source_until_the_server_says()
    {
        var store = new MemoryOfflineStore();
        MemoryFileStore templates;
        await using (var h = new HostHarness(configure: o => o.OfflineFirst = true))
        {
            h.Host.Offline = store;
            h.Host.QuickTry = TimeSpan.FromMilliseconds(50);
            h.Options.EventRetryCount = 0;
            h.Http.OnScreen = (id, p) => id == "tasks"
                ? [Offline(Screen("tasks", 1, new() { ["n"] = 1, ["tasks"] = "bread" }, "tasks=shop.tasks"), "task.add")]
                : [Screen("today", 1, new() { ["n"] = 1, ["todo"] = "bread" }, "todo=shop.tasks")];
            await OpenAsync(h, "today");
            await OpenAsync(h, "tasks");

            // The user adds an item while offline: the screen shows it immediately and the action is queued.
            h.Host.CurrentViewModel!.Values["tasks"] = "bread,milk";
            h.Http.FailNextSends = 99;
            await h.Host.InvokeActionAsync("task.add", "milk");
            await Wait.UntilAsync(() => store.LoadQueue().Count == 1);
            h.Http.Hang = true;
            var today = new FakeSurface("today");
            _ = h.Host.AttachAsync(today);
            await Wait.UntilAsync(() => today.PresentCount == 1);
            Assert.Equal("bread,milk", Value(h, "todo"));
            templates = h.TemplateStore;
        }

        // The same after an offline restart.
        await using (var offline = Restarted(store, templates))
        {
            offline.Http.Hang = true;
            var shown = new FakeSurface("today");
            _ = offline.Host.AttachAsync(shown);
            await Wait.UntilAsync(() => shown.PresentCount == 1, 2000);
            Assert.Equal("bread,milk", Value(offline, "todo"));
        }

        // Back online, the server rejects the queued action: the screen shows the server's value again, even though that value never changed.
        await using var online = Restarted(store, templates);
        var rev = 10L;
        online.Http.OnSend = m => m switch
        {
            ClientHello => [new HelloAck { SessionId = "s2" }],
            ClientReplay r => [new ReplayAck { Results = [.. r.Events.Select(static e => new ReplayResult { EventId = e.EventId, Ok = false, Code = "forbidden" })] }],
            _ => null,
        };
        online.Http.OnScreen = (id, p) => [Screen(id, ++rev, new() { ["n"] = 1, ["todo"] = "bread" }, "todo=shop.tasks")];
        await OpenAsync(online, "today");
        await Wait.UntilAsync(() => store.LoadQueue().Count == 0 && Equals(Value(online, "todo"), "bread"));
        Assert.Equal("bread", online.Host.Sources.Find(SourceCache.IdOf(new DataSourceRef { Name = "shop.tasks" }, null))!.Value.GetString());
    }

    [Fact]
    public async Task What_the_device_has_is_not_sent_again()
    {
        var store = new MemoryOfflineStore();
        await using var h = new HostHarness(configure: o => o.OfflineFirst = true);
        h.Host.Offline = store;
        var full = Screen("tasks", 1, new() { ["n"] = 7, ["tasks"] = "bread", ["book"] = "old" }, "tasks=shop.tasks", "book=shop.book");
        h.Http.OnScreen = (id, p) => [full];
        await OpenAsync(h, "tasks");
        Assert.Null(h.Http.Haves.Single().Have);

        // The server omits what the device already has and sends only the source that changed.
        h.Host.Discard();
        h.Http.OnScreen = (id, p) =>
        [
            new ShowScreen
            {
                ScreenId = "tasks", Rev = 2, XamlHash = full.XamlHash, Tag = full.Tag, Same = true, Values = new() { ["book"] = Json("new") },
                Tags = new() { ["tasks"] = full.Tags!["tasks"], ["book"] = SourceTags.Of(Json("new")) },
            },
        ];
        var again = await OpenAsync(h, "tasks");
        await Wait.UntilAsync(() => Equals(Value(h, "book"), "new"));

        Assert.Equal($"{full.Tag};tasks={full.Tags!["tasks"]},book={full.Tags["book"]}", h.Http.Haves.Last().Have);
        Assert.Equal("bread", Value(h, "tasks"));
        Assert.Equal("7", ((Label)again.Content!.FindByName("n")).Text);
        Assert.Empty(h.Http.CacheMissRequests);
    }

    [Fact]
    public async Task A_screen_that_counts_on_what_is_gone_is_asked_for_again_whole()
    {
        await using var h = new HostHarness();
        var full = Screen("tasks", 2, new() { ["n"] = 7, ["tasks"] = "bread" }, "tasks=shop.tasks");
        h.Http.OnScreen = (id, p) => h.Http.CacheMissRequests.IsEmpty
            ? [new ShowScreen { ScreenId = "tasks", Rev = 1, XamlHash = full.XamlHash, Tag = "other", Same = true, Tags = new() { ["tasks"] = "t" } }]
            : [full];
        await OpenAsync(h, "tasks");
        Assert.Equal("bread", Value(h, "tasks"));
        Assert.Single(h.Http.CacheMissRequests);
    }

    [Fact]
    public async Task A_source_the_server_could_not_load_keeps_its_last_value()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen("tasks", 1, new() { ["n"] = 1, ["tasks"] = "bread" }, "tasks=shop.tasks")];
        await OpenAsync(h, "tasks");

        var failed = Screen("tasks", 2, new() { ["n"] = 1, ["tasks"] = null }, "tasks=shop.tasks");
        failed.Tags = [];
        await h.ApplyAsync(failed);

        Assert.Equal("bread", Value(h, "tasks"));
        Assert.True(h.Host.Sources.AnyStale);
    }

    [Fact]
    public async Task A_screen_saved_by_an_older_app_is_shown_as_it_was_saved()
    {
        var store = new MemoryOfflineStore();
        await using var h = new HostHarness(configure: o => o.OfflineFirst = true);
        h.Host.Offline = store;
        var old = Show("tasks", 1, values: new() { ["n"] = 1, ["tasks"] = "bread" });
        old.XamlHash = TemplateHash.Compute(old.Xaml!, old.Rules);
        old.DataSources = [new DataSourceRef { Key = "tasks", Name = "shop.tasks" }];
        h.TemplateCache.Set(new CachedTemplate(old.XamlHash!, h.Loader.Sanitizer.Sanitize(old.Xaml).Xaml!, []));
        old.Xaml = "";
        store.SaveSnapshot(old);
        store.SaveNote("sources", "{ not json");

        h.Http.Hang = true;
        var surface = new FakeSurface("tasks");
        _ = h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1, 2000);
        Assert.Equal("bread", Value(h, "tasks"));
        Assert.Null(surface.Problem);
    }

    [Fact]
    public async Task A_value_that_cannot_be_read_is_as_if_the_screen_had_never_been_saved()
    {
        var store = new MemoryOfflineStore();
        MemoryFileStore templates;
        await using (var h = new HostHarness())
        {
            h.Host.Offline = store;
            h.Http.OnScreen = (id, p) => [Screen("tasks", 1, new() { ["n"] = 1, ["tasks"] = "bread" }, "tasks=shop.tasks")];
            await OpenAsync(h, "tasks");
            templates = h.TemplateStore;
        }

        store.SaveNote("sources/" + SourceCache.IdOf(new DataSourceRef { Name = "shop.tasks" }, null), "{\"v\":99}");
        await using var again = Restarted(store, templates);
        again.Http.OnScreen = (id, p) => [Screen("tasks", 1, new() { ["n"] = 1, ["tasks"] = "milk" }, "tasks=shop.tasks")];
        var surface = await OpenAsync(again, "tasks");
        Assert.Equal("milk", Value(again, "tasks"));
        Assert.Null(surface.Problem);
    }

    [Fact]
    public async Task Another_person_on_the_device_finds_nothing_of_the_one_before()
    {
        var store = new MemoryOfflineStore();
        MemoryFileStore templates;
        await using (var h = new HostHarness())
        {
            h.Host.Offline = store;
            h.Http.OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "s1", Person = "ann" }] : null;
            h.Http.OnScreen = (id, p) => [Screen("tasks", 1, new() { ["n"] = 1, ["tasks"] = "bread" }, "tasks=shop.tasks")];
            await OpenAsync(h, "tasks");
            store.SaveQueue([new QueuedEvent { EventId = "q1", ScreenId = "tasks", Action = "task.add" }]);
            templates = h.TemplateStore;
        }

        await using var other = Restarted(store, templates);
        other.Http.OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "s2", Person = "bob" }] : null;
        other.Http.OnScreen = (id, p) => [Screen("home", 1, new() { ["n"] = 1 })];
        await OpenAsync(other, "home");

        Assert.Null(store.LoadSnapshot("tasks", null));
        Assert.Empty(store.LoadQueue());
        Assert.Null(other.Host.Sources.Find(SourceCache.IdOf(new DataSourceRef { Name = "shop.tasks" }, null)));
        Assert.DoesNotContain(other.Http.Sent, m => m is ClientReplay);
    }

    [Fact]
    public async Task An_event_does_not_carry_what_the_server_has_itself()
    {
        await using var h = new HostHarness();
        var show = Screen("tasks", 1, new() { ["n"] = 1, ["tasks"] = "bread", ["mine"] = "x" }, "tasks=shop.tasks");
        show.DataSources[0].NotSent = true;
        show.Rules =
        [
            new ScreenRule { Kind = RuleKind.Calc, Target = "picked", Expression = "obj('all', Values.tasks)" },
            new ScreenRule { Kind = RuleKind.Calc, Target = "count", Expression = "len(Values.tasks)" },
        ];
        show.XamlHash = XamlR.Protocol.Caching.TemplateHash.Compute(show.Xaml!, show.Rules);
        h.Http.OnScreen = (id, p) => [show];
        await OpenAsync(h, "tasks");
        await h.Host.InvokeActionAsync("task.add", "milk");

        var sent = h.Http.Sent.OfType<ClientEvent>().Single();
        Assert.False(sent.Values.ContainsKey("tasks"));
        Assert.Equal("x", sent.Values["mine"].GetString());

        // Nor a copy a rule made of it; a computed word or number goes.
        Assert.NotNull(Value(h, "picked"));
        Assert.False(sent.Values.ContainsKey("picked"));
        Assert.Equal(5, sent.Values["count"].GetInt32());
    }

    [Fact]
    public async Task A_page_loaded_with_other_parameters_is_the_screens_own()
    {
        await using var h = new HostHarness();
        var show = Screen("money", 1, new() { ["n"] = 1, ["ops"] = "november" }, "ops=shop.ops");
        show.DataSources[0].Parameters["month"] = "";
        h.Http.OnScreen = (id, p) => [show];
        h.Http.OnData = (id, key, p) => [new UpdateValues { ScreenId = id, Rev = 2, Values = new() { [key] = Json("october") } }];
        await OpenAsync(h, "money");
        await h.Host.InvokeActionAsync("data.load", "ops?month=2026-10");
        await Wait.UntilAsync(() => Equals(Value(h, "ops"), "october"));

        Assert.Equal("november", h.Host.Sources.Find(SourceCache.IdOf(show.DataSources[0], null))!.Value.GetString());
    }

    [Fact]
    public void The_cache_is_bounded_the_least_used_first()
    {
        var store = new MemoryOfflineStore();
        var cache = new SourceCache(() => store, () => 3, NullLogger.Instance);
        var sources = Enumerable.Range(0, 5).Select(static i => new DataSourceRef { Key = "k", Name = "s" + i }).ToList();
        foreach (var source in sources)
        {
            cache.Put(SourceCache.IdOf(source, null), source, "screen", null, Json(source.Name), "t");
            cache.Find(SourceCache.IdOf(sources[0], null));
        }

        Assert.NotNull(cache.Find(SourceCache.IdOf(sources[0], null)));
        Assert.Null(cache.Find(SourceCache.IdOf(sources[1], null)));
        Assert.NotNull(cache.Find(SourceCache.IdOf(sources[4], null)));
        Assert.Null(store.LoadNote("sources/" + SourceCache.IdOf(sources[1], null)));

        // A new cache over the same store still sees the retained entries.
        var again = new SourceCache(() => store, () => 3, NullLogger.Instance);
        Assert.Equal("s0", again.Find(SourceCache.IdOf(sources[0], null))!.Value.GetString());
        Assert.Equal("t", again.Known(SourceCache.IdOf(sources[4], null)).Tag);
    }

    [Fact]
    public async Task Controls_are_said_once_to_a_server_that_keeps_them()
    {
        var store = new MemoryOfflineStore();
        var hellos = new List<ClientHello>();
        var forgot = false;
        HostHarness Make()
        {
            var h = new HostHarness(controls: [ControlRegistration.Create<Controls.XamlRCard>("card")]);
            h.Host.Offline = store;
            h.Http.OnSend = m =>
            {
                if (m is not ClientHello hello)
                {
                    return null;
                }

                hellos.Add(hello);
                return [forgot && hello.Controls.Count == 0 ? new HelloAck { ControlsWanted = true } : new HelloAck { SessionId = "s" + hellos.Count, ControlsHash = hello.ControlsHash }];
            };
            h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
            return h;
        }

        await using (var h = Make())
        {
            await OpenAsync(h, "a");
        }

        await using (var h = Make())
        {
            await OpenAsync(h, "a");
        }

        forgot = true;
        await using (var h = Make())
        {
            await OpenAsync(h, "a");
        }

        Assert.Equal([true, false, false, true], hellos.Select(static h => h.Controls.Count > 0));
        Assert.All(hellos, h => Assert.Equal(hellos[0].ControlsHash, h.ControlsHash));
    }

    [Fact]
    public async Task A_photo_picked_without_the_line_waits_and_goes_after_the_actions_before_it()
    {
        var store = new MemoryOfflineStore();
        MemoryFileStore templates;
        await using (var h = new HostHarness())
        {
            h.Host.Offline = store;
            h.Http.OnScreen = (id, p) => [Offline(Screen("pets", 1, new() { ["n"] = 1, ["petId"] = "p7" }), "pet.photo")];
            await OpenAsync(h, "pets");
            h.Device.FilesToPick.Add(new Actions.PickedFile("pet.jpg", "image/jpeg", 3, new byte[] { 1, 2, 3 }));
            h.Http.UploadsFail = true;
            await h.Host.InvokeActionAsync("device.camera", "photo?resize=1200&upload=pet.photo");

            Assert.Equal(1200, Protocol.Files.FilePickOptions.Parse("photo?resize=1200").Resize);
            Assert.Equal(true, Value(h, "photo:waiting"));
            Assert.Equal(1, h.Host.Uploads.Count);
            templates = h.TemplateStore;
        }

        // Next start, online: queued actions replay first, then the photo uploads with its screen values and is removed from the device.
        await using var again = Restarted(store, templates);
        store.SaveQueue([new QueuedEvent { EventId = "q1", ScreenId = "pets", Action = "pet.add" }]);
        var order = new List<string>();
        again.Http.OnSend = m => m switch
        {
            ClientHello => [new HelloAck { SessionId = "s2" }],
            ClientReplay r => Replayed(r),
            _ => null,
        };
        IEnumerable<ServerMessage> Replayed(ClientReplay r)
        {
            order.Add("replay");
            return [new ReplayAck { Results = [.. r.Events.Select(static e => new ReplayResult { EventId = e.EventId, Ok = true })] }];
        }

        again.Http.OnUpload = (key, handler, file) =>
        {
            order.Add("upload");
            return [];
        };
        again.Http.OnScreen = (id, p) => [Offline(Screen("pets", 2, new() { ["n"] = 1, ["petId"] = "p7" }), "pet.photo")];
        await OpenAsync(again, "pets");
        await Wait.UntilAsync(() => again.Host.Uploads.Count == 0);

        Assert.Equal(["replay", "upload"], order.Distinct());
        Assert.Equal("upload", order.Last());
        var (values, queued) = again.Http.UploadExtras.Single();
        Assert.Contains("\"petId\":\"p7\"", values, StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{32};20", queued);
        Assert.Null(store.LoadNote("uploads/" + queued!.Split(';')[0]));
    }

    [Fact]
    public async Task A_photo_that_waits_goes_when_the_line_is_back_without_a_new_hello()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Offline(Screen("pets", 1, new() { ["n"] = 1, ["petId"] = "p7" }), "pet.photo")];
        await OpenAsync(h, "pets");
        h.Device.FilesToPick.Add(new Actions.PickedFile("pet.jpg", "image/jpeg", 3, new byte[] { 1, 2, 3 }));
        h.Http.UploadsFail = true;
        await h.Host.InvokeActionAsync("device.camera", "photo?upload=pet.photo");
        Assert.Equal(0, await h.Host.FlushOutboxAsync());
        Assert.Equal(1, h.Host.Uploads.Count);

        // The app flushes the outbox when the network comes back.
        h.Http.UploadsFail = false;
        Assert.Equal(1, await h.Host.FlushOutboxAsync());
        Assert.Equal(0, h.Host.Uploads.Count);
        Assert.Null(Value(h, "photo:waiting"));
    }

    [Fact]
    public void Parameters_are_part_of_the_address()
    {
        var month = new DataSourceRef { Name = "shop.ops", Parameters = new() { ["month"] = "$parameter" } };
        Assert.Equal(SourceCache.IdOf(month, "2026-11"), SourceCache.IdOf(new DataSourceRef { Name = "shop.ops", Parameters = new() { ["month"] = "2026-11" } }, "x"));
        Assert.NotEqual(SourceCache.IdOf(month, "2026-11"), SourceCache.IdOf(month, "2026-10"));
    }

    [Fact]
    public void The_header_goes_there_and_back()
    {
        var have = new SourceTags("abc", new Dictionary<string, string> { ["tasks"] = "t-1_" });
        var read = SourceTags.Parse(have.ToHeader())!;
        Assert.Equal("abc", read.Screen);
        Assert.Equal("t-1_", read.Values["tasks"]);
        Assert.Null(SourceTags.Parse("rubbish"));
        Assert.Null(new SourceTags(null, new Dictionary<string, string>()).ToHeader());
    }
}
