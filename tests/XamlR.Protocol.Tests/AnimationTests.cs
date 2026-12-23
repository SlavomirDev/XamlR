using XamlR.Protocol.Animation;
using XamlR.Protocol.Authoring;
using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Tests;

public class AnimationTests
{
    private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\"";

    private static string Wrap(string body, string attributes = "") => $"<ContentView {Ns} {attributes}>{body}</ContentView>";

    private static AnimationStep Step(AnimationNode node) => Assert.IsType<AnimationStep>(node);

    [Fact]
    public void Parse_ParallelGroup()
    {
        var spec = AnimationSpec.Parse("FadeIn(ms=200) & SlideIn(Up, 24, ms=300, ease=CubicOut)");
        var group = Assert.Single(spec.Root.Groups);
        Assert.Equal(2, group.Items.Count);
        var fade = Step(group.Items[0].Body);
        Assert.Equal((AnimationStepKind.FadeIn, 200, 0, (AnimationEasing?)null), (fade.Kind, fade.StepDurationMs, fade.DelayMs, fade.Easing));
        Assert.Empty(fade.Values);
        var slide = Step(group.Items[1].Body);
        Assert.Equal((AnimationStepKind.SlideIn, SlideDirection.Up, 300, AnimationEasing.CubicOut), (slide.Kind, slide.Direction!.Value, slide.StepDurationMs, slide.Easing!.Value));
        Assert.Equal([24.0], slide.Values);
        Assert.Equal(300, spec.TotalDurationMs);
        Assert.Equal(2, spec.ExpandedStepCount);
        Assert.False(spec.HasForever);
        Assert.Equal("FadeIn(ms=200) & SlideIn(Up, 24, ms=300, ease=CubicOut)", spec.ToString());
    }

    [Fact]
    public void Parse_RepeatsSequencesAndForever()
    {
        var shake = AnimationSpec.Parse("Shake x2");
        Assert.Equal(2, shake.Root.Groups[0].Items[0].Count);
        Assert.Equal((2, 500), (shake.ExpandedStepCount, shake.TotalDurationMs));

        var nested = AnimationSpec.Parse("(Scale(0.95, 1, ms=120) then Pulse) x3");
        var repeat = nested.Root.Groups[0].Items[0];
        Assert.Equal(3, repeat.Count);
        var inner = Assert.IsType<AnimationSequence>(repeat.Body);
        Assert.Equal(2, inner.Groups.Count);
        Assert.Equal([0.95, 1.0], Step(inner.Groups[0].Items[0].Body).Values);
        Assert.Equal((6, 1110), (nested.ExpandedStepCount, nested.TotalDurationMs));

        var sequence = AnimationSpec.Parse("FadeIn then Wait(1500) then FadeOut");
        Assert.Equal(3, sequence.Root.Groups.Count);
        Assert.Equal(1500, Step(sequence.Root.Groups[1].Items[0].Body).StepDurationMs);
        Assert.Equal(2000, sequence.TotalDurationMs);

        var spinner = AnimationSpec.Parse("Rotate(360, ms=1000, ease=Linear) forever");
        Assert.True(spinner.HasForever);
        Assert.True(spinner.Root.Groups[0].Items[0].Forever);
        Assert.Equal(1000, spinner.TotalDurationMs);

        var mixed = AnimationSpec.Parse("FadeIn then Rotate(360, ms=800) forever & Pulse");
        Assert.True(mixed.HasForever);
        Assert.False(mixed.Root.Groups[1].Items[1].Forever);
    }

    [Theory]
    [InlineData("fadein THEN shake X 3")]
    [InlineData("FADEIN then Shake x3")]
    [InlineData("FadeIn then Shake X3")]
    [InlineData("  FadeIn\n then\tShake  x  3  ")]
    public void Parse_IsCaseAndWhitespaceInsensitive(string text)
    {
        var spec = AnimationSpec.Parse(text);
        Assert.Equal(AnimationStepKind.Shake, Step(spec.Root.Groups[1].Items[0].Body).Kind);
        Assert.Equal(3, spec.Root.Groups[1].Items[0].Count);
    }

