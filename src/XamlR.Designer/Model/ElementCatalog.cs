using System.Xml.Linq;
using XamlR.Protocol;
using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Model;

/// <summary>Kind of a palette entry.</summary>
public enum PaletteItemKind
{
    /// <summary>MAUI element (<c>Label</c>).</summary>
    Element,

    /// <summary>Custom control from a control pack (<c>c:rating</c>).</summary>
    Control,

    /// <summary>Property element of the selected element (<c>Grid.RowDefinitions</c>).</summary>
    PropertyElement,
}

/// <summary>One insertable element.</summary>
/// <param name="Label">Display text.</param>
/// <param name="Name">Element name to insert.</param>
/// <param name="Kind">Entry kind.</param>
/// <param name="Description">Optional description (from the control descriptor).</param>
public sealed record PaletteItem(string Label, XName Name, PaletteItemKind Kind, string? Description = null);

/// <summary>A titled group of palette entries.</summary>
/// <param name="Title">Group title (MAUI category or control pack).</param>
/// <param name="Items">Entries.</param>
public sealed record PaletteGroup(string Title, IReadOnlyList<PaletteItem> Items);

/// <summary>Why an attribute is offered for an element.</summary>
public enum AttributeGroup
{
    /// <summary>Commonly used on this element.</summary>
    Suggested,

    /// <summary>Declared by the control's descriptor.</summary>
    Control,

    /// <summary>XamlR attached properties (<c>xr:Action.*</c>).</summary>
    XamlR,

    /// <summary>XAML language attributes (<c>x:Name</c>, <c>x:Key</c>).</summary>
    Language,

    /// <summary>Any other attribute on the server's common allow-list.</summary>
    Common,
}

/// <summary>An attribute the sanitizer allows on an element.</summary>
/// <param name="Name">Attribute name.</param>
/// <param name="Group">Why it is offered.</param>
/// <param name="IsUrl">Whether the value is checked as a URL (https or bundled file name).</param>
public sealed record AttributeInfo(XName Name, AttributeGroup Group, bool IsUrl)
{
    /// <summary>Name as written in XAML.</summary>
    public string DisplayName => XamlDocumentModel.DisplayName(Name);
}

/// <summary>How many content children an element takes.</summary>
public enum ChildPolicy
{
    /// <summary>No content children (only property elements).</summary>
    None,

    /// <summary>One content child (<c>Content</c> property).</summary>
    Single,

    /// <summary>Any number of children.</summary>
    Many,
}

/// <summary>
/// What may be written for a given server: palette groups, allowed attributes and property elements per element,
/// value suggestions and known actions. Everything is derived from the server's <see cref="DesignerManifest"/>, so the
/// designer only offers what <see cref="XamlSanitizer"/> with <see cref="DesignerManifest.ToSanitizerOptions"/> accepts.
/// Curated per-element hints only order and narrow the offer; they never add anything outside the allow-lists.
/// </summary>
public sealed class ElementCatalog
{
    /// <summary>Client actions built into every XamlR app (ARCHITECTURE §3, §4); offered next to the server's known actions.</summary>
    public static IReadOnlyList<string> BuiltInClientActions { get; } =
    [
        XamlRConstants.Actions.NavPush, XamlRConstants.Actions.NavBack, XamlRConstants.Actions.NavReplace,
        XamlRConstants.Actions.NavNative, XamlRConstants.Actions.DeviceOpenUrl, XamlRConstants.Actions.DeviceCall,
        XamlRConstants.Actions.DeviceShare, XamlRConstants.Actions.DeviceClipboard, XamlRConstants.Actions.DeviceCamera,
        XamlRConstants.Actions.DeviceGeo, XamlRConstants.Actions.LocalSet, XamlRConstants.Actions.LocalToggle,
        XamlRConstants.Actions.LocalInc,
    ];

