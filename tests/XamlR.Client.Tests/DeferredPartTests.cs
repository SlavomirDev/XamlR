using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Rendering;
using XamlR.Client.Rules;
using XamlR.Client.Values;
using XamlR.Protocol;
using XamlR.Protocol.Messages;

namespace XamlR.Client.Tests;

/// <summary>A sheet-like control: its body is deferred and joins the page only when it opens.</summary>
[ContentProperty(nameof(Body))]
public sealed class TestSheet : ContentView
{
    public static readonly BindableProperty BodyProperty = BindableProperty.Create(nameof(Body), typeof(View), typeof(TestSheet));

    public View? Body { get => (View?)GetValue(BodyProperty); set => SetValue(BodyProperty, value); }

    public void Open() => Content = Body;
}

public sealed class TestPanel : ContentView
{
    public TestPanel() => VerticalOptions = LayoutOptions.End;
}

public class DeferredPartTests
{
    private const string Sheet =
        "<ContentView.Resources><Color x:Key=\"ink\">#FF0000</Color></ContentView.Resources>" +
        "<VerticalStackLayout><Label x:Name=\"outside\" Text=\"a\" />" +
        "<c:sheet x:Name=\"sheet\"><c:sheet.Body><VerticalStackLayout><Label x:Name=\"inner\" Text=\"{Binding [title]}\" TextColor=\"{StaticResource ink}\" />" +
        "</VerticalStackLayout></c:sheet.Body></c:sheet></VerticalStackLayout>";

    [Fact]
    public void A_deferred_body_is_built_only_when_put_on_the_page_with_its_bindings_and_the_screens_resources()
    {
        var result = CreateLoader().Load(Xaml.Screen(Sheet));
        Assert.True(result.Success, result.Error);
        result.View.BindingContext = new Dictionary<string, string> { ["title"] = "Weight" };
        var sheet = Assert.IsType<TestSheet>(result.View.FindByName("sheet"));
        var deferred = Assert.IsType<XamlR.Client.Xaml.Deferred>(sheet.Body);
        Assert.False(deferred.IsRealized);

        sheet.Open();

        Assert.True(deferred.IsRealized);
        var inner = Assert.IsType<Label>(deferred.Content!.FindByName("inner"));
        Assert.Equal("Weight", inner.Text);
        Assert.Equal(Colors.Red, inner.TextColor);
    }

    [Fact]
    public void A_rule_on_an_element_inside_a_deferred_body_waits_for_it_and_applies_when_it_is_built()
    {
        var result = CreateLoader().Load(Xaml.Screen(Sheet));
        Assert.True(result.Success, result.Error);
        var values = new ValueBag();
        var state = new ScreenState(null!, "s", RenderMode.InteractiveClient, null, new DynamicViewModel("s", RenderMode.InteractiveClient, static (_, _, _) => Task.CompletedTask), result.View);
        state.Adopt(result.Deferred);
        values["on"] = false;
        using var rules = new RulesEngine([new ScreenRule { Kind = RuleKind.Visible, Target = "inner", Expression = "Values.on" }], values, state.FindBuilt, NullLogger.Instance, state.Waiting);
        state.Rules = rules;
        var sheet = Assert.IsType<TestSheet>(result.View.FindByName("sheet"));
        var deferred = Assert.IsType<XamlR.Client.Xaml.Deferred>(sheet.Body);

        rules.Run();
        Assert.False(deferred.IsRealized);
        sheet.Open();

        var inner = Assert.IsType<Label>(state.FindByName("inner"));
        Assert.False(inner.IsVisible);
    }

    [Fact]
    public void A_body_using_a_resource_of_an_element_around_it_is_not_deferred()
    {
        var result = CreateLoader().Load(Xaml.Screen(
            "<Grid><Grid.Resources><Color x:Key=\"near\">#00FF00</Color></Grid.Resources>" +
            "<c:sheet x:Name=\"sheet\"><c:sheet.Body><Label TextColor=\"{StaticResource near}\" /></c:sheet.Body></c:sheet></Grid>"));

        Assert.True(result.Success, result.Error);
        var sheet = Assert.IsType<TestSheet>(result.View.FindByName("sheet"));
        Assert.IsType<Label>(sheet.Body);
    }

    [Fact]
    public void Implicit_content_of_a_deferred_content_property_is_deferred_too()
    {
        var result = CreateLoader().Load(Xaml.Screen("<c:sheet x:Name=\"sheet\"><Label x:Name=\"inner\" Text=\"b\" /></c:sheet>"));

        Assert.True(result.Success, result.Error);
        var sheet = Assert.IsType<TestSheet>(result.View.FindByName("sheet"));
        Assert.IsType<XamlR.Client.Xaml.Deferred>(sheet.Body);
        sheet.Open();
        Assert.Equal("b", Assert.IsType<Label>(((XamlR.Client.Xaml.Deferred)sheet.Body!).Content!.FindByName("inner")).Text);
    }

