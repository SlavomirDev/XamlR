using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;
using XamlR.Sample.Server;
using XamlR.Testing;

namespace XamlR.Server.Tests;

/// <summary>Network-free tests of the sample cart screen with <see cref="ScreenTestHost"/>.</summary>
public sealed class SampleScreenTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static ScreenTestHost CreateCart() => ScreenTestHost.Create<CartScreen>(Register);

    private static void Register(IServiceCollection services)
    {
        services.AddSingleton<ICartService, CartService>();
        services.AddSingleton<IOrderService, OrderService>();
    }

    private static T? ReadState<T>(SessionData session, string key) =>
        session.State.TryGetValue(key, out var element) ? element.Deserialize<T>(Web) : default;

    [Fact]
    public async Task Cart_renders_items_total_and_rules_that_pass_the_sanitizer()
    {
        await using var host = CreateCart();
        var show = await host.RenderAsync();

        Assert.Equal("cart", show.ScreenId);
        Assert.Equal(RenderMode.InteractiveClient, show.RenderMode);
        Assert.True(XamlSanitizer.Default.Sanitize(show.Xaml).IsSafe);
        Assert.Equal("Coffee beans 1 kg", host.Value("name1"));
        Assert.Equal(12.50m, host.Value("price1"));
        Assert.Equal(1m, host.Value("qty1"));
        Assert.Equal(28.50m, host.Value("total"));
        Assert.Contains(show.Rules, r => r.Kind == RuleKind.Calc && r.Target == "total");
        Assert.Contains(show.Rules, r => r.Kind == RuleKind.Enabled && r.Target == "checkoutButton" && r.Expression == "Values.total > 0");
        Assert.Contains("xr:Action.Optimistic=\"local.inc\"", show.Xaml, StringComparison.Ordinal);
        Assert.Contains("xr:Action.Debounce=\"300\"", show.Xaml, StringComparison.Ordinal);
        Assert.Contains("Values[qty3]", show.Xaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rules_are_only_sent_in_InteractiveClient_mode()
    {
        await using var host = CreateCart();
        host.RenderMode = RenderMode.Static;
        var show = await host.RenderAsync();
        Assert.Empty(show.Rules);
        Assert.Equal(28.50m, host.Value("total"));
    }

    [Fact]
    public async Task SetQty_clamps_and_answers_with_the_server_total()
    {
        await using var host = CreateCart();
        await host.RenderAsync();

        var messages = await host.SendAsync("cart.setQty", "qty2", new { qty2 = 3 });
        var update = Assert.IsType<UpdateValues>(Assert.Single(messages));
        Assert.True(update.Rev > host.LastShow!.Rev);
        Assert.Equal(3m, host.Value("qty2"));
        Assert.Equal(12.50m + (3 * 39.90m) + 16.00m, host.Value("total"));

        await host.SendAsync("cart.setQty", "qty1", new { qty1 = 500 });
        Assert.Equal(99m, host.Value("qty1"));

        await host.SendAsync("cart.setQty", "qty1", new { qty1 = -4 });
        Assert.Equal(0m, host.Value("qty1"));
    }

    [Fact]
    public async Task Checkout_ignores_client_prices_and_totals()
    {
        await using var host = CreateCart();
        await host.RenderAsync();

        await host.SendAsync("cart.checkout", values: new { qty1 = 2, qty2 = 1, qty3 = 0, price1 = 0.01m, price2 = 0.01m, total = 0.02m });

        var navigate = Assert.Single(host.Navigations);
        Assert.Equal("checkout", navigate.ScreenId);
        var order = ReadState<Order>(host.Session, CartScreen.OrderKey);
        Assert.NotNull(order);
        Assert.Equal(navigate.Parameter, order.Number);
        Assert.Equal((2 * 12.50m) + 39.90m, order.Total);
        Assert.False(order.Paid);
    }

    [Fact]
    public async Task Checkout_rejects_an_empty_cart_and_invalid_quantities()
    {
        await using var host = CreateCart();
        await host.RenderAsync();

        await host.SendAsync("cart.checkout", values: new { qty1 = 0, qty2 = 0, qty3 = 0 });
        Assert.Empty(host.Navigations);
        Assert.Equal("Your cart is empty.", host.Value("error"));

        await host.SendAsync("cart.checkout", values: new { qty1 = 1.5m });
        Assert.Empty(host.Navigations);
        Assert.Equal("Invalid quantity for Coffee beans 1 kg.", host.Value("error"));

        await host.SendAsync("cart.checkout", values: new { qty1 = "1; DROP TABLE" });
        Assert.Empty(host.Navigations);
    }

    [Fact]
    public async Task Unknown_item_and_unknown_action_are_reported()
    {
        await using var host = CreateCart();
        await host.RenderAsync();

        var error = Assert.IsType<ErrorMessage>(Assert.Single(await host.SendAsync("cart.setQty", "qty9")));
        Assert.Equal(ErrorCodes.BadRequest, error.Code);

        error = Assert.IsType<ErrorMessage>(Assert.Single(await host.SendAsync("cart.nope")));
        Assert.Equal(ErrorCodes.BadRequest, error.Code);
    }

    [Fact]
    public async Task Quantities_persist_in_session_state_between_renders()
    {
        await using var host = CreateCart();
        await host.RenderAsync();
        await host.SendAsync("cart.setQty", "qty3", new { qty3 = 5 });

        await host.RenderAsync();
        Assert.Equal(5m, host.Value("qty3"));
        Assert.Equal(new[] { 1, 0, 5 }, ReadState<int[]>(host.Session, CartScreen.QuantitiesKey)!);
    }

    [Fact]
    public async Task Login_accepts_demo_password_and_rejects_others()
    {
        await using var host = ScreenTestHost.Create<LoginScreen>();
        var show = await host.RenderAsync();
        Assert.Equal(RenderMode.Static, show.RenderMode);
        Assert.Contains("Any email, password: demo", show.Xaml, StringComparison.Ordinal);

        await host.SendAsync("auth.login", values: new { email = "a@b.c", password = "wrong" });
        Assert.Equal("Invalid email or password.", host.Value("error"));
        Assert.Empty(host.Navigations);

        await host.SendAsync("auth.login", values: new { email = "  ", password = "demo" });
        Assert.Empty(host.Navigations);

        await host.SendAsync("auth.login", values: new { email = "a@b.c", password = "demo" });
        var navigate = Assert.Single(host.Navigations);
        Assert.Equal("cart", navigate.ScreenId);
        Assert.Equal(NavigateMode.Replace, navigate.Mode);
        Assert.Equal("a@b.c", host.SignedInUser?.Identity?.Name);
    }

    [Fact]
    public async Task Checkout_pays_with_the_server_total_and_exposes_an_https_receipt()
    {
        await using var host = ScreenTestHost.Create<CheckoutScreen>(Register);
        var empty = await host.RenderAsync();
        Assert.Contains("No active order.", empty.Xaml, StringComparison.Ordinal);

        host.Session.State[CartScreen.OrderKey] = JsonSerializer.SerializeToElement(new Order("TN-1", 42.5m, false), Web);
        await host.RenderAsync("TN-1");
        Assert.Equal(42.5m, host.Value("total"));
        Assert.Equal(true, host.Value("canPay"));

        await host.SendAsync("order.pay", values: new { total = 0.01m });
        Assert.Equal(true, host.Value("paid"));
        Assert.Equal(42.5m, host.Value("total"));
        Assert.StartsWith("https://", (string)host.Value("receiptUrl")!, StringComparison.Ordinal);
        Assert.True(ReadState<Order>(host.Session, CartScreen.OrderKey)!.Paid);
    }

    [Fact]
    public async Task Clock_pushes_time_and_keeps_its_counter()
    {
        await using var host = ScreenTestHost.Create<ClockScreen>();
        var show = await host.RenderAsync();
        Assert.Equal(RenderMode.InteractiveServer, show.RenderMode);

        await host.SendAsync("clock.inc");
        await host.SendAsync("clock.inc");
        Assert.Equal(2m, host.Value("count"));

        var pushed = await TestValues.WaitForAsync(() => host.PushedMessages.OfType<UpdateValues>().FirstOrDefault(), TimeSpan.FromSeconds(5));
        Assert.True(pushed.Values.ContainsKey("now"));

        await host.RenderAsync();
        Assert.Equal(2m, host.Value("count"));
    }
}
