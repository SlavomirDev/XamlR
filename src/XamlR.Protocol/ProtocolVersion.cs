using System.Globalization;

namespace XamlR.Protocol;

/// <summary>
/// Protocol version handling. Versions follow semver (<c>MAJOR.MINOR.PATCH</c>). A server must accept the
/// current major version and the previous one (N-1).
/// </summary>
public static class ProtocolVersion
{
    /// <summary>The protocol version implemented by this assembly.</summary>
    public const string Current = "1.1.0";

    /// <summary>Major component of <see cref="Current"/>.</summary>
    public const int CurrentMajor = 1;

    /// <summary>
    /// Parses a semver string (<c>1</c>, <c>1.2</c>, <c>1.2.3</c>; pre-release/build suffixes are ignored).
    /// </summary>
    /// <param name="value">Version text.</param>
    /// <param name="version">Parsed version on success; <c>0.0.0</c> otherwise.</param>
    /// <returns><see langword="true"/> when <paramref name="value"/> is a valid version.</returns>
    public static bool TryParse(string? value, out Version version)
    {
        version = new Version(0, 0, 0);
        if (value is null || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        var cut = text.IndexOfAny(['-', '+']);
        if (cut >= 0)
        {
            text = text.Substring(0, cut);
        }

        var parts = text.Split('.');
        if (parts.Length is < 1 or > 3)
        {
            return false;
        }

        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return false;
            }
        }

        version = new Version(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when a peer speaking <paramref name="peerVersion"/> can talk to an
    /// implementation of <see cref="Current"/>: the same major version or exactly one major behind (N-1).
    /// </summary>
    /// <param name="peerVersion">The version announced by the peer.</param>
    public static bool IsSupported(string? peerVersion)
    {
        if (!TryParse(peerVersion, out var v))
        {
            return false;
        }

        return v.Major == CurrentMajor || (v.Major > 0 && v.Major == CurrentMajor - 1);
    }
}
