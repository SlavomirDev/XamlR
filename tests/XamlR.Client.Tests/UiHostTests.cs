using System.Text.Json;
using Microsoft.Extensions.Logging;
using XamlR.Client.Actions;
using XamlR.Client.Controls;
using XamlR.Client.Rendering;
using XamlR.Protocol;
using XamlR.Protocol.Messages;

namespace XamlR.Client.Tests;

public class UiHostTests
{
    private const string CounterXaml = "<VerticalStackLayout><Label x:Name=\"n\" Text=\"{Binding Values[n]}\" /><Label x:Name=\"box\" Text=\"old\" /></VerticalStackLayout>";

    [Fact]
    public async Task Attach_says_hello_then_loads_and_presents_the_screen()
    {
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (id, p) => [Show(id, 1, values: new() { ["n"] = 1 })];
        var surface = new FakeSurface("login");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        var hello = Assert.IsType<ClientHello>(harness.Http.Sent.First());
        Assert.Equal(ProtocolVersion.Current, hello.ProtocolVersion);
        Assert.Equal("Test", hello.Platform);
        Assert.Contains(RenderMode.InteractiveClient, hello.SupportedRenderModes);
        Assert.DoesNotContain(RenderMode.InteractiveServer, hello.SupportedRenderModes);
        Assert.Contains("nav.push", hello.SupportedActions);
        Assert.Equal("s1", harness.Session.SessionId);
        Assert.Equal(("login", (string?)null), Assert.Single(harness.Http.ScreenRequests));
        Assert.Equal("1", ((Label)surface.Content!.FindByName("n")).Text);
    }

