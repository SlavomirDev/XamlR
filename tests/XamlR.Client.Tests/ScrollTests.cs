using Microsoft.Maui.Controls.Internals;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Rendering;
using XamlR.Client.Xaml;
using XamlR.Protocol;
using XamlR.Protocol.Messages;

namespace XamlR.Client.Tests;

/// <summary>Scroll effects: elements follow the offset of a scroller of their screen, a scroller stops at points (ARCHITECTURE §33).</summary>
[Collection("Animations")]
public sealed class ScrollTests : IDisposable
{
    private const string Picture = "Scale(0..216: 0% 1.14, 45% 1) &amp; TranslateY(0..216: 45% -34, 100% -120) &amp; Opacity(0..216: 45% 1, 62% 0.9, 100% 0)";

    public ScrollTests() => Animate.ReduceMotion = false;

    public void Dispose() => Animate.ReduceMotion = false;

    // A picture under the page, a title in it and a header over it that appears late; the page stops at 0, 100 and 216.
    private static (ContentView Root, VisualElement Art, VisualElement Title, VisualElement Header, ScrollView Page) Load()
    {
        var loader = new XamlLoader(new ControlRegistry([]), new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);
        var result = loader.Load(Xaml.Screen(
            "<Grid>" +
            $"<Grid x:Name=\"art\" AnchorY=\"0\" xr:Scroll.Source=\"page\" xr:Scroll.Effect=\"{Picture}\" />" +
            "<ScrollView x:Name=\"page\" xr:Scroll.Snap=\"0, 100, 216\"><VerticalStackLayout>" +
            "<Label x:Name=\"title\" Text=\"Summary\" xr:Scroll.Source=\"page\" xr:Scroll.Effect=\"Opacity(30..96: 100% 0)\" />" +
            "<BoxView HeightRequest=\"2000\" /></VerticalStackLayout></ScrollView>" +
            "<Label x:Name=\"header\" Opacity=\"0\" Text=\"Summary\" xr:Scroll.Source=\"page\" xr:Scroll.Effect=\"Opacity(160..216: 100% 1)\" />" +
            "</Grid>"));
        Assert.True(result.Success, result.Error);
        var root = result.View!;
        var art = root.FindByName<VisualElement>("art");
        var title = root.FindByName<VisualElement>("title");
        var header = root.FindByName<VisualElement>("header");
        var page = root.FindByName<ScrollView>("page");

        // What Loaded does on a device: the picture stands before the page in the markup and finds it once the screen is whole.
        foreach (var element in new[] { art, title, header })
        {
            Scroll.Refresh(element);
        }

        return (root, art, title, header, page);
    }

    [Fact]
    public void Attributes_load_as_the_attached_properties()
    {
        var (_, art, _, _, page) = Load();

        Assert.Equal("page", Scroll.GetSource(art));
        Assert.StartsWith("Scale(0..216", Scroll.GetEffect(art), StringComparison.Ordinal);
        Assert.Equal("0, 100, 216", Scroll.GetSnap(page));
    }

    [Fact]
    public void At_rest_the_elements_show_the_start_of_their_effects()
    {
        var (_, art, title, header, _) = Load();

        Assert.Equal(1.14, art.Scale, 3);
        Assert.Equal(0, art.TranslationY);
        Assert.Equal(1, art.Opacity);
        Assert.Equal(1, title.Opacity);
        Assert.Equal(0, header.Opacity);
    }

    [Fact]
    public void Each_move_of_the_scroller_sets_the_values_of_that_offset()
    {
        var (_, art, title, header, page) = Load();

        page.SetScrolledPosition(0, 48.6);
        Assert.Equal(1.07, art.Scale, 3);
        Assert.Equal(-17, art.TranslationY, 3);
        Assert.Equal(1 - (18.6 / 66), title.Opacity, 3);

        page.SetScrolledPosition(0, 100);
        Assert.Equal(1, art.Scale, 3);
        Assert.Equal(-34 - (86 * 2.8 / 118.8), art.TranslationY, 2);
        Assert.Equal(0, title.Opacity);
        Assert.Equal(0, header.Opacity);

        page.SetScrolledPosition(0, 188);
        Assert.Equal(0.5, header.Opacity, 3);

        page.SetScrolledPosition(0, 216);
        Assert.Equal(-120, art.TranslationY, 3);
        Assert.Equal(0, art.Opacity);
        Assert.Equal(1, header.Opacity);

        // Back to the top: everything as it was.
        page.SetScrolledPosition(0, 0);
        Assert.Equal((1.14, 0.0, 1.0), (Math.Round(art.Scale, 3), art.TranslationY, art.Opacity));
        Assert.Equal((1.0, 0.0), (title.Opacity, header.Opacity));
    }