    [Fact]
    public void An_element_a_visible_rule_hides_is_built_when_the_rule_shows_it_and_keeps_its_place()
    {
        var result = CreateLoader().Load(Xaml.Screen(
            "<Grid RowDefinitions=\"Auto,Auto\"><Label x:Name=\"top\" Text=\"a\" />" +
            "<VerticalStackLayout x:Name=\"week\" Grid.Row=\"1\"><Label x:Name=\"inside\" Text=\"b\" />" + string.Concat(Enumerable.Repeat("<Label Text=\"c\" />", 12)) + "</VerticalStackLayout></Grid>"),
            new HashSet<string>(["week"]));
        Assert.True(result.Success, result.Error);
        var values = new ValueBag();
        var state = new ScreenState(null!, "s", RenderMode.InteractiveClient, null, new DynamicViewModel("s", RenderMode.InteractiveClient, static (_, _, _) => Task.CompletedTask), result.View);
        state.Adopt(result.Deferred);
        values["view"] = "month";
        using var rules = new RulesEngine([new ScreenRule { Kind = RuleKind.Visible, Target = "week", Expression = "Values.view == 'week'" }], values, state.FindBuilt, NullLogger.Instance, state.Waiting);
        state.Rules = rules;

        rules.Run();
        var standIn = Assert.IsType<XamlR.Client.Xaml.Deferred>(state.FindBuilt("week"));
        Assert.False(standIn.IsVisible);
        Assert.False(standIn.IsRealized);
        Assert.Equal(1, Grid.GetRow(standIn));

        values["view"] = "week";

        Assert.True(standIn.IsVisible);
        Assert.Equal("b", Assert.IsType<Label>(state.FindBuilt("inside")).Text);
    }

    [Fact]
    public void A_part_shown_while_a_screen_is_built_ahead_waits_in_the_queue_and_is_built_before_the_screen_is_shown()
    {
        var result = CreateLoader().Load(Xaml.Screen(
            "<VerticalStackLayout><VerticalStackLayout x:Name=\"week\"><Label x:Name=\"inside\" Text=\"b\" />" + string.Concat(Enumerable.Repeat("<Label Text=\"c\" />", 12)) + "</VerticalStackLayout></VerticalStackLayout>"),
            new HashSet<string>(["week"]));
        Assert.True(result.Success, result.Error);
        var values = new ValueBag();
        var state = new ScreenState(null!, "s", RenderMode.InteractiveClient, null, new DynamicViewModel("s", RenderMode.InteractiveClient, static (_, _, _) => Task.CompletedTask), result.View);
        state.Adopt(result.Deferred);
        values["on"] = true;
        using var rules = new RulesEngine([new ScreenRule { Kind = RuleKind.Visible, Target = "week", Expression = "Values.on" }], values, state.FindBuilt, NullLogger.Instance, state.Waiting);
        state.Rules = rules;
        var queued = new List<XamlR.Client.Xaml.Deferred>();

        using (XamlR.Client.Xaml.Deferred.Hold(queued))
        {
            rules.Run();
        }

        var standIn = Assert.Single(queued);
        Assert.False(standIn.IsRealized);
        state.Queued.AddRange(queued);
        state.BuildQueued();
        Assert.Equal("b", Assert.IsType<Label>(state.FindBuilt("inside")).Text);
    }

    [Fact]
    public void An_element_whose_name_is_used_elsewhere_stays_in_place()
    {
        var result = CreateLoader().Load(Xaml.Screen(
            "<Grid><ScrollView x:Name=\"page\"><Label Text=\"a\" /></ScrollView><Label xr:Scroll.Source=\"page\" /></Grid>"),
            new HashSet<string>(["page"]));

        Assert.True(result.Success, result.Error);
        Assert.IsType<ScrollView>(result.View.FindByName("page"));
    }

    private static string Twelve => string.Concat(Enumerable.Repeat("<Label Text=\"c\" />", 12));

