using System.Xml;
using System.Xml.Linq;

namespace XamlR.Protocol.Xaml;

/// <summary>
/// Version of the XamlR XAML dialect: the default allow-lists in <see cref="XamlSanitizerOptions"/> and the
/// <c>xr:</c> attached properties. Bump the minor version when the allow-lists grow, the major version when anything
/// is removed or changes meaning. Clients announce their dialect in <c>ClientHello.DialectVersion</c>; the server
/// never sends a template that requires a newer dialect than the client's.
/// </summary>
/// <remarks>
/// Some additions only decorate a screen (<see cref="Decorative"/>): a client of an older dialect gets the screen without them
/// (<see cref="ForClient"/>) instead of a fallback. So a screen requires <see cref="DefaultRequired"/> unless it says otherwise.
/// </remarks>
public static class XamlDialect
{
    /// <summary>The dialect implemented by this assembly.</summary>
    /// <remarks>1.1: <c>xr:Animate.*</c>. 1.2: <c>xr:Shared</c> (decorative). 1.3: <c>xr:Scroll.*</c> (decorative). 1.4: <c>xr:Scroll.Pull</c> (decorative). 1.5: <c>xr:Hold.*</c> (decorative).</remarks>
    public const string Version = "1.5";

    /// <summary>
    /// The dialect a screen requires unless it declares one (<c>xr:Meta.Dialect</c>, <c>XamlROptions.ScreenDialectVersion</c>): the
    /// newest dialect whose additions are not all <see cref="Decorative"/>. Content using newer decorative attributes reaches clients
    /// of this dialect through <see cref="ForClient"/>.
    /// </summary>
    public const string DefaultRequired = "1.1";

    /// <summary>
    /// <c>xr:</c> attributes that only decorate a screen, with the dialect that added them: removed from the XAML sent to a client
    /// of an older dialect (<see cref="ForClient"/>). Such a client shows the screen without them.
    /// </summary>
    public static IReadOnlyList<(string Since, string Attribute)> Decorative { get; } =
        [("1.2", "Shared"), ("1.3", "Scroll.Source"), ("1.3", "Scroll.Effect"), ("1.3", "Scroll.Snap"), ("1.4", "Scroll.Pull"), ("1.5", "Hold.Name"), ("1.5", "Hold.Parameter")];

    /// <summary>
    /// Returns <see langword="true"/> when content written for <paramref name="required"/> can be rendered by a client
    /// implementing <paramref name="available"/>: same major version and a minor version not lower than required.
    /// Unparseable versions are treated as incompatible.
    /// </summary>
    /// <param name="required">Dialect the content needs.</param>
    /// <param name="available">Dialect the client implements.</param>
    public static bool Satisfies(string? required, string? available)
    {
        if (!ProtocolVersion.TryParse(required, out var need) || !ProtocolVersion.TryParse(available, out var have))
        {
            return false;
        }

        return need.Major == have.Major && have.Minor >= need.Minor;
    }

    /// <summary>
    /// The XAML a client of <paramref name="clientDialect"/> receives: <paramref name="xaml"/> (sanitized) without the
    /// <see cref="Decorative"/> attributes of newer dialects. Returns the same string when there is nothing to remove.
    /// </summary>
    /// <param name="xaml">Sanitized XAML.</param>
    /// <param name="clientDialect">The client's <c>ClientHello.DialectVersion</c>.</param>
    public static string ForClient(string xaml, string? clientDialect)
    {
        if (xaml is null)
        {
            throw new ArgumentNullException(nameof(xaml));
        }

        var strip = Decorative.Where(d => !Satisfies(d.Since, clientDialect)).Select(d => d.Attribute).ToList();
        if (strip.Count == 0 || !strip.Any(a => xaml.Contains(a, StringComparison.Ordinal)))
        {
            return xaml;
        }

        XElement root;
        try
        {
            root = XElement.Parse(xaml, LoadOptions.None);
        }
        catch (XmlException)
        {
            return xaml;
        }

        XNamespace xr = XamlNamespaces.XamlR;
        var attributes = root.DescendantsAndSelf().Attributes().Where(a => a.Name.Namespace == xr && strip.Contains(a.Name.LocalName)).ToList();
        if (attributes.Count == 0)
        {
            return xaml;
        }

        foreach (var attribute in attributes)
        {
            attribute.Remove();
        }

        // The same serialization as XamlSanitizer's output.
        return root.ToString(SaveOptions.DisableFormatting | SaveOptions.OmitDuplicateNamespaces);
    }
}