    private static readonly (string Title, string[] Elements)[] Categories =
    [
        ("Layouts", ["VerticalStackLayout", "HorizontalStackLayout", "StackLayout", "Grid", "FlexLayout", "AbsoluteLayout", "ScrollView", "ContentView", "Border", "Frame", "RefreshView", "SwipeView", "SwipeItems", "SwipeItem", "RowDefinition", "ColumnDefinition"]),
        ("Controls", ["Label", "Button", "ImageButton", "Image", "Entry", "Editor", "SearchBar", "CheckBox", "Switch", "RadioButton", "Stepper", "Slider", "Picker", "DatePicker", "TimePicker", "ProgressBar", "ActivityIndicator", "BoxView", "FormattedString", "Span"]),
        ("Collections", ["CollectionView", "CarouselView", "IndicatorView", "DataTemplate", "LinearItemsLayout", "GridItemsLayout"]),
        ("Gestures", ["TapGestureRecognizer"]),
        ("Shapes & brushes", ["RoundRectangle", "Rectangle", "Ellipse", "Line", "SolidColorBrush", "LinearGradientBrush", "RadialGradientBrush", "GradientStop", "Shadow"]),
        ("Resources & styles", ["ResourceDictionary", "Style", "Setter", "Trigger", "DataTrigger", "Color", "ControlTemplate", "ContentPresenter"]),
    ];

    private static readonly string[] LayoutHints = ["Margin", "HorizontalOptions", "VerticalOptions", "WidthRequest", "HeightRequest", "IsVisible", "IsEnabled", "BackgroundColor", "Style", "Grid.Row", "Grid.Column", "Grid.RowSpan", "Grid.ColumnSpan", "AutomationId"];

    private static readonly Dictionary<string, string[]> AttributeHints = new(StringComparer.Ordinal)
    {
        ["ContentView"] = ["Padding", "BackgroundColor"],
        ["Label"] = ["Text", "TextColor", "FontSize", "FontAttributes", "HorizontalTextAlignment", "VerticalTextAlignment", "LineBreakMode", "MaxLines", "TextType", "TextDecorations"],
        ["Span"] = ["Text", "TextColor", "FontSize", "FontAttributes", "TextDecorations"],
        ["Button"] = ["Text", "TextColor", "FontSize", "FontAttributes", "CornerRadius", "BorderColor", "BorderWidth", "ImageSource", "Padding", "Command", "CommandParameter"],
        ["ImageButton"] = ["Source", "Aspect", "CornerRadius", "BorderColor", "BorderWidth", "Padding", "Command", "CommandParameter"],
        ["Image"] = ["Source", "Aspect", "IsAnimationPlaying"],
        ["Entry"] = ["Text", "Placeholder", "PlaceholderColor", "TextColor", "IsPassword", "Keyboard", "ReturnType", "MaxLength", "IsReadOnly", "ClearButtonVisibility", "HorizontalTextAlignment"],
        ["Editor"] = ["Text", "Placeholder", "AutoSize", "MaxLength", "IsReadOnly", "Keyboard"],
        ["SearchBar"] = ["Text", "Placeholder", "SearchCommand", "SearchCommandParameter"],
        ["CheckBox"] = ["IsChecked", "Color"],
        ["Switch"] = ["IsToggled", "OnColor", "ThumbColor"],
        ["RadioButton"] = ["Content", "IsChecked", "GroupName", "Value", "TextColor"],
        ["Stepper"] = ["Value", "Minimum", "Maximum", "Increment"],
        ["Slider"] = ["Value", "Minimum", "Maximum", "MinimumTrackColor", "MaximumTrackColor", "ThumbColor"],
        ["Picker"] = ["Title", "ItemsSource", "SelectedIndex", "SelectedItem", "ItemDisplayBinding", "TextColor"],
        ["DatePicker"] = ["Date", "Format", "MinimumDate", "MaximumDate", "TextColor"],
        ["TimePicker"] = ["Time", "Format", "TextColor"],
        ["ProgressBar"] = ["Progress", "ProgressColor"],
        ["ActivityIndicator"] = ["IsRunning", "Color"],
        ["BoxView"] = ["Color", "CornerRadius"],
        ["VerticalStackLayout"] = ["Spacing", "Padding"],
        ["HorizontalStackLayout"] = ["Spacing", "Padding"],
        ["StackLayout"] = ["Orientation", "Spacing", "Padding"],
        ["Grid"] = ["RowDefinitions", "ColumnDefinitions", "RowSpacing", "ColumnSpacing", "Padding"],
        ["FlexLayout"] = ["Direction", "Wrap", "JustifyContent", "AlignItems", "AlignContent", "Padding"],
        ["AbsoluteLayout"] = ["Padding"],
        ["ScrollView"] = ["Orientation", "VerticalScrollBarVisibility", "HorizontalScrollBarVisibility", "Padding"],
        ["Border"] = ["Stroke", "StrokeThickness", "StrokeShape", "Padding", "Shadow"],
        ["Frame"] = ["BorderColor", "CornerRadius", "HasShadow", "Padding"],
        ["RefreshView"] = ["IsRefreshing", "RefreshColor", "Command", "CommandParameter"],
        ["SwipeView"] = [],
        ["SwipeItems"] = ["Mode"],
        ["SwipeItem"] = ["Text", "IconImageSource", "BackgroundColor", "Command", "CommandParameter"],
        ["RowDefinition"] = ["Height"],
        ["ColumnDefinition"] = ["Width"],
        ["CollectionView"] = ["ItemsSource", "SelectionMode", "SelectedItem", "SelectionChangedCommand", "ItemsLayout", "EmptyView", "Header", "Footer", "ItemSizingStrategy", "RemainingItemsThreshold", "RemainingItemsThresholdReachedCommand"],
        ["CarouselView"] = ["ItemsSource", "Loop", "PeekAreaInsets", "ItemsLayout", "Position"],
        ["IndicatorView"] = ["IndicatorColor", "SelectedIndicatorColor", "IndicatorSize"],
        ["DataTemplate"] = [],
        ["LinearItemsLayout"] = ["Orientation", "ItemSpacing"],
        ["GridItemsLayout"] = ["Orientation", "Span", "HorizontalItemSpacing", "VerticalItemSpacing"],
        ["TapGestureRecognizer"] = ["NumberOfTapsRequired", "Command", "CommandParameter"],
        ["RoundRectangle"] = ["CornerRadius"],
        ["Rectangle"] = ["Fill", "Stroke", "StrokeThickness", "RadiusX", "RadiusY"],
        ["Ellipse"] = ["Fill", "Stroke", "StrokeThickness"],
        ["Line"] = ["X1", "Y1", "X2", "Y2", "Stroke", "StrokeThickness", "StrokeDashArray", "StrokeLineCap"],
        ["SolidColorBrush"] = ["Color"],
        ["LinearGradientBrush"] = ["StartPoint", "EndPoint"],
        ["RadialGradientBrush"] = ["Center", "Radius"],
        ["GradientStop"] = ["Color", "Offset"],
        ["Shadow"] = ["Brush", "Offset", "Radius", "Opacity"],
        ["ResourceDictionary"] = [],
        ["Style"] = ["TargetType", "BasedOn", "ApplyToDerivedTypes", "Class"],
        ["Setter"] = ["Property", "Value"],
        ["Trigger"] = ["TargetType", "Property", "Value"],
        ["DataTrigger"] = ["TargetType", "Binding", "Value"],
        ["Color"] = [],
        ["FormattedString"] = [],
        ["ControlTemplate"] = [],
        ["ContentPresenter"] = [],
    };

