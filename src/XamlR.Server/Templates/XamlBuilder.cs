using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using XamlR.Protocol.Xaml;
using XamlR.Server.Internal;

namespace XamlR.Server;

/// <summary>
/// Strongly typed XAML builder. Literal attribute values are escaped (including the XAML <c>{}</c> escape for a
/// leading brace), bindings are generated from validated value keys, and <see cref="ToXaml"/> declares the four
/// allowed namespaces on the root. Start with the factory methods of <see cref="Xaml"/>.
/// </summary>
public sealed partial class XamlElement
{
    private static readonly XNamespace MauiNs = XamlNamespaces.Maui;
    private static readonly XNamespace XNs = XamlNamespaces.Xaml2009;
    private static readonly XNamespace TxNs = XamlNamespaces.XamlR;
    private static readonly XNamespace ControlsNs = XamlNamespaces.Controls;

    private readonly List<(string Name, string Value)> _attributes = [];
    private readonly List<XamlElement> _children = [];

    /// <summary>Creates an element.</summary>
    /// <param name="name">
    /// MAUI element name (e.g. <c>Label</c>), property element (<c>Grid.RowDefinitions</c>) or custom control
    /// (<c>c:card</c>).
    /// </param>
    public XamlElement(string name)
    {
        if (name is null || !ElementNameRegex().IsMatch(name))
        {
            throw new ArgumentException($"'{name}' is not a valid XAML element name.", nameof(name));
        }

        ElementName = name;
    }

    /// <summary>Element name.</summary>
    public string ElementName { get; }

    /// <summary>Child elements.</summary>
    public IReadOnlyList<XamlElement> Children => _children;

    /// <summary>
    /// Sets an attribute to a literal value (booleans as <c>True</c>/<c>False</c>, numbers invariant, braces neutralized
    /// with <see cref="XamlText.Literal"/>, XML-escaped on output).
    /// </summary>
    /// <param name="attribute">Attribute name: <c>Text</c>, <c>Grid.Row</c>, <c>x:Name</c> or <c>xr:Action.Name</c>.</param>
    /// <param name="value">Value; <see langword="null"/> removes the attribute.</param>
    public XamlElement Set(string attribute, object? value)
    {
        ValidateAttribute(attribute);
        _attributes.RemoveAll(a => a.Name == attribute);
        if (value is null)
        {
            return this;
        }

        var text = value switch
        {
            bool b => b ? "True" : "False",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
        _attributes.Add((attribute, XamlText.Literal(text)));
        return this;
    }

    /// <summary>Sets an attribute to a markup extension written verbatim (e.g. <c>{StaticResource Primary}</c>). Only for trusted text.</summary>
    /// <param name="attribute">Attribute name.</param>
    /// <param name="markup">Markup extension starting with <c>{</c>.</param>
    public XamlElement SetMarkup(string attribute, string markup)
    {
        ValidateAttribute(attribute);
        if (markup is null || !markup.StartsWith('{') || !markup.EndsWith('}'))
        {
            throw new ArgumentException("A markup extension must be enclosed in braces.", nameof(markup));
        }

        _attributes.RemoveAll(a => a.Name == attribute);
        _attributes.Add((attribute, markup));
        return this;
    }

    /// <summary>Binds a property to a value: <c>{Binding Values[key]}</c>.</summary>
    /// <param name="property">Property, e.g. <c>Text</c>.</param>
    /// <param name="key">Value key (no dots).</param>
    /// <param name="twoWay">Adds <c>Mode=TwoWay</c> (inputs write back into the value bag).</param>
    public XamlElement Bind(string property, string key, bool twoWay = false) => SetMarkup(property, XamlText.Binding(key, twoWay));

    /// <summary>Sets <c>x:Name</c> (target of rules and <c>ReplaceNode</c>).</summary>
    /// <param name="name">Element name.</param>
    public XamlElement XName(string name)
    {
        if (!ViewCompiler.IsValidName(name))
        {
            throw new ArgumentException($"'{name}' is not a valid x:Name.", nameof(name));
        }

        return Set("x:Name", name);
    }

    /// <summary>Attaches an action: <c>xr:Action.Name</c>, <c>xr:Action.Parameter</c>, <c>xr:Action.Debounce</c>.</summary>
    /// <param name="action">Action name, e.g. <c>cart.setQty</c> or <c>nav.push</c>.</param>
    /// <param name="parameter">Optional parameter.</param>
    /// <param name="debounceMilliseconds">Optional debounce in milliseconds.</param>
    public XamlElement Action(string action, string? parameter = null, int? debounceMilliseconds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        Set("xr:Action.Name", action);
        Set("xr:Action.Parameter", parameter);
        return Set("xr:Action.Debounce", debounceMilliseconds);
    }

    /// <summary>Binds <c>xr:Action.Parameter</c> to a value.</summary>
    /// <param name="key">Value key.</param>
    public XamlElement ActionParameterBinding(string key) => Bind("xr:Action.Parameter", key);

    /// <summary>Runs a local action immediately on every trigger: <c>xr:Action.Optimistic</c> + <c>xr:Action.OptimisticParameter</c>.</summary>
    /// <param name="localAction">Local action, e.g. <c>local.inc</c>.</param>
    /// <param name="parameter">Its parameter, e.g. <c>qty1,1</c>.</param>
    public XamlElement Optimistic(string localAction, string? parameter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localAction);
        Set("xr:Action.Optimistic", localAction);
        return Set("xr:Action.OptimisticParameter", parameter);
    }

