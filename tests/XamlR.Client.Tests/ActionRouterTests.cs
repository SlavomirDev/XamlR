using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Actions;
using XamlR.Protocol;

namespace XamlR.Client.Tests;

public class ActionRouterTests
{
    private readonly FakeNavigator _navigator = new();
    private readonly FakeDevice _device = new();
    private readonly XamlRClientOptions _options = new() { BaseAddress = new Uri("https://example.test") };

    [Fact]
    public async Task Unknown_local_action_is_rejected_and_never_reaches_the_server()
    {
        var router = CreateRouter(includeLocal: true);
        var scope = new FakeScope(RenderMode.InteractiveClient);

        var outcome = await router.DispatchAsync("local.explode", "x", ActionOrigin.User, scope);

        Assert.Equal(ActionOutcome.Rejected, outcome);
        Assert.Empty(scope.SentToServer);
    }

    [Theory]
    [InlineData("device.selfDestruct")]
    [InlineData("nav.teleport")]
    public async Task Unknown_device_and_nav_actions_are_rejected_without_sending(string name)
    {
        var router = CreateRouter(includeLocal: true);
        var scope = new FakeScope(RenderMode.InteractiveClient);

        Assert.Equal(ActionOutcome.Rejected, await router.DispatchAsync(name, null, ActionOrigin.User, scope));
        Assert.Empty(scope.SentToServer);
    }

    [Fact]
    public async Task Unknown_local_action_never_reaches_the_transport_through_the_host()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(new Protocol.Messages.HelloAck { SessionId = "s1" });
        await harness.ApplyAsync(new Protocol.Messages.ShowScreen { ScreenId = "cart", Rev = 1, RenderMode = RenderMode.InteractiveClient, Xaml = Xaml.Screen("<Label Text=\"x\" />") });

        var outcome = await harness.Host.InvokeActionAsync("local.unknown", null);