    private static readonly HashSet<string> NonVisual = new(StringComparer.Ordinal)
    {
        "RowDefinition", "ColumnDefinition", "DataTemplate", "LinearItemsLayout", "GridItemsLayout", "TapGestureRecognizer",
        "RoundRectangle", "SolidColorBrush", "LinearGradientBrush", "RadialGradientBrush", "GradientStop", "Shadow",
        "ResourceDictionary", "Style", "Setter", "Trigger", "DataTrigger", "Color", "FormattedString", "Span", "SwipeItems",
        "SwipeItem", "ControlTemplate",
    };

    private static readonly HashSet<string> ActionTriggerElements = new(StringComparer.Ordinal)
    {
        "Button", "ImageButton", "SwipeItem", "TapGestureRecognizer", "Entry", "SearchBar", "Switch", "CheckBox", "Stepper",
        "Slider", "Picker", "DatePicker", "RadioButton",
    };

    private static readonly string[] VisualPropertyElements = ["GestureRecognizers", "Resources", "Triggers", "Shadow", "Background"];

    private static readonly Dictionary<string, string[]> PropertyElementHints = new(StringComparer.Ordinal)
    {
        ["ContentView"] = ["Content", "Resources"],
        ["Grid"] = ["RowDefinitions", "ColumnDefinitions"],
        ["Label"] = ["FormattedText"],
        ["FormattedString"] = ["Spans"],
        ["Border"] = ["StrokeShape", "Stroke"],
        ["ScrollView"] = ["Content"],
        ["CollectionView"] = ["ItemTemplate", "EmptyView", "Header", "Footer", "ItemsLayout"],
        ["CarouselView"] = ["ItemTemplate", "EmptyView", "ItemsLayout"],
        ["SwipeView"] = ["LeftItems", "RightItems", "TopItems", "BottomItems", "Content"],
        ["Style"] = ["Setters", "Triggers"],
        ["Trigger"] = ["Setters"],
        ["DataTrigger"] = ["Setters"],
        ["Rectangle"] = ["Fill", "Stroke"],
        ["Ellipse"] = ["Fill", "Stroke"],
        ["Line"] = ["Stroke"],
        ["LinearGradientBrush"] = ["GradientStops"],
        ["RadialGradientBrush"] = ["GradientStops"],
        ["VerticalStackLayout"] = ["Children"],
        ["HorizontalStackLayout"] = ["Children"],
        ["StackLayout"] = ["Children"],
        ["FlexLayout"] = ["Children"],
        ["AbsoluteLayout"] = ["Children"],
        ["ResourceDictionary"] = [],
        ["RowDefinition"] = [],
        ["ColumnDefinition"] = [],
        ["DataTemplate"] = [],
        ["Span"] = [],
        ["Setter"] = [],
        ["GradientStop"] = [],
        ["SolidColorBrush"] = [],
        ["RoundRectangle"] = [],
        ["LinearItemsLayout"] = [],
        ["GridItemsLayout"] = [],
        ["TapGestureRecognizer"] = [],
        ["Color"] = [],
        ["SwipeItems"] = [],
        ["SwipeItem"] = [],
    };