    /// <summary>Adds child elements.</summary>
    /// <param name="children">Children (<see langword="null"/> entries are skipped).</param>
    public XamlElement Add(params XamlElement?[] children)
    {
        foreach (var child in children)
        {
            if (child is not null)
            {
                _children.Add(child);
            }
        }

        return this;
    }

    /// <summary>Adds a property element <c>&lt;{ElementName}.{property}&gt;</c> with children.</summary>
    /// <param name="property">Property name, e.g. <c>GestureRecognizers</c>.</param>
    /// <param name="children">Property content.</param>
    public XamlElement Property(string property, params XamlElement[] children) =>
        Add(new XamlElement(ElementName + "." + property).Add(children));

    /// <summary>Sets <c>Text</c>.</summary>
    /// <param name="text">Literal text.</param>
    public XamlElement Text(string? text) => Set("Text", text);

    /// <summary>Sets <c>Title</c>.</summary>
    /// <param name="title">Literal title.</param>
    public XamlElement Title(string? title) => Set("Title", title);

    /// <summary>Sets <c>FontSize</c>.</summary>
    /// <param name="size">Size in device-independent units.</param>
    public XamlElement FontSize(double size) => Set("FontSize", size);

    /// <summary>Sets <c>FontAttributes</c> (<c>Bold</c>, <c>Italic</c>, <c>None</c>).</summary>
    /// <param name="attributes">Font attributes.</param>
    public XamlElement FontAttributes(string attributes) => Set("FontAttributes", attributes);

    /// <summary>Sets <c>TextColor</c>.</summary>
    /// <param name="color">Color name or <c>#RRGGBB</c>.</param>
    public XamlElement TextColor(string color) => Set("TextColor", color);

    /// <summary>Sets <c>BackgroundColor</c>.</summary>
    /// <param name="color">Color name or <c>#RRGGBB</c>.</param>
    public XamlElement BackgroundColor(string color) => Set("BackgroundColor", color);

    /// <summary>Sets <c>Padding</c>.</summary>
    /// <param name="thickness">Thickness, e.g. <c>16</c> or <c>16,8</c>.</param>
    public XamlElement Padding(string thickness) => Set("Padding", thickness);

    /// <summary>Sets <c>Margin</c>.</summary>
    /// <param name="thickness">Thickness, e.g. <c>0,8,0,0</c>.</param>
    public XamlElement Margin(string thickness) => Set("Margin", thickness);