    [Fact]
    public void Parse_DefaultsAreResolved()
    {
        var slide = Step(AnimationSpec.Parse("SlideOut(left, delay=100)").Root.Groups[0].Items[0].Body);
        Assert.Equal(SlideDirection.Left, slide.Direction);
        Assert.Equal([AnimationSpec.DefaultSlideDistance], slide.Values);
        Assert.Equal((AnimationSpec.DefaultDurationMs, 100, AnimationSpec.DefaultDurationMs + 100), (slide.StepDurationMs, slide.DelayMs, slide.DurationMs));
        Assert.Equal(300, Step(AnimationSpec.Parse("Wait(ms=300)").Root.Groups[0].Items[0].Body).StepDurationMs);
        Assert.Equal(0, Step(AnimationSpec.Parse("FadeIn(ms=0)").Root.Groups[0].Items[0].Body).StepDurationMs);
        Assert.Equal([-0.5], Step(AnimationSpec.Parse("FadeTo(.5) then Rotate(-.5)").Root.Groups[1].Items[0].Body).Values);
    }

    [Theory]
    [InlineData("FadeIn")]
    [InlineData("FadeOut()")]
    [InlineData("FadeTo(0.5)")]
    [InlineData("SlideIn(Down)")]
    [InlineData("SlideOut(Right, 100)")]
    [InlineData("TranslateTo(-10, 20.5)")]
    [InlineData("ScaleTo(1.2)")]
    [InlineData("Scale(0, 10)")]
    [InlineData("RotateTo(-3600)")]
    [InlineData("Rotate(3600)")]
    [InlineData("Pulse")]
    [InlineData("Shake(ms=400, ease=SpringOut)")]
    [InlineData("Bounce(delay=5000, ms=5000)")]
    [InlineData("Wait(0)")]
    [InlineData("((((FadeIn))))")]
    [InlineData("FadeIn(ms=0) x20 then FadeIn(ms=0) x12")]
    [InlineData("Wait(5000) then Wait(5000)")]
    [InlineData("Rotate(360) forever & FadeIn")]
    [InlineData("(Pulse then Shake) forever")]
    public void Parse_Valid(string text)
    {
        Assert.True(AnimationSpec.TryParse(text, out var spec, out var error), error);
        Assert.NotNull(spec);
        Assert.True(spec.ExpandedStepCount <= AnimationSpec.MaxSteps);
        Assert.True(spec.TotalDurationMs <= AnimationSpec.MaxTotalDurationMs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Unknown")]
    [InlineData("Fade In")]
    [InlineData("FadeIn then")]
    [InlineData("then FadeIn")]
    [InlineData("FadeIn &")]
    [InlineData("& FadeIn")]
    [InlineData("FadeIn FadeOut")]
    [InlineData("FadeIn(")]
    [InlineData("FadeIn)")]
    [InlineData("FadeIn,")]
    [InlineData("()")]
    [InlineData("(FadeIn")]
    [InlineData("FadeTo")]
    [InlineData("FadeTo()")]
    [InlineData("FadeTo(2)")]
    [InlineData("FadeTo(-0.1)")]
    [InlineData("FadeTo(Up)")]
    [InlineData("FadeTo(1e3)")]
    [InlineData("SlideIn")]
    [InlineData("SlideIn(Sideways)")]
    [InlineData("SlideIn(5)")]
    [InlineData("SlideIn(Up, 3000)")]
    [InlineData("SlideIn(Up, 1, 2)")]
    [InlineData("SlideIn(Up, Down)")]
    [InlineData("TranslateTo(1)")]
    [InlineData("TranslateTo(1, 9999)")]
    [InlineData("ScaleTo(11)")]
    [InlineData("Scale(1)")]
    [InlineData("Rotate(4000)")]
    [InlineData("FadeIn(1)")]
    [InlineData("Pulse(ms=)")]
    [InlineData("Pulse(ms)")]
    [InlineData("FadeIn(ms=5001)")]
    [InlineData("FadeIn(ms=-1)")]
    [InlineData("FadeIn(ms=1.5)")]
    [InlineData("FadeIn(ms=Fast)")]
    [InlineData("FadeIn(delay=6000)")]
    [InlineData("FadeIn(ease=Wobble)")]
    [InlineData("FadeIn(ease=5)")]
    [InlineData("FadeIn(speed=2)")]
    [InlineData("FadeIn(ms=1, ms=2)")]
    [InlineData("FadeIn(MS=1, ms=2)")]
    [InlineData("SlideIn(ms=100, Up)")]
    [InlineData("FadeIn(ms=99999999)")]
    [InlineData("FadeIn(ms=1.2.3)")]
    [InlineData("Wait")]
    [InlineData("Wait()")]
    [InlineData("Wait(100, ms=200)")]
    [InlineData("Wait(6000)")]
    [InlineData("Wait(Up)")]
    [InlineData("Shake x0")]
    [InlineData("Shake x21")]
    [InlineData("Shake x")]
    [InlineData("Shake x -1")]
    [InlineData("Shake x1.5")]
    [InlineData("Shake x2 x3")]
    [InlineData("Shake forever then FadeIn")]
    [InlineData("Shake forever forever")]
    [InlineData("(Shake forever) x2")]
    [InlineData("(Shake forever)")]
    [InlineData("FadeIn(ms=0) forever")]
    [InlineData("Wait(50) forever")]
    [InlineData("@cardIn")]
    [InlineData("FadeIn then @x")]
    [InlineData("FadeIn; FadeOut")]
    [InlineData("FadeIn | FadeOut")]
    [InlineData("FadeIn + FadeOut")]
    [InlineData("FädeÏn")]
    [InlineData("FadeIn{x:Static A.B}")]
    [InlineData("(((((FadeIn)))))")]
    [InlineData("FadeIn(ms=0) x20 then FadeIn(ms=0) x13")]
    [InlineData("(FadeIn(ms=0) x20) x20")]
    [InlineData("((((Wait(5000, delay=5000) x20) x20) x20) x20) then ((((Wait(5000, delay=5000) x20) x20) x20) x20)")]
    [InlineData("Wait(5000) then Wait(5000) then FadeIn(ms=1)")]
    [InlineData("Wait(5000, delay=5000) then Wait(1)")]
    public void Parse_Invalid(string? text)
    {
        Assert.False(AnimationSpec.TryParse(text, out var spec, out var error));
        Assert.Null(spec);
        Assert.False(string.IsNullOrWhiteSpace(error));
        if (text is not null)
        {
            Assert.Throws<AnimationSpecException>(() => AnimationSpec.Parse(text));
        }
    }

    [Fact]
    public void Parse_LengthAndTokenLimits()
    {
        Assert.False(AnimationSpec.TryParse(new string(' ', AnimationSpec.MaxLength) + "F", out _, out var error));
        Assert.Contains("longer", error, StringComparison.Ordinal);
        Assert.False(AnimationSpec.TryParse(string.Concat(Enumerable.Repeat("Pulse&", 130)) + "Pulse", out _, out error));
        Assert.Contains("tokens", error, StringComparison.Ordinal);
        Assert.False(AnimationSpec.TryParse("(FadeIn(ms=0) x20) x20", out _, out error));
        Assert.Contains("steps", error, StringComparison.Ordinal);
        Assert.False(AnimationSpec.TryParse("Wait(5000) then Wait(5000) then Wait(1)", out _, out error));
        Assert.Contains("10000", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Catalogue()
    {
        Assert.Equal(14, AnimationSpec.StepNames.Count);
        Assert.Equal(AnimationSpec.StepNames.OrderBy(n => n, StringComparer.Ordinal), AnimationSpec.StepSignatures.Keys.OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(11, AnimationSpec.EasingNames.Count);
        Assert.Equal(["Up", "Down", "Left", "Right"], AnimationSpec.DirectionNames);
        Assert.Equal(["ms", "delay", "ease"], AnimationSpec.NamedArguments);
        Assert.Equal(4, AnimationSpec.SpecAttributes.Count);
        Assert.Equal(7, AnimationSpec.Attributes.Count);
        Assert.All(AnimationSpec.SpecAttributes, a => Assert.Contains(a, AnimationSpec.Attributes));
        Assert.All(AnimationSpec.Attributes, a => Assert.Contains(a, XamlSanitizerOptions.DefaultXamlRAttributes));
        foreach (var easing in AnimationSpec.EasingNames)
        {
            Assert.True(AnimationSpec.TryParseEasing(easing.ToLowerInvariant(), out var parsed));
            Assert.Equal(easing, parsed.ToString());
        }

        Assert.False(AnimationSpec.TryParseEasing("Wobble", out _));
        Assert.False(AnimationSpec.TryParseEasing(null, out _));
        Assert.False(AnimationSpec.TryParseEasing(" ", out _));
        Assert.Equal("m", new AnimationSpecException("m").Message);
    }

    [Fact]
    public void Fuzz_OnlyAnimationSpecExceptionEscapes()
    {
        string[] alphabet = ["FadeIn", "SlideIn", "Up", "Wait", "Rotate", "(", ")", ",", "=", "&", " then ", " forever", " x", "2", "20", "21", "-1", ".5", "ms", "delay", "ease", "Linear", "5000", "@", "x3", " "];
        var random = new Random(16);
        var parsed = 0;
        for (var i = 0; i < 20000; i++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 16)).Select(_ => alphabet[random.Next(alphabet.Length)]));
            try
            {
                var spec = AnimationSpec.Parse(text);
                parsed++;
                Assert.InRange(spec.ExpandedStepCount, 1, AnimationSpec.MaxSteps);
                Assert.InRange(spec.TotalDurationMs, 0, AnimationSpec.MaxTotalDurationMs);
            }
            catch (AnimationSpecException)
            {
            }
        }

        Assert.True(parsed > 50, $"Fuzzer parsed only {parsed}.");
    }

    [Fact]
    public void Sanitizer_AllowsAnimationAttributesAndReorder()
    {
        var xaml = Wrap("<CollectionView CanReorderItems=\"True\" xr:Action.Name=\"list.reordered\"><CollectionView.ItemTemplate><DataTemplate><Border xr:Animate.Appear=\"FadeIn &amp; SlideIn(Up, 24)\" xr:Animate.Disappear=\"FadeOut\" xr:Animate.Tap=\"Pulse\" xr:Animate.OnChange=\"Shake\" xr:Animate.When=\"{Binding Values[total]}\" xr:Animate.Easing=\"CubicOut\" xr:Animate.Delay=\"100\" /></DataTemplate></CollectionView.ItemTemplate></CollectionView>");
        var result = XamlSanitizer.Default.Sanitize(xaml);
        Assert.True(result.IsSafe, result.ToString());

        Assert.Contains(XamlSanitizer.Default.Sanitize(Wrap("<Label xr:Animate.Appear=\"{x:Static A.B}\" />")).Violations, v => v.Rule == "markup");
        Assert.Contains(XamlSanitizer.Default.Sanitize(Wrap("<Label xr:Animate.Script=\"x\" />")).Violations, v => v.Rule == "xr-attribute");
        Assert.Contains(XamlSanitizer.Default.Sanitize(Wrap("<Label xr:Animate.When=\"{x:Reference a}\" />")).Violations, v => v.Rule == "markup");
    }

    [Fact]
    public void Dialect_IsOnePointFive_and_screens_still_require_OnePointOne()
    {
        Assert.Equal("1.5", XamlDialect.Version);
        Assert.Equal("1.1", XamlDialect.DefaultRequired);
        Assert.True(XamlDialect.Satisfies("1.0", XamlDialect.Version));
        Assert.True(XamlDialect.Satisfies("1.1", XamlDialect.Version));
        Assert.False(XamlDialect.Satisfies("1.1", "1.0"));
        Assert.True(XamlDialect.Satisfies("1.2", XamlDialect.Version));
        Assert.True(XamlDialect.Satisfies("1.5", XamlDialect.Version));
        Assert.False(XamlDialect.Satisfies("1.6", XamlDialect.Version));
    }

    private static void HasDiagnostic(ValidationReport report, string code, DiagnosticSeverity severity) =>
        Assert.True(report.Diagnostics.Any(d => d.Code == code && d.Severity == severity), $"Expected {severity} '{code}', got: {string.Join("; ", report.Diagnostics.Select(d => d.Code))}");

    [Theory]
    [InlineData("<Label xr:Animate.Appear=\"FadeIn then\" />", "lint/animation")]
    [InlineData("<Label xr:Animate.Tap=\"Shake x99\" />", "lint/animation")]
    [InlineData("<Label xr:Animate.Disappear=\"Rotate forever then FadeOut\" />", "lint/animation")]
    [InlineData("<Label xr:Animate.Appear=\"@cardIn\" />", "lint/animation-reference")]
    [InlineData("<Label xr:Animate.Appear=\"FadeIn then @x\" />", "lint/animation-reference")]
    [InlineData("<Label xr:Animate.Easing=\"Wobble\" />", "lint/animation-easing")]
    [InlineData("<Label xr:Animate.Delay=\"6000\" />", "lint/animation-delay")]
    [InlineData("<Label xr:Animate.Delay=\"-1\" />", "lint/animation-delay")]
    [InlineData("<Label xr:Animate.Delay=\"soon\" />", "lint/animation-delay")]
    [InlineData("<Button xr:Action.Name=\"local.add\" xr:Action.Parameter=\"items\" />", "lint/action-parameter")]
    [InlineData("<Button xr:Action.Name=\"local.remove\" />", "lint/action-parameter")]
    [InlineData("<Button xr:Action.Name=\"local.move\" xr:Action.Parameter=\"items,1,2,3\" />", "lint/action-parameter")]
    [InlineData("<Button xr:Action.Name=\"local.insert\" xr:Action.Parameter=\"a.b,0=1\" />", "lint/action-parameter")]
    [InlineData("<Button xr:Action.Name=\"device.pickFile\" />", "lint/action-parameter")]
    [InlineData("<Button xr:Action.Name=\"device.pickFile\" xr:Action.Parameter=\"f?types=..\" />", "lint/action-parameter")]
    [InlineData("<Button xr:Action.Name=\"device.camera\" xr:Action.Parameter=\"p?source=camera&amp;maxCount=2\" />", "lint/action-parameter")]
    public void Linter_Errors(string body, string code)
    {
        var report = XamlLinter.Validate(Wrap(body));
        Assert.False(report.IsValid);
        HasDiagnostic(report, code, DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("<Label xr:Animate.OnChange=\"Pulse\" />", "lint/animate-onchange-without-when")]
    [InlineData("<Label xr:Animate.When=\"{Binding Values[x]}\" />", "lint/animate-when-without-onchange")]
    [InlineData("<Label xr:Animate.OnChange=\"Pulse\" xr:Animate.When=\"constant\" />", "lint/animate-when-literal")]
    public void Linter_Warnings(string body, string code)
    {
        var report = XamlLinter.Validate(Wrap(body));
        Assert.True(report.IsValid);
        HasDiagnostic(report, code, DiagnosticSeverity.Warning);
    }

    [Theory]
    [InlineData("<Label xr:Animate.Appear=\"FadeIn(ms=200) &amp; SlideIn(Up, 24)\" xr:Animate.Easing=\"cubicout\" xr:Animate.Delay=\"0\" />")]
    [InlineData("<Label xr:Animate.Appear=\"{Binding Values[anim]}\" xr:Animate.Easing=\"{Binding Values[e]}\" xr:Animate.Delay=\"{Binding Values[d]}\" />")]
    [InlineData("<Label xr:Animate.OnChange=\"Pulse\" xr:Animate.When=\"{Binding Values[total]}\" />")]
    [InlineData("<Button xr:Action.Name=\"local.add\" xr:Action.Parameter=\"items=obj('title', Values.t, 'qty', 1)\" />")]
    [InlineData("<Button xr:Action.Name=\"local.remove\" xr:Action.Parameter=\"items\" />")]
    [InlineData("<Button xr:Action.Name=\"local.move\" xr:Action.Parameter=\"items,-1\" />")]
    [InlineData("<Button xr:Action.Name=\"local.clear\" xr:Action.Parameter=\"items\" />")]
    [InlineData("<Button xr:Action.Name=\"local.insert\" xr:Action.Parameter=\"{Binding Values[p]}\" />")]
    [InlineData("<Button xr:Action.Name=\"device.pickFile\" xr:Action.Parameter=\"avatar?types=image/*&amp;maxSize=5MB&amp;upload=avatar.upload\" />")]
    [InlineData("<Button xr:Action.Name=\"device.camera\" xr:Action.Parameter=\"photo\" />")]
    [InlineData("<Button xr:Action.Name=\"device.camera\" />")]
    public void Linter_Valid(string body)
    {
        var report = XamlLinter.Validate(Wrap(body));
        Assert.True(report.IsValid, string.Join("; ", report.Diagnostics.Select(d => d.Code + ": " + d.Message)));
        Assert.DoesNotContain(report.Diagnostics, d => d.Code.StartsWith("lint/anim", StringComparison.Ordinal));
    }

    private static CompiledScreen Compile(string body, string attributes = "") => AuthoringXaml.Compile(Wrap(body, attributes));

    private static void CompileFails(string body, string code)
    {
        var compiled = Compile(body);
        Assert.False(compiled.Success);
        Assert.True(compiled.Diagnostics.Any(d => d.Code == code), $"Expected '{code}', got: {string.Join("; ", compiled.Diagnostics.Select(d => d.Code))}");
    }

    [Fact]
    public void Authoring_InlinesNamedAnimations()
    {
        var compiled = Compile(
            "<xr:Animations><xr:Animation Name=\"cardIn\" Value=\" FadeIn &amp; SlideIn(Up,24) \" /><xr:Animation Name=\"pop-2\" Value=\"Pulse x2\" /></xr:Animations>" +
            "<VerticalStackLayout><Border xr:Animate.Appear=\"@cardIn\" xr:Animate.Tap=\"@cardIn then Shake &amp; @pop-2\" /><Label xr:Animate.Appear=\"FadeIn\" xr:Animate.OnChange=\"{Binding Values[a]}\" /></VerticalStackLayout>");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics.Select(d => d.Code + ": " + d.Message)));
        Assert.Equal("FadeIn & SlideIn(Up,24)", compiled.Animations["cardIn"]);
        Assert.Equal("Pulse x2", compiled.Animations["pop-2"]);
        Assert.Contains("xr:Animate.Appear=\"FadeIn &amp; SlideIn(Up,24)\"", compiled.Xaml, StringComparison.Ordinal);
        Assert.Contains("xr:Animate.Tap=\"(FadeIn &amp; SlideIn(Up,24)) then Shake &amp; (Pulse x2)\"", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("@", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("xr:Animations", compiled.Xaml, StringComparison.Ordinal);
        Assert.True(XamlLinter.ValidateAuthoring(Wrap("<xr:Animations><xr:Animation Name=\"a\" Value=\"FadeIn\" /></xr:Animations><Label xr:Animate.Appear=\"@a\" />")).IsValid);
    }

    [Theory]
    [InlineData("<Label xr:Animate.Appear=\"@missing\" />", "authoring/animation-reference")]
    [InlineData("<xr:Animations><xr:Animation Name=\"a\" Value=\"FadeIn\" /></xr:Animations><Label xr:Animate.Appear=\"@a then @b\" />", "authoring/animation-reference")]
    [InlineData("<xr:Animations><xr:Animation Name=\"a\" Value=\"FadeIn\" /><xr:Animation Name=\"b\" Value=\"@a then Shake\" /></xr:Animations><Label />", "authoring/animation-reference")]
    [InlineData("<xr:Animations><xr:Animation Name=\"a\" Value=\"FadeIn\" /><xr:Animation Name=\"a\" Value=\"Shake\" /></xr:Animations><Label />", "authoring/animation-duplicate")]
    [InlineData("<xr:Animations><xr:Animation Name=\"1a\" Value=\"FadeIn\" /></xr:Animations><Label />", "authoring/animation-name")]
    [InlineData("<xr:Animations><xr:Animation Name=\"a.b\" Value=\"FadeIn\" /></xr:Animations><Label />", "authoring/animation-name")]
    [InlineData("<xr:Animations><xr:Animation Value=\"FadeIn\" /></xr:Animations><Label />", "authoring/animation-name")]
    [InlineData("<xr:Animations><xr:Animation Name=\"a\" /></xr:Animations><Label />", "authoring/animation")]
    [InlineData("<xr:Animations><xr:Animation Name=\"a\" Value=\"Explode\" /></xr:Animations><Label />", "authoring/animation")]
    [InlineData("<xr:Animations><xr:Animation Name=\"a\" Value=\"FadeIn\" Speed=\"2\" /></xr:Animations><Label />", "authoring/animation-attribute")]
    [InlineData("<xr:Animations><Label /></xr:Animations><Label />", "authoring/animation-element")]
    [InlineData("<xr:Animations>text</xr:Animations><Label />", "authoring/animation-element")]
    [InlineData("<StackLayout><xr:Animations /></StackLayout>", "authoring/block-position")]
    [InlineData("<xr:Animations><xr:Animation Name=\"a\" Value=\"FadeIn(ms=0) x20\" /></xr:Animations><Label xr:Animate.Appear=\"@a then @a\" />", "authoring/animation")]
    [InlineData("<xr:Animations><xr:Animation Name=\"n\" Value=\"((((FadeIn))))\" /></xr:Animations><Label xr:Animate.Appear=\"@n then Shake\" />", "authoring/animation")]
    [InlineData("<xr:Animations><xr:Animation Name=\"s\" Value=\"Rotate(360) forever\" /></xr:Animations><Label xr:Animate.Appear=\"@s then FadeIn\" />", "authoring/animation")]
    public void Authoring_AnimationErrors(string body, string code)
    {
        CompileFails(body, code);
    }

    [Fact]
    public void Authoring_WholeReferenceDoesNotAddNesting()
    {
        var compiled = Compile("<xr:Animations><xr:Animation Name=\"n\" Value=\"((((FadeIn))))\" /></xr:Animations><Label xr:Animate.Appear=\"@n\" />");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics.Select(d => d.Code + ": " + d.Message)));
        Assert.Contains("xr:Animate.Appear=\"((((FadeIn))))\"", compiled.Xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ResourcePacks_CannotDefineAnimations()
    {
        var report = XamlLinter.ValidateResourcePack("<ResourceDictionary " + Ns + "><xr:Animations><xr:Animation Name=\"a\" Value=\"FadeIn\" /></xr:Animations></ResourceDictionary>");
        Assert.False(report.IsValid);
    }
}