    [Fact]
    public void With_less_motion_only_opacity_follows()
    {
        Animate.ReduceMotion = true;
        var (_, art, _, header, page) = Load();

        page.SetScrolledPosition(0, 160);
        Assert.Equal(1, art.Scale);
        Assert.Equal(0, art.TranslationY);
        Assert.InRange(art.Opacity, 0.3, 0.9);

        page.SetScrolledPosition(0, 216);
        Assert.Equal((1.0, 0.0, 0.0), (art.Scale, art.TranslationY, art.Opacity));
        Assert.Equal(1, header.Opacity);
    }

    [Fact]
    public void The_scroller_stops_at_its_points_and_goes_freely_beyond_the_last()
    {
        var (_, _, _, _, page) = Load();

        Assert.Equal(0, Scroll.SnapTarget(page, 40));
        Assert.Equal(100, Scroll.SnapTarget(page, 61));
        Assert.Equal(216, Scroll.SnapTarget(page, 250));
        Assert.Null(Scroll.SnapTarget(page, 400));
    }

    [Fact]
    public async Task Pulled_down_at_its_top_a_page_runs_its_action_once_a_pull()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(
            new HelloAck { SessionId = "s1" },
            UiHostTests.Show("find", 1,
                "<ScrollView x:Name=\"page\" xr:Scroll.Pull=\"60\" xr:Action.Name=\"local.inc\" xr:Action.Parameter=\"pulls,1\"><BoxView HeightRequest=\"2000\" /></ScrollView>",
                RenderMode.InteractiveClient,
                new() { ["pulls"] = 0 }));
        var page = (ScrollView)harness.Host.Current!.FindByName("page")!;
        decimal Pulls() => Convert.ToDecimal(harness.Host.CurrentViewModel!.Values["pulls"], System.Globalization.CultureInfo.InvariantCulture);

        // Not far enough; then a page that did not stand at its top when the finger came down.
        Scroll.Pull(page, 0, 20, 59);
        Scroll.Pull(page, 200, 40, 300);
        Assert.Equal(0, Pulls());

        // Far enough: once, however far it goes on; the next pull is the next one.
        Scroll.Pull(page, 0, 30, 61, 120, 40, 200);
        Assert.Equal(1, Pulls());
        Scroll.Pull(page, 0, 80);
        Assert.Equal(2, Pulls());
    }

    [Fact]
    public void A_list_drives_elements_by_its_vertical_offset()
    {
        var list = new CollectionView();
        var bar = new BoxView();
        var root = new Grid { list, bar };
        var scope = new NameScope();
        NameScope.SetNameScope(root, scope);
        ((INameScope)scope).RegisterName("list", list);
        Scroll.SetSource(bar, "list");
        Scroll.SetEffect(bar, "TranslateY(0..50: 100% -10) & Opacity(0..50: 100% 0.5)");

        list.SendScrolled(new ItemsViewScrolledEventArgs { VerticalOffset = 25 });

        Assert.Equal(-5, bar.TranslationY, 3);
        Assert.Equal(0.75, bar.Opacity, 3);
        Assert.Equal(25, Scroll.OffsetOf(list));
    }

    [Fact]
    public void A_wrong_effect_is_ignored_and_a_new_one_takes_over()
    {
        var (_, art, _, _, page) = Load();

        // A wrong effect is no effect: the picture stands at its own scale.
        Scroll.SetEffect(art, "Spin(0..1: 0% 1)");
        page.SetScrolledPosition(0, 216);
        Assert.Equal(1, art.Scale, 3);

        Scroll.SetEffect(art, "Opacity(0..216: 100% 0.25)");
        page.SetScrolledPosition(0, 216);
        Assert.Equal(0.25, art.Opacity, 3);
    }

    [Fact]
    public void An_effect_taken_away_leaves_the_element_as_its_own_values_say()
    {
        var (_, _, _, header, page) = Load();
        page.SetScrolledPosition(0, 216);
        Assert.Equal(1, header.Opacity);

        Scroll.SetEffect(header, string.Empty);

        Assert.Equal(0, header.Opacity);
        page.SetScrolledPosition(0, 200);
        Assert.Equal(0, header.Opacity);
    }

    [Fact]
    public void The_own_values_are_those_the_markup_gave_not_those_of_the_moment_the_scroller_is_found()
    {
        var (_, art, _, _, page) = Load();
        var picture = new BoxView();
        Scroll.SetSource(picture, "page");
        Scroll.SetEffect(picture, "Opacity(0..216: 45% 1, 100% 0)");
        // The screen's showing has it faded out at the moment it finds its scroller.
        picture.Opacity = 0;
        ((Grid)art.Parent).Add(picture);
        Scroll.Refresh(picture);
        page.SetScrolledPosition(0, 0);

        Assert.Equal(1, picture.Opacity);
    }

    [Fact]
    public void An_element_taken_off_the_screen_no_longer_follows()
    {
        var (root, _, _, header, page) = Load();
        var grid = (Grid)root.Content;

        grid.Remove(header);
        page.SetScrolledPosition(0, 216);

        Assert.Equal(0, header.Opacity);
    }
}
