using System.Globalization;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Server;

namespace XamlR.Sample.Server;

/// <summary>Login (Static). Any non-empty email with password <c>demo</c> signs in.</summary>
[Screen("login")]
[RenderMode(RenderMode.Static)]
public sealed class LoginScreen(IXamlTemplateEngine templates, ISessionState state) : Screen
{
    /// <summary>Session state key of the signed-in email.</summary>
    public const string UserKey = "user";

    /// <inheritdoc />
    public override Task<ScreenView> RenderAsync(ScreenContext ctx)
    {
        var xaml = templates.Render("login", new { Title = "XamlR demo", Hint = "Any email, password: demo" });
        var view = new ScreenView(xaml)
            .WithTitle("Sign in")
            .WithValue("email", state.Get<string>(UserKey) ?? string.Empty)
            .WithValue("password", string.Empty)
            .WithValue("error", string.Empty)
            .WithValue("attempt", state.Get<int>(AttemptKey));
        return Task.FromResult(view);
    }

    /// <summary>Session state key of the failed sign-in counter (the card shakes whenever <c>attempt</c> changes).</summary>
    public const string AttemptKey = "loginAttempt";

    /// <summary>Checks the credentials (client values are untrusted input).</summary>
    [OnAction("auth.login")]
    public async Task LoginAsync(UiEvent e, IUiResponder ui)
    {
        var email = e.GetString("email")?.Trim();
        var password = e.GetString("password");
        if (!string.IsNullOrEmpty(email) && email.Length <= 254 && password == "demo")
        {
            state.Remove(AttemptKey);
            await ui.SignIn(userId: email, name: email);

            // Return to the screen that required sign-in (e.g. checkout), otherwise to the cart.
            await ui.ReturnToRequested("cart");
            return;
        }

        var attempt = state.Get<int>(AttemptKey) + 1;
        state.Set(AttemptKey, attempt);
        await ui.Update(new Dictionary<string, object?> { ["error"] = "Invalid email or password.", ["password"] = string.Empty, ["attempt"] = attempt });
    }
}

/// <summary>
/// Cart (InteractiveClient). Values <c>name{i}</c>, <c>price{i}</c>, <c>qty{i}</c>; the client recomputes
/// <c>total</c> with a calc rule as a preview, the server recomputes it from its own prices on every event.
/// </summary>
[Screen("cart")]
[RenderMode(RenderMode.InteractiveClient)]
public sealed class CartScreen(ICartService cart, IOrderService orders, IXamlTemplateEngine templates, ISessionState state) : Screen
{
    /// <summary>Session state key of the quantities.</summary>
    public const string QuantitiesKey = "cart";

    /// <summary>Session state key of the current order.</summary>
    public const string OrderKey = "order";

    /// <inheritdoc />
    public override Task<ScreenView> RenderAsync(ScreenContext ctx)
    {
        var quantities = LoadQuantities();
        var xaml = templates.Render("cart", new { Title = "Cart", Indexes = cart.Items.Select(i => i.Index).ToArray() });
        var view = new ScreenView(xaml).WithTitle("Cart");
        var total = new List<string>();
        foreach (var item in cart.Items)
        {
            var i = item.Index.ToString(CultureInfo.InvariantCulture);
            view.WithValue("name" + i, item.Name)
                .WithValue("price" + i, item.Price)
                .WithValue("qty" + i, quantities[item.Index - 1])
                .Validate("qty" + i, $"Values.qty{i} >= 0 and Values.qty{i} <= {cart.MaxQuantity}", $"Quantity must be between 0 and {cart.MaxQuantity}.");
            total.Add($"Values.price{i} * Values.qty{i}");
        }

        view.WithValue("total", cart.Total(quantities))
            .WithValue("error", string.Empty)
            .Calc("total", string.Join(" + ", total))
            .Enabled("checkoutButton", "Values.total > 0");
        return Task.FromResult(view);
    }

