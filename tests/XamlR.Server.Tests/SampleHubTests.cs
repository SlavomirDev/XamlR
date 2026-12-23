using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR.Client;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Server.Tests;

/// <summary>InteractiveServer integration tests with a real SignalR client over the in-memory server.</summary>
public sealed class SampleHubTests(SampleAppFactory factory) : IClassFixture<SampleAppFactory>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Hello_screen_resume_event_and_timer_push_work_end_to_end()
    {
        var (hub, pushed) = await ConnectAsync();
        await using var lifetime = hub;

        var ack = (await hub.InvokeAsync("Hello", TnClient.DefaultHello(RenderMode.InteractiveServer))).OfType<HelloAck>().Single();
        using var http = factory.CreateTnClient();
        http.SessionId = ack.SessionId;

        // ShowScreen arrives over HTTP, then the client binds the hub with Resume.
        var show = Assert.IsType<ShowScreen>(Assert.Single(await http.ScreenAsync("clock")));
        Assert.Equal(RenderMode.InteractiveServer, show.RenderMode);

        var resumed = await hub.InvokeAsync("Resume", new Resume { SessionId = ack.SessionId, LastRev = show.Rev, ScreenId = "clock" });
        var resumeAck = Assert.IsType<ResumeAck>(resumed[0]);
        Assert.True(resumeAck.Resumed);
        var reshow = Assert.IsType<ShowScreen>(resumed[1]);
        Assert.True(reshow.Rev > show.Rev);

        var inc = await hub.InvokeAsync("Event", Event(ack.SessionId, "clock.inc", reshow.Rev));
        Assert.Equal(1m, TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(inc)).Values, "count"));

        var tick = await TestValues.WaitForAsync(() => pushed.OfType<UpdateValues>().FirstOrDefault(u => u.Values.ContainsKey("now")), Wait);
        Assert.Equal("clock", tick.ScreenId);
        Assert.Matches("^\\d{2}:\\d{2}:\\d{2}$", (string)TestValues.Get(tick.Values, "now")!);
        Assert.True(tick.Rev > reshow.Rev);
    }

    [Fact]
    public async Task Server_state_survives_disconnect_and_Resume_restores_the_screen()
    {
        var (hub, _) = await ConnectAsync();
        var ack = (await hub.InvokeAsync("Hello", TnClient.DefaultHello(RenderMode.InteractiveServer))).OfType<HelloAck>().Single();
        using var http = factory.CreateTnClient();
        http.SessionId = ack.SessionId;
        var show = Assert.IsType<ShowScreen>(Assert.Single(await http.ScreenAsync("clock")));
        var rev = Assert.IsType<ShowScreen>((await hub.InvokeAsync("Resume", new Resume { SessionId = ack.SessionId, LastRev = show.Rev, ScreenId = "clock" }))[1]).Rev;
        await hub.InvokeAsync("Event", Event(ack.SessionId, "clock.inc", rev));
        await hub.InvokeAsync("Event", Event(ack.SessionId, "clock.inc", rev));

        // Network drop: the connection goes away, the session and the session-lifetime screen stay.
        await hub.StopAsync();
        await hub.DisposeAsync();

        var (again, pushed) = await ConnectAsync();
        await using var lifetime = again;
        var resumed = await again.InvokeAsync("Resume", new Resume { SessionId = ack.SessionId, LastRev = rev, ScreenId = "clock" });
        Assert.True(Assert.IsType<ResumeAck>(resumed[0]).Resumed);
        var restored = Assert.IsType<ShowScreen>(resumed[1]);
        Assert.Equal("clock", restored.ScreenId);
        Assert.Equal(2m, TestValues.Get(restored.Values, "count"));

        // Pushes reach the new connection.
        await TestValues.WaitForAsync(() => pushed.OfType<UpdateValues>().FirstOrDefault(u => u.Rev > restored.Rev), Wait);

        var inc = await again.InvokeAsync("Event", Event(ack.SessionId, "clock.inc", restored.Rev));
        Assert.Equal(3m, TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(inc)).Values, "count"));
    }

    [Fact]
    public async Task Resume_of_an_unknown_session_asks_for_a_new_hello()
    {
        var (hub, _) = await ConnectAsync();
        await using var lifetime = hub;
        var resumed = await hub.InvokeAsync("Resume", new Resume { SessionId = "unknown", LastRev = 3 });
        Assert.False(Assert.IsType<ResumeAck>(Assert.Single(resumed)).Resumed);
    }

    [Fact]
    public async Task Hub_events_are_idempotent_by_EventId()
    {
        var (hub, _) = await ConnectAsync();
        await using var lifetime = hub;
        var ack = (await hub.InvokeAsync("Hello", TnClient.DefaultHello(RenderMode.InteractiveServer))).OfType<HelloAck>().Single();
        using var http = factory.CreateTnClient();
        http.SessionId = ack.SessionId;
        var show = Assert.IsType<ShowScreen>(Assert.Single(await http.ScreenAsync("clock")));

        var e = Event(ack.SessionId, "clock.inc", show.Rev);
        var first = Assert.IsType<UpdateValues>(Assert.Single(await hub.InvokeAsync("Event", e)));
        var second = Assert.IsType<UpdateValues>(Assert.Single(await hub.InvokeAsync("Event", e)));
        Assert.Equal(first.Rev, second.Rev);
        Assert.Equal(1m, TestValues.Get(second.Values, "count"));

        var third = Assert.IsType<UpdateValues>(Assert.Single(await hub.InvokeAsync("Event", Event(ack.SessionId, "clock.inc", show.Rev))));
        Assert.Equal(2m, TestValues.Get(third.Values, "count"));
    }

    [Fact]
    public async Task Clock_falls_back_to_Static_when_the_client_has_no_InteractiveServer()
    {
        using var http = factory.CreateTnClient();
        await http.HelloAsync();
        var show = Assert.IsType<ShowScreen>(Assert.Single(await http.ScreenAsync("clock")));
        Assert.Equal(RenderMode.Static, show.RenderMode);
        Assert.Equal("Static", TestValues.Get(show.Values, "mode"));
    }

    [Fact]
    public async Task Pushes_stop_when_the_screen_is_no_longer_current()
    {
        var (hub, pushed) = await ConnectAsync();
        await using var lifetime = hub;
        var ack = (await hub.InvokeAsync("Hello", TnClient.DefaultHello(RenderMode.InteractiveServer))).OfType<HelloAck>().Single();
        using var http = factory.CreateTnClient();
        http.SessionId = ack.SessionId;
        await http.ScreenAsync("clock");
        await TestValues.WaitForAsync(() => pushed.OfType<UpdateValues>().FirstOrDefault(), Wait);

        await http.ScreenAsync("login");
        await Task.Delay(1200);
        var count = pushed.Count;
        await Task.Delay(1500);
        Assert.Equal(count, pushed.Count);
    }

    [Fact]
    public async Task Garbage_payloads_are_answered_with_bad_request()
    {
        var (hub, _) = await ConnectAsync();
        await using var lifetime = hub;
        var json = await hub.InvokeAsync<string>("Event", "{\"t\":\"nope\"}");
        var error = Assert.IsType<ErrorMessage>(Assert.Single(ProtocolSerializer.DeserializeBatch(json)));
        Assert.Equal(ErrorCodes.BadRequest, error.Code);
    }

    private static ClientEvent Event(string sessionId, string action, long rev) => new()
    {
        SessionId = sessionId,
        ScreenId = "clock",
        Rev = rev,
        Action = action,
        EventId = Guid.NewGuid().ToString("N"),
    };

    private async Task<(HubConnection Hub, ConcurrentQueue<ServerMessage> Pushed)> ConnectAsync()
    {
        var hub = factory.CreateHub();
        var pushed = new ConcurrentQueue<ServerMessage>();
        hub.On<string>(XamlRConstants.HubMethods.Receive, json =>
        {
            foreach (var message in ProtocolSerializer.DeserializeBatch(json))
            {
                pushed.Enqueue(message);
            }
        });
        await hub.StartAsync();
        return (hub, pushed);
    }
}
