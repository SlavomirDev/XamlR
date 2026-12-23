using System.Collections.Concurrent;
using System.Text.Json;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;
using XamlR.Protocol;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using static XamlR.Client.Tests.UiHostTests;

namespace XamlR.Client.Tests;

/// <summary>Queueable actions keep their order, and what is on its way to the server is not undone by what the server says meanwhile (ARCHITECTURE §31).</summary>
public class OrderedActionsTests
{
    private const string CounterButton =
        "<VerticalStackLayout><Label x:Name=\"n\" Text=\"{Binding Values[n]}\" />" +
        "<Button x:Name=\"plus\" Text=\"+\" xr:Action.Name=\"counter.add\" xr:Action.Optimistic=\"local.inc\" xr:Action.OptimisticParameter=\"n,1\" /></VerticalStackLayout>";

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    /// <summary>A screen with a template hash whose listed actions may wait; each entry of <paramref name="sources"/> is a value key that is a data source.</summary>
    private static ShowScreen Screen(string id, long rev, Dictionary<string, object?> values, string body = CounterButton, bool shared = false, params string[] sources)
    {
        var show = Show(id, rev, body, values: values);
        show.XamlHash = TemplateHash.Compute(show.Xaml!, show.Rules);
        show.OfflineActions = ["counter.add", "list.add"];
        show.DataSources = [.. sources.Select(s => new DataSourceRef { Key = s, Name = "app." + s, Shared = shared })];
        if (shared)
        {
            show.Tags = show.DataSources.ToDictionary(static d => d.Key, d => SourceTags.Of(show.Values[d.Key]), StringComparer.Ordinal);
            show.Tag = SourceTags.OfScreen(show, show.DataSources.Select(static d => d.Key).ToHashSet());
        }

        return show;
    }

    private static async Task<FakeSurface> OpenAsync(HostHarness h, string screen)
    {
        var surface = new FakeSurface(screen);
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        return surface;
    }

    private static object? Value(HostHarness h, string key) => h.Host.CurrentViewModel!.Values.TryGetValue(key, out var value) ? value : null;

