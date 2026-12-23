using XamlR.Protocol.Authoring;
using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Tests;

public class SharedElementTests
{
    private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\"";

    private static string Wrap(string body) => $"<ContentView {Ns}>{body}</ContentView>";

    [Fact]
    public void Shared_is_allowed_on_any_element_literal_or_bound_also_in_templates()
    {
        var xaml = Wrap(
            "<VerticalStackLayout><Image Source=\"lamp.png\" xr:Shared=\"dev_42\" /><Label Text=\"Lamp\" xr:Shared=\"dev_42:title\" />" +
            "<CollectionView><CollectionView.ItemTemplate><DataTemplate><Border xr:Shared=\"{Binding [id]}\">" +
            "<Label Text=\"{Binding [name]}\" xr:Shared=\"{Binding [id], StringFormat='{0}:title'}\" /></Border></DataTemplate>" +
            "</CollectionView.ItemTemplate></CollectionView></VerticalStackLayout>");

        var result = XamlSanitizer.Default.Sanitize(xaml);

        Assert.True(result.IsSafe, result.ToString());
        Assert.True(XamlLinter.Validate(xaml).IsValid);
    }

    [Fact]
    public void Shared_takes_only_allowed_markup()
    {
        Assert.Contains(XamlSanitizer.Default.Sanitize(Wrap("<Label xr:Shared=\"{x:Static A.B}\" />")).Violations, v => v.Rule == "markup");
        Assert.Contains(XamlSanitizer.Default.Sanitize(Wrap("<Label xr:Shared.Key=\"dev_1\" />")).Violations, v => v.Rule == "xr-attribute");
        Assert.Contains(XamlSanitizer.Default.Sanitize(Wrap("<Label xr:SharedFlight.Key=\"dev_1\" />")).Violations, v => v.Rule == "xr-attribute");
    }

    [Theory]
    [InlineData("dev 42")]
    [InlineData("dev/42")]
    [InlineData("")]
    public void Linter_rejects_bad_literal_keys(string key)
    {
        var report = XamlLinter.Validate(Wrap($"<Label xr:Shared=\"{key}\" />"));

        Assert.False(report.IsValid);
        Assert.Contains(report.Diagnostics, d => d.Code == "lint/shared-key" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Shared_is_part_of_dialect_one_point_two()
    {
        Assert.Contains("Shared", XamlSanitizerOptions.DefaultXamlRAttributes);
        Assert.True(XamlDialect.Satisfies("1.2", XamlDialect.Version));
        Assert.False(XamlDialect.Satisfies("1.2", "1.1"));
    }

    [Fact]
    public void Shared_is_decorative_so_screens_still_require_only_one_point_one()
    {
        Assert.Contains(XamlDialect.Decorative, d => d.Since == "1.2" && d.Attribute == "Shared");
        Assert.All(XamlDialect.Decorative, d =>
        {
            Assert.False(XamlDialect.Satisfies(d.Since, XamlDialect.DefaultRequired));
            Assert.True(XamlDialect.Satisfies(d.Since, XamlDialect.Version));
        });
        Assert.True(XamlDialect.Satisfies(XamlDialect.DefaultRequired, "1.1"));
        Assert.Equal(XamlDialect.DefaultRequired, AuthoringXaml.Compile(Wrap("<Label xr:Shared=\"dev_1\" />")).Meta.DialectVersion);
    }

    [Fact]
    public void An_older_client_gets_the_screen_without_shared_keys()
    {
        var sanitized = XamlSanitizer.Default.Sanitize(Wrap(
            "<Grid><Label Text=\"a\" xr:Shared=\"dev_1\" xr:Animate.Appear=\"FadeIn\" /><CollectionView><CollectionView.ItemTemplate><DataTemplate>" +
            "<Label Text=\"{Binding [name]}\" xr:Shared=\"{Binding [id], StringFormat='{0}:title'}\" /></DataTemplate>" +
            "</CollectionView.ItemTemplate></CollectionView></Grid>")).Xaml!;

        var old = XamlDialect.ForClient(sanitized, "1.1");

        Assert.DoesNotContain("Shared", old, StringComparison.Ordinal);
        Assert.Contains("xr:Animate.Appear=\"FadeIn\"", old, StringComparison.Ordinal);
        Assert.Contains("{Binding [name]}", old, StringComparison.Ordinal);
        // What a 1.1 client's sanitizer accepts.
        var dialect11 = XamlSanitizerOptions.CreateDefault();
        dialect11.AllowedXamlRAttributes.Remove("Shared");
        Assert.True(new XamlSanitizer(dialect11).Sanitize(old).IsSafe);
        Assert.False(new XamlSanitizer(dialect11).Sanitize(sanitized).IsSafe);

        Assert.Same(sanitized, XamlDialect.ForClient(sanitized, "1.2"));
        Assert.DoesNotContain("Shared", XamlDialect.ForClient(sanitized, null), StringComparison.Ordinal);
        var plain = XamlSanitizer.Default.Sanitize(Wrap("<Label Text=\"Shared\" />")).Xaml!;
        Assert.Same(plain, XamlDialect.ForClient(plain, "1.1"));
    }

    [Fact]
    public void Resource_packs_take_no_shared_keys()
    {
        var pack = "<ResourceDictionary " + Ns + "><ControlTemplate x:Key=\"t\"><Label xr:Shared=\"dev_1\" /></ControlTemplate></ResourceDictionary>";

        Assert.Contains(new XamlSanitizer(XamlSanitizerOptions.CreateForResources()).Sanitize(pack).Violations, v => v.Rule == "xr-attribute");
    }
}
