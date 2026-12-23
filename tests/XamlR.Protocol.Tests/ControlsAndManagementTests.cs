using System.Text.Json;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Tests;

public class ControlsAndManagementTests
{
    private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\" xmlns:c=\"http://schemas.xamlr.dev/xaml/2026/controls\"";

    private static string Wrap(string body) => $"<ContentView {Ns}>{body}</ContentView>";

    private static XamlSanitizer GridSanitizer()
    {
        var options = XamlSanitizerOptions.CreateDefault()
            .AddControl(new XamlControlDescriptor
            {
                Alias = "grid",
                Attributes = ["AutoGenerateColumns", "VendorLogo"],
                PropertyElements = ["Columns"],
                UrlAttributes = ["VendorLogo"],
            })
            .AddControl(new XamlControlDescriptor { Alias = "strict", InheritCommonAttributes = false, Attributes = ["Own"] });
        return new XamlSanitizer(options);
    }

    private static void Safe(XamlSanitizer sanitizer, string xaml)
    {
        var result = sanitizer.Sanitize(xaml);
        Assert.True(result.IsSafe, result.ToString());
        Assert.True(sanitizer.Sanitize(result.Xaml).IsSafe);
    }

    private static void Rejected(XamlSanitizer sanitizer, string xaml, string rule)
    {
        var result = sanitizer.Sanitize(xaml);
        Assert.False(result.IsSafe);
        Assert.True(result.Violations.Any(v => v.Rule == rule), $"Expected '{rule}', got: {result}");
    }

    [Fact]
    public void ControlDescriptor_AllowsOnlyDeclaredSurface()
    {
        var s = GridSanitizer();
        Safe(s, Wrap("<c:grid AutoGenerateColumns=\"True\" Margin=\"4\" ItemsSource=\"{Binding Values[rows]}\"><c:grid.Columns><Label Text=\"a\" /></c:grid.Columns></c:grid>"));
        Safe(s, Wrap("<c:grid VendorLogo=\"https://cdn.example.com/logo.png\" />"));
        Safe(s, Wrap("<c:strict Own=\"x\" />"));

        Rejected(s, Wrap("<c:grid VendorLogo=\"file:///etc/passwd\" />"), "url-scheme");
        Rejected(s, Wrap("<c:grid VendorLogo=\"{Binding Values[u]}\" />"), "url-binding");
        Rejected(s, Wrap("<c:grid Source=\"http://evil.example/a.png\" />"), "url-scheme");
        Rejected(s, Wrap("<c:grid AutoGenerateColumns=\"{x:Static A.B}\" />"), "markup");
        Rejected(s, Wrap("<c:grid Clicked=\"Handler\" />"), "attribute");
        Rejected(s, Wrap("<c:grid.Rows />"), "property-element");
        Rejected(s, Wrap("<c:grid><c:grid.Columns Margin=\"1\" /></c:grid>"), "attribute");
        Rejected(s, Wrap("<c:other.Columns />"), "property-element");
        Rejected(s, Wrap("<c:strict Margin=\"4\" />"), "attribute");
        Rejected(s, Wrap("<c:unknown />"), "control");
        Rejected(s, Wrap("<Label AutoGenerateColumns=\"True\" />"), "attribute");
    }