        Assert.Equal(ActionOutcome.Rejected, outcome);
        Assert.DoesNotContain(harness.Http.Sent, m => m is Protocol.Messages.ClientEvent);
    }

    [Fact]
    public async Task Local_actions_are_refused_on_static_screens()
    {
        var router = CreateRouter(includeLocal: true);
        var scope = new FakeScope(RenderMode.Static);

        Assert.Equal(ActionOutcome.Rejected, await router.DispatchAsync("local.inc", "qty", ActionOrigin.User, scope));
        Assert.Null(scope.Values["qty"]);
        Assert.Empty(scope.SentToServer);
    }

    [Fact]
    public async Task Other_actions_are_sent_to_the_server()
    {
        var router = CreateRouter();
        var scope = new FakeScope();

        var outcome = await router.DispatchAsync("cart.checkout", "now", ActionOrigin.User, scope);

        Assert.Equal(ActionOutcome.SentToServer, outcome);
        Assert.Equal(("cart.checkout", (string?)"now"), Assert.Single(scope.SentToServer));
    }

    [Fact]
    public async Task Server_device_call_with_a_non_client_action_is_not_echoed_back()
    {
        var router = CreateRouter();
        var scope = new FakeScope();

        Assert.Equal(ActionOutcome.Rejected, await router.DispatchAsync("cart.checkout", null, ActionOrigin.Server, scope));
        Assert.Empty(scope.SentToServer);
    }

    [Fact]
    public async Task Nav_actions_are_handled_locally()
    {
        var router = CreateRouter();
        var scope = new FakeScope();

        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("nav.push", "orders/details?p=42", ActionOrigin.User, scope));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("nav.back", "2", ActionOrigin.User, scope));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("nav.replace", "checkout", ActionOrigin.User, scope));

        Assert.Equal(["push:orders/details:42", "back:2", "replace:checkout:"], _navigator.Calls);
        Assert.Empty(scope.SentToServer);
    }

    [Theory]
    [InlineData("../secret")]
    [InlineData("a b")]
    [InlineData("")]
    [InlineData("/abs")]
    public async Task Nav_push_refuses_invalid_screen_ids(string parameter)
    {
        var router = CreateRouter();
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("nav.push", parameter, ActionOrigin.User, new FakeScope()));
        Assert.Empty(_navigator.Calls);
    }

    [Fact]
    public async Task Nav_native_only_allows_listed_routes()
    {
        _options.AllowedNativeRoutes.Add("settings");
        _options.AllowedServerInitiatedActions.Add("nav.native");
        var router = CreateRouter();

        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("nav.native", "admin", ActionOrigin.Server, new FakeScope()));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("nav.native", "settings", ActionOrigin.Server, new FakeScope()));
        Assert.Equal(["native:settings"], _navigator.Calls);
    }

    [Theory]
    [InlineData("http://example.com/receipt")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:pw@example.com/")]
    [InlineData("not a url")]
    public async Task OpenUrl_refuses_non_https_urls(string url)
    {
        var router = CreateRouter();
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("device.openUrl", url, ActionOrigin.User, new FakeScope()));
        Assert.Empty(_device.Calls);
    }

    [Fact]
    public async Task OpenUrl_honours_the_host_allow_list()
    {
        _options.AllowedUrlHosts.Add("*.example.com");
        var router = CreateRouter();

        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.openUrl", "https://shop.example.com/r/1", ActionOrigin.User, new FakeScope()));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.openUrl", "https://example.com/", ActionOrigin.User, new FakeScope()));
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("device.openUrl", "https://evil.com/", ActionOrigin.User, new FakeScope()));
        Assert.Equal(["open:https://shop.example.com/r/1", "open:https://example.com/"], _device.Calls);
    }

    [Fact]
    public async Task Device_actions_use_the_device_abstraction()
    {
        var router = CreateRouter();
        var scope = new FakeScope();

        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.call", "+7 (900) 123-45-67", ActionOrigin.User, scope));
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("device.call", "tel:123;rm", ActionOrigin.User, scope));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.share", "hello", ActionOrigin.User, scope));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.clipboard", "copy me", ActionOrigin.User, scope));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.camera", "photo", ActionOrigin.User, scope));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.geo", "where", ActionOrigin.User, scope));

        Assert.Equal("/tmp/photo.jpg", scope.Values["photo"]);
        Assert.Equal("55.75,37.6175", scope.Values["where"]);
        Assert.Contains("dial:+7 (900) 123-45-67", _device.Calls);
        Assert.Empty(scope.SentToServer);
    }

    [Theory]
    [InlineData("device.openUrl", "https://example.test/x")]
    [InlineData("device.clipboard", "overwritten")]
    [InlineData("device.call", "123")]
    [InlineData("device.share", "text")]
    [InlineData("device.geo", "where")]
    [InlineData("device.camera", "photo")]
    [InlineData("nav.native", "settings")]
    public async Task Server_initiated_device_and_native_actions_are_refused_unless_allowed(string name, string parameter)
    {
        _options.AllowedNativeRoutes.Add("settings");
        var scope = new FakeScope();

        Assert.Equal(ActionOutcome.Rejected, await CreateRouter().DispatchAsync(name, parameter, ActionOrigin.Server, scope));
        Assert.Empty(_device.Calls);
        Assert.Empty(_navigator.Calls);

        _options.AllowedServerInitiatedActions.Add(name);
        Assert.Equal(ActionOutcome.Handled, await CreateRouter().DispatchAsync(name, parameter, ActionOrigin.Server, scope));
    }

    [Fact]
    public async Task Server_initiated_custom_device_actions_are_refused_and_other_client_actions_still_run()
    {
        var vibrate = new RecordingHandler("device.vibrate");
        var router = new ActionRouter([vibrate, new NavigationActionHandler(_navigator, _options)], _options, NullLogger<ActionRouter>.Instance);

        Assert.Equal(ActionOutcome.Rejected, await router.DispatchAsync("device.vibrate", null, ActionOrigin.Server, new FakeScope()));
        Assert.Equal(0, vibrate.Calls);
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("nav.push", "orders", ActionOrigin.Server, new FakeScope()));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.vibrate", null, ActionOrigin.Optimistic, new FakeScope()));
        Assert.Equal(1, vibrate.Calls);
    }

    private sealed class RecordingHandler(string name) : IActionHandler
    {
        public int Calls { get; private set; }

        public IReadOnlyCollection<string> ActionNames { get; } = [name];

        public Task HandleAsync(ActionContext context)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Router_without_options_allows_no_server_initiated_device_action()
    {
        Assert.True(ActionRouter.RequiresUserGesture("device.openUrl"));
        Assert.True(ActionRouter.RequiresUserGesture("nav.native"));
        Assert.False(ActionRouter.RequiresUserGesture("nav.push"));
        Assert.False(ActionRouter.RequiresUserGesture("local.set"));

        var router = new ActionRouter([new DeviceActionHandler(_device, _options)], NullLogger<ActionRouter>.Instance);
        Assert.Equal(ActionOutcome.Rejected, await router.DispatchAsync("device.clipboard", "x", ActionOrigin.Server, new FakeScope()));
        Assert.Empty(_device.Calls);
    }

    [Theory]
    [InlineData("*#06#")]
    [InlineData("*100#")]
    [InlineData("123#")]
    public async Task Device_call_refuses_service_codes_unless_allowed(string number)
    {
        var scope = new FakeScope();
        Assert.Equal(ActionOutcome.Failed, await CreateRouter().DispatchAsync("device.call", number, ActionOrigin.User, scope));
        Assert.Empty(_device.Calls);

        _options.AllowPhoneServiceCodes = true;
        Assert.Equal(ActionOutcome.Handled, await CreateRouter().DispatchAsync("device.call", number, ActionOrigin.User, scope));
        Assert.Equal(["dial:" + number], _device.Calls);
    }

    [Fact]
    public async Task OpenUrl_with_an_empty_allow_list_opens_only_the_server_host()
    {
        var router = CreateRouter();

        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.openUrl", "https://EXAMPLE.test/receipt", ActionOrigin.User, new FakeScope()));
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("device.openUrl", "https://evil.com/", ActionOrigin.User, new FakeScope()));
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("device.openUrl", "https://sub.example.test/", ActionOrigin.User, new FakeScope()));
        Assert.Equal(["open:https://example.test/receipt"], _device.Calls);

        _options.AllowAnyUrlHost = true;
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.openUrl", "https://evil.com/", ActionOrigin.User, new FakeScope()));

        // An explicit list wins over AllowAnyUrlHost.
        _options.AllowedUrlHosts.Add("cdn.example.org");
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("device.openUrl", "https://other.com/", ActionOrigin.User, new FakeScope()));
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("device.openUrl", "https://example.test/", ActionOrigin.User, new FakeScope()));
    }

    [Fact]
    public async Task Local_actions_set_toggle_and_inc()
    {
        var router = CreateRouter(includeLocal: true);
        var scope = new FakeScope(RenderMode.InteractiveClient);
        scope.Values["price"] = 10m;

        await router.DispatchAsync("local.inc", "qty", ActionOrigin.User, scope);
        await router.DispatchAsync("local.inc", "qty,2.5", ActionOrigin.User, scope);
        await router.DispatchAsync("local.inc", "qty,-1", ActionOrigin.User, scope);
        await router.DispatchAsync("local.toggle", "flag", ActionOrigin.User, scope);
        await router.DispatchAsync("local.set", "total=Values.qty * Values.price", ActionOrigin.User, scope);

        Assert.Equal(2.5m, scope.Values["qty"]);
        Assert.Equal(true, scope.Values["flag"]);
        Assert.Equal(25m, scope.Values["total"]);
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("local.set", "bad.key=1", ActionOrigin.User, scope));
        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("local.set", "x=(1", ActionOrigin.User, scope));
        Assert.Empty(scope.SentToServer);
    }

    [Fact]
    public async Task Local_set_takes_several_assignments_in_order_and_none_when_one_is_wrong()
    {
        var router = CreateRouter(includeLocal: true);
        var scope = new FakeScope(RenderMode.InteractiveClient);

        await router.DispatchAsync("local.set", "open=true; title='a;b'; n=len(Values.title) ;", ActionOrigin.User, scope);
        Assert.Equal(true, scope.Values["open"]);
        Assert.Equal("a;b", scope.Values["title"]);
        Assert.Equal(3m, scope.Values["n"]);

        await router.DispatchAsync("local.set", "list=append(Values.list, obj('id', newid())); last=Values.list[0].id", ActionOrigin.User, scope);
        Assert.Matches("^[0-9a-f]{32}$", (string)scope.Values["last"]!);

        Assert.Equal(ActionOutcome.Failed, await router.DispatchAsync("local.set", "open=false; x=(1", ActionOrigin.User, scope));
        Assert.Equal(true, scope.Values["open"]);
        Assert.Equal(["a", "b=c", "f(x;y)"], LocalActionHandler.Assignments("a; b=c ;;f(x;y)"));
    }

    [Fact]
    public void Handlers_may_only_declare_client_actions()
    {
        Assert.Throws<InvalidOperationException>(() => new ActionRouter([new BadHandler()], NullLogger<ActionRouter>.Instance));
    }

    [Fact]
    public void SupportedActions_lists_every_handled_name()
    {
        var router = CreateRouter(includeLocal: true);
        Assert.Contains("nav.push", router.SupportedActions);
        Assert.Contains("device.openUrl", router.SupportedActions);
        Assert.Contains("local.inc", router.SupportedActions);
    }

    [Fact]
    public async Task Custom_handlers_registered_with_AddAction_win_over_built_ins()
    {
        var services = new ServiceCollection();
        services.AddXamlRClient(o => o.BaseAddress = new Uri("https://example.test"))
            .AddDeviceActions()
            .AddAction<CustomCallHandler>();
        services.AddSingleton<IDeviceServices>(_device);
        using var provider = services.BuildServiceProvider();

        var router = provider.GetRequiredService<ActionRouter>();
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.call", "123", ActionOrigin.User, new FakeScope()));
        Assert.Equal(ActionOutcome.Handled, await router.DispatchAsync("device.vibrate", null, ActionOrigin.User, new FakeScope()));

        Assert.Equal(2, CustomCallHandler.Calls);
        Assert.DoesNotContain("dial:123", _device.Calls);
    }

    private ActionRouter CreateRouter(bool includeLocal = false)
    {
        var handlers = new List<IActionHandler> { new NavigationActionHandler(_navigator, _options), new DeviceActionHandler(_device, _options) };
        if (includeLocal)
        {
            handlers.Add(new LocalActionHandler());
        }

        return new ActionRouter(handlers, _options, NullLogger<ActionRouter>.Instance);
    }

    private sealed class BadHandler : IActionHandler
    {
        public IReadOnlyCollection<string> ActionNames { get; } = ["cart.checkout"];

        public Task HandleAsync(ActionContext context) => Task.CompletedTask;
    }
}

public sealed class CustomCallHandler : IActionHandler
{
    public static int Calls;

    public IReadOnlyCollection<string> ActionNames { get; } = ["device.call", "device.vibrate"];

    public Task HandleAsync(ActionContext context)
    {
        Interlocked.Increment(ref Calls);
        return Task.CompletedTask;
    }
}
