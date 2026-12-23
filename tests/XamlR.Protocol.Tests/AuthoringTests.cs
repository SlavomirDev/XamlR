using System.Text.Json;
using System.Xml;
using XamlR.Protocol.Authoring;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Tests;

public class AuthoringTests
{
    private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\" xmlns:c=\"http://schemas.xamlr.dev/xaml/2026/controls\"";

    private static string A(string body, string attributes = "") => $"<ContentView {Ns} {attributes}>{body}</ContentView>";

    private static CompiledScreen Ok(string xaml, XamlSanitizerOptions? options = null)
    {
        var compiled = AuthoringXaml.Compile(xaml, options);
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(compiled.Xaml);
        Assert.True(new XamlSanitizer(options).Sanitize(compiled.Xaml).IsSafe);
        Assert.DoesNotContain("Meta.", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Rule.", compiled.Xaml, StringComparison.Ordinal);
        return compiled;
    }

    private static CompiledScreen Fails(string xaml, string code, XamlSanitizerOptions? options = null)
    {
        var compiled = AuthoringXaml.Compile(xaml, options);
        Assert.False(compiled.Success);
        Assert.Null(compiled.Xaml);
        Assert.True(compiled.Diagnostics.Any(d => d.Code == code && d.Severity == DiagnosticSeverity.Error), $"Expected '{code}', got: {string.Join("; ", compiled.Diagnostics.Select(d => d.Code))}");
        return compiled;
    }

    [Fact]
    public void Compile_FullScreen()
    {
        var xaml = $"""
            <!-- stored screen -->
            <ContentView {Ns}
                xr:Meta.Title="Machine info" xr:Meta.Description="Shows a machine" xr:Meta.Version="7"
                xr:Meta.RenderMode=" interactiveclient " xr:Meta.MinAppVersion="1.2" xr:Meta.MaxAppVersion="3.0.0"
                xr:Meta.Platforms="Android, iOS,,Android" xr:Meta.RequiresActions="device.camera" xr:Meta.RequiresControls="card" xr:Meta.Dialect="1.0">
              <xr:Rules>
                <xr:Calc Target="total" Expression="Values.price * Values.qty" />
                <xr:Validate Target="email" Expression="len(Values.email) &gt; 3" Message="Enter an email" />
                <xr:Visible Target="Hint" Expression="Values.qty &gt; 1" />
                <xr:Enabled Target="Hint" Expression="true" />
              </xr:Rules>
              <xr:Values>
                <xr:Value Key="qty" Type="number" Value="1" />
                <xr:Value Key="price" Type="NUMBER" Value=" 2.50 " />
                <xr:Value Key="name" Value="Zoë" />
                <xr:Value Key="flag" Type="bool" Value="True" />
                <xr:Value Key="opts" Type="json">{"{"}"a":[1,2],"b":null{"}"}</xr:Value>
                <xr:Value Key="none" Type="null" />
                <xr:Value Key="k:error" Type="string"> spaced </xr:Value>
              </xr:Values>
              <xr:Data>
                <xr:Source Key="videos" Name="videos.list" Parameters="page=1&amp;size=20&amp;id=$parameter&amp;q=a%20b&amp;flag" />
              </xr:Data>
              <VerticalStackLayout>
                <Label x:Name="Hint" Text="{"{Binding Values[name]}"}" />
                <Button Text="Pay" xr:Rule.Enabled="Values.total &gt; 0" xr:Action.Name="order.pay" />
              </VerticalStackLayout>
            </ContentView>
            """;
        var compiled = Ok(xaml);

        var meta = compiled.Meta;
        Assert.Equal("Machine info", meta.Title);
        Assert.Equal("Shows a machine", meta.Description);
        Assert.Equal(7, meta.Version);
        Assert.Equal(RenderMode.InteractiveClient, meta.RenderMode);
        Assert.Equal("1.2", meta.MinAppVersion);
        Assert.Equal("3.0.0", meta.MaxAppVersion);
        Assert.Equal(["Android", "iOS"], meta.Platforms);
        Assert.Equal(["device.camera"], meta.RequiresActions);
        Assert.Equal(["card"], meta.RequiresControls);
        Assert.Equal("1.0", meta.DialectVersion);

        Assert.Equal(5, compiled.Rules.Count);
        Assert.Equal((RuleKind.Calc, "total"), (compiled.Rules[0].Kind, compiled.Rules[0].Target));
        Assert.Equal("Enter an email", compiled.Rules[1].Message);
        Assert.Equal((RuleKind.Enabled, "txr_1", "Values.total > 0"), (compiled.Rules[4].Kind, compiled.Rules[4].Target, compiled.Rules[4].Expression));

        Assert.Equal(1m, compiled.Values["qty"].GetDecimal());
        Assert.Equal(2.50m, compiled.Values["price"].GetDecimal());
        Assert.Equal("Zoë", compiled.Values["name"].GetString());
        Assert.Equal(JsonValueKind.True, compiled.Values["flag"].ValueKind);
        Assert.Equal(2, compiled.Values["opts"].GetProperty("a").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, compiled.Values["none"].ValueKind);
        Assert.Equal(" spaced ", compiled.Values["k:error"].GetString());

        var source = Assert.Single(compiled.DataSources);
        Assert.Equal(("videos", "videos.list"), (source.Key, source.Name));
        Assert.Equal("1", source.Parameters["page"]);
        Assert.Equal("$parameter", source.Parameters["id"]);
        Assert.Equal("a b", source.Parameters["q"]);
        Assert.Equal(string.Empty, source.Parameters["flag"]);

        Assert.Contains("x:Name=\"txr_1\"", compiled.Xaml, StringComparison.Ordinal);
        Assert.Contains("xr:Action.Name=\"order.pay\"", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("xr:Rules", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("xr:Values", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("xr:Data", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("stored screen", compiled.Xaml, StringComparison.Ordinal);
        Assert.Empty(compiled.Diagnostics);
    }

    [Fact]
    public void Compile_MinimalScreen_HasDefaults()
    {
        var compiled = Ok(A("<Label Text=\"x\" />"));
        Assert.Equal(0, compiled.Meta.Version);
        Assert.Null(compiled.Meta.RenderMode);
        Assert.Equal(XamlDialect.DefaultRequired, compiled.Meta.DialectVersion);
        Assert.Empty(compiled.Rules);
        Assert.Empty(compiled.Values);
        Assert.Empty(compiled.DataSources);

        Ok(A("   \n  "));
        Ok(A(string.Empty));
        Ok(A("<!-- <WebView /> {x:Static A.B} --><Label />"));
    }

    [Theory]
    [InlineData("xr:Meta.Version=\"-1\"", "meta/version")]
    [InlineData("xr:Meta.Version=\"abc\"", "meta/version")]
    [InlineData("xr:Meta.Version=\"99999999999\"", "meta/version")]
    [InlineData("xr:Meta.Version=\"+1\"", "meta/version")]
    [InlineData("xr:Meta.RenderMode=\"1\"", "meta/render-mode")]
    [InlineData("xr:Meta.RenderMode=\"Warp\"", "meta/render-mode")]
    [InlineData("xr:Meta.RenderMode=\"\"", "meta/render-mode")]
    [InlineData("xr:Meta.RenderMode=\"Static,InteractiveServer\"", "meta/render-mode")]
    [InlineData("xr:Meta.RenderMode=\"Static, Static\"", "meta/render-mode")]
    [InlineData("xr:Meta.MinAppVersion=\"x\"", "meta/app-version")]
    [InlineData("xr:Meta.MaxAppVersion=\"1.2.3.4\"", "meta/app-version")]
    [InlineData("xr:Meta.MinAppVersion=\"3.0\" xr:Meta.MaxAppVersion=\"2.0\"", "meta/version-range")]
    [InlineData("xr:Meta.Dialect=\"x\"", "meta/dialect")]
    [InlineData("xr:Meta.Dialect=\"1.99\"", "meta/dialect")]
    [InlineData("xr:Meta.Dialect=\"2.0\"", "meta/dialect")]
    [InlineData("xr:Meta.Script=\"x\"", "meta/unknown")]
    public void Compile_MetaErrors(string attributes, string code)
    {
        Fails(A("<Label />", attributes), code);
    }

    [Fact]
    public void Compile_MetaValues_NeverReachTheXaml()
    {
        // Meta values are plain strings for the server; markup in them is never interpreted.
        var compiled = Ok(A("<Label />", "xr:Meta.Title=\"{x:Static A.B}\" xr:Meta.Description=\"&lt;WebView /&gt;\""));
        Assert.Equal("{x:Static A.B}", compiled.Meta.Title);
        Assert.DoesNotContain("Static", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("WebView", compiled.Xaml, StringComparison.Ordinal);

        // Meta attributes are only meaningful on the root; elsewhere the sanitizer rejects them.
        Fails(A("<Label xr:Meta.Title=\"x\" />"), "sanitizer/xr-attribute");
    }

    [Theory]
    [InlineData("<xr:Rules><xr:Calc Target=\"a\" /></xr:Rules>", "authoring/rule-incomplete")]
    [InlineData("<xr:Rules><xr:Calc Expression=\"1\" /></xr:Rules>", "authoring/rule-incomplete")]
    [InlineData("<xr:Rules><xr:Calc Target=\" \" Expression=\"1\" /></xr:Rules>", "authoring/rule-incomplete")]
    [InlineData("<xr:Rules><xr:Calc Target=\"a\" Expression=\"1\" OnError=\"x\" /></xr:Rules>", "authoring/rule-attribute")]
    [InlineData("<xr:Rules><xr:Calc Target=\"a.b\" Expression=\"1\" /></xr:Rules>", "rule/target")]
    [InlineData("<xr:Rules><xr:Validate Target=\"a b\" Expression=\"true\" Message=\"m\" /></xr:Rules>", "rule/target")]
    [InlineData("<xr:Rules><xr:Calc Target=\"a\" Expression=\"Values.x +\" /></xr:Rules>", "rule/expression")]
    [InlineData("<xr:Rules><xr:Calc Target=\"a\" Expression=\"System.IO.File\" /></xr:Rules>", "rule/expression")]
    [InlineData("<xr:Rules Mode=\"x\" />", "authoring/rules-attribute")]
    [InlineData("<xr:Rules><Label /></xr:Rules>", "authoring/rule-element")]
    [InlineData("<xr:Rules>text</xr:Rules>", "authoring/rule-element")]
    [InlineData("<xr:Rules><xr:Script /></xr:Rules>", "authoring/rule-element")]
    [InlineData("<xr:Rules><xr:Rules /></xr:Rules>", "authoring/rule-element")]
    [InlineData("<xr:Rules><xr:Values /></xr:Rules>", "authoring/rule-element")]
    [InlineData("<xr:Rules><calc Target=\"a\" Expression=\"1\" /></xr:Rules>", "authoring/rule-element")]
    [InlineData("<Label xr:Rule.Visible=\"Values.x +\" />", "rule/expression")]
    [InlineData("<Label xr:Rule.Text=\"1\" />", "authoring/rule-attribute")]
    [InlineData("<Label xr:Rule.visible=\"true\" />", "authoring/rule-attribute")]
    public void Compile_RuleErrors(string body, string code)
    {
        Fails(A(body), code);
    }

    [Fact]
    public void Compile_ValidateWithoutMessage_IsAWarning()
    {
        var compiled = Ok(A("<xr:Rules><xr:Validate Target=\"email\" Expression=\"true\" /></xr:Rules><Label />"));
        Assert.Contains(compiled.Diagnostics, d => d.Code == "rule/message" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Single(compiled.Rules);
    }

    [Theory]
    [InlineData("<CollectionView><CollectionView.ItemTemplate><DataTemplate><Label xr:Rule.Visible=\"Values.on\" /></DataTemplate></CollectionView.ItemTemplate></CollectionView>", "DataTemplate")]
    [InlineData("<CarouselView><CarouselView.ItemTemplate><DataTemplate><Grid><Entry xr:Rule.Enabled=\"true\" /></Grid></DataTemplate></CarouselView.ItemTemplate></CarouselView>", "DataTemplate")]
    [InlineData("<StackLayout><StackLayout.Resources><DataTemplate x:Key=\"Row\"><Label xr:Rule.Visible=\"true\" /></DataTemplate></StackLayout.Resources><CollectionView ItemTemplate=\"{StaticResource Row}\" /></StackLayout>", "DataTemplate")]
    public void Compile_RuleAttributeInsideTemplate_IsAWarning(string body, string template)
    {
        var compiled = Ok(A(body));
        var warning = Assert.Single(compiled.Diagnostics, d => d.Code == AuthoringXaml.RuleInTemplateCode);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains($"inside <{template}>", warning.Message, StringComparison.Ordinal);
        Assert.Contains("{Binding [flag]}", warning.Message, StringComparison.Ordinal);
        Assert.True(warning.Line > 0);

        // Behaviour is unchanged: the screen is served and the rule is still emitted.
        Assert.Single(compiled.Rules);
    }

    [Fact]
    public void Compile_ExplicitRuleTargetingTemplateContent_IsAWarning()
    {
        var compiled = Ok(A("<xr:Rules><xr:Visible Target=\"Row\" Expression=\"true\" /><xr:Enabled Target=\"Pay\" Expression=\"true\" /></xr:Rules>"
            + "<StackLayout><Button x:Name=\"Pay\" /><CollectionView><CollectionView.ItemTemplate><DataTemplate><Label x:Name=\"Row\" /></DataTemplate></CollectionView.ItemTemplate></CollectionView></StackLayout>"));
        var warning = Assert.Single(compiled.Diagnostics, d => d.Code == AuthoringXaml.RuleInTemplateCode);
        Assert.Contains("Target=\"Row\"", warning.Message, StringComparison.Ordinal);
        Assert.Equal(2, compiled.Rules.Count);
    }

    [Fact]
    public void Compile_RulesOutsideTemplates_HaveNoTemplateWarning()
    {
        var compiled = Ok(A("<StackLayout><Label xr:Rule.Visible=\"true\" /><CollectionView xr:Rule.Visible=\"true\"><CollectionView.ItemTemplate><DataTemplate><Label IsVisible=\"{Binding [flag]}\" /></DataTemplate></CollectionView.ItemTemplate>"
            + "<CollectionView.EmptyView><Label xr:Rule.Visible=\"true\" /></CollectionView.EmptyView></CollectionView></StackLayout>"));
        Assert.DoesNotContain(compiled.Diagnostics, d => d.Code == AuthoringXaml.RuleInTemplateCode);
        Assert.Equal(3, compiled.Rules.Count);
    }

    [Fact]
    public void Linter_ReportsRuleInsideTemplateOnce()
    {
        // The authoring compile and the wire linter both see it; ValidateAuthoring keeps one finding.
        var report = XamlLinter.ValidateAuthoring(A("<CollectionView><CollectionView.ItemTemplate><DataTemplate><Label xr:Rule.Visible=\"true\" /></DataTemplate></CollectionView.ItemTemplate></CollectionView>"));
        Assert.True(report.IsValid);
        Assert.Single(report.Diagnostics, d => d.Code == AuthoringXaml.RuleInTemplateCode && d.Severity == DiagnosticSeverity.Warning);

        // Wire XAML of a code screen: a visible rule whose target is named only inside a template.
        var wire = XamlLinter.Validate(
            A("<CollectionView><CollectionView.ItemTemplate><DataTemplate><Label x:Name=\"Row\" /></DataTemplate></CollectionView.ItemTemplate></CollectionView>"),
            [new ScreenRule { Kind = RuleKind.Visible, Target = "Row", Expression = "true" }]);
        Assert.True(wire.IsValid);
        Assert.Single(wire.Diagnostics, d => d.Code == AuthoringXaml.RuleInTemplateCode && d.Severity == DiagnosticSeverity.Warning);
    }

    [Theory]
    [InlineData("<xr:Value Key=\"n\" Type=\"number\" Value=\"1e400\" />")]
    [InlineData("<xr:Value Key=\"n\" Type=\"number\" Value=\"NaN\" />")]
    [InlineData("<xr:Value Key=\"n\" Type=\"number\" Value=\"\" />")]
    [InlineData("<xr:Value Key=\"n\" Type=\"number\" Value=\"1,5\" />")]
    [InlineData("<xr:Value Key=\"b\" Type=\"bool\" Value=\"1\" />")]
    [InlineData("<xr:Value Key=\"j\" Type=\"json\" Value=\"{bad\" />")]
    [InlineData("<xr:Value Key=\"j\" Type=\"json\" Value=\"[1] // c\" />")]
    [InlineData("<xr:Value Key=\"j\" Type=\"json\" Value=\"\" />")]
    [InlineData("<xr:Value Key=\"t\" Type=\"date\" Value=\"x\" />")]
    public void Compile_BadValues(string value)
    {
        Fails(A($"<xr:Values>{value}</xr:Values><Label />"), "authoring/value");
    }

    [Fact]
    public void Compile_JsonValueDepthIsLimited()
    {
        var deep = new string('[', 40) + new string(']', 40);
        Fails(A($"<xr:Values><xr:Value Key=\"j\" Type=\"json\" Value=\"{deep}\" /></xr:Values><Label />"), "authoring/value");
        var ok = new string('[', 30) + new string(']', 30);
        Ok(A($"<xr:Values><xr:Value Key=\"j\" Type=\"json\" Value=\"{ok}\" /></xr:Values><Label />"));
    }

    [Theory]
    [InlineData("<xr:Value Value=\"1\" />", "authoring/value-key")]
    [InlineData("<xr:Value Key=\"a.b\" Value=\"1\" />", "authoring/value-key")]
    [InlineData("<xr:Value Key=\"1a\" Value=\"1\" />", "authoring/value-key")]
    [InlineData("<xr:Value Key=\"\" Value=\"1\" />", "authoring/value-key")]
    [InlineData("<xr:Value Key=\"a\" /><xr:Value Key=\"a\" />", "authoring/value-duplicate")]
    [InlineData("<Label />", "authoring/value-element")]
    [InlineData("text", "authoring/value-element")]
    [InlineData("<xr:Values />", "authoring/value-element")]
    public void Compile_ValuesStructure(string values, string code)
    {
        Fails(A($"<xr:Values>{values}</xr:Values><Label />"), code);
    }

    [Fact]
    public void Compile_ValueAndDataKeysMustBeUnique_InAnyOrder()
    {
        Fails(A("<xr:Values><xr:Value Key=\"videos\" /></xr:Values><xr:Data><xr:Source Key=\"videos\" Name=\"videos.list\" /></xr:Data><Label />"), "authoring/data-duplicate");
        Fails(A("<xr:Data><xr:Source Key=\"videos\" Name=\"videos.list\" /></xr:Data><xr:Values><xr:Value Key=\"videos\" /></xr:Values><Label />"), "authoring/value-duplicate");
        Fails(A("<xr:Data><xr:Source Key=\"v\" Name=\"a.b\" /><xr:Source Key=\"v\" Name=\"c.d\" /></xr:Data><Label />"), "authoring/data-duplicate");
        Fails(A("<xr:Values><xr:Value Key=\"a\" /></xr:Values><xr:Values><xr:Value Key=\"a\" /></xr:Values><Label />"), "authoring/value-duplicate");
    }

    [Fact]
    public void Compile_ValuesAreData_NotMarkup()
    {
        // Values reach the client as data and are bound as plain values; markup inside them is never parsed.
        var compiled = Ok(A(
            "<xr:Values>" +
            "<xr:Value Key=\"s\" Value=\"{x:Static A.B}\" />" +
            "<xr:Value Key=\"x\">&lt;WebView Source=\"file:///etc/passwd\" /&gt;</xr:Value>" +
            "<xr:Value Key=\"j\" Type=\"json\" Value=\"{&quot;xaml&quot;:&quot;&lt;x:Code /&gt;&quot;}\" />" +
            "<xr:Value Key=\"nested\"><WebView /><x:Code>evil</x:Code></xr:Value>" +
            "</xr:Values><Label Text=\"{Binding Values[s]}\" />"));
        Assert.Equal("{x:Static A.B}", compiled.Values["s"].GetString());
        Assert.Equal("<WebView Source=\"file:///etc/passwd\" />", compiled.Values["x"].GetString());
        Assert.Equal("<x:Code />", compiled.Values["j"].GetProperty("xaml").GetString());
        Assert.Equal("evil", compiled.Values["nested"].GetString());
        Assert.DoesNotContain("WebView", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Code", compiled.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Static", compiled.Xaml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<xr:Source Name=\"a.b\" />", "authoring/data-key")]
    [InlineData("<xr:Source Key=\"a.b\" Name=\"a.b\" />", "authoring/data-key")]
    [InlineData("<xr:Source Key=\"v\" />", "authoring/data-name")]
    [InlineData("<xr:Source Key=\"v\" Name=\"../admin\" />", "authoring/data-name")]
    [InlineData("<xr:Source Key=\"v\" Name=\"a b\" />", "authoring/data-name")]
    [InlineData("<xr:Source Key=\"v\" Name=\"a?x=1\" />", "authoring/data-name")]
    [InlineData("<xr:Source Key=\"v\" Name=\"a&amp;b\" />", "authoring/data-name")]
    [InlineData("<xr:Source Key=\"v\" Name=\"a.b\" Parameters=\"key=x\" />", "authoring/data-parameter")]
    [InlineData("<xr:Source Key=\"v\" Name=\"a.b\" Parameters=\"=1\" />", "authoring/data-parameter")]
    [InlineData("<xr:Source Key=\"v\" Name=\"a.b\" Parameters=\"%6Bey=x\" />", "authoring/data-parameter")]
    [InlineData("<xr:Source Key=\"v\" Name=\"a.b\" Url=\"http://evil\" />", "authoring/data-attribute")]
    [InlineData("<Label />", "authoring/data-element")]
    [InlineData("<xr:Value Key=\"a\" />", "authoring/data-element")]
    public void Compile_DataErrors(string data, string code)
    {
        Fails(A($"<xr:Data>{data}</xr:Data><Label />"), code);
    }

    [Theory]
    [InlineData("<StackLayout><xr:Rules /></StackLayout>")]
    [InlineData("<StackLayout><xr:Values /></StackLayout>")]
    [InlineData("<StackLayout><xr:Data /></StackLayout>")]
    [InlineData("<ContentView.Resources><xr:Rules /></ContentView.Resources><Label />")]
    public void Compile_BlocksOnlyAtRoot(string body)
    {
        Fails(A(body), "authoring/block-position");
    }

    [Fact]
    public void Compile_RootMustNotBeABlock()
    {
        Fails($"<xr:Rules {Ns}><xr:Calc Target=\"a\" Expression=\"1\" /></xr:Rules>", "authoring/block-position");
        Fails($"<Grid {Ns}><Label /></Grid>", "sanitizer/root");
    }

    [Fact]
    public void Compile_ContentChildren()
    {
        Fails(A("<Label /><Label />"), "authoring/content");
        Fails(A("<xr:Rules /><Label /><xr:Values /><Button />"), "authoring/content");
        Fails(A("<ContentView.Content><Label /></ContentView.Content><Label />"), "authoring/content");
        Ok(A("<ContentView.Content><Label /></ContentView.Content>"));
        Ok(A("<ContentView.Resources><ResourceDictionary /></ContentView.Resources><Label />"));
        Ok(A("<xr:Rules /><xr:Values /><xr:Data /><Label />"));
    }

    [Fact]
    public void Compile_GeneratedNames_NeverCollide()
    {
        // Existing names are skipped.
        var compiled = Ok(A("<StackLayout><Label x:Name=\"txr_1\" /><Label xr:Rule.Visible=\"true\" /><Label x:Name=\"txr_3\" /><Label xr:Rule.Visible=\"false\" /></StackLayout>"));
        Assert.Equal(["txr_2", "txr_4"], compiled.Rules.Select(r => r.Target));

        // A name referenced by an explicit rule is reserved even when no element has it yet.
        var reserved = AuthoringXaml.Compile(A("<xr:Rules><xr:Visible Target=\"txr_1\" Expression=\"false\" /></xr:Rules><StackLayout><Label xr:Rule.Enabled=\"true\" /></StackLayout>"));
        Assert.Equal(["txr_1", "txr_2"], reserved.Rules.Select(r => r.Target));
        Assert.DoesNotContain("x:Name=\"txr_1\"", reserved.Xaml, StringComparison.Ordinal);

        // Both rule attributes on one element share one generated name; explicit names are kept.
        var both = Ok(A("<StackLayout><Label xr:Rule.Visible=\"true\" xr:Rule.Enabled=\"false\" /><Button x:Name=\"Pay\" xr:Rule.Enabled=\"true\" /></StackLayout>"));
        Assert.Equal(["txr_1", "txr_1", "Pay"], both.Rules.Select(r => r.Target));
        Assert.Equal(1, both.Xaml!.Split("txr_1").Length - 1);

        // A rule on the root names the root.
        Assert.Equal("txr_1", Ok(A("<Label />", "xr:Rule.Visible=\"true\"")).Rules[0].Target);

        // Property elements cannot take a name.
        Fails(A("<Grid><Grid.Resources xr:Rule.Visible=\"true\" /></Grid>"), "sanitizer/attribute");
    }

    [Fact]
    public void Compile_SecurityStillApplies()
    {
        Fails("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]>" + A("<Label Text=\"&e;\" />"), "authoring/malformed");
        Fails(A("<Label>"), "authoring/malformed");
        Fails(string.Empty, "authoring/empty");
        Fails("  \n ", "authoring/empty");
        Fails(null!, "authoring/empty");
        Fails(A("<WebView />"), "sanitizer/element");
        Fails(A("<Label Text=\"{x:Static A.B}\" />"), "sanitizer/markup");
        Fails(A("<Label Text=\"{:Static A.B}\" />"), "sanitizer/markup");
        Fails(A("<?evil x?><Label />"), "sanitizer/processing-instruction");
        Fails(A("<xr:Script>alert(1)</xr:Script>"), "sanitizer/element-namespace");
        Fails(A("<Label />", "x:Class=\"Evil\""), "sanitizer/x-attribute");
        Fails(A("<Image Source=\"file:///etc/passwd\" />"), "sanitizer/url-scheme");
        Fails(A("<Button xr:Action.Eval=\"x\" />"), "sanitizer/xr-attribute");

        var small = XamlSanitizerOptions.CreateDefault();
        small.MaxLength = 100;
        Fails(A(new string(' ', 200)), "authoring/too-large", small);
    }

    [Fact]
    public void Compile_DeepNesting_DoesNotCrash()
    {
        var depth = 30000;
        var xaml = A(string.Concat(Enumerable.Repeat("<Grid>", depth)) + string.Concat(Enumerable.Repeat("</Grid>", depth)));
        Fails(xaml, "sanitizer/too-deep");
    }

    [Fact]
    public void Compile_UsesSanitizerOptions()
    {
        var options = XamlSanitizerOptions.CreateDefault().AddControl(new XamlControlDescriptor { Alias = "card" });
        Ok(A("<c:card xr:Rule.Visible=\"true\" />"), options);
        Fails(A("<c:card />"), "sanitizer/control");
    }

    [Fact]
    public void ReadMeta_IgnoresInvalidValues()
    {
        var meta = AuthoringXaml.ReadMeta(A("<Label />", "xr:Meta.Title=\" T \" xr:Meta.Version=\"x\" xr:Meta.RenderMode=\"Static\" xr:Meta.Dialect=\"9.0\""));
        Assert.Equal("T", meta.Title);
        Assert.Equal(0, meta.Version);
        Assert.Equal(RenderMode.Static, meta.RenderMode);
        Assert.Equal(XamlDialect.DefaultRequired, meta.DialectVersion);
        Assert.Null(AuthoringXaml.ReadMeta("<broken").Title);
        Assert.Null(AuthoringXaml.ReadMeta(string.Empty).Title);
        Assert.Equal(3, AuthoringXaml.ReadMeta(A(string.Empty, "xr:Meta.Version=\"3\"")).Version);
    }

    [Fact]
    public void WithVersion_SetsVersion_PreservingFormatting()
    {
        var original = "<!-- header -->\n" + A("\n  <!-- body -->\n  <Label Text=\"a\" />\n", "xr:Meta.Version=\"2\"") + "<!-- footer -->";
        var updated = AuthoringXaml.WithVersion(original, 3);
        Assert.Contains("<!-- header -->", updated, StringComparison.Ordinal);
        Assert.Contains("<!-- body -->", updated, StringComparison.Ordinal);
        Assert.Contains("<!-- footer -->", updated, StringComparison.Ordinal);
        Assert.Contains("\n  <Label Text=\"a\" />\n", updated, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", updated, StringComparison.Ordinal);

        // Newlines inside attribute values survive a round trip (no attribute-value normalization to spaces).
        var multiline = AuthoringXaml.WithVersion(A("<Label Text=\"a&#10;b\" />"), 1);
        Assert.Contains("a\nb", AuthoringXaml.Compile(multiline).Xaml!.Replace("&#xA;", "\n"), StringComparison.Ordinal);
        Assert.Contains("xr:Meta.Version=\"3\"", updated, StringComparison.Ordinal);
        Assert.DoesNotContain("Meta.Version=\"2\"", updated, StringComparison.Ordinal);
        Assert.Equal(3, AuthoringXaml.Compile(updated).Meta.Version);

        // xr namespace is added when missing; an existing prefix for it is reused.
        var bare = AuthoringXaml.WithVersion("<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\"><Label /></ContentView>", 1);
        Assert.Contains("xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\"", bare, StringComparison.Ordinal);
        Assert.Equal(1, AuthoringXaml.Compile(bare).Meta.Version);
        var otherPrefix = AuthoringXaml.WithVersion("<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:t=\"http://schemas.xamlr.dev/xaml/2026\"><Label /></ContentView>", 5);
        Assert.Contains("t:Meta.Version=\"5\"", otherPrefix, StringComparison.Ordinal);
        Assert.Equal(5, AuthoringXaml.ReadMeta(otherPrefix).Version);

        Assert.Throws<XmlException>(() => AuthoringXaml.WithVersion("<!DOCTYPE x []><ContentView />", 1));
        Assert.Throws<XmlException>(() => AuthoringXaml.WithVersion("<ContentView>", 1));
        Assert.ThrowsAny<XmlException>(() => AuthoringXaml.WithVersion(string.Empty, 1));
    }

    [Fact]
    public void ValidateAuthoring()
    {
        var options = XamlSanitizerOptions.CreateDefault().AddControl(new XamlControlDescriptor { Alias = "card" });
        var report = XamlLinter.ValidateAuthoring(A("<xr:Rules><xr:Validate Target=\"email\" Expression=\"true\" /></xr:Rules><xr:Data><xr:Source Key=\"v\" Name=\"videos.list\" /></xr:Data><c:card xr:Rule.Visible=\"true\" />", "xr:Meta.Title=\"T\""), options);
        Assert.True(report.IsValid, string.Join("; ", report.Diagnostics.Select(d => d.Code)));
        Assert.Equal("T", report.Meta!.Title);
        Assert.Equal(2, report.Rules.Count);
        Assert.Single(report.DataSources);
        Assert.NotNull(report.NormalizedXaml);
        Assert.Single(report.Diagnostics, d => d.Code == "rule/message");
        Assert.Contains(report.Diagnostics, d => d.Code == "meta/requires-controls" && d.Severity == DiagnosticSeverity.Warning);

        Assert.DoesNotContain(XamlLinter.ValidateAuthoring(A("<c:card />", "xr:Meta.RequiresControls=\"card\""), options).Diagnostics, d => d.Code == "meta/requires-controls");

        var invalid = XamlLinter.ValidateAuthoring(A("<WebView />", "xr:Meta.Title=\"T\""));
        Assert.False(invalid.IsValid);
        Assert.Equal("T", invalid.Meta!.Title);
        Assert.Null(invalid.NormalizedXaml);

        Assert.Contains(XamlLinter.ValidateAuthoring(A("<Label Text=\"{Binding Values[a.b]}\" />")).Diagnostics, d => d.Code == "lint/dotted-key");
        Assert.False(XamlLinter.ValidateAuthoring(A("<xr:Rules><xr:Visible Target=\"Nope\" Expression=\"true\" /></xr:Rules><Label />")).IsValid);
        Assert.Contains(XamlLinter.ValidateAuthoring(A("<StackLayout><Label x:Name=\"a\" /><Label x:Name=\"a\" /></StackLayout>")).Diagnostics, d => d.Code == "lint/duplicate-name");

        // A rule pointing at a reserved-but-missing generated name stays an error instead of hitting another element.
        Assert.Contains(
            XamlLinter.ValidateAuthoring(A("<xr:Rules><xr:Visible Target=\"txr_1\" Expression=\"true\" /></xr:Rules><Label xr:Rule.Enabled=\"true\" />")).Diagnostics,
            d => d.Code == "rule/target");
    }

    [Fact]
    public void ValidateResourcePack()
    {
        const string pack = "<ResourceDictionary " + Ns + "><Style TargetType=\"Label\"><Setter Property=\"TextColor\" Value=\"Red\" /></Style></ResourceDictionary>";
        var report = XamlLinter.ValidateResourcePack(pack);
        Assert.True(report.IsValid);
        Assert.NotNull(report.NormalizedXaml);

        Assert.False(XamlLinter.ValidateResourcePack(A("<Label />")).IsValid);
        Assert.False(XamlLinter.ValidateResourcePack("<ResourceDictionary " + Ns + "><ControlTemplate x:Key=\"t\"><WebView /></ControlTemplate></ResourceDictionary>").IsValid);

        var options = XamlSanitizerOptions.CreateDefault().AddControl(new XamlControlDescriptor { Alias = "card" });
        options.AllowedControls.Add("badge");
        options.AllowedUrlHosts.Add("cdn.example.com");
        Assert.True(XamlLinter.ValidateResourcePack("<ResourceDictionary " + Ns + "><ControlTemplate x:Key=\"t\"><StackLayout><c:card /><c:badge /></StackLayout></ControlTemplate></ResourceDictionary>", options).IsValid);
        var evil = XamlLinter.ValidateResourcePack("<ResourceDictionary " + Ns + "><Style TargetType=\"Image\"><Setter Property=\"Source\" Value=\"https://evil.example/a.png\" /></Style></ResourceDictionary>", options);
        Assert.False(evil.IsValid);
        Assert.Contains(evil.Diagnostics, d => d.Code == "sanitizer/url-host");
    }

    [Fact]
    public void GetUsedControlAliases()
    {
        var aliases = XamlLinter.GetUsedControlAliases(A("<StackLayout><c:card /><c:card><c:card.Body /></c:card><c:chart /></StackLayout>"));
        Assert.Equal(["card", "chart"], aliases.OrderBy(a => a, StringComparer.Ordinal));
        Assert.Empty(XamlLinter.GetUsedControlAliases(A("<Label />")));
    }

    [Theory]
    [InlineData("HomePage", "home")]
    [InlineData("MachineInfoPage", "machine-info")]
    [InlineData("Machine info", "machine-info")]
    [InlineData("Settings/ProfileScreen", "settings/profile")]
    [InlineData("Settings\\ProfileScreen", "settings/profile")]
    [InlineData("HTMLViewer", "html-viewer")]
    [InlineData("Page", "page")]
    [InlineData("MainView", "main")]
    [InlineData("machine_info", "machine-info")]
    [InlineData("  Order   Details  ", "order-details")]
    [InlineData("Machine2Info", "machine2-info")]
    [InlineData("v2/Orders", "v2/orders")]
    [InlineData("/Leading/Trailing/", "leading/trailing")]
    [InlineData("../../etc/passwd", "etc/passwd")]
    [InlineData("a/../b", "a/b")]
    [InlineData("Éàü", "")]
    [InlineData("Éàü/Settings", "settings")]
    [InlineData("Café", "caf")]
    [InlineData("---", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ScreenIds_FromName(string? name, string expected)
    {
        Assert.Equal(expected, ScreenIds.FromName(name));
        if (expected.Length > 0)
        {
            Assert.True(ScreenIds.IsValid(expected));
        }
    }

    [Fact]
    public void ScreenIds_FromName_AlwaysValidOrEmpty()
    {
        var random = new Random(42);
        const string alphabet = "aZ09 -_/\\.ßéHTMLPageView:?#%";
        for (var i = 0; i < 5000; i++)
        {
            var name = new string(Enumerable.Range(0, random.Next(0, 40)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
            var id = ScreenIds.FromName(name);
            Assert.True(id.Length == 0 || ScreenIds.IsValid(id), $"'{name}' → '{id}'");
        }

        var longId = ScreenIds.FromName(string.Concat(Enumerable.Repeat("VeryLongWord ", 100)));
        Assert.True(longId.Length <= ScreenIds.MaxLength);
        Assert.True(ScreenIds.IsValid(longId));
    }

    [Theory]
    [InlineData("home", true)]
    [InlineData("machine-info", true)]
    [InlineData("settings/profile", true)]
    [InlineData("v2/orders-2026", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("Home", false)]
    [InlineData("machine_info", false)]
    [InlineData("machine info", false)]
    [InlineData("-home", false)]
    [InlineData("home-", false)]
    [InlineData("ma--chine", false)]
    [InlineData("/home", false)]
    [InlineData("home/", false)]
    [InlineData("a//b", false)]
    [InlineData("..", false)]
    [InlineData("../admin", false)]
    [InlineData("a/./b", false)]
    [InlineData("a\\b", false)]
    [InlineData("home?x=1", false)]
    [InlineData("home#x", false)]
    [InlineData("über", false)]
    [InlineData("café", false)]
    [InlineData(ScreenIds.ResourcePackKey, false)]
    public void ScreenIds_IsValid(string? id, bool expected)
    {
        Assert.Equal(expected, ScreenIds.IsValid(id));
    }

    [Fact]
    public void ScreenIds_LengthLimit()
    {
        Assert.True(ScreenIds.IsValid(new string('a', ScreenIds.MaxLength)));
        Assert.False(ScreenIds.IsValid(new string('a', ScreenIds.MaxLength + 1)));
        Assert.Equal("_resources", ScreenIds.ResourcePackKey);
    }

    [Fact]
    public void NewModels_RoundTrip()
    {
        static T RoundTrip<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) => JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info)!;

        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var record = RoundTrip(new ScreenRecord { Id = "home", Xaml = "<x/>", ETag = "e", UpdatedAt = now, UpdatedBy = "admin" }, XamlRJsonContext.Default.ScreenRecord);
        Assert.Equal(("home", "<x/>", "e", now, "admin"), (record.Id, record.Xaml, record.ETag, record.UpdatedAt, record.UpdatedBy));

        var summary = RoundTrip(new ScreenSummary { Id = "a", Title = "T", Version = 3, RenderMode = RenderMode.InteractiveServer, ETag = "e", UpdatedAt = now }, XamlRJsonContext.Default.ScreenSummary);
        Assert.Equal((3, RenderMode.InteractiveServer), (summary.Version, summary.RenderMode));
        Assert.Single(RoundTrip(new List<ScreenSummary> { summary }, XamlRJsonContext.Default.ListScreenSummary));

        Assert.Equal("\"x\"", RoundTrip(new SaveScreenRequest { Xaml = "<x/>", ExpectedETag = "\"x\"" }, XamlRJsonContext.Default.SaveScreenRequest).ExpectedETag);
        Assert.True(RoundTrip(new ValidateScreenRequest { Xaml = "<x/>", IsResourcePack = true }, XamlRJsonContext.Default.ValidateScreenRequest).IsResourcePack);

        var meta = RoundTrip(new XamlScreenMeta { Title = "T", Version = 2, RenderMode = RenderMode.Static, Platforms = ["iOS"] }, XamlRJsonContext.Default.XamlScreenMeta);
        Assert.Equal(("T", 2, RenderMode.Static, "iOS"), (meta.Title, meta.Version, meta.RenderMode, meta.Platforms[0]));

        var source = RoundTrip(new DataSourceRef { Key = "v", Name = "videos.list", Parameters = { ["page"] = "1" } }, XamlRJsonContext.Default.DataSourceRef);
        Assert.Equal("1", source.Parameters["page"]);
        var descriptor = RoundTrip(new DataSourceDescriptor { Name = "videos.list", Description = "d", Parameters = ["page"], SampleJson = "[]" }, XamlRJsonContext.Default.DataSourceDescriptor);
        Assert.Equal(("videos.list", "d", "[]"), (descriptor.Name, descriptor.Description, descriptor.SampleJson));

        var report = XamlLinter.ValidateAuthoring(A("<xr:Data><xr:Source Key=\"v\" Name=\"videos.list\" /></xr:Data><Label xr:Rule.Visible=\"true\" />", "xr:Meta.Title=\"T\""));
        var reportBack = RoundTrip(report, XamlRJsonContext.Default.ValidationReport);
        Assert.Equal("T", reportBack.Meta!.Title);
        Assert.Single(reportBack.Rules);
        Assert.Equal("videos.list", reportBack.DataSources[0].Name);

        var manifest = RoundTrip(new DesignerManifest { RootScreen = "home", DataSources = [descriptor] }, XamlRJsonContext.Default.DesignerManifest);
        Assert.Equal("home", manifest.RootScreen);
        Assert.Equal("videos.list", manifest.DataSources[0].Name);

        var show = Assert.IsType<ShowScreen>(Assert.Single(ProtocolSerializer.DeserializeBatch(ProtocolSerializer.Serialize(new ShowScreen { ScreenId = "s", DataSources = [source] }))));
        Assert.Equal("videos.list", show.DataSources[0].Name);
        var ack = Assert.IsType<HelloAck>(Assert.Single(ProtocolSerializer.DeserializeBatch(ProtocolSerializer.Serialize(new HelloAck { RootScreen = "home" }))));
        Assert.Equal("home", ack.RootScreen);
        Assert.DoesNotContain("rootScreen", ProtocolSerializer.Serialize(new HelloAck()), StringComparison.Ordinal);
    }

    [Fact]
    public void NewConstants()
    {
        Assert.Equal("forbidden", ErrorCodes.Forbidden);
        Assert.Equal("data", XamlRConstants.DataPath);
        Assert.Equal("key", XamlRConstants.DataKeyQueryKey);
        Assert.Equal("data.", XamlRConstants.Actions.DataPrefix);
        Assert.StartsWith(XamlRConstants.Actions.DataPrefix, XamlRConstants.Actions.DataLoad, StringComparison.Ordinal);
        Assert.StartsWith(XamlRConstants.Actions.DataPrefix, XamlRConstants.Actions.DataAppend, StringComparison.Ordinal);
        Assert.Equal("admin/screens", XamlRConstants.Management.ScreensPath);
        Assert.Equal("admin/validate", XamlRConstants.Management.ValidatePath);
        Assert.Equal("admin/resources", XamlRConstants.Management.ResourcesPath);
        Assert.Equal("admin/manifest", XamlRConstants.Management.ManifestPath);
        Assert.Equal(["Rule.Visible", "Rule.Enabled"], AuthoringXaml.RuleAttributes);
        Assert.Equal(4, AuthoringXaml.RuleElements.Count);
        Assert.Equal(11, AuthoringXaml.MetaAttributes.Count);
    }
}