    [Fact]
    public void ControlDescriptor_SpoofingAndBypassAttempts()
    {
        var s = GridSanitizer();
        const string controlsNs = "http://schemas.xamlr.dev/xaml/2026/controls";

        // Alias matching is exact and namespace-bound.
        Rejected(s, Wrap("<c:Grid />"), "control");
        Rejected(s, Wrap("<c:GRID />"), "control");
        Rejected(s, Wrap("<grid />"), "element");
        Rejected(s, Wrap("<xr:grid />"), "element-namespace");
        Rejected(s, Wrap("<x:grid />"), "element-namespace");
        Rejected(s, Wrap("<c:grid xmlns:c=\"http://schemas.xamlr.dev/xaml/2026/controls/\" />"), "xmlns");

        // A different prefix bound to the controls namespace is the same control (and gets the same checks).
        Safe(s, Wrap($"<v:grid xmlns:v=\"{controlsNs}\" AutoGenerateColumns=\"True\" />"));
        Rejected(s, Wrap($"<v:grid xmlns:v=\"{controlsNs}\" VendorLogo=\"http://evil.example/a.png\" />"), "url-scheme");

        // Control property elements: only declared ones, never for legacy alias-only registrations, never owner-less.
        var legacy = XamlSanitizerOptions.CreateDefault();
        legacy.AllowedControls.Add("badge");
        var legacySanitizer = new XamlSanitizer(legacy);
        Safe(legacySanitizer, Wrap("<c:badge Text=\"3\" />"));
        Rejected(legacySanitizer, Wrap("<c:badge><c:badge.Content /></c:badge>"), "property-element");
        Rejected(s, Wrap("<c:grid><c:grid.columns /></c:grid>"), "property-element");
        Rejected(s, Wrap("<c:grid><c:grid.Columns.Extra /></c:grid>"), "property-element");
        Rejected(s, Wrap("<c:grid><c:grid.Columns xmlns:e=\"http://evil.example/\" /></c:grid>"), "xmlns");
        Rejected(s, Wrap("<c:grid><c:grid.Columns><WebView /></c:grid.Columns></c:grid>"), "element");

        // Control URL attributes: the same bypass attempts as for Image.Source.
        Rejected(s, Wrap("<c:grid VendorLogo=\"{}file:///etc/passwd\" />"), "url-scheme");
        Rejected(s, Wrap("<c:grid VendorLogo=\" http://evil.example/a.png \" />"), "url-scheme");
        Rejected(s, Wrap("<c:grid VendorLogo=\"{OnPlatform Android=file:///x}\" />"), "url-binding");
        Rejected(s, Wrap("<c:grid VendorLogo=\"../x.png\" />"), "url-scheme");

        // Descriptor-only attributes cannot be reached through styles (TargetType/Property must be core).
        Rejected(s, Wrap("<Style TargetType=\"Label\"><Setter Property=\"VendorLogo\" Value=\"file:///x\" /></Style>"), "setter-property");
        Rejected(s, Wrap("<Style TargetType=\"grid\" />"), "target-type");

        // Host allow-list applies to control URL attributes too.
        var hosts = XamlSanitizerOptions.CreateDefault().AddControl(new XamlControlDescriptor { Alias = "grid", Attributes = ["VendorLogo"], UrlAttributes = ["VendorLogo"] });
        hosts.AllowedUrlHosts.Add("cdn.example.com");
        Rejected(new XamlSanitizer(hosts), Wrap("<c:grid VendorLogo=\"https://evil.example/a.png\" />"), "url-host");
        Safe(new XamlSanitizer(hosts), Wrap("<c:grid VendorLogo=\"https://cdn.example.com/a.png\" />"));
    }

    [Fact]
    public void DesignerManifest_CannotSwitchOffUrlChecks()
    {
        var manifest = new DesignerManifest { UrlAttributes = ["VendorLogo"] };
        var options = manifest.ToSanitizerOptions();
        Assert.Contains("Source", options.UrlAttributes);
        Assert.Contains("VendorLogo", options.UrlAttributes);
        var result = new XamlSanitizer(options).Sanitize(Wrap("<Image Source=\"file:///etc/passwd\" />"));
        Assert.False(result.IsSafe);
    }

