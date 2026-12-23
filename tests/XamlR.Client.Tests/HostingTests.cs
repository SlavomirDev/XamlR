using Microsoft.Extensions.DependencyInjection;
using XamlR.Client.Controls;
using XamlR.Client.Rendering;
using XamlR.Protocol;

namespace XamlR.Client.Tests;

public class HostingTests
{
    [Fact]
    public async Task The_spec_section_3_2_api_compiles_and_resolves()
    {
        var builder = MauiApp.CreateBuilder();
        builder.Services.AddSingleton<IAuth, FakeAuth>();

        builder
            .UseXamlR(o =>
            {
                o.BaseAddress = new Uri("https://bff.example.com");
                o.DefaultRenderMode = RenderMode.Static;
                o.AccessTokenProvider = sp => sp.GetRequiredService<IAuth>().GetTokenAsync();
            })
            .AddInteractiveServer()
            .AddInteractiveClient()
            .AddDeviceActions()
            .AddAction<CustomCallHandler>()
            .AddControl<XamlRCard>("card");

        await using var provider = builder.Services.BuildServiceProvider();
        var host = provider.GetRequiredService<UiHost>();
        var hello = host.CreateHello();

        Assert.Equal(["card"], hello.SupportedControls);
        Assert.Contains("device.openUrl", hello.SupportedActions);
        Assert.Contains("device.vibrate", hello.SupportedActions);
        Assert.Equal(3, hello.SupportedRenderModes.Count);
    }

    [Fact]
    public void Token_providers_returning_non_nullable_tasks_are_accepted()
    {
        var options = new XamlRClientOptions();
        options.AccessTokenProvider = _ => Task.FromResult<string?>("x");
        options.AccessTokenProvider = _ => Task.FromResult("x");
        options.AccessTokenProvider = sp => new FakeAuth().GetTokenAsync();
        options.AccessTokenProvider = async _ => await new FakeAuth().GetTokenAsync();

        Assert.NotNull(options.AccessTokenProvider);
    }

    [Fact]
    public async Task Insecure_base_address_fails_fast_when_the_host_is_created()
    {
        var services = new ServiceCollection();
        services.AddXamlRClient(o => o.BaseAddress = new Uri("http://insecure.example"));
        await using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<UiHost>());
    }

    [Fact]
    public async Task Built_in_controls_register_their_aliases()
    {
        var services = new ServiceCollection();
        services.AddXamlRClient(o => o.BaseAddress = new Uri("https://x")).AddBuiltInControls();
        await using var provider = services.BuildServiceProvider();

        Assert.Equal(["badge", "card", "field"], provider.GetRequiredService<ControlRegistry>().Aliases);
    }

    [Fact]
    public void Shell_route_registration_uses_the_static_extension()
    {
        Shell.RegisterXamlRRoute("tn-test-cart", "cart");
        Assert.Throws<ArgumentException>(() => Shell.RegisterXamlRRoute("", "cart"));
    }

    [Fact]
    public void XamlRPage_hosts_a_view_and_takes_the_shell_parameter()
    {
        var host = new HostHarness().Host;
        var page = new XamlRPage(host, "cart", "7");
        Assert.Equal("cart", page.ScreenId);
        Assert.Equal("7", page.Parameter);
        Assert.IsType<XamlRView>(page.Content);

        page.ApplyQueryAttributes(new Dictionary<string, object> { ["p"] = "42" });
        Assert.Equal("42", page.Parameter);
    }

    [Fact]
    public async Task XamlRView_presents_screens_from_the_host()
    {
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1)];
        var view = new XamlRView(harness.Host, "cart") { AutoActivate = false };

        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);

        Assert.True(view.IsActive);
        Assert.Same(view, harness.Host.ActiveSurface);
        view.Deactivate();
        Assert.Null(harness.Host.ActiveSurface);
    }

    [Fact]
    public async Task Going_to_another_screen_keeps_the_screen_on_display_without_touches_until_the_next_one_arrives()
    {
        await using var harness = new HostHarness();
        // The next screen has no response yet: the current screen, with the app's bar, stays on display instead of a spinner (ARCHITECTURE §25).
        harness.Http.OnScreen = (id, _) => id == "cart" ? [UiHostTests.Show(id, 1)] : [];
        var view = new XamlRView(harness.Host, "cart") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        var shown = view.Content;

        view.Navigate("food", null);

        Assert.Same(shown, view.Content);
        Assert.True(shown.InputTransparent);
    }

    [Fact]
    public async Task Without_keeping_the_screen_going_to_another_shows_the_loading_view_at_once()
    {
        await using var harness = new HostHarness(configure: o =>
        {
            o.LoadingView = () => new Label { Text = "skeleton" };
            o.KeepScreenWhileNavigating = false;
        });
        harness.Http.OnScreen = (id, _) => id == "cart" ? [UiHostTests.Show(id, 1)] : [];
        var view = new XamlRView(harness.Host, "cart") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);

        view.Navigate("food", null);

        Assert.Equal("skeleton", Assert.IsType<Label>(view.Content).Text);
    }

    [Fact]
    public async Task The_apps_loading_view_shows_while_there_is_nothing_to_keep()
    {
        await using var harness = new HostHarness(configure: o => o.LoadingView = () => new Label { Text = "skeleton" });
        harness.Http.OnScreen = (_, _) => [];

        var view = new XamlRView(harness.Host, "cart") { AutoActivate = false };

        Assert.Equal("skeleton", Assert.IsType<Label>(view.Content).Text);
    }

    public interface IAuth
    {
        Task<string> GetTokenAsync();
    }

    private sealed class FakeAuth : IAuth
    {
        public Task<string> GetTokenAsync() => Task.FromResult("token");
    }
}
