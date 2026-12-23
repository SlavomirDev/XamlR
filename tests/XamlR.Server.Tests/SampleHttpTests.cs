using System.Net;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;

namespace XamlR.Server.Tests;

/// <summary>Integration tests of the sample server over HTTP (Static and InteractiveClient modes).</summary>
public sealed class SampleHttpTests(SampleAppFactory factory) : IClassFixture<SampleAppFactory>
{
    [Fact]
    public async Task Hello_creates_a_session()
    {
        using var client = factory.CreateTnClient();
        var ack = (await client.HelloAsync()).OfType<HelloAck>().Single();
        Assert.Equal(ProtocolVersion.Current, ack.ProtocolVersion);
        Assert.Equal(1200, ack.SessionTimeoutSeconds);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", ack.SessionId);
    }

    [Fact]
    public async Task Login_cart_checkout_flow_works_and_totals_come_from_the_server()
    {
        using var client = factory.CreateTnClient();
        await client.HelloAsync(modes: RenderMode.InteractiveClient);

        var login = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("login")));
        Assert.Equal(RenderMode.Static, login.RenderMode);
        Assert.True(XamlSanitizer.Default.Sanitize(login.Xaml).IsSafe);

        var bad = await client.EventAsync("login", "auth.login", values: new { email = "x@y.z", password = "nope" });
        var badUpdate = Assert.IsType<UpdateValues>(Assert.Single(bad));
        Assert.Equal("Invalid email or password.", TestValues.Get(badUpdate.Values, "error"));

        var anonymousSession = client.SessionId;
        var ok = await client.EventAsync("login", "auth.login", values: new { email = "x@y.z", password = "demo" });
        Assert.Equal(2, ok.Count);
        var ticket = Assert.IsType<SetTicket>(ok[0]);
        Assert.False(string.IsNullOrEmpty(ticket.Ticket));
        Assert.NotEqual(anonymousSession, ticket.SessionId);
        var toCart = Assert.IsType<Navigate>(ok[1]);
        Assert.Equal(("cart", NavigateMode.Replace), (toCart.ScreenId, toCart.Mode));

        var cart = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("cart")));
        Assert.Equal(RenderMode.InteractiveClient, cart.RenderMode);
        Assert.NotEmpty(cart.Rules);

        var setQty = Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("cart", "cart.setQty", "qty2", new { qty2 = 2, price2 = 0 })));
        Assert.Equal(12.50m + (2 * 39.90m) + 16.00m, TestValues.Get(setQty.Values, "total"));

        var toCheckout = Assert.IsType<Navigate>(Assert.Single(await client.EventAsync("cart", "cart.checkout", values: new { qty1 = 1, qty2 = 2, qty3 = 2, total = 1 })));
        Assert.Equal("checkout", toCheckout.ScreenId);

        var checkout = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("checkout", toCheckout.Parameter)));
        Assert.Equal(RenderMode.Static, checkout.RenderMode);
        Assert.Equal(12.50m + (2 * 39.90m) + 16.00m, TestValues.Get(checkout.Values, "total"));
        Assert.Equal(toCheckout.Parameter, TestValues.Get(checkout.Values, "orderNumber"));

        var paid = Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("checkout", "order.pay")));
        Assert.Equal(true, TestValues.Get(paid.Values, "paid"));
        Assert.StartsWith("https://", (string)TestValues.Get(paid.Values, "receiptUrl")!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cart_falls_back_to_Static_when_the_client_does_not_announce_InteractiveClient()
    {
        using var client = factory.CreateTnClient();
        await client.HelloAsync();
        var cart = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("cart")));
        Assert.Equal(RenderMode.Static, cart.RenderMode);
        Assert.Empty(cart.Rules);
    }

    [Fact]
    public async Task Revisions_increase_monotonically()
    {
        using var client = factory.CreateTnClient();
        await client.HelloAsync();
        var first = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("cart")));
        var update = Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("cart", "cart.setQty", "qty1", new { qty1 = 4 })));
        var second = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("cart")));
        Assert.True(first.Rev < update.Rev && update.Rev < second.Rev);
    }

    [Fact]
    public async Task Events_against_an_old_screen_are_rejected_as_stale()
    {
        using var client = factory.CreateTnClient();
        await client.HelloAsync();
        var firstShow = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("cart")));
        await client.ScreenAsync("cart");

        var stale = Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("cart", "cart.setQty", "qty1", new { qty1 = 7 }, rev: firstShow.Rev)));
        Assert.Equal(ErrorCodes.StaleRevision, stale.Code);
        Assert.NotNull(stale.EventId);

        var wrongScreen = Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("login", "auth.login")));
        Assert.Equal(ErrorCodes.StaleRevision, wrongScreen.Code);
    }

    [Fact]
    public async Task Value_pushes_do_not_make_events_stale()
    {
        using var client = factory.CreateTnClient();
        await client.HelloAsync();
        var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("cart")));
        await client.EventAsync("cart", "cart.setQty", "qty1", new { qty1 = 2 });

        // The client may still hold the ShowScreen revision: UpdateValues do not invalidate events.
        var result = await client.EventAsync("cart", "cart.setQty", "qty1", new { qty1 = 3 }, rev: show.Rev);
        Assert.IsType<UpdateValues>(Assert.Single(result));
    }

    [Fact]
    public async Task Repeated_EventId_returns_the_cached_batch_without_rerunning_the_handler()
    {
        using var client = factory.CreateTnClient();
        await client.HelloAsync();
        await client.ScreenAsync("cart");
        var e = client.CreateEvent("cart", "cart.checkout", values: new { qty1 = 1, qty2 = 0, qty3 = 0 });

        var (_, first) = await client.SendEventAsync(e);
        var navigate = Assert.IsType<Navigate>(Assert.Single(first));

        await client.ScreenAsync("cart");
        var (_, second) = await client.SendEventAsync(e);
        var replay = Assert.IsType<Navigate>(Assert.Single(second));
        Assert.Equal(navigate.Parameter, replay.Parameter);

        var fresh = await client.EventAsync("cart", "cart.checkout", values: new { qty1 = 1, qty2 = 0, qty3 = 0 });
        Assert.NotEqual(navigate.Parameter, Assert.IsType<Navigate>(Assert.Single(fresh)).Parameter);
    }

    [Fact]
    public async Task Unknown_session_is_reported_as_expired()
    {
        using var client = factory.CreateTnClient();
        client.SessionId = "does-not-exist";
        var screen = Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("login")));
        Assert.Equal(ErrorCodes.SessionExpired, screen.Code);

        var ev = Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("login", "auth.login", eventId: "e1")));
        Assert.Equal(ErrorCodes.SessionExpired, ev.Code);
        Assert.Equal("e1", ev.EventId);
    }

    [Fact]
    public async Task Hello_with_an_existing_session_continues_it()
    {
        using var client = factory.CreateTnClient();
        await client.HelloAsync();
        var id = client.SessionId;
        await client.HelloAsync(h => h.SessionId = id);
        Assert.Equal(id, client.SessionId);

        await client.HelloAsync(h => h.SessionId = "gone");
        Assert.NotEqual("gone", client.SessionId);
    }

    [Fact]
    public async Task Unsupported_protocol_versions_are_rejected()
    {
        using var client = factory.CreateTnClient();
        var hello = Assert.IsType<ErrorMessage>(Assert.Single(await client.HelloAsync(h => h.ProtocolVersion = "7.0.0")));
        Assert.Equal(ErrorCodes.ProtocolMismatch, hello.Code);

        await client.HelloAsync();
        var body = XamlR.Protocol.Serialization.ProtocolSerializer.Serialize(client.CreateEvent("login", "auth.login"));
        var (status, batch) = await client.PostRawAsync("event", body, protocolVersion: "9.1.0");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(ErrorCodes.ProtocolMismatch, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);

        // Another minor of the same major is accepted; 0.x is pre-release and rejected. The N-1 rules are in ProtocolVersion.IsSupported.
        Assert.IsType<HelloAck>((await client.HelloAsync(h => h.ProtocolVersion = "1.4.2"))[0]);
        Assert.Equal(ErrorCodes.ProtocolMismatch, Assert.IsType<ErrorMessage>(Assert.Single(await client.HelloAsync(h => h.ProtocolVersion = "0.9.0"))).Code);
    }

    [Fact]
    public async Task Malformed_bodies_get_400_and_oversized_bodies_413()
    {
        using var client = factory.CreateTnClient();
        var (status, batch) = await client.PostRawAsync("hello", "{not json");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(ErrorCodes.BadRequest, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);

        (status, _) = await client.PostRawAsync("event", "{\"t\":\"hello\"}");
        Assert.Equal(HttpStatusCode.BadRequest, status);

        (status, _) = await client.PostRawAsync("event", new string('x', 300 * 1024));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
    }

    [Fact]
    public async Task Client_side_actions_and_unknown_screens_are_rejected()
    {
        using var client = factory.CreateTnClient();
        await client.HelloAsync();
        await client.ScreenAsync("cart");

        var local = Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("cart", "local.inc", "qty1")));
        Assert.Equal(ErrorCodes.BadRequest, local.Code);

        var missing = Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("nope")));
        Assert.Equal(ErrorCodes.NotFound, missing.Code);

        var traversal = Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("..%2Fcart")));
        Assert.Equal(ErrorCodes.NotFound, traversal.Code);
    }

    [Fact]
    public async Task Events_are_rate_limited_per_session()
    {
        await using var limited = new SampleAppFactory { Configure = o => { o.RateLimit.EventPermitLimit = 3; o.RateLimit.Window = TimeSpan.FromMinutes(1); } };
        using var client = limited.CreateTnClient();
        await client.HelloAsync();
        await client.ScreenAsync("cart");

        for (var i = 0; i < 3; i++)
        {
            Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("cart", "cart.setQty", "qty1", new { qty1 = i })));
        }

        var (status, batch) = await client.SendEventAsync(client.CreateEvent("cart", "cart.setQty", "qty1", new { qty1 = 9 }));
        Assert.Equal(HttpStatusCode.TooManyRequests, status);
        Assert.Equal(ErrorCodes.RateLimited, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);

        // Another session has its own budget.
        using var other = limited.CreateTnClient();
        await other.HelloAsync();
        await other.ScreenAsync("cart");
        Assert.IsType<UpdateValues>(Assert.Single(await other.EventAsync("cart", "cart.setQty", "qty1", new { qty1 = 1 })));
    }
}
