using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Tests;

/// <summary>Control versions in xr:Meta.RequiresControls ("alias@2") and in hello descriptors (ARCHITECTURE §20).</summary>
public class ControlRequirementTests
{
    [Theory]
    [InlineData("stars", "stars", null)]
    [InlineData(" stars@2 ", "stars", "2.0.0")]
    [InlineData("video-card@1.3", "video-card", "1.3.0")]
    public void Requirements_parse_into_alias_and_minimum_version(string text, string alias, string? version)
    {
        Assert.True(ControlRequirement.TryParse(text, out var parsedAlias, out var parsedVersion));
        Assert.Equal(alias, parsedAlias);
        Assert.Equal(version, parsedVersion?.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("1stars")]
    [InlineData("stars@")]
    [InlineData("stars@two")]
    [InlineData("st ars")]
    public void Malformed_requirements_are_rejected(string text) => Assert.False(ControlRequirement.TryParse(text, out _, out _));

    [Fact]
    public void Requirements_are_checked_against_announced_aliases_and_descriptor_versions()
    {
        XamlControlDescriptor[] descriptors = [new() { Alias = "stars", Version = "2.1" }, new() { Alias = "plain" }];
        string[] aliases = ["stars", "plain", "legacy"];

        Assert.True(ControlRequirement.IsSatisfied("stars", aliases, descriptors));
        Assert.True(ControlRequirement.IsSatisfied("stars@2", aliases, descriptors));
        Assert.False(ControlRequirement.IsSatisfied("stars@3", aliases, descriptors));
        Assert.True(ControlRequirement.IsSatisfied("plain@1", aliases, descriptors));
        Assert.False(ControlRequirement.IsSatisfied("plain@1.1", aliases, descriptors));
        Assert.True(ControlRequirement.IsSatisfied("legacy@1", aliases, null));
        Assert.False(ControlRequirement.IsSatisfied("missing", aliases, descriptors));
        Assert.False(ControlRequirement.IsSatisfied("stars@bad", aliases, descriptors));
    }

    [Fact]
    public void Descriptor_versions_are_copied_and_default_to_one()
    {
        var descriptor = new XamlControlDescriptor { Alias = "stars", Version = "2" };
        Assert.Equal("2", descriptor.Clone().Version);
        Assert.Equal(new Version(1, 0, 0), ControlRequirement.VersionOf(new XamlControlDescriptor { Alias = "x" }));
    }

    [Fact]
    public void The_linter_accepts_versioned_requirements_and_flags_malformed_ones()
    {
        const string ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\" xmlns:c=\"http://schemas.xamlr.dev/xaml/2026/controls\"";
        var options = XamlSanitizerOptions.CreateDefault().AddControl(new XamlControlDescriptor { Alias = "stars" });

        var good = XamlLinter.ValidateAuthoring($"<ContentView {ns} xr:Meta.RequiresControls=\"stars@2\"><c:stars /></ContentView>", options);
        Assert.True(good.IsValid);
        Assert.DoesNotContain(good.Diagnostics, d => d.Code == "meta/requires-controls");

        var bad = XamlLinter.ValidateAuthoring($"<ContentView {ns} xr:Meta.RequiresControls=\"stars@soon\"><c:stars /></ContentView>", options);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Diagnostics, d => d.Code == "meta/requires-controls" && d.Severity == DiagnosticSeverity.Error);
    }
}
