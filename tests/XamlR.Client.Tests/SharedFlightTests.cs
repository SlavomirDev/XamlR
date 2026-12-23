using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Rendering;
using XamlR.Client.Xaml;

namespace XamlR.Client.Tests;

/// <summary>Shared elements: xr:Shared, the FLIP math, the spring and the flights of XamlRView (ARCHITECTURE §29).</summary>
[Collection("Animations")]
public sealed class SharedFlightTests : IDisposable
{
    private readonly List<(VisualElement Root, uint Length, System.Action Finished)> _committed = [];

    public SharedFlightTests()
    {
        Animate.ReduceMotion = false;
        // Animations are held instead of run, so the start state of a flight can be checked.
        SharedFlight.Committer = (root, _, length, finished) => _committed.Add((root, length, finished));
    }

    public void Dispose()
    {
        SharedFlight.Committer = null;
        Animate.ReduceMotion = false;
    }

    // ---------- The spring ----------

    [Fact]
    public void The_base_spring_settles_in_about_540_ms_without_overshoot()
    {
        var spring = SpringCurve.Base;

        Assert.Equal((0.4, 1.0), (spring.Response, spring.DampingRatio));
        Assert.InRange(spring.Duration.TotalMilliseconds, 535, 545);
        Assert.Equal(0, spring.Progress(0));
        // Critically damped: 1 - (1 + wt)e^-wt with w = 2*pi/0.4.
        Assert.Equal(0.46558, spring.Progress(0.1), 4);
        Assert.Equal(0.92461, spring.Progress(0.27), 4);
        var previous = 0.0;
        for (var f = 0.0; f <= 1.0; f += 0.01)
        {
            var value = spring.Ease(f);
            Assert.True(value >= previous && value <= 1, $"Ease({f}) = {value}");
            previous = value;
        }

        Assert.Equal(1, spring.Ease(1));
        Assert.Equal(spring.Ease(0.3), spring.ToEasing().Ease(0.3), 12);
    }