    [Fact]
    public void ControlDescriptor_IsCopied()
    {
        var descriptor = new XamlControlDescriptor { Alias = "grid", Attributes = ["A"] };
        var options = XamlSanitizerOptions.CreateDefault().AddControl(descriptor);
        descriptor.Attributes.Add("Clicked");
        var sanitizer = new XamlSanitizer(options);
        options.Controls["grid"].Attributes.Add("Tapped");
        Rejected(sanitizer, Wrap("<c:grid Clicked=\"x\" />"), "attribute");
        Rejected(sanitizer, Wrap("<c:grid Tapped=\"x\" />"), "attribute");

        var clone = options.Clone();
        clone.Controls["grid"].Attributes.Add("Other");
        Assert.DoesNotContain("Other", options.Controls["grid"].Attributes);

        var copy = new XamlControlDescriptor { Alias = "a", Description = "d", Category = "c", InheritCommonAttributes = false, UrlAttributes = ["U"], PropertyElements = ["P"] }.Clone();
        Assert.Equal(("a", "d", "c", false), (copy.Alias, copy.Description, copy.Category, copy.InheritCommonAttributes));
        Assert.Equal(["U"], copy.UrlAttributes);
        Assert.Equal(["P"], copy.PropertyElements);
    }

    [Theory]
    [InlineData("grid", true)]
    [InlineData("sf-Data_Grid2", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("1grid", false)]
    [InlineData("_grid", false)]
    [InlineData("grid.Columns", false)]
    [InlineData("gr id", false)]
    [InlineData("grïd", false)]
    [InlineData("x:grid", false)]
    public void ControlAlias_Validation(string? alias, bool valid)
    {
        Assert.Equal(valid, XamlSanitizerOptions.IsValidAlias(alias));
        if (!valid)
        {
            Assert.Throws<ArgumentException>(() => XamlSanitizerOptions.CreateDefault().AddControl(new XamlControlDescriptor { Alias = alias! }));
        }
    }

    [Fact]
    public void ControlAlias_LengthLimit()
    {
        Assert.True(XamlSanitizerOptions.IsValidAlias(new string('a', 64)));
        Assert.False(XamlSanitizerOptions.IsValidAlias(new string('a', 65)));
    }

    [Fact]
    public void Manifest_RegistersEveryControl_AndRoundTripsAsJson()
    {
        var manifest = new ControlManifest
        {
            Name = "vendor",
            Version = "2.1.0",
            Controls = [new XamlControlDescriptor { Alias = "chart", Category = "Data", UrlAttributes = ["Logo"], Attributes = ["Logo"] }, new XamlControlDescriptor { Alias = "gauge" }],
        };
        var options = XamlSanitizerOptions.CreateDefault().AddManifest(manifest);
        Assert.Equal(["chart", "gauge"], options.Controls.Keys.OrderBy(k => k, StringComparer.Ordinal));

        var json = JsonSerializer.Serialize(manifest, XamlRJsonContext.Default.ControlManifest);
        var back = JsonSerializer.Deserialize(json, XamlRJsonContext.Default.ControlManifest)!;
        Assert.Equal("vendor", back.Name);
        Assert.Equal("2.1.0", back.Version);
        Assert.Equal(["Logo"], back.Controls[0].UrlAttributes);

        Assert.Throws<ArgumentNullException>(() => XamlSanitizerOptions.CreateDefault().AddManifest(null!));
        Assert.Throws<ArgumentNullException>(() => XamlSanitizerOptions.CreateDefault().AddControl(null!));
        Assert.Throws<ArgumentException>(() => XamlSanitizerOptions.CreateDefault().AddManifest(new ControlManifest { Controls = [new XamlControlDescriptor { Alias = "bad alias" }] }));
    }

    [Fact]
    public void ResourceOptions()
    {
        var s = new XamlSanitizer(XamlSanitizerOptions.CreateForResources());
        Safe(s, $"<ResourceDictionary {Ns}><Color x:Key=\"Accent\">#512BD4</Color><Style TargetType=\"Label\"><Setter Property=\"TextColor\" Value=\"{{StaticResource Accent}}\" /></Style><ControlTemplate x:Key=\"Card\"><Border><ContentPresenter /></Border></ControlTemplate></ResourceDictionary>");
        Rejected(s, Wrap(string.Empty), "root");
        Rejected(s, $"<ResourceDictionary {Ns}><Style TargetType=\"Label\"><Setter Property=\"Text\" Value=\"{{x:Static A.B}}\" /></Style></ResourceDictionary>", "markup");
        Rejected(s, $"<ResourceDictionary {Ns}><ControlTemplate x:Key=\"T\"><Label Text=\"{{TemplateBinding Text}}\" /></ControlTemplate></ResourceDictionary>", "markup");
        Rejected(s, $"<ResourceDictionary {Ns}><ControlTemplate x:Key=\"T\"><WebView /></ControlTemplate></ResourceDictionary>", "element");

        // ControlTemplate stays out of ordinary screens.
        Rejected(XamlSanitizer.Default, Wrap("<ControlTemplate />"), "element");
    }

    [Theory]
    [InlineData("1.0", "1.0", true)]
    [InlineData("1.0", "1.2", true)]
    [InlineData("1", "1.0", true)]
    [InlineData("1.3", "1.2", false)]
    [InlineData("2.0", "1.9", false)]
    [InlineData("1.0", "2.0", false)]
    [InlineData(null, "1.0", false)]
    [InlineData("1.0", null, false)]
    [InlineData("x", "1.0", false)]
    public void Dialect_Satisfies(string? required, string? available, bool expected)
    {
        Assert.Equal(expected, XamlDialect.Satisfies(required, available));
        Assert.True(XamlDialect.Satisfies(XamlDialect.Version, XamlDialect.Version));
    }

    [Fact]
    public void NewMessages_RoundTrip()
    {
        var pack = Assert.IsType<ResourcePack>(Assert.Single(ProtocolSerializer.DeserializeBatch(ProtocolSerializer.Serialize(new ResourcePack { Version = "abc", Xaml = "<ResourceDictionary />" }))));
        Assert.Equal("abc", pack.Version);
        Assert.Equal("<ResourceDictionary />", pack.Xaml);
        Assert.Contains("\"t\":\"resources\"", ProtocolSerializer.Serialize(pack), StringComparison.Ordinal);

        var ackJson = ProtocolSerializer.Serialize(new HelloAck { Compatibility = AppCompatibility.UpdateRequired, MinAppVersion = "2.0.0", UpdateUrl = "https://store.example/app" });
        Assert.Contains("\"compatibility\":\"UpdateRequired\"", ackJson, StringComparison.Ordinal);
        var ack = Assert.IsType<HelloAck>(Assert.Single(ProtocolSerializer.DeserializeBatch(ackJson)));
        Assert.Equal(AppCompatibility.UpdateRequired, ack.Compatibility);
        Assert.Equal("2.0.0", ack.MinAppVersion);
        Assert.Equal(XamlDialect.Version, ack.DialectVersion);

        Assert.True(ProtocolSerializer.TryDeserializeClientMessage(ProtocolSerializer.Serialize(new ClientHello { MauiVersion = "10.0.101", ResourcePackVersion = "abc" }), out var hello, out _));
        var h = Assert.IsType<ClientHello>(hello);
        Assert.Equal("10.0.101", h.MauiVersion);
        Assert.Equal("abc", h.ResourcePackVersion);
        Assert.Equal(XamlDialect.Version, h.DialectVersion);
    }

    private static ValidationReport Lint(string body, params ScreenRule[] rules) => XamlLinter.Validate(Wrap(body), rules);

    private static void HasDiagnostic(ValidationReport report, string code, DiagnosticSeverity severity)
    {
        Assert.True(report.Diagnostics.Any(d => d.Code == code && d.Severity == severity), $"Expected {severity} '{code}', got: {string.Join("; ", report.Diagnostics.Select(d => d.Code))}");
    }

    [Fact]
    public void Linter_ValidTemplate()
    {
        var report = Lint(
            "<VerticalStackLayout><Entry x:Name=\"Email\" Text=\"{Binding Values[email]}\" /><Button x:Name=\"Send\" xr:Action.Name=\"auth.login\" xr:Action.Debounce=\"300\" xr:Action.Optimistic=\"local.set\" /></VerticalStackLayout>",
            new ScreenRule { Kind = RuleKind.Enabled, Target = "Send", Expression = "len(Values.email) > 3" },
            new ScreenRule { Kind = RuleKind.Validate, Target = "email", Expression = "len(Values.email) > 0", Message = "Required" },
            new ScreenRule { Kind = RuleKind.Calc, Target = "count", Expression = "len(Values.email)" });
        Assert.True(report.IsValid, string.Join("; ", report.Diagnostics.Select(d => d.Code + ": " + d.Message)));
        Assert.Empty(report.Diagnostics);
        Assert.NotNull(report.NormalizedXaml);
    }

    [Fact]
    public void Linter_SanitizerViolationsAreErrors()
    {
        var report = Lint("<WebView />", new ScreenRule { Kind = RuleKind.Visible, Target = "Missing", Expression = "true" });
        Assert.False(report.IsValid);
        Assert.Null(report.NormalizedXaml);
        HasDiagnostic(report, "sanitizer/element", DiagnosticSeverity.Error);

        // Targets cannot be checked against an unsafe document.
        Assert.DoesNotContain(report.Diagnostics, d => d.Code == "rule/target");
    }

    [Theory]
    [InlineData("<Label Text=\"{Binding Values[a.b]}\" />", "lint/dotted-key")]
    [InlineData("<Button Command=\"{Binding Actions[cart.add]}\" />", "lint/dotted-key")]
    [InlineData("<Label Text=\"{Binding Values[]}\" />", "lint/empty-key")]
    [InlineData("<StackLayout><Label x:Name=\"A\" /><Label x:Name=\"A\" /></StackLayout>", "lint/duplicate-name")]
    [InlineData("<Button xr:Action.Name=\"login\" />", "lint/action-name")]
    [InlineData("<Button xr:Action.Name=\"cart:add\" />", "lint/action-name")]
    [InlineData("<Button xr:Action.Name=\"cart.add\" xr:Action.Optimistic=\"cart.inc\" />", "lint/optimistic-local")]
    [InlineData("<Button xr:Action.Name=\"cart.add\" xr:Action.Debounce=\"abc\" />", "lint/debounce")]
    [InlineData("<Button xr:Action.Name=\"cart.add\" xr:Action.Debounce=\"70000\" />", "lint/debounce")]
    [InlineData("<Button xr:Action.Name=\"cart.add\" xr:Action.Debounce=\"-1\" />", "lint/debounce")]
    public void Linter_Errors(string body, string code)
    {
        var report = Lint(body);
        Assert.False(report.IsValid);
        HasDiagnostic(report, code, DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("<Entry xr:Action.Debounce=\"300\" />", "lint/debounce-without-action")]
    [InlineData("<Button xr:Action.Name=\"cart.add\" Command=\"{Binding Actions[cart:add]}\" />", "lint/double-action")]
    public void Linter_Warnings(string body, string code)
    {
        var report = Lint(body);
        Assert.True(report.IsValid);
        HasDiagnostic(report, code, DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Linter_BoundActionNamesAreNotLinted()
    {
        Assert.True(Lint("<Button xr:Action.Name=\"{Binding Values[action]}\" xr:Action.Optimistic=\"{Binding Values[o]}\" />").IsValid);
    }

    [Fact]
    public void Linter_Rules()
    {
        var report = Lint(
            "<Label x:Name=\"Total\" />",
            new ScreenRule { Kind = RuleKind.Visible, Target = "Total", Expression = "Values.x >" },
            new ScreenRule { Kind = RuleKind.Enabled, Target = "Missing", Expression = "true" },
            new ScreenRule { Kind = RuleKind.Calc, Target = "a.b", Expression = "1" },
            new ScreenRule { Kind = RuleKind.Validate, Target = "email", Expression = "true" });
        Assert.False(report.IsValid);
        HasDiagnostic(report, "rule/expression", DiagnosticSeverity.Error);
        Assert.Equal(2, report.Diagnostics.Count(d => d.Code == "rule/target"));
        HasDiagnostic(report, "rule/message", DiagnosticSeverity.Warning);
    }

    /// <summary>Linter checks on authoring XAML: xr:Meta.* and xr:Values.</summary>
    [Fact]
    public void Linter_AuthoringCarriesFormerDocumentChecks()
    {
        static ValidationReport V(string body, string attributes = "", XamlSanitizerOptions? options = null) =>
            XamlLinter.ValidateAuthoring($"<ContentView {Ns} {attributes}>{body}</ContentView>", options);

        Assert.True(V("<Label Text=\"x\" />").IsValid);
        HasDiagnostic(V("<Label />", "xr:Meta.MinAppVersion=\"x\""), "meta/app-version", DiagnosticSeverity.Error);
        HasDiagnostic(V("<Label />", "xr:Meta.MinAppVersion=\"3.0\" xr:Meta.MaxAppVersion=\"2.0\""), "meta/version-range", DiagnosticSeverity.Error);
        HasDiagnostic(V("<Label />", "xr:Meta.Dialect=\"x\""), "meta/dialect", DiagnosticSeverity.Error);
        HasDiagnostic(V("<Label />", "xr:Meta.Dialect=\"1.99\""), "meta/dialect", DiagnosticSeverity.Error);
        HasDiagnostic(V("<xr:Values><xr:Value Key=\"a.b\" Value=\"1\" /></xr:Values><Label />"), "authoring/value-key", DiagnosticSeverity.Error);

        var options = XamlSanitizerOptions.CreateDefault().AddControl(new XamlControlDescriptor { Alias = "card" });
        HasDiagnostic(V("<c:card />", options: options), "meta/requires-controls", DiagnosticSeverity.Warning);
        Assert.Empty(V("<c:card />", "xr:Meta.RequiresControls=\"card\"", options).Diagnostics);
    }

    [Fact]
    public void DesignerManifest_DescribesAndRebuildsOptions()
    {
        var defaults = XamlSanitizerOptions.CreateDefault();
        var manifest = DesignerManifest.FromSanitizerOptions(defaults);
        Assert.Equal(defaults.AllowedElements.OrderBy(x => x, StringComparer.Ordinal), manifest.Elements);
        Assert.Equal(manifest.Elements.OrderBy(x => x, StringComparer.Ordinal), manifest.Elements);
        Assert.Equal(ProtocolVersion.Current, manifest.ProtocolVersion);

        manifest.Elements = ["ContentView", "Label"];
        manifest.ControlPacks.Add(new ControlManifest { Name = "p", Controls = [new XamlControlDescriptor { Alias = "card" }] });
        var rebuilt = manifest.ToSanitizerOptions();
        Assert.Equal(["ContentView", "Label"], rebuilt.AllowedElements.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(defaults.AllowedAttributes, rebuilt.AllowedAttributes);
        Assert.True(rebuilt.Controls.ContainsKey("card"));

        var json = JsonSerializer.Serialize(manifest, XamlRJsonContext.Default.DesignerManifest);
        Assert.Equal(["ContentView", "Label"], JsonSerializer.Deserialize(json, XamlRJsonContext.Default.DesignerManifest)!.Elements);
        Assert.Throws<ArgumentNullException>(() => DesignerManifest.FromSanitizerOptions(null!));
    }

    [Fact]
    public void ManagementModels_RoundTripAsJson()
    {
        var report = XamlLinter.Validate(Wrap("<WebView />"));
        var reportBack = JsonSerializer.Deserialize(JsonSerializer.Serialize(report, XamlRJsonContext.Default.ValidationReport), XamlRJsonContext.Default.ValidationReport)!;
        Assert.False(reportBack.IsValid);
        Assert.Equal(report.Diagnostics[0].Code, reportBack.Diagnostics[0].Code);
        Assert.True(reportBack.Diagnostics[0].Line > 0);
    }
}