    [Fact]
    public async Task Messages_with_a_lower_rev_are_ignored()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("cart", 5, values: new() { ["n"] = 1 }));
        var vm = harness.Host.CurrentViewModel!;

        await harness.ApplyAsync(Update("cart", 3, "n", 2));
        Assert.Equal(1m, vm.Values["n"]);

        await harness.ApplyAsync(Update("cart", 6, "n", 3));
        Assert.Equal(3m, vm.Values["n"]);

        await harness.ApplyAsync(Show("other", 4));
        Assert.Equal("cart", harness.Host.CurrentScreenId);
        Assert.Equal(6, harness.Session.LastRev);
    }

    [Fact]
    public async Task Updates_for_other_screens_are_dropped()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("cart", 1, values: new() { ["n"] = 1 }));

        await harness.ApplyAsync(Update("clock", 2, "n", 99));

        Assert.Equal(1m, harness.Host.CurrentViewModel!.Values["n"]);
        Assert.Equal(1, harness.Session.LastRev);
    }

    [Fact]
    public async Task Unknown_message_types_are_logged_and_skipped()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("cart", 1));

        await harness.Host.ProcessPayloadAsync("""[{"t":"teleport","to":"mars"},{"t":"update","screenId":"cart","rev":2,"values":{"n":7}}]""");

        Assert.Equal(7m, harness.Host.CurrentViewModel!.Values["n"]);
        Assert.Contains(harness.Logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("teleport", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Garbage_payloads_do_not_crash_the_host()
    {
        await using var harness = new HostHarness();
        await harness.Host.ProcessPayloadAsync("not json at all");
        await harness.Host.ProcessPayloadAsync("42");
        Assert.Null(harness.Host.CurrentScreenId);
    }

    [Fact]
    public async Task Events_carry_session_screen_rev_values_and_a_stable_event_id_across_retries()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("cart", 4, values: new() { ["qty1"] = 2 }));
        harness.Http.FailNextSends = 1;

        var outcome = await harness.Host.InvokeActionAsync("cart.checkout", "go");

        Assert.Equal(ActionOutcome.SentToServer, outcome);
        var events = harness.Http.Sent.OfType<ClientEvent>().ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal(events[0].EventId, events[1].EventId);
        var e = events[1];
        Assert.Equal("s1", e.SessionId);
        Assert.Equal("cart", e.ScreenId);
        Assert.Equal(4, e.Rev);
        Assert.Equal("cart.checkout", e.Action);
        Assert.Equal("go", e.Parameter);
        Assert.Equal(2, e.Values["qty1"].GetInt32());
    }

    [Fact]
    public async Task A_failed_event_sets_the_error_value_and_raises_Error()
    {
        await using var harness = new HostHarness(configure: o => o.EventRetryCount = 0);
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("cart", 1));
        harness.Http.FailNextSends = 1;
        XamlRErrorEventArgs? raised = null;
        harness.Host.Error += (_, e) => raised = e;

        Assert.Equal(ActionOutcome.Failed, await harness.Host.InvokeActionAsync("cart.checkout", null));

        Assert.NotNull(harness.Host.CurrentViewModel!.Values[UiHost.ErrorValueKey]);
        Assert.Equal("transport", raised?.Code);
    }

    [Fact]
    public async Task Session_expired_says_hello_again_and_reloads_the_screen()
    {
        await using var harness = new HostHarness();
        var hellos = 0;
        harness.Http.OnSend = m =>
        {
            if (m is ClientHello)
            {
                hellos++;
                return [new HelloAck { SessionId = "s" + hellos }];
            }

            return null;
        };
        var rev = 0;
        harness.Http.OnScreen = (id, _) => [Show(id, ++rev)];
        var surface = new FakeSurface("cart");
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        harness.Http.Push([new ErrorMessage { Code = ErrorCodes.SessionExpired }]);

        await Wait.UntilAsync(() => surface.PresentCount == 2);
        Assert.Equal(2, hellos);
        Assert.Equal("s2", harness.Session.SessionId);
        Assert.Equal(2, harness.Http.ScreenRequests.Count);
    }

    [Fact]
    public async Task SetTicket_stores_the_ticket_moves_the_session_and_ignores_late_answers_about_the_old_one()
    {
        await using var harness = new HostHarness();
        var hellos = 0;
        harness.Http.OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "s" + ++hellos }] : null;
        var rev = 0;
        harness.Http.OnScreen = (id, _) => [Show(id, ++rev)];
        var changes = new List<bool>();
        harness.Host.SignInChanged += (_, e) => changes.Add(e.IsSignedIn);
        var surface = new FakeSurface("cart");
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        // Sign-in: the ticket is kept, the session continues under the new id with the same revisions.
        harness.Http.Push([new SetTicket { Ticket = "t1", SessionId = "s-user" }]);
        await Wait.UntilAsync(() => harness.Session.SessionId == "s-user");
        Assert.Equal("t1", await harness.Tickets.GetAsync());
        Assert.True(harness.Host.IsSignedIn);
        Assert.Equal(1, harness.Session.LastRev);

        // A request still in flight for the anonymous session returns session_expired: the session does not restart.
        harness.Http.Push([new ErrorMessage { Code = ErrorCodes.SessionExpired, SessionId = "s1" }, new SetTicket { Ticket = "t2" }]);
        await Wait.UntilAsync(() => harness.Tickets.Current == "t2");
        Assert.Equal(1, hellos);
        Assert.Equal("s-user", harness.Session.SessionId);

        // Sign-out.
        harness.Http.Push([new SetTicket { SessionId = "s-anonymous" }]);
        await Wait.UntilAsync(() => !harness.Host.IsSignedIn);
        Assert.Equal("s-anonymous", harness.Session.SessionId);
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public async Task Stale_rev_reloads_the_current_screen()
    {
        await using var harness = new HostHarness();
        var rev = 0;
        harness.Http.OnScreen = (id, _) => [Show(id, ++rev)];
        var surface = new FakeSurface("cart");
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        harness.Http.Push([new ErrorMessage { Code = ErrorCodes.StaleRevision, EventId = "e1" }]);

        await Wait.UntilAsync(() => surface.PresentCount == 2);
    }

    [Fact]
    public async Task Rejected_markup_shows_the_error_view_instead_of_crashing()
    {
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (id, _) => [new ShowScreen { ScreenId = id, Rev = 1, Xaml = Xaml.Screen("<WebView Source=\"https://evil.example\" />") }];
        var surface = new FakeSurface("cart");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.Error is not null);

        Assert.Null(surface.Content);
        Assert.Null(harness.Host.CurrentScreenId);
    }

    [Fact]
    public async Task Navigation_back_and_device_calls_from_the_server_use_the_client_handlers()
    {
        await using var harness = new HostHarness(configure: o =>
        {
            o.AllowedServerInitiatedActions.Add("device.openUrl");
            o.AllowedUrlHosts.Add("example.com");
        });
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("login", 1));

        await harness.ApplyAsync(
            new Navigate { ScreenId = "cart", Mode = NavigateMode.Root },
            new Navigate { ScreenId = "clock", Parameter = "x" },
            new Back { Count = 2 },
            new DeviceCall { Action = "device.openUrl", Parameter = "https://example.com/receipt" },
            new DeviceCall { Action = "device.openUrl", Parameter = "http://example.com/insecure" },
            new DeviceCall { Action = "cart.checkout" },
            new Navigate { ScreenId = "../etc" });

        Assert.Equal(["root:cart:", "push:clock:x", "back:2"], harness.Navigator.Calls);
        Assert.Equal(["open:https://example.com/receipt"], harness.Device.Calls);
        Assert.DoesNotContain(harness.Http.Sent, m => m is ClientEvent);
    }

    [Fact]
    public async Task Server_device_calls_without_a_user_gesture_are_refused_by_default()
    {
        await using var harness = new HostHarness(configure: o => o.AllowedNativeRoutes.Add("settings"));
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("login", 1));

        await harness.ApplyAsync(
            new DeviceCall { Action = "device.openUrl", Parameter = "https://example.test/receipt" },
            new DeviceCall { Action = "device.clipboard", Parameter = "pwned" },
            new DeviceCall { Action = "device.call", Parameter = "123" },
            new DeviceCall { Action = "device.geo", Parameter = "where" },
            new DeviceCall { Action = "device.camera", Parameter = "photo" },
            new DeviceCall { Action = "device.pickFile", Parameter = "doc" },
            new DeviceCall { Action = "nav.native", Parameter = "settings" });

        Assert.Empty(harness.Device.Calls);
        Assert.Null(harness.Device.LastPick);
        Assert.Empty(harness.Navigator.Calls);
        Assert.Null(harness.Host.CurrentViewModel!.Values["where"]);
        Assert.DoesNotContain(harness.Http.Sent, m => m is ClientEvent);

        // The same action still runs from the user's own interaction.
        Assert.Equal(ActionOutcome.Handled, await harness.Host.InvokeActionAsync("device.openUrl", "https://example.test/receipt"));
        Assert.Equal(["open:https://example.test/receipt"], harness.Device.Calls);
    }

    [Fact]
    public async Task ReplaceNode_swaps_a_named_element()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("cart", 1, CounterXaml));

        await harness.ApplyAsync(new ReplaceNode
        {
            ScreenId = "cart",
            Rev = 2,
            NodeName = "box",
            Xaml = Xaml.Screen("<Label x:Name=\"inner\" Text=\"{Binding Values[n]}\" />"),
        });
        harness.Host.CurrentViewModel!.Values["n"] = "fresh";

        var state = harness.Host.Current!;
        var replaced = Assert.IsType<ContentView>(state.FindByName("box"));
        var inner = Assert.IsType<Label>(state.FindByName("inner"));
        Assert.Equal("fresh", inner.Text);
        Assert.Contains(replaced, ((Layout)state.Root.Content).Children.Cast<object>());
    }

    [Fact]
    public async Task InteractiveServer_screens_resume_on_the_hub_and_send_events_there()
    {
        await using var harness = new HostHarness(interactiveServer: true);
        var hub = harness.Hub!;
        hub.OnSend = m => m switch
        {
            Resume r => [new ResumeAck { SessionId = r.SessionId, Resumed = true, Rev = 2 }],
            _ => null,
        };
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("clock", 2, mode: RenderMode.InteractiveServer));

        await Wait.UntilAsync(() => hub.Sent.OfType<Resume>().Any());
        var resume = hub.Sent.OfType<Resume>().Single();
        Assert.Equal(("s1", 2L, (string?)"clock"), (resume.SessionId, resume.LastRev, resume.ScreenId));
        await harness.Host.ProcessPayloadAsync(Protocol.Serialization.ProtocolSerializer.SerializeBatch(
            await DrainAsync(hub)));

        Assert.Equal(ActionOutcome.SentToServer, await harness.Host.InvokeActionAsync("clock.inc", null));
        Assert.Single(hub.Sent.OfType<ClientEvent>());
        Assert.DoesNotContain(harness.Http.Sent, m => m is ClientEvent);

        // After a reconnect the host resumes again.
        hub.RaiseReconnected();
        await Wait.UntilAsync(() => hub.Sent.OfType<Resume>().Count() == 2);
    }

    [Fact]
    public async Task Hub_events_fall_back_to_http_while_disconnected()
    {
        await using var harness = new HostHarness(interactiveServer: true);
        harness.Hub!.IsConnected = false;
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, Show("clock", 1, mode: RenderMode.InteractiveServer));

        Assert.Equal(ActionOutcome.SentToServer, await harness.Host.InvokeActionAsync("clock.inc", null));

        Assert.Single(harness.Http.Sent.OfType<ClientEvent>());
    }

    [Fact]
    public async Task Unresumable_session_starts_over_with_hello()
    {
        await using var harness = new HostHarness(interactiveServer: true);
        var hellos = 0;
        harness.Http.OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "s" + ++hellos }] : null;
        harness.Http.OnScreen = (id, _) => [Show(id, 1, mode: RenderMode.Static)];
        var surface = new FakeSurface("clock");
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        await harness.ApplyAsync(new ResumeAck { Resumed = false });

        await Wait.UntilAsync(() => hellos == 2 && surface.PresentCount == 2);
    }

    [Fact]
    public async Task Rules_run_on_interactive_client_screens()
    {
        await using var harness = new HostHarness();
        var show = Show("cart", 1, "<Button x:Name=\"checkoutButton\" Text=\"Pay\" />", RenderMode.InteractiveClient, new() { ["price1"] = 10, ["qty1"] = 0 });
        show.Rules.Add(new ScreenRule { Kind = RuleKind.Calc, Target = "total", Expression = "Values.price1 * Values.qty1" });
        show.Rules.Add(new ScreenRule { Kind = RuleKind.Enabled, Target = "checkoutButton", Expression = "Values.total > 0" });
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, show);
        var button = (Button)harness.Host.Current!.FindByName("checkoutButton")!;
        Assert.False(button.IsEnabled);

        Assert.Equal(ActionOutcome.Handled, await harness.Host.InvokeActionAsync("local.inc", "qty1"));

        Assert.Equal(10m, harness.Host.CurrentViewModel!.Values["total"]);
        Assert.True(button.IsEnabled);
        Assert.DoesNotContain(harness.Http.Sent, m => m is ClientEvent);
    }

    [Fact]
    public async Task Rules_are_ignored_on_static_screens()
    {
        await using var harness = new HostHarness();
        var show = Show("cart", 1, mode: RenderMode.Static, values: new() { ["a"] = 1 });
        show.Rules.Add(new ScreenRule { Kind = RuleKind.Calc, Target = "b", Expression = "Values.a + 1" });
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, show);

        Assert.False(harness.Host.CurrentViewModel!.Values.ContainsKey("b"));
    }

    [Fact]
    public async Task Registered_controls_are_announced_in_hello()
    {
        await using var harness = new HostHarness(controls: [ControlRegistration.Create<XamlRCard>("card")]);
        Assert.Equal(["card"], harness.Host.CreateHello().SupportedControls);
    }

    internal static ShowScreen Show(string id, long rev, string body = CounterXaml, RenderMode mode = RenderMode.InteractiveClient, Dictionary<string, object?>? values = null) => new()
    {
        ScreenId = id,
        Rev = rev,
        RenderMode = mode,
        Xaml = Xaml.Screen(body),
        Values = values is null ? new Dictionary<string, JsonElement>() : Protocol.Serialization.JsonValues.FromDictionary(values),
    };

    private static UpdateValues Update(string id, long rev, string key, object value) => new()
    {
        ScreenId = id,
        Rev = rev,
        Values = Protocol.Serialization.JsonValues.FromDictionary([new KeyValuePair<string, object?>(key, value)]),
    };

    private static async Task<List<ServerMessage>> DrainAsync(FakeTransport transport)
    {
        var result = new List<ServerMessage>();
        while (transport.Incoming.TryRead(out var json))
        {
            result.AddRange(Protocol.Serialization.ProtocolSerializer.DeserializeBatch(json));
        }

        await Task.CompletedTask;
        return result;
    }
}
