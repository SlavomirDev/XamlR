using Microsoft.Maui.Controls.Shapes;
using XamlR.Client.Xaml;

namespace XamlR.Client.Tests;

/// <summary>How a view's screens change places (ARCHITECTURE §32): out of the touched element and back into it, from the side of a tab, at once with reduce motion.</summary>
[Collection("Animations")]
public sealed class ScreenMotionTests : IDisposable
{
    private readonly List<(VisualElement Driver, uint Length, System.Action Finish, Action<double> Draw)> _held = [];

    public ScreenMotionTests()
    {
        ScreenMotion.Committer = (driver, length, finish, draw) => _held.Add((driver, length, finish, draw));
    }

    public void Dispose() => ScreenMotion.Committer = null;

    [Fact]
    public void The_curves_start_and_end_where_they_should_and_the_coming_one_is_quick_out()
    {
        foreach (var curve in new Func<double, double>[] { ScreenMotion.Settle, ScreenMotion.Return })
        {
            Assert.Equal((0.0, 1.0), (curve(0), curve(1)));
            var previous = 0.0;
            for (var t = 0.0; t <= 1.0; t += 0.02)
            {
                Assert.True(curve(t) >= previous - 1e-9, $"{t}");
                previous = curve(t);
            }
        }

        Assert.True(ScreenMotion.Settle(0.25) > 0.6);
        Assert.True(ScreenMotion.Return(0.25) < ScreenMotion.Settle(0.25));
        Assert.InRange(ScreenMotion.Length.TotalMilliseconds, 150, 350);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.1)]
    [InlineData(0.3)]
    [InlineData(0.6)]
    [InlineData(0.9)]
    public void A_change_turned_back_starts_as_open_as_the_other_one_stood(double t)
    {
        // Going back from a growth at t: as open as the growth was; growing again from that point: the same.
        var back = ScreenMotion.ReturnFrom(t);
        Assert.Equal(ScreenMotion.Settle(t), 1 - ScreenMotion.Return(back), 4);
        Assert.Equal(1 - ScreenMotion.Return(back), ScreenMotion.Settle(ScreenMotion.GrowFrom(back)), 4);
    }

    [Fact]
    public void The_clip_goes_from_the_element_to_the_whole_view_and_loses_its_corner()
    {
        var from = new Rect(20, 300, 136, 168);
        Assert.Equal((from, 28.0), ScreenMotion.ClipAt(from, 28, new Size(390, 844), 0));
        Assert.Equal((new Rect(0, 0, 390, 844), 0.0), ScreenMotion.ClipAt(from, 28, new Size(390, 844), 1));
        var (half, radius) = ScreenMotion.ClipAt(from, 28, new Size(390, 844), 0.5);
        Assert.Equal((new Rect(10, 150, 263, 506), 14.0), (half, radius));
    }

    [Fact]
    public async Task A_touched_tile_grows_into_the_next_screen_over_the_one_that_steps_back_and_the_screen_goes_back_into_it()
    {
        await using var harness = Screens();
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        Place(view, 0, 0, 390, 844);
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        var list = (ContentView)view.Content;
        var tile = Lay(list);

        var presented = 0;
        view.Presented += (_, _) => presented++;
        ScreenMotion.From(tile);
        view.Navigate("food", null);
        await Wait.UntilAsync(() => Staged(view));
        await Task.Delay(300);
        Assert.Equal(1, presented);

        var stage = (Grid)view.Content;
        var food = (ContentView)stage.Children[1];
        Assert.Same(list, stage.Children[0]);
        Assert.Equal(new Rect(20, 300, 136, 168), ((RoundRectangleGeometry)food.Clip!).Rect);
        Assert.Equal(28, ((RoundRectangleGeometry)food.Clip!).CornerRadius.TopLeft);
        Assert.Equal(0, food.Opacity);
        Assert.Single(_held);
        Assert.Equal(350u, _held[0].Length);
        // What stands on the going screen is leaving; the coming one is not.
        Assert.True(ScreenMotion.Leaving(tile));
        Assert.False(ScreenMotion.Leaving(food));

        _held[0].Finish();
        Assert.False(ScreenMotion.Leaving(tile));
        Assert.Same(food, view.Content);
        Assert.Null(food.Clip);
        Assert.Equal((1.0, 1.0), (list.Scale, food.Opacity));

        // Back to the screen it grew out of: it goes back into the tile, the list under it.
        Place(food, 0, 0, 390, 844);
        view.Navigate("list", null);
        await Wait.UntilAsync(() => Staged(view));
        stage = (Grid)view.Content;
        var again = (ContentView)stage.Children[0];
        Assert.Equal("tile", TextOf(again));
        Assert.Same(food, stage.Children[1]);
        Assert.Equal(new Rect(0, 0, 390, 844), ((RoundRectangleGeometry)food.Clip!).Rect);
        Assert.Equal(ScreenMotion.Under, again.Scale, 6);

        _held[1].Finish();
        Assert.Same(again, view.Content);
        Assert.Equal((1.0, 1.0), (again.Scale, food.Opacity));
        Assert.Null(food.Clip);
    }

    [Fact]
    public async Task Going_back_while_the_screen_grows_turns_it_where_it_stands_and_a_touch_again_grows_it_from_there()
    {
        await using var harness = Screens();
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        Place(view, 0, 0, 390, 844);
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        var list = (ContentView)view.Content;
        ScreenMotion.From(Lay(list));
        view.Navigate("food", null);
        await Wait.UntilAsync(() => Staged(view));
        await Task.Delay(300);
        var food = (ContentView)((Grid)view.Content).Children[1];

        // A third of the way: the clip stands between the tile and the whole view.
        Place(food, 0, 0, 390, 844);
        _held[0].Draw(0.3);
        var grown = ((RoundRectangleGeometry)food.Clip!).Rect;
        Assert.True(grown.Width is > 136 and < 390, $"{grown}");

        // Back now: the screen does not first grow to the end; it goes back into the tile from where it stood, in the time left.
        view.Navigate("list", null);
        await Wait.UntilAsync(() => _held.Count == 2);
        var back = ((RoundRectangleGeometry)food.Clip!).Rect;
        Assert.Equal(grown.Width, back.Width, 0);
        Assert.Equal(grown.Height, back.Height, 0);
        // As transparent as it was: it had not fully shown yet.
        Assert.Equal(ScreenMotion.ShownAt(0.3), food.Opacity, 3);
        Assert.InRange(_held[1].Length, 1u, 349u);

        // And the tile touched again while it goes back: the screen grows again from there.
        var again = (ContentView)((Grid)view.Content).Children[0];
        _held[1].Draw(ScreenMotion.ReturnFrom(0.3) + 0.2);
        var going = ((RoundRectangleGeometry)food.Clip!).Rect;
        ScreenMotion.From(Lay(again));
        view.Navigate("food", null);
        await Wait.UntilAsync(() => _held.Count == 3);
        var regrown = (View)((Grid)view.Content).Children[1];
        Assert.Equal(going.Width, ((RoundRectangleGeometry)regrown.Clip!).Rect.Width, 0);
        Assert.InRange(_held[2].Length, 1u, 349u);

        _held[2].Finish();
        Assert.Same(regrown, view.Content);
        Assert.Null(regrown.Clip);
    }

    [Fact]
    public async Task A_screen_that_has_the_touched_key_lets_the_element_fly_instead_and_a_new_change_completes_the_running_one()
    {
        await using var harness = Screens();
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        var list = (ContentView)view.Content;
        var tile = Lay(list);

        // "same" has an element of the tile's key: no growth.
        ScreenMotion.From(tile);
        view.Navigate("same", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && !ReferenceEquals(c, list));
        Assert.Empty(_held);

        view.Navigate("list", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && TextOf(c) == "tile");
        list = (ContentView)view.Content;
        tile = Lay(list);
        ScreenMotion.From(tile);
        view.Navigate("food", null);
        await Wait.UntilAsync(() => Staged(view));
        var food = (View)((Grid)view.Content).Children[1];

        view.EnterNext(1);
        view.Navigate("sport", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && TextOf(c) == "sport");
        Assert.Null(food.Clip);
        Assert.Equal(1.0, food.Opacity);
    }

    [Fact]
    public void Another_view_changing_its_screen_meanwhile_leaves_the_origin_to_the_view_that_holds_it()
    {
        var tile = new Border { StrokeShape = new RoundRectangle { CornerRadius = 28 }, Content = new Label() };
        SharedFlight.SetKey(tile, "food:tile");
        var list = new ContentView { Content = new Grid { tile } };
        Place(tile, 20, 300, 136, 168);
        Place((Grid)list.Content, 0, 0, 390, 844);
        Place(list, 0, 0, 390, 844);
        ScreenMotion.From(tile);

        // A view elsewhere presents a screen of its own first: the origin stays for the list's view, which takes it once.
        Assert.Null(ScreenMotion.Take(new ContentView { Content = new Label() }));
        var origin = ScreenMotion.Take(list);
        Assert.NotNull(origin);
        Assert.Equal((new Rect(20, 300, 136, 168), 28.0, "food:tile"), (origin.Rect, origin.Radius, origin.Key));
        Assert.Null(ScreenMotion.Take(list));
    }

    [Fact]
    public async Task A_tab_further_on_comes_from_the_right_and_one_before_from_the_left()
    {
        await using var harness = Screens();
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        var list = view.Content;

        view.EnterNext(1);
        view.Navigate("food", null);
        await Wait.UntilAsync(() => !ReferenceEquals(view.Content, list));
        var food = view.Content;
        Assert.Equal((ScreenMotion.SlideDistance, 0.0), (food.TranslationX, food.Opacity));
        _held[0].Finish();
        Assert.Equal((0.0, 1.0), (food.TranslationX, food.Opacity));

        view.EnterNext(-1);
        view.Navigate("list", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && TextOf(c) == "tile");
        Assert.Equal(-ScreenMotion.SlideDistance, view.Content.TranslationX);
    }

    [Fact]
    public async Task A_page_pushed_for_a_flight_that_has_no_pair_on_it_comes_from_the_side()
    {
        await using var harness = Screens();
        var tile = new Border { Content = new Label() };
        SharedFlight.SetKey(tile, "tile_without_a_pair");
        Place(tile, 20, 300, 136, 168);
        var left = new Grid { tile };
        Place(left, 0, 0, 390, 844);
        var capture = SharedFlight.Capture(left);
        Assert.Equal(1, capture.Count);

        var view = new XamlRView(harness.Host, "food") { AutoActivate = false };
        view.PushedFor(capture);
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView { Content: not null } && _held.Count > 0);

        Assert.Equal(ScreenMotion.SlideDistance, view.Content.TranslationX);
        _held[0].Finish();
        Assert.Equal((0.0, 1.0), (view.Content.TranslationX, view.Content.Opacity));
    }

    [Fact]
    public async Task With_reduce_motion_the_screens_simply_change_places()
    {
        await using var harness = Screens(o => o.ReduceMotion = true);
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        var list = (ContentView)view.Content;
        ScreenMotion.From(Lay(list));
        view.Navigate("food", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && !ReferenceEquals(c, list));
        view.EnterNext(1);
        view.Navigate("sport", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && TextOf(c) == "sport");

        Assert.Empty(_held);
        Assert.Equal(0, view.Content.TranslationX);
    }

    [Fact]
    public async Task Reduce_motion_turned_on_while_the_app_runs_takes_effect_at_once()
    {
        XamlRClientOptions? kept = null;
        await using var harness = Screens(o => kept = o);
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        kept!.ReduceMotion = true;
        Assert.True(Animate.ReduceMotion);
        var list = (ContentView)view.Content;
        ScreenMotion.From(Lay(list));
        view.Navigate("food", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && !ReferenceEquals(c, list));
        view.EnterNext(1);
        view.Navigate("sport", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && TextOf(c) == "sport");

        Assert.Empty(_held);
        Assert.Equal(0, view.Content.TranslationX);
        kept.ReduceMotion = false;
        Assert.False(Animate.ReduceMotion);
    }

    [Fact]
    public async Task Motion_speed_divides_the_length_of_a_change_and_follows_the_option_while_the_app_runs()
    {
        XamlRClientOptions? kept = null;
        await using var harness = Screens(o =>
        {
            o.MotionSpeed = 0.25;
            kept = o;
        });
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        var list = view.Content;

        // Four times slower.
        view.EnterNext(1);
        view.Navigate("food", null);
        await Wait.UntilAsync(() => !ReferenceEquals(view.Content, list));
        Assert.Equal((uint)(ScreenMotion.Length.TotalMilliseconds * 4), _held[0].Length);
        _held[0].Finish();

        // Changed in the app's settings: the next change is already twice as fast. Beyond 0.1…4 the nearest end is taken.
        kept!.MotionSpeed = 2;
        view.EnterNext(-1);
        view.Navigate("list", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && TextOf(c) == "tile");
        Assert.Equal((uint)(ScreenMotion.Length.TotalMilliseconds / 2), _held[1].Length);
        kept.MotionSpeed = 100;
        Assert.Equal(TimeSpan.FromMilliseconds(100), Pace.Of(TimeSpan.FromMilliseconds(400)));
        kept.MotionSpeed = 0;
        Assert.Equal(TimeSpan.FromMilliseconds(4000), Pace.Of(TimeSpan.FromMilliseconds(400)));
    }

    // "list" has a tile with a key; "same" has an element of that key; the others have none.
    private static HostHarness Screens(Action<XamlRClientOptions>? configure = null)
    {
        var harness = new HostHarness(configure: configure);
        harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1, id switch
        {
            "list" => "<Grid><Border xr:Shared=\"food:tile\" StrokeShape=\"RoundRectangle 28\"><Label Text=\"tile\" /></Border></Grid>",
            "same" => "<Grid><Label Text=\"same\" xr:Shared=\"food:tile\" /></Grid>",
            _ => "<Grid><Label Text=\"" + id + "\" /></Grid>",
        })];
        return harness;
    }

    // Lays the list out at 390x844 with its tile at 20,300 136x168; returns the tile.
    private static Border Lay(ContentView list)
    {
        var grid = (Grid)list.Content;
        var tile = (Border)grid.Children[0];
        Place(tile, 20, 300, 136, 168);
        Place(grid, 0, 0, 390, 844);
        Place(list, 0, 0, 390, 844);
        return tile;
    }

    // Two screens on the stage of a change (not the view's loading placeholder).
    private static bool Staged(XamlRView view) => view.Content is Grid { Count: 2 } g && g.Children.All(static c => c is ContentView);

    // The text of the first label of a screen.
    private static string? TextOf(View screen) =>
        ((IVisualTreeElement)screen).GetVisualTreeDescendants().OfType<Label>().FirstOrDefault()?.Text;

    private static void Place(VisualElement view, double x, double y, double width, double height) =>
        ((IView)view).Arrange(new Rect(x, y, width, height));
}