    [Fact]
    public void Springs_match_the_design_durations_and_bounce_below_critical_damping()
    {
        Assert.InRange(new SpringCurve(0.25, 1).Duration.TotalMilliseconds, 333, 343);
        Assert.InRange(new SpringCurve(0.35, 0.8).Duration.TotalMilliseconds, 440, 456);

        var bouncy = new SpringCurve(0.4, 0.5);
        Assert.True(Enumerable.Range(0, 100).Select(i => bouncy.Ease(i / 100.0)).Max() > 1.05);
        var overdamped = new SpringCurve(0.4, 2);
        Assert.True(overdamped.Duration > SpringCurve.Base.Duration);
        Assert.InRange(overdamped.Progress(0.2), 0, 1);

        Assert.Throws<ArgumentOutOfRangeException>(() => new SpringCurve(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpringCurve(0.4, -1));
    }

    // ---------- Rect -> transform ----------

    [Theory]
    [InlineData(0.5, 0.5, -165, -272.5)]
    [InlineData(0, 0, -190, -280)]
    [InlineData(1, 1, -140, -265)]
    public void The_flip_transform_puts_the_new_element_over_the_old_bounds(double anchorX, double anchorY, double tx, double ty)
    {
        var old = new Rect(10, 20, 100, 30);
        var layout = new Rect(200, 300, 50, 15);

        var flip = FlipTransform.Between(old, layout, anchorX, anchorY);

        Assert.Equal(new FlipTransform(tx, ty, 2, 2), flip);
        AssertRect(old, flip.Map(layout, layout, anchorX, anchorY));
        AssertRect(layout, flip.Map(layout, old, anchorX, anchorY, inverse: true));
        Assert.Equal(FlipTransform.Identity, FlipTransform.Lerp(flip, FlipTransform.Identity, 1));
        Assert.Equal(new FlipTransform(tx / 2, ty / 2, 1.5, 1.5), FlipTransform.Lerp(flip, FlipTransform.Identity, 0.5));
    }

    [Fact]
    public void Window_bounds_add_up_the_layout_and_the_transforms_of_the_element_and_its_ancestors()
    {
        var label = new Label();
        var border = new Border { Content = label };
        var root = new ContentView { Content = new Grid { border } };
        Place(root, 0, 0, 400, 800);
        Place(border, 5, 100, 300, 200);
        Place(label, 10, 30, 100, 20);

        AssertRect(new Rect(15, 130, 100, 20), SharedFlight.WindowRect(label, includeSelf: true)!.Value);

        label.TranslationX = 10;
        label.ScaleX = 2;
        border.TranslationY = 50;
        AssertRect(new Rect(-25, 180, 200, 20), SharedFlight.WindowRect(label, includeSelf: true)!.Value);
        AssertRect(new Rect(15, 180, 100, 20), SharedFlight.WindowRect(label, includeSelf: false)!.Value);
        Assert.Null(SharedFlight.WindowRect(new Label(), includeSelf: true));
    }

    // ---------- Keys, capture, matching ----------

    [Fact]
    public void Capture_takes_the_first_visible_laid_out_element_of_each_key_inside_the_root()
    {
        var hidden = Keyed("dev_1", 0, 0, 10, 10);
        hidden.IsVisible = false;
        var first = Keyed("dev_1", 20, 20, 10, 10);
        var second = Keyed("dev_1", 40, 40, 10, 10);
        var part = Keyed(" dev_1:title ", 60, 60, 30, 10);
        var notLaidOut = new Label();
        SharedFlight.SetKey(notLaidOut, "dev_2");
        var outside = Keyed("dev_3", 900, 900, 10, 10);
        var root = Root(hidden, first, second, part, notLaidOut, outside, new Label());

        var capture = SharedFlight.Capture(root);

        Assert.Equal(["dev_1", "dev_1:title"], capture.Bounds.Keys.Order(StringComparer.Ordinal));
        AssertRect(new Rect(20, 20, 10, 10), capture.Bounds["dev_1"]);
        Assert.True(capture.Age < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void An_element_inside_a_flying_element_is_planned_relative_to_it()
    {
        var oldTitle = Keyed("dev_1:title", 20, 10, 80, 20);
        var oldCard = Keyed("dev_1", 0, 0, 120, 60, new Grid { oldTitle });
        var capture = SharedFlight.Capture(Root(oldCard));
        Assert.Equal(new Rect(20, 10, 80, 20), capture.Bounds["dev_1:title"]);

        var title = Keyed("dev_1:title", 16, 16, 160, 40);
        var card = Keyed("dev_1", 0, 100, 400, 200, new Grid { title });
        var root = Root(card);

        var items = SharedFlight.Plan(capture, root);

        Assert.Equal(["dev_1", "dev_1:title"], items.Select(i => i.Key));
        var cardItem = items[0];
        var titleItem = items[1];
        AssertRect(new Rect(0, 0, 120, 60), cardItem.Start.Map(cardItem.Layout, cardItem.Layout, 0.5, 0.5));
        // What is seen at the start: the title's own transform, then the card's.
        var seen = cardItem.Start.Map(cardItem.Layout, titleItem.Start.Map(titleItem.Layout, titleItem.Layout, 0.5, 0.5), 0.5, 0.5);
        AssertRect(new Rect(20, 10, 80, 20), seen);
    }

    [Fact]
    public void Only_what_does_not_fly_fades_in()
    {
        var a = new Label();
        var b = new Label();
        var d = new Label();
        var e = new Label();
        var c = new VerticalStackLayout { d, e };
        var grid = new Grid { a, b, c };
        var root = new ContentView { Content = grid };

        Assert.Equal(new VisualElement[] { a, e }, SharedFlight.FadeTargets(root, [b, d]));
        Assert.Equal(new VisualElement[] { root }, SharedFlight.FadeTargets(root, []));
        Assert.Empty(SharedFlight.FadeTargets(root, [root]));
    }

    // ---------- Flights ----------

    [Fact]
    public void A_flight_starts_over_the_old_bounds_and_completes_at_identity()
    {
        var capture = SharedFlight.Capture(Root(Keyed("dev_1", 10, 20, 100, 30)));
        var label = Keyed("dev_1", 200, 300, 50, 15);
        var other = new Label();
        var root = Root(label, other);

        var run = SharedFlight.Fly(capture, root, TimeSpan.FromMilliseconds(200));

        Assert.Equal(["dev_1"], run.Keys);
        Assert.Equal((-165.0, -272.5, 2.0, 2.0), (label.TranslationX, label.TranslationY, label.ScaleX, label.ScaleY));
        Assert.Equal(1, label.Opacity);
        Assert.Equal(0, other.Opacity);
        var (_, length, _) = Assert.Single(_committed);
        Assert.Equal((uint)Math.Ceiling(SpringCurve.Base.Duration.TotalMilliseconds), length);

        run.Complete();

        Assert.True(run.IsCompleted);
        Assert.True(run.Completion.IsCompleted);
        Assert.Equal((0.0, 0.0, 1.0, 1.0), (label.TranslationX, label.TranslationY, label.ScaleX, label.ScaleY));
        Assert.Equal(1, other.Opacity);
    }

    [Fact]
    public void A_flight_waits_for_the_first_layout_with_the_matching_elements_hidden()
    {
        var capture = SharedFlight.Capture(Root(Keyed("dev_1", 10, 20, 100, 30)));
        var label = new Label();
        SharedFlight.SetKey(label, "dev_1");
        var root = new ContentView { Content = new Grid { label } };

        var run = SharedFlight.Fly(capture, root);

        Assert.Equal(0, label.Opacity);
        Assert.Empty(_committed);
        Place(label, 200, 300, 50, 15);
        Place(root, 0, 0, 400, 800);

        Assert.Equal(1, label.Opacity);
        Assert.Equal(2, label.ScaleX);
        Assert.Single(_committed);
        _committed[0].Finished();
        Assert.True(run.IsCompleted);
        Assert.Equal(1, label.ScaleX);
    }

    [Fact]
    public void Completing_before_the_layout_shows_the_hidden_elements_again()
    {
        var capture = SharedFlight.Capture(Root(Keyed("dev_1", 10, 20, 100, 30)));
        var label = new Label { Opacity = 0.7 };
        SharedFlight.SetKey(label, "dev_1");
        var root = new ContentView { Content = new Grid { label } };
        var run = SharedFlight.Fly(capture, root);

        run.Complete();
        Place(label, 200, 300, 50, 15);
        Place(root, 0, 0, 400, 800);

        Assert.Equal(0.7, label.Opacity);
        Assert.Equal(1, label.ScaleX);
        Assert.Empty(_committed);
    }

    [Fact]
    public void A_new_flight_on_the_same_root_completes_the_running_one()
    {
        var capture = SharedFlight.Capture(Root(Keyed("dev_1", 10, 20, 100, 30)));
        var label = Keyed("dev_1", 200, 300, 50, 15);
        var root = Root(label);
        var first = SharedFlight.Fly(capture, root);

        var second = SharedFlight.Fly(capture, root);

        Assert.True(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(2, label.ScaleX);
        SharedFlight.Complete(root);
        Assert.True(second.IsCompleted);
        Assert.Equal(1, label.ScaleX);
    }

    [Fact]
    public void Nothing_flies_with_reduced_motion_or_an_entrance_animation_or_without_a_match()
    {
        var capture = SharedFlight.Capture(Root(Keyed("dev_1", 10, 20, 100, 30)));

        Animate.ReduceMotion = true;
        var label = Keyed("dev_1", 200, 300, 50, 15);
        Assert.Empty(SharedFlight.Fly(capture, Root(label)).Keys);
        Assert.Equal(1, label.ScaleX);
        Animate.ReduceMotion = false;

        var animated = Keyed("dev_1", 200, 300, 50, 15);
        Animate.SetAppear(animated, "FadeIn");
        Assert.Empty(SharedFlight.Fly(capture, Root(animated)).Keys);

        var unmatched = Keyed("dev_2", 200, 300, 50, 15);
        var run = SharedFlight.Fly(capture, Root(unmatched));
        Assert.Empty(run.Keys);
        Assert.True(run.IsCompleted);
        Assert.Empty(_committed);
    }

    // ---------- XAML ----------

    [Fact]
    public void Xr_shared_loads_as_the_attached_key_also_bound_in_row_templates()
    {
        var loader = new XamlLoader(new ControlRegistry([]), new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);

        var result = loader.Load(Xaml.Screen(
            "<VerticalStackLayout><Image xr:Shared=\"dev_42\" /><Label xr:Shared=\"{Binding Values[open]}\" />" +
            "<CollectionView ItemsSource=\"{Binding Values[rows]}\"><CollectionView.ItemTemplate><DataTemplate>" +
            "<Label Text=\"{Binding [name]}\" xr:Shared=\"{Binding [id], StringFormat='{0}:title'}\" />" +
            "</DataTemplate></CollectionView.ItemTemplate></CollectionView></VerticalStackLayout>"));

        Assert.True(result.Success, result.Error);
        var vm = new DynamicViewModel("s", Protocol.RenderMode.Static, (_, _, _) => Task.CompletedTask);
        vm.Values.Set("open", "dev_7");
        vm.Values.Set("rows", new ValueList([Row("dev_1", "Lamp")]));
        result.View.BindingContext = vm;

        Assert.Equal(["dev_42", "dev_7"], SharedFlight.KeyedElements(result.View).Select(e => SharedFlight.GetKey(e)));
        // A row: the template's content bound to the item, as the list creates it.
        var list = (CollectionView)((VerticalStackLayout)result.View.Content).Children[2];
        var row = (Label)list.ItemTemplate.CreateContent();
        row.BindingContext = Row("dev_1", "Lamp");
        Assert.Equal("dev_1:title", SharedFlight.GetKey(row));
    }

    // ---------- XamlRView ----------

    [Fact]
    public async Task Going_to_another_screen_in_a_view_flies_the_shared_element_and_a_new_navigation_completes_it()
    {
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1, "<Grid><Label Text=\"" + id + "\" xr:Shared=\"dev_1\" /></Grid>")];
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        var list = (ContentView)view.Content;
        Layout(list, 10, 20, 100, 30);

        view.Navigate("device", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && !ReferenceEquals(c, list));
        var device = (ContentView)view.Content;
        var label = SharedFlight.KeyedElements(device).Single();
        Assert.Equal(0, label.Opacity);

        Layout(device, 200, 300, 50, 15);

        Assert.Equal((2.0, 1.0), (label.ScaleX, label.Opacity));
        Assert.Single(_committed);

        view.Navigate("list", null);
        await Wait.UntilAsync(() => view.Content is ContentView c && !ReferenceEquals(c, device));

        Assert.Equal((0.0, 1.0), (label.TranslationX, label.ScaleX));
    }

    [Fact]
    public async Task Flights_can_be_turned_off_per_host_and_follow_reduce_motion()
    {
        foreach (var configure in new Action<XamlRClientOptions>[] { o => o.SharedFlights = false, o => o.ReduceMotion = true })
        {
            await using var harness = new HostHarness(configure: configure);
            harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1, "<Grid><Label Text=\"" + id + "\" xr:Shared=\"dev_1\" /></Grid>")];
            var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
            view.Activate();
            await Wait.UntilAsync(() => view.Content is ContentView);
            var list = (ContentView)view.Content;
            Layout(list, 10, 20, 100, 30);

            view.Navigate("device", null);
            await Wait.UntilAsync(() => view.Content is ContentView c && !ReferenceEquals(c, list));
            var label = SharedFlight.KeyedElements((ContentView)view.Content).Single();

            Assert.Equal(1, label.Opacity);
            Layout((ContentView)view.Content, 200, 300, 50, 15);
            Assert.Equal(1, label.ScaleX);
        }

        Assert.Empty(_committed);
    }