    /// <summary>Sets <c>Spacing</c>.</summary>
    /// <param name="spacing">Spacing.</param>
    public XamlElement Spacing(double spacing) => Set("Spacing", spacing);

    /// <summary>Sets <c>HorizontalOptions</c>.</summary>
    /// <param name="options">Layout options, e.g. <c>Center</c>.</param>
    public XamlElement HorizontalOptions(string options) => Set("HorizontalOptions", options);

    /// <summary>Sets <c>VerticalOptions</c>.</summary>
    /// <param name="options">Layout options, e.g. <c>Center</c>.</param>
    public XamlElement VerticalOptions(string options) => Set("VerticalOptions", options);

    /// <summary>Sets <c>IsVisible</c>.</summary>
    /// <param name="visible">Visibility.</param>
    public XamlElement IsVisible(bool visible) => Set("IsVisible", visible);

    /// <summary>Sets <c>IsEnabled</c>.</summary>
    /// <param name="enabled">Enabled state.</param>
    public XamlElement IsEnabled(bool enabled) => Set("IsEnabled", enabled);

    /// <summary>Sets <c>Placeholder</c>.</summary>
    /// <param name="placeholder">Placeholder text.</param>
    public XamlElement Placeholder(string placeholder) => Set("Placeholder", placeholder);

    /// <summary>Sets <c>IsPassword</c>.</summary>
    /// <param name="isPassword">Mask the input.</param>
    public XamlElement IsPassword(bool isPassword = true) => Set("IsPassword", isPassword);

    /// <summary>Sets <c>Keyboard</c> (<c>Email</c>, <c>Numeric</c>, ...).</summary>
    /// <param name="keyboard">Keyboard name.</param>
    public XamlElement Keyboard(string keyboard) => Set("Keyboard", keyboard);

    /// <summary>Sets <c>WidthRequest</c>.</summary>
    /// <param name="width">Width.</param>
    public XamlElement WidthRequest(double width) => Set("WidthRequest", width);

    /// <summary>Sets <c>HeightRequest</c>.</summary>
    /// <param name="height">Height.</param>
    public XamlElement HeightRequest(double height) => Set("HeightRequest", height);

    /// <summary>Sets <c>Grid.Row</c>.</summary>
    /// <param name="row">Row index.</param>
    public XamlElement Row(int row) => Set("Grid.Row", row);

    /// <summary>Sets <c>Grid.Column</c>.</summary>
    /// <param name="column">Column index.</param>
    public XamlElement Column(int column) => Set("Grid.Column", column);

    /// <summary>Sets <c>Grid.ColumnSpan</c>.</summary>
    /// <param name="span">Column span.</param>
    public XamlElement ColumnSpan(int span) => Set("Grid.ColumnSpan", span);

    /// <summary>Sets <c>AutomationId</c>.</summary>
    /// <param name="id">Automation id.</param>
    public XamlElement AutomationId(string id) => Set("AutomationId", id);

