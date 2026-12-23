using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using static XamlR.Client.Tests.UiHostTests;

namespace XamlR.Client.Tests;

/// <summary>Browser-like screen cache (ARCHITECTURE §27): saved screens show immediately, fresh ones replace them, and nothing is lost or stuck while offline.</summary>
public class BrowserCacheTests
{
    private static ShowScreen Hashed(ShowScreen show, params string[] offline)
    {
        show.XamlHash = TemplateHash.Compute(show.Xaml!, show.Rules);
        show.OfflineActions = [.. offline];
        return show;
    }

    private static async Task<(MemoryOfflineStore Store, MemoryFileStore Templates)> VisitedAsync(params string[] screens)
    {
        var store = new MemoryOfflineStore();
        await using var online = new HostHarness();
        online.Host.Offline = store;
        online.Http.OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "s1", RootScreen = screens[0] }] : null;
        online.Http.OnScreen = (id, p) => [Hashed(Show(id, 1, values: new() { ["n"] = 7 }))];
        foreach (var screen in screens)
        {
            var surface = new FakeSurface(screen);
            await online.Host.AttachAsync(surface);
            await Wait.UntilAsync(() => surface.PresentCount == 1);
        }

        return (store, online.TemplateStore);
    }

    private static HostHarness Restarted((MemoryOfflineStore Store, MemoryFileStore Templates) kept)
    {
        var h = new HostHarness(configure: o => o.OfflineFirst = true);
        h.Host.Offline = kept.Store;
        foreach (var file in kept.Templates.Files)
        {
            h.TemplateStore.Files[file.Key] = file.Value;
        }

        return h;
    }

    [Fact]
    public async Task The_saved_root_shows_while_the_server_does_not_answer_at_all()
    {
        var kept = await VisitedAsync("today");
        await using var h = Restarted(kept);
        h.Http.Hang = true;
        var surface = new FakeSurface("") { OnNavigate = s => _ = h.Host.AttachAsync(s) };

        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1, 2000);

        Assert.Equal("today", surface.ScreenId);
        Assert.Null(surface.Error);
        Assert.Equal("7", ((Label)surface.Content!.FindByName("n")).Text);
    }

    [Fact]
    public async Task A_saved_screen_shows_for_another_parameter_of_the_screen_on_display()
    {
        var store = new MemoryOfflineStore();
        await using var h = new HostHarness(configure: o => o.OfflineFirst = true);
        h.Host.Offline = store;
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 1, values: new() { ["n"] = p ?? "all" }))];
        var shown = Show("home", 1, values: new() { ["n"] = "kitchen" });
        Hashed(shown).Parameter = "kitchen";
        h.TemplateCache.Set(new CachedTemplate(shown.XamlHash!, h.Loader.Sanitizer.Sanitize(shown.Xaml).Xaml!, []));
        shown.Xaml = "";
        store.SaveSnapshot(shown);
        var home = new FakeSurface("home");
        await h.Host.AttachAsync(home);
        await Wait.UntilAsync(() => home.PresentCount == 1);

        h.Http.Hang = true;
        var room = new FakeSurface("home", "kitchen");
        _ = h.Host.AttachAsync(room);
        await Wait.UntilAsync(() => room.PresentCount == 1);
        Assert.Equal("kitchen", ((Label)room.Content!.FindByName("n")).Text);
    }

    [Fact]
    public async Task A_section_opened_again_in_a_new_page_is_there_at_once()
    {
        await using var h = new HostHarness(configure: o => o.OfflineFirst = true);
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 1, values: new() { ["n"] = 1 }))];
        var first = new FakeSurface("home");
        await h.Host.AttachAsync(first);
        await Wait.UntilAsync(() => first.PresentCount == 1);
        h.Host.Detach(first);

        h.Http.Hang = true;
        var again = new FakeSurface("home");
        await h.Host.AttachAsync(again);

        Assert.Equal(1, again.PresentCount);
        Assert.Same(first.Content, again.Content);
    }

    [Fact]
    public async Task A_saved_root_the_server_no_longer_has_gives_way_to_the_new_one()
    {
        var kept = await VisitedAsync("today");
        await using var h = Restarted(kept);
        h.Http.OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "s2", RootScreen = "start" }] : null;
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 2, values: new() { ["n"] = 8 }))];
        var surface = new FakeSurface("") { OnNavigate = s => _ = h.Host.AttachAsync(s) };

        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.ScreenId == "start" && surface.Content is not null && ((Label)surface.Content.FindByName("n")).Text == "8");
    }

    [Fact]
    public async Task A_saved_screen_whose_template_is_gone_is_as_if_never_saved_and_comes_from_the_server()
    {
        var kept = await VisitedAsync("today");
        kept.Templates.Files.Clear();
        await using var h = Restarted(kept);
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 1, values: new() { ["n"] = 9 }))];
        var surface = new FakeSurface("today");

        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        Assert.Null(surface.Problem);
        Assert.Equal("9", ((Label)surface.Content!.FindByName("n")).Text);
        Assert.Empty(h.Http.TemplateRequests);
    }

    [Fact]
    public async Task A_saved_screen_this_app_no_longer_takes_never_shows_an_error_of_its_own()
    {
        var kept = await VisitedAsync("today");
        foreach (var name in kept.Templates.Files.Keys.Where(k => k.Length > 20).ToList())
        {
            kept.Templates.Files[name] = kept.Templates.Files[name].Replace("Label", "c:gone-control", StringComparison.Ordinal);
        }

        await using var h = Restarted(kept);
        h.Http.OnSend = _ => throw new TransportException("offline");
        var surface = new FakeSurface("today");

        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.Problem is not null);

        Assert.Equal(XamlRProblemKind.Offline, surface.Problem!.Kind);
        Assert.Equal(0, surface.PresentCount);
    }

    [Fact]
    public async Task An_updated_app_still_opens_its_saved_screens()
    {
        var kept = await VisitedAsync("today");
        await using var h = Restarted(kept);
        h.Options.AppVersion = "99.0";
        h.Http.OnSend = _ => throw new TransportException("offline");
        var surface = new FakeSurface("today");

        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        Assert.Null(surface.Error);
    }

    [Fact]
    public async Task The_saved_pack_is_there_before_the_saved_screen()
    {
        var kept = await VisitedAsync("today");
        await using var h = Restarted(kept);
        h.ResourceCache.Stored = new ResourcePack { Version = "p1", Xaml = $"<ResourceDictionary {Xaml.Header}><Color x:Key=\"Ink\">#FF0000</Color></ResourceDictionary>" };
        h.Http.Hang = true;
        var surface = new FakeSurface("today");

        _ = h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        Assert.Equal("p1", h.Host.ResourcePackVersion);
    }

    [Fact]
    public async Task An_action_that_may_wait_is_on_the_device_before_a_dead_line_is_tried()
    {
        await using var h = new HostHarness();
        h.Host.QuickTry = TimeSpan.FromMilliseconds(100);
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 1, values: new() { ["n"] = 1 }), "water.add")];
        var surface = new FakeSurface("water");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        var counts = new List<int>();
        h.Host.OutboxChanged += (_, n) => counts.Add(n);

        h.Http.Hang = true;
        _ = h.Host.InvokeActionAsync("water.add", "250");
        await Wait.UntilAsync(() => h.Host.Offline.LoadQueue().Count == 1);

        // In flight, not yet waiting: OutboxChanged has not fired, and a flush does not send the action twice.
        Assert.Empty(counts);
        Assert.Equal(0, await h.Host.FlushOutboxAsync());
        h.Http.Release(new TransportException("timed out"));
        await Wait.UntilAsync(() => counts.Count == 1);
        Assert.Equal(1, counts[0]);
    }

    [Fact]
    public async Task An_action_the_server_took_does_not_wait()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 1, values: new() { ["n"] = 1 }), "water.add")];
        var surface = new FakeSurface("water");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        await h.Host.InvokeActionAsync("water.add", "250");

        Assert.Empty(h.Host.Offline.LoadQueue());
        Assert.Single(h.Http.Sent.OfType<ClientEvent>());
    }

    [Fact]
    public async Task A_remembered_answer_shows_at_once_and_stays_without_the_server()
    {
        await using var h = new HostHarness(configure: o => o.RememberedActions.Add("lamp.open"));
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 1, values: new() { ["n"] = 1, ["lamp"] = null }))];
        h.Http.OnSend = m => m switch
        {
            ClientHello => [new HelloAck { SessionId = "s1" }],
            ClientEvent e => [new UpdateValues { ScreenId = e.ScreenId, Rev = 2, Values = new() { ["lamp"] = JsonSerializer.SerializeToElement("on " + e.Parameter) } }],
            _ => null,
        };
        var surface = new FakeSurface("home");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        await h.Host.InvokeActionAsync("lamp.open", "a");
        await Wait.UntilAsync(() => (string?)h.Host.CurrentViewModel!.Values["lamp"] == "on a");
        await h.Host.InvokeActionAsync("lamp.open", "b");
        await Wait.UntilAsync(() => (string?)h.Host.CurrentViewModel!.Values["lamp"] == "on b");

        h.Http.OnSend = _ => throw new TransportException("offline");
        await h.Host.InvokeActionAsync("lamp.open", "a");

        Assert.Equal("on a", h.Host.CurrentViewModel!.Values["lamp"]);
        Assert.False(h.Host.CurrentViewModel!.Values.ContainsKey(UiHost.ErrorValueKey));
    }

    [Fact]
    public async Task A_fresh_screen_does_not_take_back_what_an_action_answered_with()
    {
        await using var h = new HostHarness(configure: o => o.RefreshOnReturn = true);
        var n = 0;
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, ++n + 5, values: new() { ["n"] = n, ["dev"] = "" }))];
        var surface = new FakeSurface("home");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        await h.ApplyAsync(new UpdateValues { ScreenId = "home", Rev = 6, Values = new() { ["dev"] = JsonSerializer.SerializeToElement("lamp") } });

        h.Host.Detach(surface);
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => ((Label)surface.Content!.FindByName("n")).Text == "2");

        Assert.Equal("lamp", h.Host.CurrentViewModel!.Values["dev"]);
    }

    private static ShowScreen With(ShowScreen show, params string[] sources)
    {
        show.DataSources = [.. sources.Select(static s => new DataSourceRef { Key = s, Name = "shop." + s })];
        return show;
    }

    private static ShowScreen WithTasks(string id) =>
        With(Hashed(Show(id, 1, values: new() { ["n"] = 1, ["open"] = false, ["tasks"] = "bread,milk", ["other"] = "x" })), "tasks", "other");

    [Fact]
    public async Task What_was_deleted_online_stays_deleted_after_a_restart_without_the_server()
    {
        var store = new MemoryOfflineStore();
        MemoryFileStore templates;
        await using (var h = new HostHarness())
        {
            h.Host.Offline = store;
            h.Host.AnswerSettle = TimeSpan.Zero;
            h.Http.OnScreen = (id, p) => [WithTasks(id)];
            h.Http.OnSend = m => m switch
            {
                ClientHello => [new HelloAck { SessionId = "s1", RootScreen = "tasks" }],
                // The response also opens a sheet. That is UI state, not data, so the saved screen starts with it closed.
                ClientEvent e => [new UpdateValues { ScreenId = e.ScreenId, Rev = 2, Values = new() { ["tasks"] = JsonSerializer.SerializeToElement("milk"), ["open"] = JsonSerializer.SerializeToElement(true) } }],
                _ => null,
            };
            var surface = new FakeSurface("tasks");
            await h.Host.AttachAsync(surface);
            await Wait.UntilAsync(() => surface.PresentCount == 1);

            await h.Host.InvokeActionAsync("task.delete", "bread");
            await Wait.UntilAsync(() => store.LoadSnapshot("tasks", null)!.Values["tasks"].GetString() == "milk");
            templates = h.TemplateStore;
        }

        Assert.False(store.LoadSnapshot("tasks", null)!.Values["open"].GetBoolean());
        Assert.Equal("x", store.LoadSnapshot("tasks", null)!.Values["other"].GetString());

        await using var again = Restarted((store, templates));
        again.Http.Hang = true;
        var shown = new FakeSurface("tasks");
        _ = again.Host.AttachAsync(shown);
        await Wait.UntilAsync(() => shown.PresentCount == 1, 2000);
        Assert.Equal("milk", again.Host.CurrentViewModel!.Values["tasks"]);
        Assert.Equal(false, again.Host.CurrentViewModel!.Values["open"]);
    }

    [Fact]
    public async Task An_answer_that_comes_after_the_person_left_renews_what_is_saved()
    {
        var store = new MemoryOfflineStore();
        await using var h = new HostHarness(configure: o => o.KeepScreens = 3);
        h.Host.Offline = store;
        h.Http.OnScreen = (id, p) => [WithTasks(id)];
        var tasks = new FakeSurface("tasks");
        await h.Host.AttachAsync(tasks);
        await Wait.UntilAsync(() => tasks.PresentCount == 1);
        h.Host.Detach(tasks);
        var goals = new FakeSurface("goals");
        await h.Host.AttachAsync(goals);
        await Wait.UntilAsync(() => goals.PresentCount == 1);

        await h.ApplyAsync(new UpdateValues { ScreenId = "tasks", Rev = 5, Values = new() { ["tasks"] = JsonSerializer.SerializeToElement("milk") } });

        Assert.Equal("milk", store.LoadSnapshot("tasks", null)!.Values["tasks"].GetString());
    }

    [Fact]
    public async Task An_answer_while_changes_wait_keeps_them_in_what_is_saved()
    {
        var store = new MemoryOfflineStore();
        await using var h = new HostHarness();
        h.Host.Offline = store;
        h.Host.AnswerSettle = TimeSpan.Zero;
        h.Host.QuickTry = TimeSpan.FromMilliseconds(50);
        h.Http.OnScreen = (id, p) => [With(Hashed(Show(id, 1, values: new() { ["n"] = 1, ["tasks"] = "bread", ["other"] = "x" }), "task.add"), "tasks", "other")];
        var surface = new FakeSurface("tasks");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        h.Http.OnSend = _ => throw new TransportException("offline");
        h.Host.CurrentViewModel!.Values["tasks"] = "bread,new";
        await h.Host.InvokeActionAsync("task.add", "new");
        Assert.Single(h.Host.Offline.LoadQueue());

        await h.ApplyAsync(new UpdateValues { ScreenId = "tasks", Rev = 5, Values = new() { ["other"] = JsonSerializer.SerializeToElement("y") } });
        await Wait.UntilAsync(() => store.LoadSnapshot("tasks", null)!.Values["other"].GetString() == "y");

        Assert.Equal("bread,new", store.LoadSnapshot("tasks", null)!.Values["tasks"].GetString());
    }

    [Fact]
    public async Task Updates_of_one_answer_are_one_change()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Show(id, 1, values: new() { ["n"] = 1 })];
        var surface = new FakeSurface("home");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        var seen = new List<object?>();
        h.Host.CurrentViewModel!.Values.ValueChanged += (_, e) =>
        {
            if (e.Key == "hist")
            {
                seen.Add(h.Host.CurrentViewModel!.Values["hist"]);
            }
        };

        await h.ApplyAsync(
            new UpdateValues { ScreenId = "home", Rev = 2, Values = new() { ["hist"] = JsonSerializer.SerializeToElement("") } },
            new UpdateValues { ScreenId = "home", Rev = 3, Values = new() { ["hist"] = JsonSerializer.SerializeToElement("day") } });

        Assert.Equal(["day"], seen);
    }

    [Fact]
    public async Task A_session_that_cannot_be_restored_leaves_the_screen_on_display()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Show(id, 1, values: new() { ["n"] = 1 })];
        var surface = new FakeSurface("home");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        h.Http.OnSend = _ => throw new TransportException("offline");
        await h.ApplyAsync(new ErrorMessage { Code = XamlR.Protocol.ErrorCodes.SessionExpired });
        await Wait.UntilAsync(() => Equals(h.Host.CurrentViewModel?.Values[UiHost.OfflineValueKey], true));

        Assert.Null(surface.Problem);
    }

    [Fact]
    public async Task Screens_fetched_ahead_open_without_the_server_and_the_session_of_the_person_is_untouched()
    {
        var store = new MemoryOfflineStore();
        await using var h = new HostHarness(configure: o => o.OfflineFirst = true);
        h.Host.Offline = store;
        var ahead = new FakeTransport("ahead")
        {
            OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "other", RootScreen = "home" }] : null,
            OnScreen = (id, p) => [Hashed(Show(id, 1, values: new() { ["n"] = 4 }))],
        };
        h.Host.Prefetcher = () => new ScreenPrefetcher(ahead, new XamlRSession(), ahead.Incoming, NullLogger<ScreenPrefetcher>.Instance);

        var saved = await h.Host.PrefetchAsync([("rooms", null), ("home", "kitchen")]);

        Assert.Equal(["rooms", "home"], saved.Select(s => s.ScreenId));
        Assert.Null(h.Session.SessionId);
        Assert.Empty(h.Http.ScreenRequests);
        h.Http.OnSend = _ => throw new TransportException("offline");
        var surface = new FakeSurface("home", "kitchen");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        Assert.Equal("4", ((Label)surface.Content!.FindByName("n")).Text);
    }

    [Fact]
    public async Task The_pack_answered_to_the_hello_ahead_is_applied_and_kept_before_the_screens_are_saved()
    {
        await using var h = new HostHarness(configure: o => o.OfflineFirst = true);
        h.Host.Offline = new MemoryOfflineStore();
        var pack = new ResourcePack { Version = "p2", Xaml = $"<ResourceDictionary {Xaml.Header}><Color x:Key=\"Ink\">#FF0000</Color></ResourceDictionary>" };
        string? packWhenFetched = null;
        var ahead = new FakeTransport("ahead")
        {
            OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "other", RootScreen = "home" }, pack] : null,
            OnScreen = (id, p) =>
            {
                packWhenFetched = h.ResourceCache.Stored?.Version;
                return [Hashed(Show(id, 1, values: new() { ["n"] = 4 }))];
            },
        };
        h.Host.Prefetcher = () => new ScreenPrefetcher(ahead, new XamlRSession(), ahead.Incoming, NullLogger<ScreenPrefetcher>.Instance);

        var saved = await h.Host.PrefetchAsync([("shop", null)]);

        Assert.Equal(["shop"], saved.Select(s => s.ScreenId));
        Assert.Equal("p2", packWhenFetched);
        Assert.Equal("p2", h.Host.ResourcePackVersion);
        Assert.Equal(1, h.ResourceCache.SaveCount);
    }

    [Fact]
    public async Task A_screen_built_ahead_is_there_at_once_and_takes_the_fresh_values()
    {
        var kept = await VisitedAsync("today", "food");
        await using var h = Restarted(kept);
        h.Options.KeepScreens = 4;
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 3, values: new() { ["n"] = 8 }))];
        var surface = new FakeSurface("today") { OnNavigate = s => _ = h.Host.AttachAsync(s) };
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        Assert.True(h.Host.Prepare("food", null));
        Assert.False(h.Host.Prepare("food", null));
        Assert.False(h.Host.Prepare("today", null));
        Assert.False(h.Host.Prepare("never", null));
        surface.Navigate("food", null);

        await Wait.UntilAsync(() => surface.PresentCount == 2);
        await Wait.UntilAsync(() => ((Label)surface.Content!.FindByName("n")).Text == "8");
        Assert.Equal(2, surface.PresentCount);
        Assert.Equal(false, h.Host.CurrentViewModel!.Values[UiHost.OfflineValueKey]);
    }

    [Fact]
    public async Task A_screen_built_ahead_in_steps_waits_for_the_apps_turn_and_is_there_at_once()
    {
        var kept = await VisitedAsync("today", "food");
        await using var h = Restarted(kept);
        h.Options.KeepScreens = 4;
        var turns = 0;
        h.Options.PrepareTurn = _ =>
        {
            turns++;
            return Task.CompletedTask;
        };
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 3, values: new() { ["n"] = 8 }))];
        var surface = new FakeSurface("today") { OnNavigate = s => _ = h.Host.AttachAsync(s) };
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        Assert.True(await h.Host.PrepareAsync("food", null));
        Assert.True(turns >= 2);
        Assert.True(h.Host.IsKept("food", null));
        Assert.False(await h.Host.PrepareAsync("food", null));
        Assert.False(await h.Host.PrepareAsync("today", null));
        Assert.False(await h.Host.PrepareAsync("never", null));
        surface.Navigate("food", null);

        await Wait.UntilAsync(() => surface.PresentCount == 2);
        await Wait.UntilAsync(() => ((Label)surface.Content!.FindByName("n")).Text == "8");
        Assert.Equal(2, surface.PresentCount);
    }

    [Fact]
    public async Task A_screen_built_ahead_in_steps_stops_when_cancelled_or_shown_meanwhile()
    {
        var kept = await VisitedAsync("today", "food");
        await using var h = Restarted(kept);
        h.Options.KeepScreens = 4;
        h.Http.OnScreen = (id, p) => [Hashed(Show(id, 3, values: new() { ["n"] = 8 }))];
        var surface = new FakeSurface("today") { OnNavigate = s => _ = h.Host.AttachAsync(s) };
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        using var cancel = new CancellationTokenSource();
        h.Options.PrepareTurn = ct =>
        {
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Host.PrepareAsync("food", null, cancel.Token));
        Assert.False(h.Host.IsKept("food", null));

        // The person went to the screen while it was being read: it is the one on display, nothing is built beside it.
        h.Options.PrepareTurn = _ =>
        {
            surface.Navigate("food", null);
            return Wait.UntilAsync(() => surface.PresentCount == 2);
        };
        Assert.False(await h.Host.PrepareAsync("food", null));
        Assert.False(h.Host.IsKept("food", null));
    }

    [Fact]
    public async Task The_saved_screens_are_bounded_and_gone_after_clear()
    {
        var folder = Directory.CreateTempSubdirectory("xamlr-offline").FullName;
        try
        {
            var store = new FileOfflineStore(NullLogger<FileOfflineStore>.Instance, new XamlRClientOptions { OfflineMaxEntries = 5, Origin = "shop" }, folder);
            for (var i = 0; i < 33; i++)
            {
                store.SaveSnapshot(Show("s" + i, 1, values: new() { ["n"] = i }));
                Assert.NotNull(store.LoadSnapshot("s" + i, null));
            }

            await store.WrittenAsync();
            Assert.Equal(5, Directory.GetFiles(System.IO.Path.Combine(folder, "shop", "snapshots")).Length);
            Assert.NotNull(store.LoadSnapshot("s32", null));
            store.SaveAnswer("home", null, "lamp.open", "a", new() { ["lamp"] = JsonSerializer.SerializeToElement("on") });
            Assert.Equal("on", store.LoadAnswer("home", null, "lamp.open", "a")!["lamp"].GetString());
            await store.WrittenAsync();
            Assert.Equal("on", store.LoadAnswer("home", null, "lamp.open", "a")!["lamp"].GetString());

            store.SaveSnapshot(Show("late", 1));
            store.Clear();
            await store.WrittenAsync();
            Assert.Null(store.LoadSnapshot("s32", null));
            Assert.Null(store.LoadSnapshot("late", null));
            Assert.Null(store.LoadAnswer("home", null, "lamp.open", "a"));
            Assert.Empty(store.LoadQueue());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Without_a_line_to_renew_the_token_the_request_fails_on_transport_not_as_unauthorized()
    {
        var options = new XamlRClientOptions { BaseAddress = new Uri("https://example.test"), AccessTokenProvider = _ => throw new HttpRequestException("no line") };
        using var http = new HttpTransport(options, new XamlRSession(), new IncomingChannel(), new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider(), NullLogger<HttpTransport>.Instance);

        await Assert.ThrowsAsync<TransportException>(() => http.RequestScreenAsync("home", null, false, CancellationToken.None));
    }
}
