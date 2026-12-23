using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using static XamlR.Client.Tests.UiHostTests;

namespace XamlR.Client.Tests;

/// <summary>A fresh response for the same template updates values in place, and kept screens are restored immediately (ARCHITECTURE §26).</summary>
public class KeepScreensTests
{
    private static ShowScreen Hashed(ShowScreen show)
    {
        show.XamlHash = TemplateHash.Compute(show.Xaml!, show.Rules);
        return show;
    }

    [Fact]
    public async Task A_fresh_answer_for_the_same_template_updates_the_values_without_a_new_view()
    {
        await using var harness = new HostHarness(configure: o => o.RefreshOnReturn = true);
        var n = 0;
        harness.Http.OnScreen = (id, p) => [Hashed(Show(id, ++n, values: new() { ["n"] = n }))];
        var surface = new FakeSurface("home");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        var first = surface.Content;
        harness.Host.Detach(surface);
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => ((Label)surface.Content!.FindByName("n")).Text == "2");

        Assert.Equal(1, surface.PresentCount);
        Assert.Same(first, surface.Content);
    }

    [Fact]
    public async Task What_the_person_changed_meanwhile_stays_and_the_rest_is_fresh()
    {
        await using var harness = new HostHarness(configure: o => o.RefreshOnReturn = true);
        var n = 0;
        harness.Http.OnScreen = (id, p) => [Hashed(Show(id, ++n, values: new() { ["n"] = n, ["open"] = false, ["note"] = "a" + n }))];
        var surface = new FakeSurface("home");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        harness.Host.CurrentViewModel!.Values.Set("open", true);
        harness.Host.Detach(surface);
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => ((Label)surface.Content!.FindByName("n")).Text == "2");

        var values = harness.Host.CurrentViewModel!.Values;
        Assert.Equal(true, values["open"]);
        Assert.Equal("a2", values["note"]);
    }

    [Fact]
    public async Task A_kept_screen_comes_back_at_once_as_it_was_left()
    {
        await using var harness = new HostHarness(configure: o => o.KeepScreens = 2);
        var n = 0;
        harness.Http.OnScreen = (id, p) => [Hashed(Show(id, ++n, values: new() { ["n"] = n }))];
        var surface = new FakeSurface("home") { OnNavigate = s => _ = harness.Host.AttachAsync(s) };

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        var home = surface.Content;
        surface.Navigate("cart", null);
        await Wait.UntilAsync(() => surface.PresentCount == 2);
        surface.Navigate("home", null);
        await Wait.UntilAsync(() => surface.PresentCount == 3);

        Assert.Same(home, surface.Content);
        await Wait.UntilAsync(() => harness.Http.ScreenRequests.Count == 3);
        await Wait.UntilAsync(() => ((Label)surface.Content!.FindByName("n")).Text == "3");
        Assert.Equal(3, surface.PresentCount);
    }

    [Fact]
    public async Task Without_the_option_a_screen_is_built_again()
    {
        await using var harness = new HostHarness();
        var n = 0;
        harness.Http.OnScreen = (id, p) => [Hashed(Show(id, ++n, values: new() { ["n"] = n }))];
        var surface = new FakeSurface("home") { OnNavigate = s => _ = harness.Host.AttachAsync(s) };

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);
        var home = surface.Content;
        surface.Navigate("cart", null);
        await Wait.UntilAsync(() => surface.PresentCount == 2);
        surface.Navigate("home", null);
        await Wait.UntilAsync(() => surface.PresentCount == 3);

        Assert.NotSame(home, surface.Content);
    }
}