    /// <summary>Quantity changed (debounced): clamps and stores it, then responds with the server total.</summary>
    [OnAction("cart.setQty")]
    public async Task SetQuantityAsync(UiEvent e, IUiResponder ui)
    {
        var index = ParseIndex(e.Parameter);
        if (index is null)
        {
            await ui.Error(ErrorCodes.BadRequest, "Unknown cart item.");
            return;
        }

        var quantities = LoadQuantities();
        var key = e.Parameter!;
        var requested = e.TryGetInt32(key, out var value) ? value : quantities[index.Value - 1];
        quantities[index.Value - 1] = Math.Clamp(requested, 0, cart.MaxQuantity);
        state.Set(QuantitiesKey, quantities);
        await ui.Update(new Dictionary<string, object?>
        {
            [key] = quantities[index.Value - 1],
            ["total"] = cart.Total(quantities),
            ["error"] = string.Empty,
        });
    }

    /// <summary>Checkout: validates every quantity, recomputes the total from server prices and creates the order.</summary>
    [OnAction("cart.checkout")]
    public async Task CheckoutAsync(UiEvent e, IUiResponder ui)
    {
        var quantities = LoadQuantities();
        foreach (var item in cart.Items)
        {
            var key = "qty" + item.Index.ToString(CultureInfo.InvariantCulture);
            if (!e.Values.ContainsKey(key))
            {
                continue;
            }

            if (!e.TryGetInt32(key, out var quantity) || quantity < 0 || quantity > cart.MaxQuantity)
            {
                await ui.Update("error", $"Invalid quantity for {item.Name}.");
                return;
            }

            quantities[item.Index - 1] = quantity;
        }

        state.Set(QuantitiesKey, quantities);
        var total = cart.Total(quantities);
        if (total <= 0)
        {
            await ui.Update(new Dictionary<string, object?> { ["total"] = total, ["error"] = "Your cart is empty." });
            return;
        }

        var order = orders.Create(total);
        state.Set(OrderKey, order);
        await ui.Navigate("checkout", order.Number);
    }

    private int[] LoadQuantities()
    {
        var stored = state.Get<int[]>(QuantitiesKey);
        return stored is { } q && q.Length == cart.Items.Count ? q : cart.DefaultQuantities.ToArray();
    }

    private int? ParseIndex(string? parameter)
    {
        if (parameter is null || !parameter.StartsWith("qty", StringComparison.Ordinal)
            || !int.TryParse(parameter.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || index < 1 || index > cart.Items.Count)
        {
            return null;
        }

        return index;
    }
}

/// <summary>Checkout (Static): shows the server-computed total and the order number, pays the order and opens the receipt.</summary>
[Screen("checkout")]
[RenderMode(RenderMode.Static)]
[Microsoft.AspNetCore.Authorization.Authorize]
public sealed class CheckoutScreen(IOrderService orders, ISessionState state) : Screen
{
    /// <inheritdoc />
    public override Task<ScreenView> RenderAsync(ScreenContext ctx)
    {
        var order = state.Get<Order>(CartScreen.OrderKey);
        if (order is null || (ctx.Parameter is not null && ctx.Parameter != order.Number))
        {
            var empty = Xaml.ContentView(
                Xaml.VerticalStackLayout(
                    Xaml.Label("No active order.").FontSize(20).AutomationId("noOrder"),
                    Xaml.Button("Back").Action(XamlRConstants.Actions.NavBack))
                .Padding("24").Spacing(16));
            return Task.FromResult(new ScreenView(empty.ToXaml()).WithTitle("Checkout"));
        }

        var xaml = Xaml.ContentView(
            Xaml.ScrollView(
                Xaml.VerticalStackLayout(
                    Xaml.Label("Checkout").FontSize(28).FontAttributes("Bold"),
                    Xaml.HorizontalStackLayout(Xaml.Label("Order"), Xaml.Label().Bind("Text", "orderNumber").AutomationId("orderNumber")).Spacing(8),
                    Xaml.HorizontalStackLayout(
                        Xaml.Label("Total").FontSize(20),
                        Xaml.Label().SetMarkup("Text", "{Binding Values[total], StringFormat='{0:0.00}'}").FontSize(20).FontAttributes("Bold").AutomationId("total"))
                        .Spacing(8),
                    Xaml.Label().Bind("Text", "status").AutomationId("status"),
                    Xaml.Button("Pay").Action("order.pay").Bind("IsVisible", "canPay").AutomationId("pay"),
                    Xaml.Button("Open receipt").Action(XamlRConstants.Actions.DeviceOpenUrl).ActionParameterBinding("receiptUrl")
                        .Bind("IsVisible", "paid").AutomationId("receipt"),
                    Xaml.Button("Back to cart").Action(XamlRConstants.Actions.NavBack))
                .Padding("24").Spacing(16)));
        var view = new ScreenView(xaml.ToXaml()).WithTitle("Checkout");
        Apply(view.Values, order);
        return Task.FromResult(view);
    }

