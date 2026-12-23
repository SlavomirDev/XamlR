using XamlR.Client.Transport;
using XamlR.Protocol;
using static XamlR.Client.Tests.UiHostTests;

namespace XamlR.Client.Tests;

/// <summary><see cref="XamlRClientOptions.RefreshOnReturn"/>: a screen shown again is requested again.</summary>
public class RefreshOnReturnTests
{
    [Fact]
    public async Task A_screen_shown_again_is_asked_for_again_and_replaced()
    {
        await using var harness = new HostHarness(configure: o => o.RefreshOnReturn = true);
        var n = 0;
        harness.Http.OnScreen = (id, p) => [Show(id, ++n, values: new() { ["n"] = n })];
        var surface = new FakeSurface("home");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        harness.Host.Detach(surface);
        await harness.Host.AttachAsync(surface);

        await Wait.UntilAsync(() => surface.PresentCount == 2);
        Assert.Equal(2, harness.Http.ScreenRequests.Count);
        Assert.Equal("2", ((Label)surface.Content!.FindByName("n")).Text);
    }

    [Fact]
    public async Task Without_the_option_the_screen_on_display_is_kept()
    {
        await using var harness = new HostHarness();
        var n = 0;
        harness.Http.OnScreen = (id, p) => [Show(id, ++n, values: new() { ["n"] = n })];
        var surface = new FakeSurface("home");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        harness.Host.Detach(surface);
        await harness.Host.AttachAsync(surface);
        await Task.Delay(100);

        Assert.Single(harness.Http.ScreenRequests);
        Assert.Equal(1, surface.PresentCount);
    }

    [Fact]
    public async Task A_refresh_that_cannot_reach_the_server_keeps_the_screen()
    {
        await using var harness = new HostHarness(configure: o => o.RefreshOnReturn = true);
        var n = 0;
        harness.Http.OnScreen = (id, p) => ++n == 1 ? [Show(id, 1, values: new() { ["n"] = 1 })] : throw new TransportException("offline");
        var surface = new FakeSurface("home");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        harness.Host.Detach(surface);
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => harness.Http.ScreenRequests.Count == 2);
        await Task.Delay(100);

        Assert.Equal(1, surface.PresentCount);
        Assert.Null(surface.Error);
        Assert.Equal("1", ((Label)surface.Content!.FindByName("n")).Text);
    }

    [Fact]
    public async Task InteractiveServer_screens_are_not_asked_again()
    {
        await using var harness = new HostHarness(interactiveServer: true, configure: o => o.RefreshOnReturn = true);
        harness.Http.OnScreen = (id, p) => [Show(id, 1, mode: RenderMode.InteractiveServer, values: new() { ["n"] = 1 })];
        var surface = new FakeSurface("clock");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        harness.Host.Detach(surface);
        await harness.Host.AttachAsync(surface);
        await Task.Delay(100);

        Assert.Single(harness.Http.ScreenRequests);
    }
}
