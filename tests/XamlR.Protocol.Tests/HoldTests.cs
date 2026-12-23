using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Tests;

/// <summary>An action run by holding an element (ARCHITECTURE §35).</summary>
public class HoldTests
{
    private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\"";

    private static string Wrap(string body) => $"<ContentView {Ns}>{body}</ContentView>";

    [Fact]
    public void A_hold_passes_the_sanitizer_and_a_client_before_one_point_five_gets_the_element_without_it()
    {
        var result = XamlSanitizer.Default.Sanitize(Wrap(
            "<Border xr:Shared=\"dev_7\" xr:Hold.Name=\"nav.push\" xr:Hold.Parameter=\"{Binding Values[menu]}\"><Border.GestureRecognizers>" +
            "<TapGestureRecognizer xr:Action.Name=\"device.toggle\" xr:Action.Parameter=\"7\" /></Border.GestureRecognizers></Border>"));
        Assert.True(result.IsSafe, result.ToString());
        Assert.Contains(XamlSanitizer.Default.Sanitize(Wrap("<Border xr:Hold.Script=\"x\" />")).Violations, v => v.Rule == "xr-attribute");

        var current = XamlDialect.ForClient(result.Xaml!, "1.5");
        Assert.Contains("Hold.Name=\"nav.push\"", current, StringComparison.Ordinal);
        Assert.Contains("Hold.Parameter=\"{Binding Values[menu]}\"", current, StringComparison.Ordinal);

        // The tap and the shared key stay: the screen is the same but for the hold.
        var older = XamlDialect.ForClient(result.Xaml!, "1.4");
        Assert.DoesNotContain("Hold.", older, StringComparison.Ordinal);
        Assert.Contains("Action.Name=\"device.toggle\"", older, StringComparison.Ordinal);
        Assert.Contains("Shared=\"dev_7\"", older, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<Border xr:Hold.Name=\"nav:push\" />", "lint/action-name", DiagnosticSeverity.Error)]
    [InlineData("<Border xr:Hold.Parameter=\"7\" />", "lint/hold-without-name", DiagnosticSeverity.Warning)]
    [InlineData("<Border><Border.GestureRecognizers><TapGestureRecognizer xr:Hold.Name=\"nav.push\" /></Border.GestureRecognizers></Border>", "lint/hold-target", DiagnosticSeverity.Warning)]
    public void The_linter_names_hold_mistakes(string body, string code, DiagnosticSeverity severity)
    {
        var report = XamlLinter.Validate(Wrap("<Grid>" + body + "</Grid>"));
        Assert.Contains(report.Diagnostics, d => d.Code == code && d.Severity == severity);
    }
}