    [Fact]
    public void An_element_with_its_own_animation_or_touch_passing_stays_in_place_and_a_cut_one_hands_its_frame_to_the_stand_in()
    {
        var result = CreateLoader().Load(Xaml.Screen(
            "<Grid><VerticalStackLayout x:Name=\"anim\" xr:Animate.Appear=\"FadeIn(ms=200)\">" + Twelve + "</VerticalStackLayout>" +
            "<VerticalStackLayout x:Name=\"pass\" InputTransparent=\"True\">" + Twelve + "</VerticalStackLayout>" +
            "<VerticalStackLayout x:Name=\"over\" ZIndex=\"5\" Margin=\"4,8,4,8\" HorizontalOptions=\"End\">" + Twelve + "</VerticalStackLayout></Grid>"),
            new HashSet<string>(["anim", "pass", "over"]));

        Assert.True(result.Success, result.Error);
        Assert.IsType<VerticalStackLayout>(result.View.FindByName("anim"));
        Assert.IsType<VerticalStackLayout>(result.View.FindByName("pass"));
        var standIn = Assert.IsType<XamlR.Client.Xaml.Deferred>(result.View.FindByName("over"));
        Assert.Equal((5, new Thickness(4, 8, 4, 8), LayoutOptions.End), (standIn.ZIndex, standIn.Margin, standIn.HorizontalOptions));
    }

    [Fact]
    public void A_body_whose_names_are_used_outside_it_or_that_uses_names_from_outside_is_not_deferred()
    {
        var result = CreateLoader().Load(Xaml.Screen(
            "<Grid><Label xr:Scroll.Source=\"inner\" /><ScrollView x:Name=\"page\"><Label /></ScrollView>" +
            "<c:sheet x:Name=\"a\"><c:sheet.Body><ScrollView x:Name=\"inner\"><Label /></ScrollView></c:sheet.Body></c:sheet>" +
            "<c:sheet x:Name=\"b\"><c:sheet.Body><Label xr:Scroll.Source=\"page\" /></c:sheet.Body></c:sheet>" +
            "<c:sheet x:Name=\"c\"><c:sheet.Body><Label Text=\"plain\" /></c:sheet.Body></c:sheet></Grid>"));

        Assert.True(result.Success, result.Error);
        Assert.IsType<ScrollView>(((TestSheet)result.View.FindByName("a")).Body);
        Assert.IsType<Label>(((TestSheet)result.View.FindByName("b")).Body);
        Assert.IsType<XamlR.Client.Xaml.Deferred>(((TestSheet)result.View.FindByName("c")).Body);
    }

    [Fact]
    public void A_name_inside_a_part_inside_a_part_is_found_by_building_both()
    {
        var result = CreateLoader().Load(Xaml.Screen(
            "<c:sheet x:Name=\"outer\"><c:sheet.Body><VerticalStackLayout><c:sheet x:Name=\"inner\"><c:sheet.Body><Label x:Name=\"deep\" Text=\"d\" /></c:sheet.Body></c:sheet></VerticalStackLayout></c:sheet.Body></c:sheet>"));
        Assert.True(result.Success, result.Error);
        var state = new ScreenState(null!, "s", RenderMode.InteractiveClient, null, new DynamicViewModel("s", RenderMode.InteractiveClient, static (_, _, _) => Task.CompletedTask), result.View);
        state.Adopt(result.Deferred);

        Assert.Equal("d", Assert.IsType<Label>(state.FindByName("deep")).Text);
    }

    /// <summary>A panel that places itself at the bottom in its own code: the XAML says nothing of it.</summary>
    [Fact]
    public void The_stand_in_of_an_element_that_places_itself_takes_no_touches_and_the_element_hears_the_rule()
    {
        var result = CreateLoader().Load(Xaml.Screen("<Grid><c:panel x:Name=\"panel\"><VerticalStackLayout>" + Twelve + "</VerticalStackLayout></c:panel></Grid>"), new HashSet<string>(["panel"]));
        Assert.True(result.Success, result.Error);
        var standIn = Assert.IsType<XamlR.Client.Xaml.Deferred>(result.View.FindByName("panel"));

        standIn.IsVisible = true;

        var wrapper = Assert.IsAssignableFrom<Layout>(standIn.Content);
        var panel = Assert.IsType<TestPanel>(wrapper[0]);
        Assert.All(new Layout[] { standIn, wrapper }, static l => Assert.Equal((true, false), (l.InputTransparent, l.CascadeInputTransparent)));
        Assert.False(panel.InputTransparent);
        Assert.True(panel.IsVisible);

        standIn.IsVisible = false;
        Assert.False(panel.IsVisible);
        standIn.IsVisible = true;
        Assert.True(panel.IsVisible);
    }

    private static XamlLoader CreateLoader() => new(
        new ControlRegistry([ControlRegistration.Create<TestSheet>("sheet", d => d.Deferred(nameof(TestSheet.Body))), ControlRegistration.Create<TestPanel>("panel")]),
        new XamlRClientOptions(),
        NullLogger<XamlLoader>.Instance);
}
