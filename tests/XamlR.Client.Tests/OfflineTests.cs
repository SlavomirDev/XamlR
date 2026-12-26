using XamlR.Client.Rendering;
using XamlR.Client.Transport;
using XamlR.Protocol.Messages;
using static XamlR.Client.Tests.UiHostTests;

namespace XamlR.Client.Tests;

/// <summary>Saved screens and queued offline actions (ARCHITECTURE §23).</summary>
public class OfflineTests
{
    private static ShowScreen WithOffline(ShowScreen show, params string[] actions)
    {
        show.OfflineActions = [.. actions];
        return show;
    }

    [Fact]
    public async Task Without_the_server_the_saved_screen_is_shown_and_marked_offline()
    {
        var store = new MemoryOfflineStore();
        await using (var online = new HostHarness())
        {
            online.Host.Offline = store;
            online.Http.OnScreen = (id, p) => [Show(id, 1, values: new() { ["n"] = 7 })];
            var first = new FakeSurface("today");
            await online.Host.AttachAsync(first);
            await Wait.UntilAsync(() => first.PresentCount == 1);
        }

        await using var offline = new HostHarness();
        offline.Host.Offline = store;
        offline.Http.OnSend = _ => throw new TransportException("offline");
        offline.Http.OnScreen = (id, p) => throw new TransportException("offline");
        var surface = new FakeSurface("today");

        await offline.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        Assert.Null(surface.Error);
        Assert.Equal("7", ((Label)surface.Content!.FindByName("n")).Text);
        Assert.Equal(true, offline.Host.CurrentViewModel!.Values[UiHost.OfflineValueKey]);
    }

    [Fact]
    public async Task A_screen_never_seen_without_the_server_still_shows_the_error()
    {
        await using var offline = new HostHarness();
        offline.Http.OnSend = _ => throw new TransportException("offline");
        var surface = new FakeSurface("today");

        await offline.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.Error is not null);

