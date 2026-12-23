using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Management;

/// <summary>Severity of an <see cref="XamlDiagnostic"/>.</summary>
public enum DiagnosticSeverity
{
    /// <summary>The template cannot be saved or published.</summary>
    Error = 0,

    /// <summary>Probably a mistake; saving is allowed.</summary>
    Warning = 1,

    /// <summary>Informational hint.</summary>
    Info = 2,
}

/// <summary>A validation finding for a template.</summary>
public sealed class XamlDiagnostic
{
    /// <summary>Severity.</summary>
    public DiagnosticSeverity Severity { get; set; }

    /// <summary>Stable code, e.g. <c>sanitizer/markup</c>, <c>lint/duplicate-name</c>.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Description.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>1-based line or 0.</summary>
    public int Line { get; set; }

    /// <summary>1-based column or 0.</summary>
    public int Position { get; set; }
}

/// <summary>Result of validating a template (<see cref="XamlLinter"/>).</summary>
public sealed class ValidationReport
{
    /// <summary><see langword="true"/> when there is no <see cref="DiagnosticSeverity.Error"/>.</summary>
    public bool IsValid { get; set; }

    /// <summary>All findings.</summary>
    public List<XamlDiagnostic> Diagnostics { get; set; } = [];

    /// <summary>Normalized XAML from the sanitizer when it passed (for authoring XAML: the compiled wire XAML).</summary>
    public string? NormalizedXaml { get; set; }

    /// <summary>Metadata read from <c>xr:Meta.*</c> (authoring validation only).</summary>
    public Authoring.XamlScreenMeta? Meta { get; set; }

    /// <summary>Rules the screen compiles to (authoring validation only).</summary>
    public List<Messages.ScreenRule> Rules { get; set; } = [];

    /// <summary>Data sources the screen declares (authoring validation only).</summary>
    public List<Messages.DataSourceRef> DataSources { get; set; } = [];
}

/// <summary>
/// Everything a designer needs to build valid XAML for a given server: protocol and dialect versions, allow-lists,
/// registered control packs, known server actions and screens. Served by the management API.
/// </summary>
public sealed class DesignerManifest
{
    /// <summary>Server protocol version.</summary>
    public string ProtocolVersion { get; set; } = Protocol.ProtocolVersion.Current;

    /// <summary>Server XAML dialect version.</summary>
    public string DialectVersion { get; set; } = XamlDialect.Version;

    /// <summary>Allowed MAUI elements.</summary>
    public List<string> Elements { get; set; } = [];

    /// <summary>Allowed property-element names.</summary>
    public List<string> PropertyElements { get; set; } = [];

    /// <summary>Allowed common attributes.</summary>
    public List<string> Attributes { get; set; } = [];

    /// <summary>Allowed <c>xr:</c> attributes.</summary>
    public List<string> XamlRAttributes { get; set; } = [];

    /// <summary>Allowed markup extensions.</summary>
    public List<string> MarkupExtensions { get; set; } = [];

    /// <summary>Attributes that hold URLs.</summary>
    public List<string> UrlAttributes { get; set; } = [];

    /// <summary>Control packs registered on the server.</summary>
    public List<ControlManifest> ControlPacks { get; set; } = [];

    /// <summary>Server action names handled by registered screens (from <c>[OnAction]</c> and screen metadata), plus built-in client actions.</summary>
    public List<string> KnownActions { get; set; } = [];

    /// <summary>Screen ids known to the server (code screens and stored templates).</summary>
    public List<string> ScreenIds { get; set; } = [];

    /// <summary>Data sources registered on the server (<c>AddDataSource</c>), for <c>&lt;xr:Data&gt;</c> pickers and previews.</summary>
    public List<Messages.DataSourceDescriptor> DataSources { get; set; } = [];

    /// <summary>Upload handlers registered on the server (<c>AddUploadHandler</c>), for <c>device.pickFile</c> <c>upload=</c> pickers.</summary>
    public List<Messages.UploadHandlerDescriptor> UploadHandlers { get; set; } = [];

    /// <summary>The server's root screen id (<c>RootScreen</c> option), if any.</summary>
    public string? RootScreen { get; set; }

    /// <summary>Current resource pack version, if any.</summary>
    public string? ResourcePackVersion { get; set; }

    /// <summary>Resource keys (styles, colors, templates) defined by the current resource pack, for <c>StaticResource</c> pickers.</summary>
    public List<string> ResourceKeys { get; set; } = [];

    /// <summary>Builds sanitizer options matching this manifest (default allow-lists replaced by the manifest's non-empty lists).</summary>
    public XamlSanitizerOptions ToSanitizerOptions()
    {
        var options = XamlSanitizerOptions.CreateDefault();
        Replace(options.AllowedElements, Elements);
        Replace(options.AllowedPropertyElements, PropertyElements);
        Replace(options.AllowedAttributes, Attributes);
        Replace(options.AllowedXamlRAttributes, XamlRAttributes);
        Replace(options.AllowedMarkupExtensions, MarkupExtensions);
        // UrlAttributes is a check-list, not an allow-list: replacing it would switch off the https check for
        // still-allowed attributes such as Source, so a manifest can only add to it.
        options.UrlAttributes.UnionWith(UrlAttributes);
        foreach (var pack in ControlPacks)
        {
            options.AddManifest(pack);
        }

        return options;
    }

    /// <summary>Creates a manifest describing the given sanitizer options (control packs are not included; add them separately).</summary>
    /// <param name="options">Options to describe.</param>
    public static DesignerManifest FromSanitizerOptions(XamlSanitizerOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        return new DesignerManifest
        {
            Elements = Sorted(options.AllowedElements),
            PropertyElements = Sorted(options.AllowedPropertyElements),
            Attributes = Sorted(options.AllowedAttributes),
            XamlRAttributes = Sorted(options.AllowedXamlRAttributes),
            MarkupExtensions = Sorted(options.AllowedMarkupExtensions),
            UrlAttributes = Sorted(options.UrlAttributes),
        };
    }

    private static void Replace(HashSet<string> target, List<string> source)
    {
        if (source.Count == 0)
        {
            return;
        }

        target.Clear();
        target.UnionWith(source);
    }

    private static List<string> Sorted(IEnumerable<string> items) => items.OrderBy(x => x, StringComparer.Ordinal).ToList();
}
