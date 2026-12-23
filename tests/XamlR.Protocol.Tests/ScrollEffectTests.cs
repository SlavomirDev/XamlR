using XamlR.Protocol.Animation;
using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Tests;

public class ScrollEffectTests
{
    private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\"";

    private const string Picture = "Scale(0..216: 0% 1.14, 45% 1) & TranslateY(0..216: 45% -34, 100% -120) & Opacity(0..216: 45% 1, 62% 0.9, 100% 0)";

    private static string Wrap(string body) => $"<ContentView {Ns}>{body}</ContentView>";

    [Fact]
    public void An_effect_has_a_track_per_property_with_its_range_and_stops()
    {
        var effect = ScrollEffect.Parse(Picture);

        Assert.Equal([ScrollEffectProperty.Scale, ScrollEffectProperty.TranslateY, ScrollEffectProperty.Opacity], effect.Tracks.Select(t => t.Property));
        var scale = effect.Track(ScrollEffectProperty.Scale)!;
        Assert.Equal(0, scale.From);
        Assert.Equal(216, scale.To);
        Assert.Equal([0, 0.45], scale.Stops.Select(s => s.At));
        Assert.Null(effect.Track(ScrollEffectProperty.TranslateX));
        Assert.Equal("Opacity(0..216: 45% 1, 62% 0.9, 100% 0)", effect.Track(ScrollEffectProperty.Opacity)!.ToString());
    }

