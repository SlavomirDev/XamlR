namespace XamlR.Protocol.Xaml;

/// <summary>
/// Allow-lists and limits for <see cref="XamlSanitizer"/>. Everything not listed is rejected.
/// Start from <see cref="CreateDefault"/> and extend it; a new instance has empty allow-lists.
/// </summary>
public sealed class XamlSanitizerOptions
{
    /// <summary>Element names allowed in the MAUI namespace (e.g. <c>Label</c>).</summary>
    public HashSet<string> AllowedElements { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Property names allowed in property-element syntax <c>&lt;Owner.Property&gt;</c> (e.g. <c>RowDefinitions</c>).
    /// The owner must be in <see cref="AllowedElements"/>.
    /// </summary>
    public HashSet<string> AllowedPropertyElements { get; } = new(StringComparer.Ordinal);

    /// <summary>Unprefixed attribute names allowed on any element, including attached properties such as <c>Grid.Row</c>.</summary>
    public HashSet<string> AllowedAttributes { get; } = new(StringComparer.Ordinal);

    /// <summary>Attributes in the XamlR namespace (e.g. <c>Action.Name</c> for <c>xr:Action.Name</c>).</summary>
    public HashSet<string> AllowedXamlRAttributes { get; } = new(StringComparer.Ordinal);

    /// <summary>Attributes in the XAML 2009 namespace (default: <c>Name</c>, <c>Key</c>).</summary>
    public HashSet<string> AllowedXamlLanguageAttributes { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Custom control aliases allowed in the <see cref="XamlNamespaces.Controls"/> namespace with the common attribute
    /// allow-list only. Use <see cref="Controls"/> / <see cref="AddControl"/> for per-control allow-lists.
    /// </summary>
    public HashSet<string> AllowedControls { get; } = new(StringComparer.Ordinal);

    /// <summary>Custom/third-party controls with their own allow-lists, keyed by alias.</summary>
    public Dictionary<string, XamlControlDescriptor> Controls { get; } = new(StringComparer.Ordinal);

    /// <summary>Registers (or replaces) a control descriptor.</summary>
    /// <param name="descriptor">The descriptor; a copy is stored.</param>
    /// <returns>These options.</returns>
    public XamlSanitizerOptions AddControl(XamlControlDescriptor descriptor)
    {
        if (descriptor is null)
        {
            throw new ArgumentNullException(nameof(descriptor));
        }

        if (!IsValidAlias(descriptor.Alias))
        {
            throw new ArgumentException($"Control alias '{descriptor.Alias}' is invalid: use letters, digits, '_' and '-', starting with a letter.", nameof(descriptor));
        }

        Controls[descriptor.Alias] = descriptor.Clone();
        return this;
    }

    /// <summary>Registers every control of a pack.</summary>
    /// <param name="manifest">The pack.</param>
    /// <returns>These options.</returns>
    public XamlSanitizerOptions AddManifest(ControlManifest manifest)
    {
        if (manifest is null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        foreach (var control in manifest.Controls)
        {
            AddControl(control);
        }

        return this;
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="alias"/> is a syntactically valid control alias.</summary>
    /// <param name="alias">Alias to check.</param>
    public static bool IsValidAlias(string? alias)
    {
        if (alias is null || alias.Length is 0 or > 64 || !IsAsciiLetter(alias[0]))
        {
            return false;
        }

        foreach (var c in alias)
        {
            if (!(IsAsciiLetter(c) || (c >= '0' && c <= '9') || c == '_' || c == '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    /// <summary>
    /// Markup extensions allowed in attribute values, as <c>Name</c> for the MAUI namespace or <c>x:Name</c>
    /// for the XAML 2009 namespace (e.g. <c>Binding</c>, <c>x:Null</c>). The <c>Extension</c> suffix is ignored.
    /// </summary>
    public HashSet<string> AllowedMarkupExtensions { get; } = new(StringComparer.Ordinal);

    /// <summary>Attributes whose value is a URL/image source and must be https (or a bare bundled resource name).</summary>
    public HashSet<string> UrlAttributes { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Hosts allowed in https URLs. Empty means any host. Entries are compared case-insensitively; an entry
    /// starting with <c>*.</c> also allows sub-domains.
    /// </summary>
    public HashSet<string> AllowedUrlHosts { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When <see langword="false"/> (default), URL attributes must be literals; a binding could smuggle in a
    /// non-https URL at runtime. Set to <see langword="true"/> only if the client validates bound image sources.
    /// </summary>
    public bool AllowBoundUrls { get; set; }

    /// <summary>When <see langword="true"/> (default), bare file names (e.g. <c>logo.png</c>) are allowed in URL attributes; they refer to app-bundled resources.</summary>
    public bool AllowBundledResourceNames { get; set; } = true;

    /// <summary>
    /// Properties that a <c>Setter</c> must not set in a style that can apply outside the server's own screens: a style
    /// without <c>x:Key</c> (implicit or <c>Class</c> style), or a keyed style that such a style names in <c>BasedOn</c>.
    /// Empty (default) for screens, whose styles only reach their own subtree; <see cref="CreateForResources"/> fills it,
    /// because resource packs are merged into <c>Application.Current.Resources</c> and their implicit styles reach the host
    /// app's native pages too (ARCHITECTURE §7).
    /// </summary>
    public HashSet<string> ForbiddenStyleSetterProperties { get; } = new(StringComparer.Ordinal);

    /// <summary>Required root element in the MAUI namespace. Default <c>ContentView</c>.</summary>
    public string RootElement { get; set; } = "ContentView";

    /// <summary>Maximum XAML length in characters. Default 512 KiB.</summary>
    public int MaxLength { get; set; } = 512 * 1024;

    /// <summary>Maximum element nesting depth. Default 64.</summary>
    public int MaxDepth { get; set; } = 64;

    /// <summary>Maximum number of elements. Default 5000.</summary>
    public int MaxElements { get; set; } = 5000;

    /// <summary>Maximum length of the text of a value resource (<c>x:String</c> and the like). Default 4096.</summary>
    public int MaxValueResourceLength { get; set; } = 4096;

    /// <summary>Creates a deep copy of these options.</summary>
    public XamlSanitizerOptions Clone()
    {
        var copy = new XamlSanitizerOptions
        {
            AllowBoundUrls = AllowBoundUrls,
            AllowBundledResourceNames = AllowBundledResourceNames,
            RootElement = RootElement,
            MaxLength = MaxLength,
            MaxDepth = MaxDepth,
            MaxElements = MaxElements,
            MaxValueResourceLength = MaxValueResourceLength,
        };
        copy.AllowedElements.UnionWith(AllowedElements);
        copy.AllowedPropertyElements.UnionWith(AllowedPropertyElements);
        copy.AllowedAttributes.UnionWith(AllowedAttributes);
        copy.AllowedXamlRAttributes.UnionWith(AllowedXamlRAttributes);
        copy.AllowedXamlLanguageAttributes.UnionWith(AllowedXamlLanguageAttributes);
        copy.AllowedControls.UnionWith(AllowedControls);
        copy.AllowedMarkupExtensions.UnionWith(AllowedMarkupExtensions);
        copy.UrlAttributes.UnionWith(UrlAttributes);
        copy.AllowedUrlHosts.UnionWith(AllowedUrlHosts);
        copy.ForbiddenStyleSetterProperties.UnionWith(ForbiddenStyleSetterProperties);
        foreach (var pair in Controls)
        {
            copy.Controls[pair.Key] = pair.Value.Clone();
        }

        return copy;
    }

    /// <summary>
    /// Creates options for a resource pack (<see cref="Messages.ResourcePack"/>): the default allow-lists plus
    /// <c>ControlTemplate</c>/<c>ContentPresenter</c>, with a <c>ResourceDictionary</c> root, and
    /// <see cref="ForbiddenStyleSetterProperties"/> set to <see cref="DefaultForbiddenPackStyleSetters"/> so the pack's
    /// implicit styles cannot change behaviour of the host app's own pages (e.g. turn off <c>Entry.IsPassword</c>).
    /// </summary>
    public static XamlSanitizerOptions CreateForResources()
    {
        var o = CreateDefault();
        o.RootElement = "ResourceDictionary";
        o.AllowedElements.UnionWith(["ControlTemplate", "ContentPresenter"]);
        o.AllowedAttributes.Add("ControlTemplate");
        o.AllowedPropertyElements.Add("ControlTemplate");
        o.ForbiddenStyleSetterProperties.UnionWith(DefaultForbiddenPackStyleSetters);
        // A pack reaches every client whatever its dialect (it is not adapted per client like a screen), and a key inside a shared
        // template would be the same on every instance: no shared elements in packs.
        o.AllowedXamlRAttributes.Remove("Shared");
        return o;
    }

    /// <summary>
    /// Properties a resource pack's implicit styles must not set (<see cref="ForbiddenStyleSetterProperties"/>): they change
    /// what a control shows, accepts or does rather than how it looks, so on a native host page they could reveal a password,
    /// hide or disable a control, swap its text or content, or rewire its command.
    /// </summary>
    public static IReadOnlyList<string> DefaultForbiddenPackStyleSetters { get; } =
    [
        "IsPassword", "IsVisible", "Text", "IsEnabled", "InputTransparent", "IsReadOnly", "TextType", "Placeholder",
        "Content", "ControlTemplate", "ItemsSource", "ItemTemplate", "Source", "ImageSource",
        "Command", "CommandParameter", "ReturnCommand", "ReturnCommandParameter", "SearchCommand", "SearchCommandParameter",
        "SelectionChangedCommand", "SelectionChangedCommandParameter", "RemainingItemsThresholdReachedCommand",
        "RemainingItemsThresholdReachedCommandParameter",
    ];

    /// <summary>Creates options with the built-in XamlR allow-lists (see docs/XAML-DIALECT.md).</summary>
    public static XamlSanitizerOptions CreateDefault()
    {
        var o = new XamlSanitizerOptions();
        o.AllowedElements.UnionWith(DefaultElements);
        o.AllowedPropertyElements.UnionWith(DefaultPropertyElements);
        o.AllowedAttributes.UnionWith(DefaultAttributes);
        o.AllowedXamlRAttributes.UnionWith(DefaultXamlRAttributes);
        o.AllowedXamlLanguageAttributes.UnionWith(["Name", "Key"]);
        o.AllowedMarkupExtensions.UnionWith(["Binding", "StaticResource", "DynamicResource", "AppThemeBinding", "OnPlatform", "OnIdiom", "x:Null"]);
        o.UrlAttributes.UnionWith(["Source", "ImageSource", "IconImageSource", "ThumbImageSource", "BackgroundImageSource"]);
        return o;
    }

    /// <summary>Built-in element allow-list (MAUI namespace).</summary>
    public static IReadOnlyList<string> DefaultElements { get; } =
    [
        // Layouts and containers
        "ContentView", "Grid", "StackLayout", "VerticalStackLayout", "HorizontalStackLayout", "FlexLayout",
        "AbsoluteLayout", "ScrollView", "Frame", "Border", "RefreshView", "SwipeView", "SwipeItems", "SwipeItem",
        "RowDefinition", "ColumnDefinition",

        // Controls
        "Label", "Span", "FormattedString", "Button", "ImageButton", "Image", "Entry", "Editor", "CheckBox",
        "Switch", "Stepper", "Slider", "ProgressBar", "ActivityIndicator", "Picker", "DatePicker", "TimePicker",
        "SearchBar", "RadioButton", "BoxView",

        // Collections
        "CollectionView", "CarouselView", "IndicatorView", "DataTemplate", "LinearItemsLayout", "GridItemsLayout",

        // Gestures
        "TapGestureRecognizer",

        // Shapes and brushes
        "RoundRectangle", "Rectangle", "Ellipse", "Line", "SolidColorBrush", "LinearGradientBrush",
        "RadialGradientBrush", "GradientStop", "Shadow",

        // Resources and styling
        "ResourceDictionary", "Style", "Setter", "Trigger", "DataTrigger", "Color",
    ];

    /// <summary>Built-in property-element allow-list.</summary>
    public static IReadOnlyList<string> DefaultPropertyElements { get; } =
    [
        "RowDefinitions", "ColumnDefinitions", "FormattedText", "Spans", "StrokeShape", "Resources", "ItemTemplate",
        "EmptyView", "GestureRecognizers", "Content", "Header", "Footer", "Shadow", "Background", "ItemsLayout",
        "Triggers", "Setters", "LeftItems", "RightItems", "TopItems", "BottomItems", "Fill", "Stroke", "GradientStops",
        "Children",
    ];

    /// <summary>Built-in attribute allow-list (unprefixed property names and attached properties).</summary>
    public static IReadOnlyList<string> DefaultAttributes { get; } =
    [
        // Text
        "Text", "TextColor", "FontSize", "FontAttributes", "FontFamily", "FontAutoScalingEnabled", "CharacterSpacing",
        "TextTransform", "TextDecorations", "LineBreakMode", "MaxLines", "LineHeight", "HorizontalTextAlignment",
        "VerticalTextAlignment", "TextType", "Placeholder", "PlaceholderColor", "IsPassword", "Keyboard", "ReturnType",
        "ReturnCommand", "ReturnCommandParameter", "MaxLength", "IsReadOnly", "IsSpellCheckEnabled",
        "IsTextPredictionEnabled", "ClearButtonVisibility", "AutoSize",

        // Input values
        "Title", "TitleColor", "ItemDisplayBinding", "SelectedIndex", "SelectedItem", "ItemsSource", "Date",
        "MinimumDate", "MaximumDate", "Format", "Time", "Minimum", "Maximum", "Value", "Increment",
        "MinimumTrackColor", "MaximumTrackColor", "ThumbColor", "IsChecked", "IsToggled", "OnColor", "Color",
        "Progress", "ProgressColor", "IsRunning", "GroupName", "Content",

        // Commands (bind to {Binding Actions[...]} only; event handler attributes are never allowed)
        "Command", "CommandParameter", "SearchCommand", "SearchCommandParameter", "SelectionChangedCommand",
        "SelectionChangedCommandParameter", "RemainingItemsThreshold", "RemainingItemsThresholdReachedCommand",
        "RemainingItemsThresholdReachedCommandParameter", "NumberOfTapsRequired", "Buttons",

        // Images
        "Source", "Aspect", "IsAnimationPlaying", "IsOpaque", "ImageSource", "IconImageSource", "ThumbImageSource",
        "ContentLayout",

        // Box model and layout
        "CornerRadius", "BorderColor", "BorderWidth", "Padding", "Margin", "Spacing", "RowSpacing", "ColumnSpacing",
        "RowDefinitions", "ColumnDefinitions", "Height", "Width", "HeightRequest", "WidthRequest",
        "MinimumHeightRequest", "MinimumWidthRequest", "MaximumHeightRequest", "MaximumWidthRequest",
        "HorizontalOptions", "VerticalOptions", "Orientation", "Direction", "Wrap", "JustifyContent", "AlignItems",
        "AlignContent", "Position", "IsClippedToBounds", "FlowDirection",
        "Grid.Row", "Grid.Column", "Grid.RowSpan", "Grid.ColumnSpan", "AbsoluteLayout.LayoutBounds",
        "AbsoluteLayout.LayoutFlags", "FlexLayout.Grow", "FlexLayout.Shrink", "FlexLayout.Basis",
        "FlexLayout.AlignSelf", "FlexLayout.Order",

        // Appearance
        "BackgroundColor", "Background", "Opacity", "IsVisible", "IsEnabled", "InputTransparent", "Rotation",
        "RotationX", "RotationY", "Scale", "ScaleX", "ScaleY", "TranslationX", "TranslationY", "AnchorX", "AnchorY",
        "ZIndex", "Style", "StyleClass", "Class", "Stroke", "StrokeThickness", "StrokeShape", "StrokeDashArray",
        "StrokeLineCap", "Fill", "HasShadow", "Shadow", "Brush", "Offset", "Radius", "StartPoint", "EndPoint",
        "Center", "X1", "Y1", "X2", "Y2", "RadiusX", "RadiusY",

        // Collections
        "Header", "Footer", "EmptyView", "ItemTemplate", "ItemsLayout", "SelectionMode", "ItemSizingStrategy", "CanReorderItems",
        "Loop", "PeekAreaInsets", "IndicatorColor", "SelectedIndicatorColor", "IndicatorSize", "IsRefreshing",
        "RefreshColor", "Span", "HorizontalItemSpacing", "VerticalItemSpacing", "ItemSpacing",
        "VerticalScrollBarVisibility", "HorizontalScrollBarVisibility", "Mode", "Threshold",

        // Styles and triggers
        "TargetType", "Property", "Binding", "BasedOn", "ApplyToDerivedTypes",

        // Accessibility and testing
        "AutomationId", "SemanticProperties.Description", "SemanticProperties.Hint", "SemanticProperties.HeadingLevel",
        "AutomationProperties.IsInAccessibleTree",
    ];

    /// <summary>Built-in XamlR attached-property allow-list (see docs/XAML-DIALECT.md).</summary>
    public static IReadOnlyList<string> DefaultXamlRAttributes { get; } =
    [
        "Action.Name", "Action.Parameter", "Action.Debounce", "Action.Optimistic", "Action.OptimisticParameter",

        // Declarative animations (dialect 1.1). Values are validated by XamlLinter and AnimationSpec.
        "Animate.Appear", "Animate.Disappear", "Animate.Tap", "Animate.OnChange", "Animate.When", "Animate.Easing", "Animate.Delay",

        // Shared elements (dialect 1.2): the key of an element that flies between screens. Validated by XamlLinter.
        "Shared",

        // Scroll effects (dialect 1.3): an element follows a scroller, a scroller stops at points. Validated by XamlLinter.
        "Scroll.Source", "Scroll.Effect", "Scroll.Snap",

        // Dialect 1.4: a scroller pulled down past its top runs its xr:Action. Validated by XamlLinter.
        "Scroll.Pull",

        // Dialect 1.5: an element held runs an action. Validated by XamlLinter.
        "Hold.Name", "Hold.Parameter",
    ];
}