    /// <summary>Pays the order (the amount is the server's, never the client's).</summary>
    [OnAction("order.pay")]
    public async Task PayAsync(UiEvent e, IUiResponder ui)
    {
        var order = state.Get<Order>(CartScreen.OrderKey);
        if (order is null)
        {
            await ui.Error(ErrorCodes.NotFound, "No active order.");
            return;
        }

        if (!order.Paid)
        {
            order = order with { Paid = true };
            state.Set(CartScreen.OrderKey, order);
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        Apply(values, order);
        await ui.Update(values);
    }

    private void Apply(IDictionary<string, object?> values, Order order)
    {
        values["orderNumber"] = order.Number;
        values["total"] = order.Total;
        values["paid"] = order.Paid;
        values["canPay"] = !order.Paid;
        values["status"] = order.Paid ? "Paid. Thank you!" : "Awaiting payment";
        values["receiptUrl"] = order.Paid ? orders.ReceiptUrl(order) : string.Empty;
    }
}

/// <summary>
/// Server clock (InteractiveServer, one instance per session). A timer pushes <c>now</c> every second through
/// <see cref="ScreenContext.Push"/>; <c>clock.inc</c> increments a server-side counter that survives reconnects.
/// </summary>
[Screen("clock")]
[RenderMode(RenderMode.InteractiveServer)]
[ScreenLifetime(ScreenLifetime.Session)]
public sealed class ClockScreen(TimeProvider time, ILogger<ClockScreen> logger) : Screen, IDisposable
{
    private readonly Lock _sync = new();
    private ITimer? _timer;
    private IUiResponder? _push;
    private int _count;

    /// <summary>Current counter value.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <inheritdoc />
    public override Task<ScreenView> RenderAsync(ScreenContext ctx)
    {
        lock (_sync)
        {
            _push = ctx.Push;
            if (_timer is null)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    _timer = time.CreateTimer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
                }
            }
        }

        var xaml = Xaml.ContentView(
            Xaml.VerticalStackLayout(
                Xaml.Label("Server clock").FontSize(28).FontAttributes("Bold"),
                Xaml.Label().Bind("Text", "now").FontSize(48).HorizontalOptions("Center").AutomationId("now"),
                Xaml.Label().Bind("Text", "mode").FontSize(12).TextColor("Gray"),
                Xaml.HorizontalStackLayout(
                    Xaml.Label("Counter:").FontSize(20),
                    Xaml.Label().Bind("Text", "count").FontSize(20).AutomationId("count")).Spacing(8),
                Xaml.Button("Increment on server").Action("clock.inc").AutomationId("inc"),
                Xaml.Button("Back").Action(XamlRConstants.Actions.NavBack))
            .Padding("24").Spacing(16));
        var view = new ScreenView(xaml.ToXaml())
            .WithTitle("Server clock")
            .WithValue("now", Now())
            .WithValue("count", Count)
            .WithValue("mode", ctx.RenderMode.ToString());
        return Task.FromResult(view);
    }

    /// <summary>Increments the server-side counter.</summary>
    [OnAction("clock.inc")]
    public Task IncrementAsync(IUiResponder ui) => ui.Update("count", Interlocked.Increment(ref _count));

    /// <summary>Stops the timer (called when the session expires).</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private string Now() => time.GetLocalNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private async Task TickAsync()
    {
        var push = _push;
        if (push is null)
        {
            return;
        }

        try
        {
            await push.Update("now", Now());
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Clock push failed.");
        }
    }
}