    private static string? Text(HostHarness h, string key) => Value(h, key) is { } value ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) : null;

    private static UpdateValues Says(string screen, long rev, string key, object value) =>
        new() { ScreenId = screen, Rev = rev, Values = new() { [key] = Json(value) } };

    /// <summary>A server that answers each event only when the test lets it.</summary>
    private sealed class SlowServer
    {
        private readonly ConcurrentQueue<TaskCompletionSource> _events = new();

        public SlowServer(FakeTransport transport) =>
            transport.Gate = message =>
            {
                if (message is not ClientEvent)
                {
                    return Task.CompletedTask;
                }

                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _events.Enqueue(held);
                return held.Task;
            };

        /// <summary>Events that reached the server and wait for their answer.</summary>
        public int Arrived => _events.Count;

        public void Answer(int index) => _events.ElementAt(index).TrySetResult();

        public void Fail(int index) => _events.ElementAt(index).TrySetException(new TransportException("simulated failure"));
    }

    // ---- repeated taps (the in-flight gate of a command trigger) ----

    [Fact]
    public async Task A_second_tap_on_a_queueable_action_is_not_dropped_while_the_first_is_on_its_way()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        await OpenAsync(h, "counter");
        var slow = new SlowServer(h.Http);
        var plus = (Button)h.Host.Current!.FindByName("plus")!;

        plus.SendClicked();
        await Wait.UntilAsync(() => slow.Arrived == 1);
        plus.SendClicked();

        // Both touches show at once.
        Assert.Equal("3", Text(h, "n"));

        slow.Answer(0);
        await Wait.UntilAsync(() => slow.Arrived == 2);
        slow.Answer(1);
        await Wait.UntilAsync(() => h.Host.Offline.LoadQueue().Count == 0);
        var events = h.Http.Sent.OfType<ClientEvent>().ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal([2, 3], events.Select(static e => e.Values["n"].GetInt32()));
    }

    [Fact]
    public async Task A_second_tap_on_a_plain_command_is_still_dropped_while_the_first_is_on_its_way()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Show(id, 1, "<Button x:Name=\"pay\" Text=\"Pay\" xr:Action.Name=\"cart.pay\" />")];
        await OpenAsync(h, "cart");
        var slow = new SlowServer(h.Http);
        var pay = (Button)h.Host.Current!.FindByName("pay")!;

        pay.SendClicked();
        await Wait.UntilAsync(() => slow.Arrived == 1);
        pay.SendClicked();
        await Task.Delay(100);

        Assert.Single(h.Http.Sent.OfType<ClientEvent>());
        slow.Answer(0);
    }

    // ---- values of the moment of the touch ----

    [Theory]
    [InlineData("counter.add")]
    [InlineData("counter.plain")]
    public async Task An_event_carries_the_values_of_the_moment_of_the_touch(string action)
    {
        await using var h = new HostHarness();

        // The screen is on display before any session: the event's first step is the hello, and the hello is slow.
        await h.ApplyAsync(Screen("counter", 1, new() { ["n"] = 1 }));
        var hello = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Http.Gate = message => message is ClientHello ? hello.Task : Task.CompletedTask;

        var sending = h.Host.InvokeActionAsync(action, null);
        await Wait.UntilAsync(() => h.Http.Sent.OfType<ClientHello>().Any());
        await h.Host.InvokeActionAsync("local.set", "n=9");
        hello.SetResult();
        await sending;
        await Wait.UntilAsync(() => h.Http.Sent.OfType<ClientEvent>().Any());

        Assert.Equal(1, h.Http.Sent.OfType<ClientEvent>().Single().Values["n"].GetInt32());
    }

    // ---- the server's values do not undo what is on its way ----

    [Fact]
    public async Task An_answer_to_an_earlier_action_does_not_undo_a_later_one_and_the_last_answer_wins()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        await OpenAsync(h, "counter");
        var slow = new SlowServer(h.Http);
        var rev = 1L;
        var total = 1;
        h.Http.OnSend = message => message is ClientEvent ? [Says("counter", ++rev, "n", ++total * 10)] : null;

        await h.Host.InvokeActionAsync("local.set", "n=2");
        var first = h.Host.InvokeActionAsync("counter.add", null);
        await h.Host.InvokeActionAsync("local.set", "n=3");
        var second = h.Host.InvokeActionAsync("counter.add", null);
        await Wait.UntilAsync(() => slow.Arrived >= 1);

        // The answer to the first (the server's 20) must not replace the 3 the second touch shows.
        slow.Answer(0);
        await Wait.UntilAsync(() => slow.Arrived == 2 || h.Http.Sent.OfType<ClientEvent>().Count() == 2);
        await Task.Delay(100);
        Assert.Equal("3", Text(h, "n"));

        // Nothing is on its way any more: the server's last word is on the screen.
        if (slow.Arrived == 2)
        {
            slow.Answer(1);
        }

        await Task.WhenAll(first, second);
        await Wait.UntilAsync(() => Text(h, "n") == "30");
    }

    [Fact]
    public async Task The_screen_never_shows_an_earlier_answer_while_a_later_action_is_on_its_way()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        await OpenAsync(h, "counter");
        var rev = 1L;
        var total = 1;
        h.Http.OnSend = message => message is ClientEvent ? [Says("counter", ++rev, "n", ++total * 10)] : null;
        var shown = new ConcurrentQueue<string>();
        var label = (Label)h.Host.Current!.FindByName("n")!;
        label.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Label.Text))
            {
                shown.Enqueue(label.Text);
            }
        };
        var plus = (Button)h.Host.Current!.FindByName("plus")!;

        // The server answers at once, so every answer races the next touch. A touch runs on the dispatcher, as on a UI thread:
        // its optimistic change and its acceptance are one step there.
        for (var i = 0; i < 5; i++)
        {
            await h.Dispatcher.InvokeAsync(() =>
            {
                plus.SendClicked();
                return Task.CompletedTask;
            });
        }

        await Wait.UntilAsync(() => Text(h, "n") == "60");
        Assert.Equal(5, h.Http.Sent.OfType<ClientEvent>().Count());
        Assert.Equal(["2", "3", "4", "5", "6", "60"], shown);
    }

    [Fact]
    public async Task An_answer_that_comes_after_the_action_was_settled_is_applied_as_usual()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        await OpenAsync(h, "counter");

        // The transport gives the answer later, on its own (a push), not with the send.
        await h.Host.InvokeActionAsync("local.set", "n=2");
        await h.Host.InvokeActionAsync("counter.add", null);
        await Wait.UntilAsync(() => h.Host.Offline.LoadQueue().Count == 0);
        await Task.Delay(50);
        Assert.Equal("2", Text(h, "n"));
        h.Http.Push([Says("counter", 2, "n", 20)]);

        await Wait.UntilAsync(() => Text(h, "n") == "20");
    }

    [Fact]
    public async Task The_answer_of_the_only_action_on_its_way_replaces_the_optimistic_value()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        await OpenAsync(h, "counter");
        h.Http.OnSend = message => message is ClientEvent ? [Says("counter", 2, "n", 20)] : null;

        await h.Host.InvokeActionAsync("local.set", "n=2");
        await h.Host.InvokeActionAsync("counter.add", null);

        await Wait.UntilAsync(() => Text(h, "n") == "20");
    }

    [Fact]
    public async Task Loaded_data_does_not_undo_an_action_on_its_way()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1, ["items"] = "a" }, sources: "items")];
        await OpenAsync(h, "list");
        var slow = new SlowServer(h.Http);
        h.Http.OnSend = message => message is ClientEvent ? [Says("list", 3, "items", "a+b (server)")] : null;
        h.Http.OnData = (id, key, p) => [Says(id, 2, key, "a")];

        await h.Host.InvokeActionAsync("local.set", "items='a+b'");
        var sending = h.Host.InvokeActionAsync("list.add", null);
        await Wait.UntilAsync(() => slow.Arrived == 1);

        // The periodic reload answers with what the server had before the action reached it.
        await h.Host.InvokeActionAsync("data.load", "items");
        Assert.Equal("a+b", Text(h, "items"));

        slow.Answer(0);
        await sending;
        await Wait.UntilAsync(() => Text(h, "items") == "a+b (server)");
    }

    [Fact]
    public async Task Loaded_data_does_not_undo_an_action_that_waits_without_the_server()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1, ["items"] = "a" }, sources: "items")];
        await OpenAsync(h, "list");
        h.Http.OnData = (id, key, p) => [Says(id, 2, key, "a")];

        await h.Host.InvokeActionAsync("local.set", "items='a+b'");
        h.Http.FailNextSends = 1;
        await h.Host.InvokeActionAsync("list.add", null);
        await Wait.UntilAsync(() => Text(h, UiHost.QueuedValueKey) == "1");

        await h.Host.InvokeActionAsync("data.load", "items");

        Assert.Equal("a+b", Text(h, "items"));
    }

    [Fact]
    public async Task A_refreshed_screen_does_not_undo_an_action_on_its_way()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1, ["items"] = "a" }, sources: "items")];
        await OpenAsync(h, "list");
        var slow = new SlowServer(h.Http);
        h.Http.OnSend = message => message is ClientEvent ? [Says("list", 3, "items", "a+b (server)")] : null;

        await h.Host.InvokeActionAsync("local.set", "items='a+b'");
        var sending = h.Host.InvokeActionAsync("list.add", null);
        await Wait.UntilAsync(() => slow.Arrived == 1);

        // The same screen again, as the server had it before the action reached it, with another value next to it.
        await h.ApplyAsync(Screen("list", 2, new() { ["n"] = 5, ["items"] = "a" }, sources: "items"));
        Assert.Equal("a+b", Text(h, "items"));
        Assert.Equal("5", Text(h, "n"));

        slow.Answer(0);
        await sending;
        await Wait.UntilAsync(() => Text(h, "items") == "a+b (server)");
    }

    [Fact]
    public async Task A_refreshed_screen_with_a_newer_value_does_not_undo_an_action_on_its_way()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1, ["items"] = "a" }, sources: "items")];
        await OpenAsync(h, "list");
        var slow = new SlowServer(h.Http);
        h.Http.OnSend = message => message is ClientEvent ? [Says("list", 3, "items", "a, c, b (server)")] : null;

        await h.Host.InvokeActionAsync("local.set", "items='a+b'");
        var sending = h.Host.InvokeActionAsync("list.add", null);
        await Wait.UntilAsync(() => slow.Arrived == 1);

        // The server's value moved on by itself, still without the action.
        await h.ApplyAsync(Screen("list", 2, new() { ["n"] = 1, ["items"] = "a, c" }, sources: "items"));
        Assert.Equal("a+b", Text(h, "items"));

        slow.Answer(0);
        await sending;
        await Wait.UntilAsync(() => Text(h, "items") == "a, c, b (server)");
    }

    [Fact]
    public async Task A_shared_source_heard_elsewhere_does_not_undo_an_action_on_its_way()
    {
        await using var h = new HostHarness();
        var show = Screen("list", 1, new() { ["n"] = 1, ["items"] = "a" }, shared: true, sources: "items");
        h.Http.OnScreen = (id, p) => [show];
        await OpenAsync(h, "list");
        var slow = new SlowServer(h.Http);

        await h.Host.InvokeActionAsync("local.set", "items='a+b'");
        var sending = h.Host.InvokeActionAsync("list.add", null);
        await Wait.UntilAsync(() => slow.Arrived == 1);

        // Another screen's answer brought the source as the server had it meanwhile.
        var source = show.DataSources[0];
        h.Host.Sources.Put(SourceCache.IdOf(source, null), source, "other", null, Json("a (elsewhere)"), "t2");
        await Task.Delay(100);
        Assert.Equal("a+b", Text(h, "items"));

        // The action brought no answer of its own: with nothing on its way, the server's last word shows.
        slow.Answer(0);
        await sending;
        await Wait.UntilAsync(() => Text(h, "items") == "a (elsewhere)");
    }

    [Fact]
    public async Task A_value_the_person_did_not_change_takes_the_servers_at_once_while_an_action_is_on_its_way()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1, ["items"] = "a" }, sources: "items")];
        await OpenAsync(h, "list");
        var slow = new SlowServer(h.Http);
        h.Http.OnData = (id, key, p) => [Says(id, 2, key, "a, c")];

        var sending = h.Host.InvokeActionAsync("counter.add", null);
        await Wait.UntilAsync(() => slow.Arrived == 1);
        await h.Host.InvokeActionAsync("data.load", "items");

        Assert.Equal("a, c", Text(h, "items"));
        slow.Answer(0);
        await sending;
    }

    // ---- order ----

    [Fact]
    public async Task An_action_never_overtakes_one_that_waits_without_the_server()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        await OpenAsync(h, "counter");

        h.Http.FailNextSends = 1;
        await h.Host.InvokeActionAsync("counter.add", "first");
        await Wait.UntilAsync(() => Text(h, UiHost.QueuedValueKey) == "1");
        var before = h.Http.Sent.Count;

        // The line is back.
        h.Http.OnSend = message => message switch
        {
            ClientReplay r => [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = true }).ToList() }],
            _ => null,
        };
        await h.Host.InvokeActionAsync("counter.add", "second");
        await Wait.UntilAsync(() => h.Host.Offline.LoadQueue().Count == 0);

        var after = h.Http.Sent.Skip(before).ToList();
        Assert.DoesNotContain(after, m => m is ClientEvent);
        Assert.Equal(["first", "second"], after.OfType<ClientReplay>().SelectMany(static r => r.Events).Select(static e => e.Parameter));
        await Wait.UntilAsync(() => Text(h, UiHost.QueuedValueKey) == "0");
    }

    [Fact]
    public async Task Actions_reach_the_server_one_after_another_in_the_order_of_the_touches()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        await OpenAsync(h, "counter");
        var slow = new SlowServer(h.Http);

        for (var i = 1; i <= 4; i++)
        {
            _ = h.Host.InvokeActionAsync("counter.add", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        await Wait.UntilAsync(() => slow.Arrived == 1);
        await Task.Delay(100);

        // One at a time: the second leaves only when the first is answered.
        Assert.Single(h.Http.Sent.OfType<ClientEvent>());
        for (var i = 0; i < 4; i++)
        {
            await Wait.UntilAsync(() => slow.Arrived == i + 1);
            slow.Answer(i);
        }

        await Wait.UntilAsync(() => h.Host.Offline.LoadQueue().Count == 0);
        Assert.Equal(["1", "2", "3", "4"], h.Http.Sent.OfType<ClientEvent>().Select(static e => e.Parameter));
    }

    [Fact]
    public async Task An_action_that_fails_on_its_way_waits_and_the_next_ones_wait_behind_it()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        await OpenAsync(h, "counter");
        var slow = new SlowServer(h.Http);

        _ = h.Host.InvokeActionAsync("counter.add", "first");
        _ = h.Host.InvokeActionAsync("counter.add", "second");
        await Wait.UntilAsync(() => slow.Arrived == 1);
        h.Http.FailNextSends = 5;
        slow.Fail(0);

        await Wait.UntilAsync(() => Text(h, UiHost.QueuedValueKey) == "2");
        Assert.Equal(["first", "second"], h.Host.Offline.LoadQueue().Select(static q => q.Parameter));
        Assert.Single(h.Http.Sent.OfType<ClientEvent>());
    }

    [Fact]
    public async Task An_action_is_delivered_after_the_person_left_its_screen()
    {
        await using var h = new HostHarness();
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1 })];
        var surface = await OpenAsync(h, "counter");
        var slow = new SlowServer(h.Http);

        h.Http.OnSend = message => message switch
        {
            ClientReplay r => [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = true }).ToList() }],
            _ => null,
        };

        _ = h.Host.InvokeActionAsync("counter.add", "first");
        _ = h.Host.InvokeActionAsync("counter.add", "second");
        _ = h.Host.InvokeActionAsync("counter.add", "third");
        await Wait.UntilAsync(() => slow.Arrived == 1);
        surface.Navigate("other", null);
        await h.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => h.Host.Current?.ScreenId == "other");

        slow.Answer(0);
        await Wait.UntilAsync(() => h.Host.Offline.LoadQueue().Count == 0);

        // The server takes a plain event only for the screen it shows: what was left behind goes as a replay, in order.
        Assert.Equal(["first"], h.Http.Sent.OfType<ClientEvent>().Select(static e => e.Parameter));
        var replayed = h.Http.Sent.OfType<ClientReplay>().SelectMany(static r => r.Events).ToList();
        Assert.Equal(["second", "third"], replayed.Select(static e => e.Parameter).Distinct());
        Assert.All(replayed, static e => Assert.Equal("counter", e.ScreenId));
    }

    // ---- what waited is settled by the replay ----

    [Fact]
    public async Task After_the_replay_the_screen_takes_the_servers_values_again()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        var rev = 1L;
        var items = "a";
        h.Http.OnScreen = (id, p) => [Screen(id, rev++, new() { ["n"] = 1, ["items"] = items }, sources: "items")];
        await OpenAsync(h, "list");

        await h.Host.InvokeActionAsync("local.set", "items='a+b'");
        h.Http.FailNextSends = 1;
        await h.Host.InvokeActionAsync("list.add", null);
        await Wait.UntilAsync(() => Text(h, UiHost.QueuedValueKey) == "1");

        items = "a+b (server)";
        h.Http.OnSend = message => message switch
        {
            ClientReplay r => [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = true }).ToList() }],
            _ => null,
        };
        await h.Host.FlushOutboxAsync();

        await Wait.UntilAsync(() => Text(h, "items") == "a+b (server)");
        h.Http.OnData = (id, key, p) => [Says(id, 50, key, "later")];
        await h.Host.InvokeActionAsync("data.load", "items");
        Assert.Equal("later", Text(h, "items"));
    }

    [Fact]
    public async Task A_refused_replay_gives_the_servers_value_back()
    {
        await using var h = new HostHarness(configure: o => o.EventRetryCount = 0);
        h.Http.OnScreen = (id, p) => [Screen(id, 1, new() { ["n"] = 1, ["items"] = "a" }, sources: "items")];
        await OpenAsync(h, "list");
        h.Http.OnData = (id, key, p) => [Says(id, 2, key, "a (server)")];

        await h.Host.InvokeActionAsync("local.set", "items='a+b'");
        h.Http.FailNextSends = 1;
        await h.Host.InvokeActionAsync("list.add", null);
        await Wait.UntilAsync(() => Text(h, UiHost.QueuedValueKey) == "1");
        await h.Host.InvokeActionAsync("data.load", "items");
        Assert.Equal("a+b", Text(h, "items"));

        h.Http.OnSend = message => message switch
        {
            ClientReplay r => [new ReplayAck { Results = r.Events.Select(e => new ReplayResult { EventId = e.EventId, Ok = false, Code = ErrorCodes.Forbidden }).ToList() }],
            _ => null,
        };
        await h.Host.FlushOutboxAsync();

        await Wait.UntilAsync(() => Text(h, "items") == "a (server)");
    }
}
