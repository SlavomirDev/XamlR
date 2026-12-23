namespace XamlR.Protocol.Xaml;

/// <summary>
/// Allow-list entry for a custom or third-party control (e.g. a Syncfusion grid) used in server XAML as
/// <c>&lt;c:alias ... /&gt;</c>. Descriptors are plain data: the client registers them together with the real CLR type
/// (<c>AddControl&lt;T&gt;</c>), the server and the designer load them from a <see cref="ControlManifest"/>.
/// </summary>
public sealed class XamlControlDescriptor
{
    /// <summary>Alias used as the element name in the <see cref="XamlNamespaces.Controls"/> namespace. Letters, digits, <c>_</c> and <c>-</c>; no dots.</summary>
    public string Alias { get; set; } = string.Empty;

    /// <summary>Optional description for the designer palette.</summary>
    public string? Description { get; set; }

    /// <summary>Palette category for the designer (e.g. <c>Data</c>, <c>Input</c>).</summary>
    public string? Category { get; set; }

    /// <summary>When <see langword="true"/> (default), the common attributes of <see cref="XamlSanitizerOptions.AllowedAttributes"/> are allowed too.</summary>
    public bool InheritCommonAttributes { get; set; } = true;

    /// <summary>Additional attributes (property names) allowed on this control.</summary>
    public List<string> Attributes { get; set; } = [];

    /// <summary>Property names allowed as property elements <c>&lt;c:alias.Property&gt;</c>.</summary>
    public List<string> PropertyElements { get; set; } = [];

    /// <summary>Attributes of this control that hold URLs/image sources and must pass the https check.</summary>
    public List<string> UrlAttributes { get; set; } = [];

    /// <summary>
    /// Version of the control (semver, e.g. <c>2</c> or <c>1.3</c>; <see langword="null"/> means <c>1</c>). Bump it whenever the
    /// control changes in a way screens can notice. Screens gate on it with <c>xr:Meta.RequiresControls="alias@2"</c>
    /// (see <see cref="ControlRequirement"/>).
    /// </summary>
    public string? Version { get; set; }

    /// <summary>Creates a deep copy.</summary>
    public XamlControlDescriptor Clone() => new()
    {
        Alias = Alias,
        Version = Version,
        Description = Description,
        Category = Category,
        InheritCommonAttributes = InheritCommonAttributes,
        Attributes = [.. Attributes],
        PropertyElements = [.. PropertyElements],
        UrlAttributes = [.. UrlAttributes],
    };
}

/// <summary>
/// A named, versioned set of <see cref="XamlControlDescriptor"/>s, typically one per control vendor package
/// (for example a Syncfusion pack). Serializable with <see cref="Serialization.XamlRJsonContext"/>, so it can be
/// exported by the client, committed as <c>*.controls.json</c> and loaded by the server and the designer.
/// </summary>
public sealed class ControlManifest
{
    /// <summary>Pack name, e.g. <c>syncfusion</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Pack version (semver).</summary>
    public string Version { get; set; } = "1.0.0";

    /// <summary>The controls in the pack.</summary>
    public List<XamlControlDescriptor> Controls { get; set; } = [];
}