    private static readonly HashSet<string> ManyChildren = new(StringComparer.Ordinal)
    {
        "Grid", "StackLayout", "VerticalStackLayout", "HorizontalStackLayout", "FlexLayout", "AbsoluteLayout", "FormattedString",
        "SwipeItems", "ResourceDictionary", "Style", "Trigger", "DataTrigger", "LinearGradientBrush", "RadialGradientBrush",
    };

    private static readonly HashSet<string> SingleChild = new(StringComparer.Ordinal)
    {
        "ContentView", "ScrollView", "Frame", "Border", "RefreshView", "SwipeView", "DataTemplate", "RadioButton", "ControlTemplate",
    };

    private static readonly Dictionary<string, string[]> ValueHints = new(StringComparer.Ordinal)
    {
        ["HorizontalOptions"] = ["Start", "Center", "End", "Fill"],
        ["VerticalOptions"] = ["Start", "Center", "End", "Fill"],
        ["FontAttributes"] = ["None", "Bold", "Italic", "Bold,Italic"],
        ["HorizontalTextAlignment"] = ["Start", "Center", "End", "Justify"],
        ["VerticalTextAlignment"] = ["Start", "Center", "End"],
        ["LineBreakMode"] = ["NoWrap", "WordWrap", "CharacterWrap", "HeadTruncation", "TailTruncation", "MiddleTruncation"],
        ["Keyboard"] = ["Default", "Chat", "Email", "Numeric", "Plain", "Telephone", "Text", "Url"],
        ["ReturnType"] = ["Default", "Done", "Go", "Next", "Search", "Send"],
        ["Aspect"] = ["AspectFit", "AspectFill", "Fill", "Center"],
        ["Orientation"] = ["Vertical", "Horizontal", "Both", "Neither"],
        ["SelectionMode"] = ["None", "Single", "Multiple"],
        ["TextTransform"] = ["None", "Default", "Lowercase", "Uppercase"],
        ["TextDecorations"] = ["None", "Underline", "Strikethrough"],
        ["TextType"] = ["Text", "Html"],
        ["Direction"] = ["Row", "Column", "RowReverse", "ColumnReverse"],
        ["Wrap"] = ["NoWrap", "Wrap", "Reverse"],
        ["JustifyContent"] = ["Start", "Center", "End", "SpaceBetween", "SpaceAround", "SpaceEvenly"],
        ["AlignItems"] = ["Start", "Center", "End", "Stretch"],
        ["AlignContent"] = ["Start", "Center", "End", "Stretch", "SpaceBetween", "SpaceAround", "SpaceEvenly"],
        ["ClearButtonVisibility"] = ["Never", "WhileEditing"],
        ["VerticalScrollBarVisibility"] = ["Default", "Always", "Never"],
        ["HorizontalScrollBarVisibility"] = ["Default", "Always", "Never"],
        ["ItemSizingStrategy"] = ["MeasureAllItems", "MeasureFirstItem"],
        ["FlowDirection"] = ["MatchParent", "LeftToRight", "RightToLeft"],
        ["Mode"] = ["Reveal", "Execute"],
        ["ItemsLayout"] = ["VerticalList", "HorizontalList", "VerticalGrid, 2", "HorizontalGrid, 2"],
        ["StrokeShape"] = ["RoundRectangle 8", "Rectangle", "Ellipse"],
        ["RowDefinitions"] = ["Auto,*", "Auto,*,Auto", "*,*"],
        ["ColumnDefinitions"] = ["*,Auto", "Auto,*", "*,*"],
        ["Height"] = ["Auto", "*", "2*", "48"],
        ["Width"] = ["Auto", "*", "2*", "120"],
        ["FontSize"] = ["12", "14", "16", "18", "24", "32", "Small", "Medium", "Large", "Title"],
        ["Padding"] = ["0", "8", "16", "16,8", "16,8,16,8"],
        ["Margin"] = ["0", "8", "16", "0,8", "16,8,16,8"],
    };

