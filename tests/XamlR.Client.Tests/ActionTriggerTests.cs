using XamlR.Protocol;
using XamlR.Protocol.Messages;

namespace XamlR.Client.Tests;

public class ActionTriggerTests
{
    [Fact]
    public async Task Optimistic_action_runs_on_every_click_and_the_debounced_action_is_sent_once()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(
            new HelloAck { SessionId = "s1" },
            UiHostTests.Show("cart", 1,
                "<Button x:Name=\"plus\" Text=\"+\" xr:Action.Name=\"cart.setQty\" xr:Action.Parameter=\"qty1\" xr:Action.Debounce=\"150\" " +
                "xr:Action.Optimistic=\"local.inc\" xr:Action.OptimisticParameter=\"qty1,1\" />",
                RenderMode.InteractiveClient,
                new() { ["qty1"] = 1 }));
        var plus = (Button)harness.Host.Current!.FindByName("plus")!;

        plus.SendClicked();
        plus.SendClicked();
        plus.SendClicked();

        Assert.Equal(4m, harness.Host.CurrentViewModel!.Values["qty1"]);
        Assert.Empty(harness.Http.Sent.OfType<ClientEvent>());

        await Wait.UntilAsync(() => harness.Http.Sent.OfType<ClientEvent>().Any());
        await Task.Delay(400);
        var sent = Assert.Single(harness.Http.Sent.OfType<ClientEvent>());
        Assert.Equal("cart.setQty", sent.Action);
        Assert.Equal("qty1", sent.Parameter);
        Assert.Equal(4, sent.Values["qty1"].GetInt32());
    }

    [Fact]
    public async Task Without_debounce_every_trigger_is_sent()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(
            new HelloAck { SessionId = "s1" },
            UiHostTests.Show("login", 1, "<Button x:Name=\"go\" Text=\"Login\" xr:Action.Name=\"auth.login\" />", RenderMode.Static));
        var go = (Button)harness.Host.Current!.FindByName("go")!;

        go.SendClicked();
        go.SendClicked();

        await Wait.UntilAsync(() => harness.Http.Sent.OfType<ClientEvent>().Count() == 2);
    }

    [Fact]
    public async Task Bound_parameter_is_read_when_the_action_runs()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(
            new HelloAck { SessionId = "s1" },
            UiHostTests.Show("list", 1, "<Button x:Name=\"open\" Text=\"Open\" xr:Action.Name=\"nav.push\" xr:Action.Parameter=\"{Binding Values[target]}\" />",
                RenderMode.Static, new() { ["target"] = "orders" }));
        var open = (Button)harness.Host.Current!.FindByName("open")!;

        harness.Host.CurrentViewModel!.Values["target"] = "checkout";
        open.SendClicked();

        await Wait.UntilAsync(() => harness.Navigator.Calls.Count == 1);
        Assert.Equal("push:checkout:", harness.Navigator.Calls[0]);
    }

    [Fact]
    public async Task Value_change_triggers_fire_for_user_changes_but_not_for_server_or_local_updates()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(
            new HelloAck { SessionId = "s1" },
            UiHostTests.Show("settings", 1,
                "<Switch x:Name=\"push\" IsToggled=\"{Binding Values[push], Mode=TwoWay}\" xr:Action.Name=\"settings.push\" />",
                RenderMode.InteractiveClient, new() { ["push"] = false }));
        var toggle = (Switch)harness.Host.Current!.FindByName("push")!;

        // A server update and a local action raise no event.
        await harness.ApplyAsync(new UpdateValues { ScreenId = "settings", Rev = 2, Values = Protocol.Serialization.JsonValues.FromDictionary([new("push", true)]) });
        Assert.True(toggle.IsToggled);
        await harness.Host.InvokeActionAsync("local.toggle", "push");
        Assert.False(toggle.IsToggled);
        Assert.Empty(harness.Http.Sent.OfType<ClientEvent>());

        // A user toggle raises one event.
        toggle.IsToggled = true;
        await Wait.UntilAsync(() => harness.Http.Sent.OfType<ClientEvent>().Count() == 1);
        Assert.Equal(true, harness.Host.CurrentViewModel!.Values["push"]);
    }

    [Fact]
    public async Task Tap_gesture_and_radio_triggers()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(
            new HelloAck { SessionId = "s1" },
            UiHostTests.Show("pick", 1,
                "<VerticalStackLayout><Label x:Name=\"lbl\" Text=\"tap\"><Label.GestureRecognizers><TapGestureRecognizer x:Name=\"tap\" xr:Action.Name=\"pick.tap\" /></Label.GestureRecognizers></Label>" +
                "<RadioButton x:Name=\"r\" Content=\"A\" xr:Action.Name=\"pick.radio\" xr:Action.Parameter=\"a\" /></VerticalStackLayout>",
                RenderMode.Static));
        var state = harness.Host.Current!;
        var tap = (TapGestureRecognizer)state.FindByName("tap")!;
        var radio = (RadioButton)state.FindByName("r")!;

        await Client.Xaml.Action.FireAsync(tap);
        radio.IsChecked = true;
        radio.IsChecked = false;

        await Wait.UntilAsync(() => harness.Http.Sent.OfType<ClientEvent>().Count() == 2);
        Assert.Equal(["pick.tap", "pick.radio"], harness.Http.Sent.OfType<ClientEvent>().Select(e => e.Action));
    }

    [Fact]
    public async Task A_held_element_runs_its_hold_action_once_and_that_touch_is_not_a_tap()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(
            new HelloAck { SessionId = "s1" },
            UiHostTests.Show("tiles", 1,
                "<Button x:Name=\"tile\" Text=\"lamp\" xr:Action.Name=\"local.inc\" xr:Action.Parameter=\"taps,1\" xr:Hold.Name=\"local.inc\" xr:Hold.Parameter=\"holds,1\" />",
                RenderMode.InteractiveClient,
                new() { ["taps"] = 0, ["holds"] = 0 }));
        var tile = (Button)harness.Host.Current!.FindByName("tile")!;
        (decimal Taps, decimal Holds) Count() => (
            Convert.ToDecimal(harness.Host.CurrentViewModel!.Values["taps"], System.Globalization.CultureInfo.InvariantCulture),
            Convert.ToDecimal(harness.Host.CurrentViewModel!.Values["holds"], System.Globalization.CultureInfo.InvariantCulture));

        // The finger stays (a tremble is not a move): the hold runs once, and neither the lift nor the time it stays on is a tap.
        Client.Xaml.Hold.Down(tile, 100, 100);
        Client.Xaml.Hold.Move(tile, 104, 97);
        Client.Xaml.Hold.Elapsed(tile);
        Client.Xaml.Hold.Elapsed(tile);
        tile.SendClicked();
        Client.Xaml.Hold.Up(tile);
        tile.SendClicked();
        Assert.Equal((0, 1), Count());

        // The finger goes on (the page scrolls): no hold; a short touch after it is a tap as before.
        Client.Xaml.Hold.Down(tile, 100, 100);
        Client.Xaml.Hold.Move(tile, 100, 130);
        Client.Xaml.Hold.Elapsed(tile);
        Client.Xaml.Hold.Up(tile);
        Assert.Equal((0, 1), Count());
        Client.Xaml.Hold.Down(tile, 100, 100);
        Client.Xaml.Hold.Up(tile);
        tile.SendClicked();
        Assert.Equal((1, 1), Count());
    }
}
