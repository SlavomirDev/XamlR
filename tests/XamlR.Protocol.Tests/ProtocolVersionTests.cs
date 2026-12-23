using System.Reflection;
using XamlR.Protocol.Messages;

namespace XamlR.Protocol.Tests;

public class ProtocolVersionTests
{
    [Theory]
    [InlineData("1", 1, 0, 0)]
    [InlineData("1.2", 1, 2, 0)]
    [InlineData("1.2.3", 1, 2, 3)]
    [InlineData(" 2.0.1 ", 2, 0, 1)]
    [InlineData("1.2.3-beta.1", 1, 2, 3)]
    [InlineData("1.2.3+build.5", 1, 2, 3)]
    [InlineData("0.0.0", 0, 0, 0)]
    [InlineData("10.20.30", 10, 20, 30)]
    public void TryParse_Valid(string text, int major, int minor, int patch)
    {
        Assert.True(ProtocolVersion.TryParse(text, out var v));
        Assert.Equal(new Version(major, minor, patch), v);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.0")]
    [InlineData("1..2")]
    [InlineData("1.x")]
    [InlineData("-1.0.0")]
    [InlineData("+1.0.0")]
    [InlineData("1.-2")]
    [InlineData("99999999999.0.0")]
    [InlineData("1 .0")]
    [InlineData("١.٠.٠")]
    public void TryParse_Invalid(string? text)
    {
        Assert.False(ProtocolVersion.TryParse(text, out var v));
        Assert.Equal(new Version(0, 0, 0), v);
    }

    [Theory]
    [InlineData("1.0.0", true)]
    [InlineData("1.9.7", true)]
    [InlineData("1", true)]
    [InlineData("1.0.0-rc.1", true)]
    [InlineData("0.9.0", false)]
    [InlineData("2.0.0", false)]
    [InlineData("garbage", false)]
    [InlineData(null, false)]
    public void IsSupported_CurrentMajor(string? peer, bool expected)
    {
        Assert.Equal(expected, ProtocolVersion.IsSupported(peer));
    }

    [Fact]
    public void Current_IsConsistent()
    {
        Assert.True(ProtocolVersion.TryParse(ProtocolVersion.Current, out var v));
        Assert.Equal(ProtocolVersion.CurrentMajor, v.Major);
        Assert.True(ProtocolVersion.IsSupported(ProtocolVersion.Current));
        Assert.Equal(ProtocolVersion.Current, new ClientHello().ProtocolVersion);
        Assert.Equal(ProtocolVersion.Current, new HelloAck().ProtocolVersion);
    }

    [Fact]
    public void Constants_AreStable()
    {
        // Wire-level names: renaming any of these breaks deployed clients.
        Assert.Equal("/_xamlr", XamlRConstants.DefaultPathPrefix);
        Assert.Equal("XamlR-Session", XamlRConstants.SessionHeader);
        Assert.Equal("XamlR-Protocol", XamlRConstants.ProtocolHeader);
        Assert.Equal("local.", XamlRConstants.Actions.LocalPrefix);
        Assert.StartsWith(XamlRConstants.Actions.DevicePrefix, XamlRConstants.Actions.DeviceOpenUrl, StringComparison.Ordinal);
        Assert.StartsWith(XamlRConstants.Actions.NavPrefix, XamlRConstants.Actions.NavPush, StringComparison.Ordinal);
        Assert.StartsWith(XamlRConstants.Actions.LocalPrefix, XamlRConstants.Actions.LocalSet, StringComparison.Ordinal);
        Assert.Equal("Receive", XamlRConstants.HubMethods.Receive);
    }

    [Fact]
    public void ErrorCodes_AreDistinctSnakeCase()
    {
        var codes = typeof(ErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (string)f.GetValue(null)!).ToList();
        Assert.True(codes.Count >= 10);
        Assert.Contains("invalid_markup", codes);
        Assert.Equal(codes.Count, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, c => Assert.Matches("^[a-z_]+$", c));
    }
}