    private static readonly string[] ColorHints = ["Black", "White", "Transparent", "Gray", "LightGray", "Red", "Green", "Blue", "Orange", "#512BD4", "#F5F5F5"];

    private readonly XamlSanitizerOptions _options;
    private readonly IReadOnlyList<PaletteGroup> _palette;

    /// <summary>Creates a catalog for a server manifest.</summary>
    /// <param name="manifest">Manifest from <c>GET admin/manifest</c>.</param>
    public ElementCatalog(DesignerManifest manifest)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        _options = manifest.ToSanitizerOptions();
        _palette = BuildPalette();
        KnownActions = manifest.KnownActions.Concat(BuiltInClientActions).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
    }

    /// <summary>The server manifest.</summary>
    public DesignerManifest Manifest { get; }

    /// <summary>A fresh copy of the sanitizer options the server applies (manifest allow-lists + control packs).</summary>
    public XamlSanitizerOptions SanitizerOptions => _options.Clone();

    /// <summary>Palette groups: MAUI categories, then one group per control pack (or descriptor category).</summary>
    public IReadOnlyList<PaletteGroup> Palette => _palette;

    /// <summary>Server actions plus built-in client actions, sorted.</summary>
    public IReadOnlyList<string> KnownActions { get; }

    /// <summary>Resource keys of the server's resource pack (for <c>StaticResource</c>).</summary>
    public IReadOnlyList<string> ResourceKeys => Manifest.ResourceKeys;

    /// <summary>MAUI element name.</summary>
    /// <param name="localName">Local name.</param>
    public static XName Maui(string localName) => XName.Get(localName, XamlNamespaces.Maui);

    /// <summary>Custom control element name.</summary>
    /// <param name="alias">Control alias.</param>
    public static XName Control(string alias) => XName.Get(alias, XamlNamespaces.Controls);

    /// <summary>Looks up a control descriptor by alias.</summary>
    /// <param name="alias">Alias.</param>
    public XamlControlDescriptor? FindControl(string alias)
        => _options.Controls.TryGetValue(alias, out var d) ? d : null;

    /// <summary>Whether the sanitizer allows an element (not a property element) with this name.</summary>
    /// <param name="name">Element name.</param>
    public bool IsAllowedElement(XName name) => name.NamespaceName switch
    {
        XamlNamespaces.Maui => _options.AllowedElements.Contains(name.LocalName),
        XamlNamespaces.Controls => _options.Controls.ContainsKey(name.LocalName) || _options.AllowedControls.Contains(name.LocalName),
        _ => false,
    };

    /// <summary>
    /// Attributes allowed on <paramref name="element"/>: for MAUI elements the common allow-list, for controls the
    /// descriptor's attributes (plus the common list when it inherits it), plus <c>xr:</c> and <c>x:</c> attributes.
    /// Property elements allow none. Ordered: suggested, control, XamlR, language, other common.
    /// </summary>
    /// <param name="element">Element.</param>
    public IReadOnlyList<AttributeInfo> GetAttributes(XName element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var result = new List<AttributeInfo>();
        if (element.LocalName.Contains('.', StringComparison.Ordinal) || !IsAllowedElement(element))
        {
            return result;
        }

        var seen = new HashSet<XName>();
        // The sanitizer rejects ResourceDictionary.Source (it would load XAML past the allow-lists), so never offer it.
        var isResourceDictionary = element.NamespaceName == XamlNamespaces.Maui && element.LocalName == "ResourceDictionary";
        void Add(XName name, AttributeGroup group, bool isUrl)
        {
            if (isResourceDictionary && name == XName.Get("Source"))
            {
                return;
            }

            if (seen.Add(name))
            {
                result.Add(new AttributeInfo(name, group, isUrl));
            }
        }

        XamlControlDescriptor? descriptor = null;
        var common = true;
        if (element.NamespaceName == XamlNamespaces.Controls)
        {
            descriptor = FindControl(element.LocalName);
            common = descriptor is null || descriptor.InheritCommonAttributes;
        }

        if (descriptor is not null)
        {
            foreach (var a in descriptor.Attributes)
            {
                Add(a, AttributeGroup.Control, descriptor.UrlAttributes.Contains(a, StringComparer.Ordinal) || _options.UrlAttributes.Contains(a));
            }
        }

        if (common)
        {
            var hints = AttributeHints.TryGetValue(element.LocalName, out var h) && element.NamespaceName == XamlNamespaces.Maui ? h : [];
            var all = NonVisual.Contains(element.LocalName) && element.NamespaceName == XamlNamespaces.Maui ? hints : hints.Concat(LayoutHints);
            foreach (var a in all.Where(_options.AllowedAttributes.Contains))
            {
                Add(a, AttributeGroup.Suggested, _options.UrlAttributes.Contains(a));
            }
        }

        foreach (var a in _options.AllowedXamlRAttributes.OrderBy(a => a, StringComparer.Ordinal))
        {
            Add(XName.Get(a, XamlNamespaces.XamlR), AttributeGroup.XamlR, false);
        }

        // Authoring-only attributes: compiled into visible/enabled rules (an x:Name is generated when missing).
        foreach (var a in Protocol.Authoring.AuthoringXaml.RuleAttributes)
        {
            Add(XName.Get(a, XamlNamespaces.XamlR), AttributeGroup.XamlR, false);
        }

        foreach (var a in _options.AllowedXamlLanguageAttributes.OrderBy(a => a, StringComparer.Ordinal))
        {
            Add(XName.Get(a, XamlNamespaces.Xaml2009), AttributeGroup.Language, false);
        }

        if (common)
        {
            foreach (var a in _options.AllowedAttributes.OrderBy(a => a, StringComparer.Ordinal))
            {
                Add(a, AttributeGroup.Common, _options.UrlAttributes.Contains(a));
            }
        }

        return result;
    }

    /// <summary>Whether <paramref name="attribute"/> is allowed on <paramref name="element"/>.</summary>
    /// <param name="element">Element name.</param>
    /// <param name="attribute">Attribute name.</param>
    public bool IsAllowedAttribute(XName element, XName attribute) => GetAttributes(element).Any(a => a.Name == attribute);

    /// <summary>Whether XamlR actions (<c>xr:Action.*</c>) fire on this element (ARCHITECTURE §3 trigger table).</summary>
    /// <param name="element">Element name.</param>
    public static bool SupportsActions(XName element)
        => element.NamespaceName == XamlNamespaces.Maui && ActionTriggerElements.Contains(element.LocalName);

    /// <summary>Property elements (<c>Owner.Property</c>) that may be added under <paramref name="owner"/>.</summary>
    /// <param name="owner">Owner element name.</param>
    public IReadOnlyList<PaletteItem> GetPropertyElements(XName owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (owner.LocalName.Contains('.', StringComparison.Ordinal) || !IsAllowedElement(owner))
        {
            return [];
        }

        if (owner.NamespaceName == XamlNamespaces.Controls)
        {
            var descriptor = FindControl(owner.LocalName);
            return descriptor is null
                ? []
                : descriptor.PropertyElements.Select(p => new PaletteItem($"{owner.LocalName}.{p}", XName.Get($"{owner.LocalName}.{p}", XamlNamespaces.Controls), PaletteItemKind.PropertyElement)).ToList();
        }

        var names = PropertyElementHints.TryGetValue(owner.LocalName, out var hinted)
            ? (NonVisual.Contains(owner.LocalName) ? hinted : hinted.Concat(VisualPropertyElements))
            : VisualPropertyElements;
        return names
            .Where(_options.AllowedPropertyElements.Contains)
            .Distinct(StringComparer.Ordinal)
            .Select(p => new PaletteItem($"{owner.LocalName}.{p}", Maui($"{owner.LocalName}.{p}"), PaletteItemKind.PropertyElement))
            .ToList();
    }

    /// <summary>How many content children an element takes (property elements take any number).</summary>
    /// <param name="element">Element name.</param>
    public static ChildPolicy GetChildPolicy(XName element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.LocalName.Contains('.', StringComparison.Ordinal) || element.NamespaceName == XamlNamespaces.Controls)
        {
            return ChildPolicy.Many;
        }

        if (ManyChildren.Contains(element.LocalName))
        {
            return ChildPolicy.Many;
        }

        return SingleChild.Contains(element.LocalName) ? ChildPolicy.Single : ChildPolicy.None;
    }

    /// <summary>Value suggestions for an attribute (enum members, booleans, common sizes and colors).</summary>
    /// <param name="attribute">Attribute name.</param>
    public IReadOnlyList<string> GetValueSuggestions(XName attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        if (attribute.NamespaceName == XamlNamespaces.XamlR)
        {
            return attribute.LocalName switch
            {
                "Action.Name" => KnownActions,
                "Action.Optimistic" => KnownActions.Where(a => a.StartsWith(XamlRConstants.Actions.LocalPrefix, StringComparison.Ordinal)).ToList(),
                "Action.Debounce" => ["150", "300", "500", "1000"],
                _ => [],
            };
        }

        if (attribute.NamespaceName != string.Empty)
        {
            return [];
        }

        var local = attribute.LocalName;
        if (ValueHints.TryGetValue(local, out var values))
        {
            return values;
        }

        if (local.StartsWith("Is", StringComparison.Ordinal) || local.StartsWith("Has", StringComparison.Ordinal) || local is "Loop" or "AutoSize" or "ApplyToDerivedTypes" or "InputTransparent" or "FontAutoScalingEnabled")
        {
            return ["True", "False"];
        }

        if (local.EndsWith("Color", StringComparison.Ordinal) || local is "Stroke" or "Fill" or "Background")
        {
            return ColorHints.Concat(ResourceKeys.Select(k => "{StaticResource " + k + "}")).ToList();
        }

        if (local == "Style")
        {
            return ResourceKeys.Select(k => "{StaticResource " + k + "}").ToList();
        }

        if (local == "TargetType")
        {
            return _options.AllowedElements.OrderBy(e => e, StringComparer.Ordinal).ToList();
        }

        if (local == "Property")
        {
            return _options.AllowedAttributes.OrderBy(e => e, StringComparer.Ordinal).ToList();
        }

        return [];
    }

    private List<PaletteGroup> BuildPalette()
    {
        var groups = new List<PaletteGroup>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (title, elements) in Categories)
        {
            var items = elements.Where(_options.AllowedElements.Contains).Select(e => new PaletteItem(e, Maui(e), PaletteItemKind.Element)).ToList();
            placed.UnionWith(items.Select(i => i.Label));
            if (items.Count > 0)
            {
                groups.Add(new PaletteGroup(title, items));
            }
        }

        var other = _options.AllowedElements.Where(e => !placed.Contains(e)).OrderBy(e => e, StringComparer.Ordinal).Select(e => new PaletteItem(e, Maui(e), PaletteItemKind.Element)).ToList();
        if (other.Count > 0)
        {
            groups.Add(new PaletteGroup("Other", other));
        }

        var placedControls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pack in Manifest.ControlPacks)
        {
            foreach (var byCategory in pack.Controls.Where(c => XamlSanitizerOptions.IsValidAlias(c.Alias)).GroupBy(c => c.Category))
            {
                var title = string.IsNullOrWhiteSpace(byCategory.Key) ? $"{pack.Name} {pack.Version}" : $"{pack.Name} · {byCategory.Key}";
                var items = byCategory.OrderBy(c => c.Alias, StringComparer.Ordinal).Select(c => new PaletteItem("c:" + c.Alias, Control(c.Alias), PaletteItemKind.Control, c.Description)).ToList();
                placedControls.UnionWith(byCategory.Select(c => c.Alias));
                groups.Add(new PaletteGroup(title, items));
            }
        }

        var loose = _options.AllowedControls.Where(a => !placedControls.Contains(a)).OrderBy(a => a, StringComparer.Ordinal).Select(a => new PaletteItem("c:" + a, Control(a), PaletteItemKind.Control)).ToList();
        if (loose.Count > 0)
        {
            groups.Add(new PaletteGroup("Controls (common attributes only)", loose));
        }

        return groups;
    }
}