    [Fact]
    public async Task A_view_activated_for_a_screen_it_has_to_build_flies_the_capture_on_that_screen_not_on_the_old_one()
    {
        // The screen is built a turn after the view asks for it (as on a device): the flight must wait for it.
        var queue = new QueueDispatcher();
        TestDispatcherSetup.Override.Value = queue;
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1, "<Grid><Label Text=\"" + id + "\" xr:Shared=\"dev_1\" /></Grid>")];
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() =>
        {
            queue.RunAll();
            return view.Content is ContentView;
        });
        var list = (ContentView)view.Content;
        Layout(list, 10, 20, 100, 30);
        view.Deactivate();
        view.ScreenId = "device";
        view.FlyFrom(SharedFlight.Capture(Root(Keyed("dev_1", 10, 20, 200, 60))));

        view.Activate();
        await Wait.UntilAsync(() =>
        {
            queue.RunAll();
            return view.Content is ContentView c && !ReferenceEquals(c, list);
        });
        var device = (ContentView)view.Content;
        Layout(device, 200, 300, 50, 15);
        queue.RunAll();

        // The flight is the new screen's, from the capture: the old screen did not fly on its way out.
        Assert.NotEmpty(_committed);
        Assert.DoesNotContain(_committed, c => ReferenceEquals(c.Root, list));
        Assert.Equal(4.0, SharedFlight.KeyedElements(device).Single().ScaleX);
        TestDispatcherSetup.Override.Value = null;
    }

    [Fact]
    public async Task A_capture_handed_to_a_view_flies_its_screen_at_once_when_it_shows_it_already()
    {
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1, "<Grid><Label Text=\"x\" xr:Shared=\"dev_1\" /></Grid>")];
        var view = new XamlRView(harness.Host, "list") { AutoActivate = false };
        view.Activate();
        await Wait.UntilAsync(() => view.Content is ContentView);
        var screen = (ContentView)view.Content;
        Layout(screen, 200, 300, 50, 15);
        var capture = SharedFlight.Capture(Root(Keyed("dev_1", 10, 20, 100, 30)));

        view.FlyFrom(capture);

        var label = SharedFlight.KeyedElements(screen).Single();
        Assert.Equal(2, label.ScaleX);
        view.Deactivate();
        Assert.Equal(1, label.ScaleX);
    }

    private static ValueBag Row(string id, string name)
    {
        var row = new ValueBag();
        row.Set("id", id);
        row.Set("name", name);
        return row;
    }

    // Lays out a loaded screen: the root fills 400x800, its Grid too, the keyed label at the given bounds.
    private static void Layout(ContentView screen, double x, double y, double width, double height)
    {
        var grid = (Grid)screen.Content;
        var label = (VisualElement)grid.Children[0];
        Place(label, x, y, width, height);
        Place(grid, 0, 0, 400, 800);
        Place(screen, 0, 0, 400, 800);
    }

    private static Label Keyed(string key, double x, double y, double width, double height)
    {
        var label = new Label();
        SharedFlight.SetKey(label, key);
        Place(label, x, y, width, height);
        return label;
    }

    private static Border Keyed(string key, double x, double y, double width, double height, View content)
    {
        var border = new Border { Content = content, StrokeThickness = 0, Padding = 0 };
        SharedFlight.SetKey(border, key);
        Place(border, x, y, width, height);
        Place((VisualElement)content, 0, 0, width, height);
        return border;
    }

    private static ContentView Root(params View[] children)
    {
        var grid = new Grid();
        foreach (var child in children)
        {
            grid.Add(child);
        }

        var root = new ContentView { Content = grid };
        Place(grid, 0, 0, 400, 800);
        Place(root, 0, 0, 400, 800);
        return root;
    }

    private static void Place(VisualElement view, double x, double y, double width, double height) =>
        ((IView)view).Arrange(new Rect(x, y, width, height));

    private static void AssertRect(Rect expected, Rect actual)
    {
        Assert.Equal(expected.X, actual.X, 6);
        Assert.Equal(expected.Y, actual.Y, 6);
        Assert.Equal(expected.Width, actual.Width, 6);
        Assert.Equal(expected.Height, actual.Height, 6);
    }
}