    /// <summary>Serializes the element tree; the root declares the MAUI, x, xr and c namespaces.</summary>
    public string ToXaml()
    {
        var root = ToXElement();
        root.Add(new XAttribute(XNamespace.Xmlns + "x", XamlNamespaces.Xaml2009));
        root.Add(new XAttribute(XNamespace.Xmlns + "xr", XamlNamespaces.XamlR));
        root.Add(new XAttribute(XNamespace.Xmlns + "c", XamlNamespaces.Controls));
        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <inheritdoc />
    public override string ToString() => ToXaml();

    private XElement ToXElement()
    {
        var element = new XElement(ResolveElement(ElementName));
        foreach (var (name, value) in _attributes)
        {
            element.Add(new XAttribute(ResolveAttribute(name), value));
        }

        foreach (var child in _children)
        {
            element.Add(child.ToXElement());
        }

        return element;
    }

    private static System.Xml.Linq.XName ResolveElement(string name) =>
        name.StartsWith("c:", StringComparison.Ordinal) ? ControlsNs + name[2..] : MauiNs + name;

    private static System.Xml.Linq.XName ResolveAttribute(string name)
    {
        if (name.StartsWith("x:", StringComparison.Ordinal))
        {
            return XNs + name[2..];
        }

        return name.StartsWith("xr:", StringComparison.Ordinal) ? TxNs + name[3..] : System.Xml.Linq.XName.Get(name);
    }

    private static void ValidateAttribute(string attribute)
    {
        if (attribute is null || !AttributeNameRegex().IsMatch(attribute))
        {
            throw new ArgumentException($"'{attribute}' is not a valid attribute name.", nameof(attribute));
        }
    }

    [GeneratedRegex("^(c:[A-Za-z][A-Za-z0-9_\\-]*(\\.[A-Za-z_][A-Za-z0-9_]*)?|[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex ElementNameRegex();

    [GeneratedRegex("^((x|xr):)?[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex AttributeNameRegex();
}

/// <summary>Factory methods for <see cref="XamlElement"/>.</summary>
public static class Xaml
{
    /// <summary>Any MAUI element.</summary>
    /// <param name="name">Element name.</param>
    /// <param name="children">Children.</param>
    public static XamlElement Element(string name, params XamlElement?[] children) => new XamlElement(name).Add(children);

    /// <summary>Screen root <c>ContentView</c>.</summary>
    /// <param name="content">Content.</param>
    public static XamlElement ContentView(params XamlElement?[] content) => Element("ContentView", content);

    /// <summary><c>VerticalStackLayout</c>.</summary>
    /// <param name="children">Children.</param>
    public static XamlElement VerticalStackLayout(params XamlElement?[] children) => Element("VerticalStackLayout", children);

    /// <summary><c>HorizontalStackLayout</c>.</summary>
    /// <param name="children">Children.</param>
    public static XamlElement HorizontalStackLayout(params XamlElement?[] children) => Element("HorizontalStackLayout", children);

    /// <summary><c>Grid</c> with optional row/column definitions (e.g. <c>"*,Auto"</c>).</summary>
    /// <param name="rows">Row definitions.</param>
    /// <param name="columns">Column definitions.</param>
    /// <param name="children">Children (use <see cref="XamlElement.Row"/>/<see cref="XamlElement.Column"/>).</param>
    public static XamlElement Grid(string? rows, string? columns, params XamlElement?[] children) =>
        Element("Grid", children).Set("RowDefinitions", rows).Set("ColumnDefinitions", columns);

    /// <summary><c>ScrollView</c>.</summary>
    /// <param name="content">Content.</param>
    public static XamlElement ScrollView(XamlElement content) => Element("ScrollView", content);

    /// <summary><c>Border</c>.</summary>
    /// <param name="content">Content.</param>
    public static XamlElement Border(XamlElement content) => Element("Border", content);

    /// <summary><c>Label</c> with optional literal text.</summary>
    /// <param name="text">Text.</param>
    public static XamlElement Label(string? text = null) => Element("Label").Text(text);

    /// <summary><c>Button</c> with literal text.</summary>
    /// <param name="text">Text.</param>
    public static XamlElement Button(string text) => Element("Button").Text(text);

    /// <summary><c>Entry</c>.</summary>
    public static XamlElement Entry() => Element("Entry");

    /// <summary><c>Image</c> with an https URL or bundled file name.</summary>
    /// <param name="source">Image source.</param>
    public static XamlElement Image(string source) => Element("Image").Set("Source", source);

    /// <summary><c>Switch</c>.</summary>
    public static XamlElement Switch() => Element("Switch");

    /// <summary><c>ActivityIndicator</c>.</summary>
    public static XamlElement ActivityIndicator() => Element("ActivityIndicator");

    /// <summary>A registered custom control <c>&lt;c:alias/&gt;</c> (allowed only if the client announced it).</summary>
    /// <param name="alias">Control alias.</param>
    public static XamlElement Control(string alias) => new("c:" + alias);
}
