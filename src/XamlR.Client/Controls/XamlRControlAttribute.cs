namespace XamlR.Client;

/// <summary>
/// Marks a MAUI control as usable in server XAML as <c>&lt;c:alias /&gt;</c> without a JSON manifest:
/// <code>
/// [XamlRControl("video-card", Version = "2")]
/// public sealed class VideoCard : ContentView
/// {
///     public static readonly BindableProperty TitleProperty = BindableProperty.Create(nameof(Title), typeof(string), typeof(VideoCard));
///     public string Title { get =&gt; (string)GetValue(TitleProperty); set =&gt; SetValue(TitleProperty, value); }
/// }
/// </code>
/// Register it with <c>.AddControl&lt;VideoCard&gt;()</c> (trimming-safe), all marked controls of the app with the generated
/// <c>.AddXamlRControls()</c> (trimming-safe, needs the XamlR.Client.Generators analyzer that ships in the package) or
/// <c>.AddControlsFromAssembly(assembly)</c> (reflection, not trimming-safe). The allowed attributes are the public
/// <see cref="BindableProperty"/> fields declared by the control and its non-MAUI base classes (<c>TitleProperty</c> → <c>Title</c>);
/// <see cref="ImageSource"/> and <see cref="Uri"/> properties are URL attributes (literal https or bundled file names only).
/// Fine-tune with <see cref="Exclude"/>, <see cref="Attributes"/>, <see cref="PropertyElements"/>, <see cref="UrlAttributes"/> or
/// <see cref="XamlRIgnoreAttribute"/>, <see cref="XamlRUrlAttribute"/> and <see cref="XamlRPropertyElementAttribute"/> on
/// properties. The control descriptor is sent to the server in the hello, so the server and the designer know the control too.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class XamlRControlAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="alias">Element name in XAML: a letter followed by letters, digits, <c>_</c> or <c>-</c> (max 64).</param>
    public XamlRControlAttribute(string alias) => Alias = alias;

    /// <summary>Element name in XAML (<c>&lt;c:alias /&gt;</c>).</summary>
    public string Alias { get; }

    /// <summary>
    /// Control version (semver, default <c>1</c>). Bump it on every change visible to screens; screens require a minimum with
    /// <c>xr:Meta.RequiresControls="alias@2"</c> and older apps get the screen's fallback instead.
    /// </summary>
    public string? Version { get; set; }

    /// <summary>Designer palette category.</summary>
    public string? Category { get; set; }

    /// <summary>Designer description.</summary>
    public string? Description { get; set; }

    /// <summary>Property names that must not be settable from server XAML.</summary>
    public string[]? Exclude { get; set; }

    /// <summary>Extra attribute names to allow (e.g. plain CLR properties).</summary>
    public string[]? Attributes { get; set; }

    /// <summary>Properties allowed as property elements <c>&lt;c:alias.Property&gt;</c> (e.g. <c>Columns</c>).</summary>
    public string[]? PropertyElements { get; set; }

    /// <summary>Extra attributes that hold URLs or image sources.</summary>
    public string[]? UrlAttributes { get; set; }

    /// <summary>
    /// Property elements whose content is built only when the control first puts it on the page, e.g. the body of a closed sheet
    /// (ARCHITECTURE §34). Each is a property element too. The control must keep the value off the page until it is needed.
    /// </summary>
    public string[]? Deferred { get; set; }

    /// <summary>Whether the common MAUI attribute allow-list applies too (default <see langword="true"/>).</summary>
    public bool InheritCommonAttributes { get; set; } = true;
}

/// <summary>Keeps a bindable property of a <see cref="XamlRControlAttribute"/> control out of the server XAML allow-list.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class XamlRIgnoreAttribute : Attribute
{
}

/// <summary>Marks a property of a <see cref="XamlRControlAttribute"/> control as a URL (literal https or a bundled file name only).</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class XamlRUrlAttribute : Attribute
{
}

/// <summary>Marks a property of a <see cref="XamlRControlAttribute"/> control as a property element (<c>&lt;c:alias.Property&gt;</c>) instead of an attribute.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class XamlRPropertyElementAttribute : Attribute
{
}