        Assert.Equal(0, surface.PresentCount);
        // The app renders its own view from the problem kind (ARCHITECTURE §24): offline, with a retry.
        Assert.Equal(XamlRProblemKind.Offline, surface.Problem!.Kind);
        Assert.NotNull(surface.Problem.Retry);
    }

    [Fact]
    public async Task An_offline_action_is_queued_without_an_error_and_replayed_when_the_server_answers()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        h.Http.OnScreen = (id, p) => [WithOffline(Show(id, 1, values: new() { ["n"] = 1 }), "water.add")];
        var surface = new FakeSurface("water");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        h.Http.FailNextSends = 1;
        await h.Host.InvokeActionAsync("water.add", "250");

        var queued = Assert.Single(h.Host.Offline.LoadQueue());
        Assert.Equal(("water", "water.add", "250"), (queued.ScreenId, queued.Action, queued.Parameter));
        Assert.Equal(1, Convert.ToInt32(h.Host.CurrentViewModel!.Values[UiHost.QueuedValueKey], System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(h.Host.CurrentViewModel!.Values.ContainsKey(UiHost.ErrorValueKey));

        h.Http.OnSend = m => m switch
        {
            ClientReplay r => [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = true }).ToList() }],
            _ => null,
        };
        await h.Host.FlushOutboxAsync();
        await Wait.UntilAsync(() => h.Host.Offline.LoadQueue().Count == 0);

        var replay = Assert.Single(h.Http.Sent.OfType<ClientReplay>());
        Assert.Equal(queued.EventId, Assert.Single(replay.Events).EventId);
        Assert.Equal(0, Convert.ToInt32(h.Host.CurrentViewModel!.Values[UiHost.QueuedValueKey], System.Globalization.CultureInfo.InvariantCulture));
    }

    private static ShowScreen Hashed(ShowScreen show)
    {
        show.XamlHash = XamlR.Protocol.Caching.TemplateHash.Compute(show.Xaml!, show.Rules);
        return show;
    }

    [Fact]
    public async Task A_queued_action_saves_the_screen_as_it_shows_the_change()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        h.Http.OnScreen = (id, p) => [Hashed(WithOffline(Show(id, 1, values: new() { ["n"] = 1 }), "rec.add"))];
        var surface = new FakeSurface("food");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        // An optimistic local change, then an action that cannot reach the server.
        await h.Host.InvokeActionAsync("local.set", "n=5");
        h.Http.FailNextSends = 1;
        await h.Host.InvokeActionAsync("rec.add", null);

        Assert.Single(h.Host.Offline.LoadQueue());
        var saved = h.Host.Offline.LoadSnapshot("food", null);
        Assert.NotNull(saved);
        Assert.Equal("5", saved!.Values["n"].ToString());
        Assert.False(saved.Values.ContainsKey(UiHost.QueuedValueKey));
    }

    [Fact]
    public async Task What_waited_goes_before_the_screen_is_asked_for_and_the_app_hears_it_was_sent()
    {
        var store = new MemoryOfflineStore();
        store.SaveQueue([new QueuedEvent { EventId = "e1", ScreenId = "food", Action = "rec.add", QueuedAt = DateTimeOffset.UtcNow }]);
        await using var h = new HostHarness();
        h.Host.Offline = store;
        var sent = 0;
        h.Host.OutboxSent += (_, n) => sent += n;
        var replayFirst = (bool?)null;
        h.Http.OnSend = m => m switch
        {
            ClientHello => [new HelloAck { SessionId = "s1" }],
            ClientReplay r => [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = true }).ToList() }],
            _ => null,
        };
        h.Http.OnScreen = (id, p) =>
        {
            replayFirst ??= h.Http.Sent.OfType<ClientReplay>().Any();
            return [Show(id, 1, values: new() { ["n"] = 1 })];
        };
        var surface = new FakeSurface("food");

        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1 && store.LoadQueue().Count == 0);

        Assert.True(replayFirst);
        Assert.Equal(1, sent);
    }

    [Fact]
    public async Task A_large_queue_goes_in_parts_and_a_broken_line_costs_only_the_part_on_its_way()
    {
        var big = System.Text.Json.JsonSerializer.SerializeToElement(new string('x', 150 * 1024));
        var store = new MemoryOfflineStore();
        store.SaveQueue([.. Enumerable.Range(1, 3).Select(i => new QueuedEvent { EventId = "e" + i, ScreenId = "food", Action = "rec.add", QueuedAt = DateTimeOffset.UtcNow, Values = { ["v"] = big } })]);
        await using var h = new HostHarness();
        h.Host.Offline = store;
        var replays = new List<string>();
        h.Http.OnSend = m =>
        {
            if (m is not ClientReplay r)
            {
                return m is ClientHello ? [new HelloAck { SessionId = "s1" }] : null;
            }

            replays.Add(string.Join(',', r.Events.Select(e => e.EventId)));
            return replays.Count == 2 ? throw new TransportException("cut off") : [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = true }).ToList() }];
        };

        await h.Host.FlushOutboxAsync();
        await Wait.UntilAsync(() => store.LoadQueue().Count < 3);
        await h.Host.FlushOutboxAsync();
        await Wait.UntilAsync(() => store.LoadQueue().Count == 0);

        // The part that did not get through is sent again, the one before it is not. (The last one may go twice when flushes meet: the server applies it once.)
        Assert.Equal(["e1", "e2", "e2", "e3"], replays.Take(4));
    }

    [Fact]
    public async Task A_screen_does_not_wait_for_a_queue_on_a_slow_line()
    {
        var store = new MemoryOfflineStore();
        store.SaveQueue([new QueuedEvent { EventId = "e1", ScreenId = "food", Action = "rec.add", QueuedAt = DateTimeOffset.UtcNow }]);
        await using var h = new HostHarness();
        h.Host.Offline = store;
        h.Host.QuickTry = TimeSpan.FromMilliseconds(50);
        var line = new TaskCompletionSource();
        h.Http.Gate = m => m is ClientReplay ? line.Task : Task.CompletedTask;
        h.Http.OnSend = m => m switch
        {
            ClientHello => [new HelloAck { SessionId = "s1" }],
            ClientReplay r => [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = true }).ToList() }],
            _ => null,
        };
        h.Http.OnScreen = (id, p) => [Show(id, 1, values: new() { ["n"] = 1 })];
        var surface = new FakeSurface("food");

        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        Assert.Single(store.LoadQueue());

        line.SetResult();
        await Wait.UntilAsync(() => store.LoadQueue().Count == 0);
    }

    [Fact]
    public async Task An_applied_replay_asks_for_the_screen_on_display_again()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        var n = 0;
        h.Http.OnScreen = (id, p) => [WithOffline(Show(id, ++n, values: new() { ["n"] = n }), "rec.add")];
        var surface = new FakeSurface("food");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        h.Http.FailNextSends = 1;
        await h.Host.InvokeActionAsync("rec.add", null);
        Assert.Single(h.Host.Offline.LoadQueue());

        h.Http.OnSend = m => m switch
        {
            ClientReplay r => [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = true }).ToList() }],
            _ => null,
        };
        await h.Host.FlushOutboxAsync();

        await Wait.UntilAsync(() => h.Http.ScreenRequests.Count == 2);
        await Wait.UntilAsync(() => ((Label)surface.Content!.FindByName("n")).Text == "2");
    }

    [Fact]
    public async Task A_refused_replay_does_not_count_as_sent()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        h.Http.OnScreen = (id, p) => [WithOffline(Show(id, 1, values: new() { ["n"] = 1 }), "rec.add")];
        var surface = new FakeSurface("food");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        var sent = 0;
        h.Host.OutboxSent += (_, c) => sent += c;

        h.Http.FailNextSends = 1;
        await h.Host.InvokeActionAsync("rec.add", null);
        h.Http.OnSend = m => m switch
        {
            ClientReplay r => [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = false, Code = "forbidden" }).ToList() }],
            _ => null,
        };
        await h.Host.FlushOutboxAsync();
        await Wait.UntilAsync(() => h.Host.Offline.LoadQueue().Count == 0);

        Assert.Equal(0, sent);
        Assert.Single(h.Http.ScreenRequests);
    }

    [Fact]
    public async Task An_action_the_screen_did_not_declare_is_not_queued()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        h.Http.OnScreen = (id, p) => [Show(id, 1, values: new() { ["n"] = 1 })];
        var surface = new FakeSurface("water");
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        h.Http.FailNextSends = 1;
        await h.Host.InvokeActionAsync("water.add", "250");

        Assert.Empty(h.Host.Offline.LoadQueue());
        Assert.True(h.Host.CurrentViewModel!.Values.ContainsKey(UiHost.ErrorValueKey));
    }
}