    [Theory]
    [InlineData(-40, 1.14)]
    [InlineData(0, 1.14)]
    [InlineData(48.6, 1.07)]
    [InlineData(97.2, 1)]
    [InlineData(150, 1)]
    [InlineData(400, 1)]
    public void Scale_goes_through_its_stops_and_keeps_the_resting_value_after_the_last(double offset, double scale) =>
        Assert.Equal(scale, ScrollEffect.Parse(Picture).Track(ScrollEffectProperty.Scale)!.ValueAt(offset, 1), 3);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(48.6, -17)]
    [InlineData(97.2, -34)]
    [InlineData(156.6, -77)]
    [InlineData(216, -120)]
    [InlineData(1000, -120)]
    public void A_missing_first_stop_starts_from_the_resting_value(double offset, double y) =>
        Assert.Equal(y, ScrollEffect.Parse(Picture).Track(ScrollEffectProperty.TranslateY)!.ValueAt(offset, 0), 3);

    [Fact]
    public void A_missing_last_stop_ends_at_the_resting_value_and_ranges_may_start_later()
    {
        var header = ScrollEffect.Parse("Opacity(160..216: 100% 1)").Tracks[0];
        Assert.Equal(0, header.ValueAt(0, 0));
        Assert.Equal(0, header.ValueAt(160, 0));
        Assert.Equal(0.5, header.ValueAt(188, 0), 3);
        Assert.Equal(1, header.ValueAt(300, 0));

        var title = ScrollEffect.Parse("opacity(30..96: 100% 0)").Tracks[0];
        Assert.Equal(1, title.ValueAt(10, 1));
        Assert.Equal(0.5, title.ValueAt(63, 1), 3);
        Assert.Equal(0, title.ValueAt(96, 1));

        var back = ScrollEffect.Parse("TranslateX(0..100: 50% 40)").Tracks[0];
        Assert.Equal(40, back.ValueAt(50, 0));
        Assert.Equal(20, back.ValueAt(75, 0), 3);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("Rotate(0..10: 0% 1)", "not a property")]
    [InlineData("Opacity(10..10: 0% 1)", "must go up")]
    [InlineData("Opacity(-1..10: 0% 1)", "must go up")]
    [InlineData("Opacity(0..200000: 0% 1)", "must go up")]
    [InlineData("Opacity(0..10: 50% 1, 40% 0)", "must go up")]
    [InlineData("Opacity(0..10: 120% 1)", "outside 0%..100%")]
    [InlineData("Opacity(0..10: 0% 2)", "outside 0..1")]
    [InlineData("Scale(0..10: 0% 11)", "outside 0..10")]
    [InlineData("TranslateY(0..10: 0% 20000)", "outside -10000..10000")]
    [InlineData("Opacity(0..10: 0% 1) & Opacity(20..30: 0% 0)", "driven twice")]
    [InlineData("Opacity(0..10 0% 1)", "Expected ':'")]
    [InlineData("Opacity(0..10: 0% 1", "Expected ')'")]
    [InlineData("Opacity(0..10: 0% 1) Scale(0..1: 0% 1)", "Unexpected")]
    [InlineData("Opacity(0..10: 0 1)", "Expected '%'")]
    public void Wrong_effects_are_refused_with_a_reason(string text, string reason)
    {
        Assert.False(ScrollEffect.TryParse(text, out var effect, out var error));
        Assert.Null(effect);
        Assert.Contains(reason, error, StringComparison.Ordinal);
    }

    [Fact]
    public void An_effect_has_limits()
    {
        Assert.False(ScrollEffect.TryParse(new string(' ', ScrollEffect.MaxLength) + "Opacity(0..1: 0% 1)", out _, out _));
        var stops = string.Join(", ", Enumerable.Range(0, ScrollEffect.MaxStops + 1).Select(i => $"{i * 10}% 1"));
        Assert.False(ScrollEffect.TryParse($"Opacity(0..100: {stops})", out _, out var error));
        Assert.Contains("limit", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-20, 0)]
    [InlineData(30, 0)]
    [InlineData(60, 100)]
    [InlineData(140, 100)]
    [InlineData(170, 216)]
    [InlineData(260, 216)]
    [InlineData(274, 216)]
    public void Released_near_a_point_the_scroller_stops_on_it(double rest, double point) =>
        Assert.Equal(point, ScrollSnap.Parse("0, 100, 216").Target(rest));

    [Theory]
    [InlineData(275)]
    [InlineData(620)]
    public void Beyond_the_last_point_the_scroller_goes_on_freely(double rest) =>
        Assert.Null(ScrollSnap.Parse("0, 100, 216").Target(rest));

    [Fact]
    public void A_single_point_catches_within_its_reach()
    {
        var snap = ScrollSnap.Parse("0");
        Assert.Equal(0, snap.Target(ScrollSnap.SingleReach));
        Assert.Null(snap.Target(ScrollSnap.SingleReach + 1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0, a")]
    [InlineData("100, 50")]
    [InlineData("0, 0")]
    [InlineData("-5")]
    [InlineData("0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16")]
    public void Wrong_snap_points_are_refused(string text) => Assert.False(ScrollSnap.TryParse(text, out _, out _));

    [Fact]
    public void The_scroll_attributes_are_allowed_and_a_whole_screen_lints_clean()
    {
        var xaml = Wrap(
            "<Grid><Grid x:Name=\"art\" AnchorY=\"0\" xr:Scroll.Source=\"page\" xr:Scroll.Effect=\"" + Picture.Replace("&", "&amp;", StringComparison.Ordinal) + "\" />" +
            "<ScrollView x:Name=\"page\" xr:Scroll.Snap=\"0, 100, 216\"><Label Text=\"x\" /></ScrollView>" +
            "<Label Opacity=\"0\" xr:Scroll.Source=\"page\" xr:Scroll.Effect=\"Opacity(160..216: 100% 1)\" />" +
            "<CollectionView x:Name=\"list\" /><BoxView xr:Scroll.Source=\"list\" xr:Scroll.Effect=\"TranslateY(0..50: 100% -10)\" /></Grid>");

        Assert.True(XamlSanitizer.Default.Sanitize(xaml).IsSafe);
        var report = XamlLinter.Validate(xaml);
        Assert.True(report.IsValid);
        Assert.Empty(report.Diagnostics);
    }

    [Theory]
    [InlineData("<Label xr:Scroll.Source=\"page\" xr:Scroll.Effect=\"Opacity(0..1: 0% 5)\" /><ScrollView x:Name=\"page\" />", "lint/scroll-effect", DiagnosticSeverity.Error)]
    [InlineData("<ScrollView x:Name=\"page\" xr:Scroll.Snap=\"9, 3\" />", "lint/scroll-snap", DiagnosticSeverity.Error)]
    [InlineData("<Label xr:Scroll.Source=\"pa ge\" xr:Scroll.Effect=\"Opacity(0..1: 0% 1)\" />", "lint/scroll-source", DiagnosticSeverity.Error)]
    [InlineData("<Label xr:Scroll.Source=\"nowhere\" xr:Scroll.Effect=\"Opacity(0..1: 0% 1)\" />", "lint/scroll-source", DiagnosticSeverity.Warning)]
    [InlineData("<Label x:Name=\"title\" xr:Scroll.Source=\"title\" xr:Scroll.Effect=\"Opacity(0..1: 0% 1)\" />", "lint/scroll-source", DiagnosticSeverity.Warning)]
    [InlineData("<Label xr:Scroll.Effect=\"Opacity(0..1: 0% 1)\" />", "lint/scroll-effect-without-source", DiagnosticSeverity.Warning)]
    [InlineData("<Label xr:Scroll.Source=\"page\" /><ScrollView x:Name=\"page\" />", "lint/scroll-source-without-effect", DiagnosticSeverity.Warning)]
    [InlineData("<CollectionView xr:Scroll.Snap=\"0, 100\" />", "lint/scroll-snap-target", DiagnosticSeverity.Warning)]
    [InlineData("<ScrollView xr:Scroll.Pull=\"far\" xr:Action.Name=\"local.set\" />", "lint/scroll-pull", DiagnosticSeverity.Error)]
    [InlineData("<CollectionView xr:Scroll.Pull=\"60\" />", "lint/scroll-pull-target", DiagnosticSeverity.Warning)]
    [InlineData("<ScrollView xr:Scroll.Pull=\"60\" />", "lint/scroll-pull-without-action", DiagnosticSeverity.Warning)]
    public void The_linter_names_scroll_mistakes(string body, string code, DiagnosticSeverity severity)
    {
        var report = XamlLinter.Validate(Wrap("<Grid>" + body + "</Grid>"));
        Assert.Contains(report.Diagnostics, d => d.Code == code && d.Severity == severity);
    }

    [Fact]
    public void A_scroller_inside_a_template_is_not_found_by_the_screen()
    {
        var report = XamlLinter.Validate(Wrap(
            "<Grid><Label xr:Scroll.Source=\"inner\" xr:Scroll.Effect=\"Opacity(0..1: 0% 1)\" /><CollectionView><CollectionView.ItemTemplate><DataTemplate>" +
            "<ScrollView x:Name=\"inner\" /></DataTemplate></CollectionView.ItemTemplate></CollectionView></Grid>"));
        Assert.Contains(report.Diagnostics, d => d.Code == "lint/scroll-source" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void A_client_before_one_point_four_gets_the_page_without_its_pull()
    {
        var xaml = XamlSanitizer.Default.Sanitize(Wrap("<ScrollView x:Name=\"page\" xr:Scroll.Snap=\"0, 100\" xr:Scroll.Pull=\"60\" xr:Action.Name=\"local.set\" />")).Xaml!;

        Assert.Contains("Scroll.Pull", XamlDialect.ForClient(xaml, "1.4"), StringComparison.Ordinal);
        var older = XamlDialect.ForClient(xaml, "1.3");
        Assert.DoesNotContain("Scroll.Pull", older, StringComparison.Ordinal);
        Assert.Contains("Scroll.Snap", older, StringComparison.Ordinal);
    }

    [Fact]
    public void Scroll_attributes_are_decorative_since_one_point_three()
    {
        var xaml = XamlSanitizer.Default.Sanitize(Wrap(
            "<Grid><Label Text=\"t\" xr:Shared=\"a\" xr:Scroll.Source=\"page\" xr:Scroll.Effect=\"Opacity(0..1: 0% 1)\" />" +
            "<ScrollView x:Name=\"page\" xr:Scroll.Snap=\"0, 100\" /></Grid>")).Xaml!;

        Assert.Same(xaml, XamlDialect.ForClient(xaml, "1.3"));
        var older = XamlDialect.ForClient(xaml, "1.2");
        Assert.DoesNotContain("Scroll.", older, StringComparison.Ordinal);
        Assert.Contains("xr:Shared=\"a\"", older, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"page\"", older, StringComparison.Ordinal);
        var oldest = XamlDialect.ForClient(xaml, "1.1");
        Assert.DoesNotContain("Scroll.", oldest, StringComparison.Ordinal);
        Assert.DoesNotContain("Shared", oldest, StringComparison.Ordinal);
        Assert.Equal("1.1", XamlDialect.DefaultRequired);
    }
}
