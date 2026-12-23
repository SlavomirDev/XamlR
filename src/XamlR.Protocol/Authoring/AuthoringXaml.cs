using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using XamlR.Protocol.Animation;
using XamlR.Protocol.Expressions;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Authoring;

/// <summary>
/// Metadata of a stored screen, read from <c>xr:Meta.*</c> attributes on the root <c>ContentView</c>.
/// </summary>
public sealed class XamlScreenMeta
{
    /// <summary><c>xr:Meta.Title</c>: page title.</summary>
    public string? Title { get; set; }

    /// <summary><c>xr:Meta.Description</c>: free text for the admin UI.</summary>
    public string? Description { get; set; }

    /// <summary><c>xr:Meta.Version</c>: incremented by the server on every save; 0 when absent.</summary>
    public int Version { get; set; }

    /// <summary><c>xr:Meta.RenderMode</c>: <c>Static</c>, <c>InteractiveServer</c> or <c>InteractiveClient</c>; <see langword="null"/> = server default.</summary>
    public RenderMode? RenderMode { get; set; }

    /// <summary><c>xr:Meta.MinAppVersion</c>: lowest app version the screen may be served to.</summary>
    public string? MinAppVersion { get; set; }

    /// <summary><c>xr:Meta.MaxAppVersion</c>: highest app version the screen may be served to.</summary>
    public string? MaxAppVersion { get; set; }

    /// <summary><c>xr:Meta.Platforms</c> (comma-separated): platforms the screen is for; empty = all.</summary>
    public List<string> Platforms { get; set; } = [];

    /// <summary><c>xr:Meta.RequiresActions</c> (comma-separated): client actions the screen needs (e.g. <c>device.camera</c>).</summary>
    public List<string> RequiresActions { get; set; } = [];

    /// <summary>
    /// <c>xr:Meta.OfflineActions</c> (comma-separated): server actions of this screen that may be deferred while offline
    /// (ARCHITECTURE §23). When the server is unreachable, the app applies the change locally, queues the event and replays it later.
    /// </summary>
    public List<string> OfflineActions { get; set; } = [];

    /// <summary><c>xr:Meta.RequiresControls</c> (comma-separated): custom control aliases the screen needs.</summary>
    public List<string> RequiresControls { get; set; } = [];

    /// <summary>
    /// <c>xr:Meta.Dialect</c>: XAML dialect the screen needs (default <see cref="XamlDialect.DefaultRequired"/>: decorative attributes of
    /// newer dialects are removed for older clients, see <see cref="XamlDialect.ForClient"/>).
    /// </summary>
    public string DialectVersion { get; set; } = XamlDialect.DefaultRequired;
}

/// <summary>Result of <see cref="AuthoringXaml.Compile"/>.</summary>
public sealed class CompiledScreen
{
    /// <summary><see langword="true"/> when there is no error diagnostic and <see cref="Xaml"/> is set.</summary>
    public bool Success => Xaml is not null && Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);

    /// <summary>Metadata from the root element.</summary>
    public XamlScreenMeta Meta { get; set; } = new();

    /// <summary>Wire XAML: authoring constructs removed, sanitized. <see langword="null"/> on failure.</summary>
    public string? Xaml { get; set; }

    /// <summary>Rules collected from <c>&lt;xr:Rules&gt;</c> and <c>xr:Rule.*</c> attributes, in document order.</summary>
    public List<ScreenRule> Rules { get; set; } = [];

    /// <summary>Initial values from <c>&lt;xr:Values&gt;</c>.</summary>
    public Dictionary<string, JsonElement> Values { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Data sources from <c>&lt;xr:Data&gt;</c>; the server loads them into <see cref="Values"/> when rendering.</summary>
    public List<DataSourceRef> DataSources { get; set; } = [];

    /// <summary>All findings (authoring structure, expressions, sanitizer).</summary>
    public List<XamlDiagnostic> Diagnostics { get; set; } = [];

    /// <summary>Named animations from <c>&lt;xr:Animations&gt;</c> (name → literal spec); references are already inlined in <see cref="Xaml"/>.</summary>
    public Dictionary<string, string> Animations { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// The stored (authoring) format of a screen: plain XAML whose root <c>ContentView</c> carries metadata and rules.
/// The server stores only this XAML; before sending it compiles it into the wire format (XAML + <see cref="ScreenRule"/>s +
/// values), so clients never see authoring constructs.
/// </summary>
/// <remarks>
/// <code>
/// &lt;ContentView xmlns="http://schemas.microsoft.com/dotnet/2021/maui" xmlns:x="..." xmlns:xr="http://schemas.xamlr.dev/xaml/2026"
///     xr:Meta.Title="Machine info" xr:Meta.Version="7" xr:Meta.RenderMode="InteractiveClient" xr:Meta.MinAppVersion="1.2"&gt;
///   &lt;xr:Rules&gt;
///     &lt;xr:Calc Target="total" Expression="Values.price * Values.qty" /&gt;
///     &lt;xr:Validate Target="email" Expression="len(Values.email) &gt; 3" Message="Enter an email" /&gt;
///   &lt;/xr:Rules&gt;
///   &lt;xr:Values&gt;
///     &lt;xr:Value Key="qty" Type="number" Value="1" /&gt;
///   &lt;/xr:Values&gt;
///   &lt;VerticalStackLayout&gt;
///     &lt;Button Text="Pay" xr:Rule.Enabled="Values.total &gt; 0" xr:Action.Name="order.pay" /&gt;
///   &lt;/VerticalStackLayout&gt;
/// &lt;/ContentView&gt;
/// </code>
/// <para>
/// <c>&lt;xr:Rules&gt;</c> holds <c>Calc</c>, <c>Validate</c>, <c>Visible</c> and <c>Enabled</c> (attributes <c>Target</c>,
/// <c>Expression</c>, <c>Message</c>). <c>xr:Rule.Visible</c>/<c>xr:Rule.Enabled</c> attributes target their own element
/// (an <c>x:Name</c> is generated when missing). Element rules reach only elements of the screen itself, never the content of a
/// <c>DataTemplate</c>/<c>ControlTemplate</c> (list rows): such rules compile with the warning <see cref="RuleInTemplateCode"/>;
/// bind the property to a field of the item instead (<c>IsVisible="{Binding [flag]}"</c>). <c>&lt;xr:Values&gt;</c> holds <c>Value</c> elements with <c>Key</c>,
/// <c>Value</c> (or text content) and optional <c>Type</c> (<c>string</c>, <c>number</c>, <c>bool</c>, <c>json</c>, <c>null</c>).
/// Both blocks must be direct children of the root.
/// </para>
/// </remarks>
public static class AuthoringXaml
{
    /// <summary>Known <c>xr:Meta.*</c> attribute names (without the <c>xr:</c> prefix).</summary>
    public static IReadOnlyList<string> MetaAttributes { get; } =
    [
        "Meta.Title", "Meta.Description", "Meta.Version", "Meta.RenderMode", "Meta.MinAppVersion", "Meta.MaxAppVersion",
        "Meta.Platforms", "Meta.RequiresActions", "Meta.OfflineActions", "Meta.RequiresControls", "Meta.Dialect",
    ];

    /// <summary>Rule kinds allowed inside <c>&lt;xr:Rules&gt;</c>.</summary>
    public static IReadOnlyList<string> RuleElements { get; } = ["Calc", "Validate", "Visible", "Enabled"];

    /// <summary>Rule attributes allowed on any element (they have no effect inside a template, see <see cref="RuleInTemplateCode"/>).</summary>
    public static IReadOnlyList<string> RuleAttributes { get; } = ["Rule.Visible", "Rule.Enabled"];

    /// <summary>
    /// Diagnostic code (a warning) for a <c>visible</c>/<c>enabled</c> rule on an element inside a <c>DataTemplate</c>, a
    /// <c>ControlTemplate</c> or another <c>*Template</c> (such as <c>CollectionView.ItemTemplate</c>): the client finds rule
    /// targets by <c>x:Name</c> in the screen only, so such a rule never runs.
    /// </summary>
    public const string RuleInTemplateCode = "rule/in-template";

    private static readonly Regex ValueKeyRegex = new(@"^[A-Za-z_$][A-Za-z0-9_:$]*$", RegexOptions.CultureInvariant);
    private static readonly Regex AnimationNameRegex = new(@"^[A-Za-z_][A-Za-z0-9_\-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex AnimationReferenceRegex = new(@"@(?<name>[A-Za-z_][A-Za-z0-9_\-]*)", RegexOptions.CultureInvariant);

    /// <summary>Compiles authoring XAML into the wire format and validates it.</summary>
    /// <param name="authoringXaml">Stored XAML.</param>
    /// <param name="options">Sanitizer options for the wire XAML (default allow-lists when <see langword="null"/>).</param>
    public static CompiledScreen Compile(string authoringXaml, XamlSanitizerOptions? options = null)
    {
        var result = new CompiledScreen();
        var sanitizerOptions = options ?? XamlSanitizerOptions.CreateDefault();
        var document = Load(authoringXaml, sanitizerOptions.MaxLength, result.Diagnostics, preserveWhitespace: false);
        if (document?.Root is not { } root)
        {
            return result;
        }

        // The sanitizer has the same limit, but writing a very deep tree for it takes time quadratic in the depth.
        if (FindDeeperThan(root, sanitizerOptions.MaxDepth) is { } tooDeep)
        {
            Add(result, DiagnosticSeverity.Error, "sanitizer/too-deep", $"Nesting deeper than {sanitizerOptions.MaxDepth}.", tooDeep);
            return result;
        }

        result.Meta = ReadMeta(root, result.Diagnostics, remove: true);
        var elementRules = new List<XElement>();
        foreach (var child in root.Elements().ToList())
        {
            if (child.Name.NamespaceName != XamlNamespaces.XamlR)
            {
                continue;
            }

            switch (child.Name.LocalName)
            {
                case "Rules":
                    ReadRulesBlock(child, result, elementRules);
                    child.Remove();
                    break;
                case "Values":
                    ReadValuesBlock(child, result);
                    child.Remove();
                    break;
                case "Data":
                    ReadDataBlock(child, result);
                    child.Remove();
                    break;
                case "Animations":
                    ReadAnimationsBlock(child, result);
                    child.Remove();
                    break;
            }
        }

        InlineAnimationReferences(root, result);

        var names = new HashSet<string>(root.DescendantsAndSelf().Select(e => e.Attribute(XName.Get("Name", XamlNamespaces.Xaml2009))?.Value).OfType<string>(), StringComparer.Ordinal);

        // Element names referenced by <xr:Visible>/<xr:Enabled> are reserved too: a generated "txr_1" must never
        // silently become the target of an explicit rule that pointed at a missing element.
        names.UnionWith(result.Rules.Where(r => r.Kind is RuleKind.Visible or RuleKind.Enabled).Select(r => r.Target));
        var generated = 0;
        foreach (var element in root.DescendantsAndSelf().ToList())
        {
            if (element.Name.NamespaceName == XamlNamespaces.XamlR && element.Name.LocalName is "Rules" or "Values" or "Data" or "Animations")
            {
                Add(result, DiagnosticSeverity.Error, "authoring/block-position", $"<xr:{element.Name.LocalName}> must be a direct child of the root element.", element);
                continue;
            }

            foreach (var attribute in element.Attributes().Where(a => a.Name.NamespaceName == XamlNamespaces.XamlR && a.Name.LocalName.StartsWith("Rule.", StringComparison.Ordinal)).ToList())
            {
                var kind = attribute.Name.LocalName switch
                {
                    "Rule.Visible" => RuleKind.Visible,
                    "Rule.Enabled" => RuleKind.Enabled,
                    _ => (RuleKind?)null,
                };
                if (kind is null)
                {
                    Add(result, DiagnosticSeverity.Error, "authoring/rule-attribute", $"Unknown attribute xr:{attribute.Name.LocalName}; use xr:Rule.Visible or xr:Rule.Enabled.", attribute);
                    attribute.Remove();
                    continue;
                }

                if (XamlTemplateScope.TemplateAncestor(element) is { } template)
                {
                    Add(result, DiagnosticSeverity.Warning, RuleInTemplateCode, $"xr:{attribute.Name.LocalName} on <{element.Name.LocalName}> inside <{template.Name.LocalName}> has no effect. {XamlTemplateScope.Advice}", attribute);
                }

                var nameAttribute = element.Attribute(XName.Get("Name", XamlNamespaces.Xaml2009));
                string target;
                if (nameAttribute is null)
                {
                    do
                    {
                        target = "txr_" + (++generated).ToString(CultureInfo.InvariantCulture);
                    }
                    while (!names.Add(target));
                    element.SetAttributeValue(XName.Get("Name", XamlNamespaces.Xaml2009), target);
                }
                else
                {
                    target = nameAttribute.Value;
                }

                AddRule(result, kind.Value, target, attribute.Value, null, attribute);
                attribute.Remove();
            }
        }

        WarnAboutRulesTargetingTemplates(root, elementRules, result);

        // <ContentView.Content> sets the same property as a content child, so it counts as one.
        var contentChildren = root.Elements().Count(e => e.Name.LocalName.IndexOf('.') < 0 || e.Name.LocalName == root.Name.LocalName + ".Content");
        if (contentChildren > 1)
        {
            Add(result, DiagnosticSeverity.Error, "authoring/content", $"The root element may have only one content child after <xr:Rules>/<xr:Values> are removed; found {contentChildren}. Wrap them in a layout.", root);
        }

        var sanitized = new XamlSanitizer(sanitizerOptions).Sanitize(root.ToString(SaveOptions.DisableFormatting));
        foreach (var violation in sanitized.Violations)
        {
            result.Diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Error, Code = "sanitizer/" + violation.Rule, Message = violation.Message, Line = violation.Line, Position = violation.Position });
        }

        if (sanitized.IsSafe && result.Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error))
        {
            result.Xaml = sanitized.Xaml;
        }

        return result;
    }

    /// <summary>Reads the metadata of authoring XAML without compiling it. Invalid values are ignored.</summary>
    /// <param name="authoringXaml">Stored XAML.</param>
    public static XamlScreenMeta ReadMeta(string authoringXaml)
    {
        var diagnostics = new List<XamlDiagnostic>();
        var document = Load(authoringXaml, int.MaxValue, diagnostics, preserveWhitespace: false);
        return document?.Root is { } root ? ReadMeta(root, diagnostics, remove: false) : new XamlScreenMeta();
    }

    /// <summary>
    /// Returns <paramref name="authoringXaml"/> with <c>xr:Meta.Version</c> set to <paramref name="version"/> (the <c>xr</c>
    /// namespace is declared when missing). Whitespace and comments are preserved.
    /// </summary>
    /// <param name="authoringXaml">Stored XAML.</param>
    /// <param name="version">New version.</param>
    /// <exception cref="XmlException">The XAML is not well-formed.</exception>
    public static string WithVersion(string authoringXaml, int version)
    {
        var settings = ReaderSettings(int.MaxValue);
        settings.IgnoreComments = false;
        using var reader = XmlReader.Create(new StringReader(authoringXaml), settings);
        var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        var root = document.Root ?? throw new XmlException("XAML has no root element.");
        if (root.GetPrefixOfNamespace(XamlNamespaces.XamlR) is null)
        {
            root.SetAttributeValue(XNamespace.Xmlns + "xr", XamlNamespaces.XamlR);
        }

        root.SetAttributeValue(XName.Get("Meta.Version", XamlNamespaces.XamlR), version.ToString(CultureInfo.InvariantCulture));

        // Serialize the document, not just the root, so comments before/after the root element survive. The default
        // NewLineHandling.Replace would turn every "\n" into Environment.NewLine ("\r\n" on Windows); Entitize keeps
        // text exactly and still round-trips newlines inside attribute values.
        var output = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.Entitize }))
        {
            document.Save(writer);
        }

        return output.ToString();
    }

    private static XDocument? Load(string xaml, int maxLength, List<XamlDiagnostic> diagnostics, bool preserveWhitespace)
    {
        if (string.IsNullOrWhiteSpace(xaml))
        {
            diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Error, Code = "authoring/empty", Message = "XAML is empty." });
            return null;
        }

        if (xaml.Length > maxLength)
        {
            diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Error, Code = "authoring/too-large", Message = $"XAML length {xaml.Length} exceeds {maxLength}." });
            return null;
        }

        try
        {
            using var reader = XmlReader.Create(new StringReader(xaml), ReaderSettings(maxLength));
            return XDocument.Load(reader, LoadOptions.SetLineInfo | (preserveWhitespace ? LoadOptions.PreserveWhitespace : LoadOptions.None));
        }
        catch (XmlException ex)
        {
            diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Error, Code = "authoring/malformed", Message = "XAML is not well-formed or uses a DTD: " + ex.Message, Line = ex.LineNumber, Position = ex.LinePosition });
            return null;
        }
    }

    /// <summary>The first element nested deeper than <paramref name="limit"/> (the root is at depth 1). Does not recurse, so depth cannot exhaust the stack.</summary>
    private static XElement? FindDeeperThan(XElement root, int limit)
    {
        var element = root;
        var depth = 1;
        while (depth <= limit)
        {
            if (element.Elements().FirstOrDefault() is { } child)
            {
                element = child;
                depth++;
                continue;
            }

            XElement? next = null;
            while (element != root && (next = element.ElementsAfterSelf().FirstOrDefault()) is null)
            {
                element = element.Parent!;
                depth--;
            }

            if (next is null)
            {
                return null;
            }

            element = next;
        }

        return element;
    }

    private static XmlReaderSettings ReaderSettings(int maxLength) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = false,
        MaxCharactersInDocument = maxLength == int.MaxValue ? 0 : maxLength,
        MaxCharactersFromEntities = 0,
    };

    private static XamlScreenMeta ReadMeta(XElement root, List<XamlDiagnostic> diagnostics, bool remove)
    {
        var meta = new XamlScreenMeta();
        foreach (var attribute in root.Attributes().Where(a => a.Name.NamespaceName == XamlNamespaces.XamlR && a.Name.LocalName.StartsWith("Meta.", StringComparison.Ordinal)).ToList())
        {
            var value = attribute.Value.Trim();
            switch (attribute.Name.LocalName)
            {
                case "Meta.Title":
                    meta.Title = value;
                    break;
                case "Meta.Description":
                    meta.Description = value;
                    break;
                case "Meta.Version":
                    if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var version))
                    {
                        meta.Version = version;
                    }
                    else
                    {
                        Add(diagnostics, DiagnosticSeverity.Error, "meta/version", $"xr:Meta.Version '{value}' must be a non-negative integer.", attribute);
                    }

                    break;
                case "Meta.RenderMode":
                    // Enum.TryParse also accepts numbers and comma-separated flag lists ("Static,InteractiveServer").
                    if (!int.TryParse(value, out _) && value.IndexOf(',') < 0 && Enum.TryParse<RenderMode>(value, ignoreCase: true, out var mode) && Enum.IsDefined(typeof(RenderMode), mode))
                    {
                        meta.RenderMode = mode;
                    }
                    else
                    {
                        Add(diagnostics, DiagnosticSeverity.Error, "meta/render-mode", $"xr:Meta.RenderMode '{value}' must be Static, InteractiveServer or InteractiveClient.", attribute);
                    }

                    break;
                case "Meta.MinAppVersion":
                    meta.MinAppVersion = CheckVersion(value, attribute, diagnostics);
                    break;
                case "Meta.MaxAppVersion":
                    meta.MaxAppVersion = CheckVersion(value, attribute, diagnostics);
                    break;
                case "Meta.Platforms":
                    meta.Platforms = SplitList(value);
                    break;
                case "Meta.RequiresActions":
                    meta.RequiresActions = SplitList(value);
                    break;
                case "Meta.OfflineActions":
                    meta.OfflineActions = SplitList(value);
                    break;
                case "Meta.RequiresControls":
                    meta.RequiresControls = SplitList(value);
                    break;
                case "Meta.Dialect":
                    if (!ProtocolVersion.TryParse(value, out _))
                    {
                        Add(diagnostics, DiagnosticSeverity.Error, "meta/dialect", $"xr:Meta.Dialect '{value}' is not a version.", attribute);
                    }
                    else if (!XamlDialect.Satisfies(value, XamlDialect.Version))
                    {
                        Add(diagnostics, DiagnosticSeverity.Error, "meta/dialect", $"xr:Meta.Dialect '{value}' is newer than this dialect ({XamlDialect.Version}).", attribute);
                    }
                    else
                    {
                        meta.DialectVersion = value;
                    }

                    break;
                default:
                    Add(diagnostics, DiagnosticSeverity.Error, "meta/unknown", $"Unknown attribute xr:{attribute.Name.LocalName}. Known: {string.Join(", ", MetaAttributes)}.", attribute);
                    break;
            }

            if (remove)
            {
                attribute.Remove();
            }
        }

        if (ProtocolVersion.TryParse(meta.MinAppVersion, out var min) && ProtocolVersion.TryParse(meta.MaxAppVersion, out var max) && min > max)
        {
            diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Error, Code = "meta/version-range", Message = "xr:Meta.MinAppVersion is greater than xr:Meta.MaxAppVersion." });
        }

        return meta;
    }

    private static void ReadRulesBlock(XElement block, CompiledScreen result, List<XElement> elementRules)
    {
        foreach (var attribute in block.Attributes().Where(a => !a.IsNamespaceDeclaration))
        {
            Add(result, DiagnosticSeverity.Error, "authoring/rules-attribute", "<xr:Rules> takes no attributes.", attribute);
        }

        foreach (var node in block.Nodes())
        {
            if (node is XText text && string.IsNullOrWhiteSpace(text.Value))
            {
                continue;
            }

            if (node is not XElement rule || rule.Name.NamespaceName != XamlNamespaces.XamlR || !RuleElements.Contains(rule.Name.LocalName))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/rule-element", $"<xr:Rules> may only contain xr:{string.Join(", xr:", RuleElements)}.", node);
                continue;
            }

            var kind = rule.Name.LocalName switch
            {
                "Calc" => RuleKind.Calc,
                "Validate" => RuleKind.Validate,
                "Visible" => RuleKind.Visible,
                _ => RuleKind.Enabled,
            };
            var target = rule.Attribute("Target")?.Value?.Trim();
            var expression = rule.Attribute("Expression")?.Value;
            var message = rule.Attribute("Message")?.Value;
            foreach (var attribute in rule.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName is not ("Target" or "Expression" or "Message")))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/rule-attribute", $"Unknown attribute '{attribute.Name.LocalName}' on <xr:{rule.Name.LocalName}>.", attribute);
            }

            if (string.IsNullOrEmpty(target) || expression is null)
            {
                Add(result, DiagnosticSeverity.Error, "authoring/rule-incomplete", $"<xr:{rule.Name.LocalName}> needs Target and Expression.", rule);
                continue;
            }

            if (kind is RuleKind.Calc or RuleKind.Validate && !ValueKeyRegex.IsMatch(target))
            {
                Add(result, DiagnosticSeverity.Error, "rule/target", $"'{target}' is not a valid value key (no dots; letters, digits, '_', ':', '$').", rule);
            }

            if (kind == RuleKind.Validate && string.IsNullOrWhiteSpace(message))
            {
                Add(result, DiagnosticSeverity.Warning, "rule/message", $"<xr:Validate Target=\"{target}\"> has no Message.", rule);
            }

            if (kind is RuleKind.Visible or RuleKind.Enabled)
            {
                elementRules.Add(rule);
            }

            AddRule(result, kind, target!, expression, message, rule);
        }
    }

    /// <summary>
    /// Warns about <c>&lt;xr:Visible&gt;</c>/<c>&lt;xr:Enabled&gt;</c> rules whose target is named only inside a template:
    /// the client looks the target up in the screen's name scope and never finds it.
    /// </summary>
    private static void WarnAboutRulesTargetingTemplates(XElement root, List<XElement> elementRules, CompiledScreen result)
    {
        if (elementRules.Count == 0)
        {
            return;
        }

        var outside = new HashSet<string>(StringComparer.Ordinal);
        var inside = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var element in root.DescendantsAndSelf())
        {
            if (element.Attribute(XName.Get("Name", XamlNamespaces.Xaml2009))?.Value is not { } name)
            {
                continue;
            }

            if (XamlTemplateScope.TemplateAncestor(element) is { } template)
            {
                inside[name] = template;
            }
            else
            {
                outside.Add(name);
            }
        }

        foreach (var rule in elementRules)
        {
            var target = rule.Attribute("Target")!.Value.Trim();
            if (!outside.Contains(target) && inside.TryGetValue(target, out var template))
            {
                Add(result, DiagnosticSeverity.Warning, RuleInTemplateCode, $"<xr:{rule.Name.LocalName} Target=\"{target}\"> targets an element inside <{template.Name.LocalName}> and has no effect. {XamlTemplateScope.Advice}", rule);
            }
        }
    }

    private static void ReadValuesBlock(XElement block, CompiledScreen result)
    {
        foreach (var node in block.Nodes())
        {
            if (node is XText text && string.IsNullOrWhiteSpace(text.Value))
            {
                continue;
            }

            if (node is not XElement value || value.Name.NamespaceName != XamlNamespaces.XamlR || value.Name.LocalName != "Value")
            {
                Add(result, DiagnosticSeverity.Error, "authoring/value-element", "<xr:Values> may only contain <xr:Value>.", node);
                continue;
            }

            var key = value.Attribute("Key")?.Value?.Trim();
            if (key is null || !ValueKeyRegex.IsMatch(key))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/value-key", $"<xr:Value Key=\"{key}\"> needs a valid key (no dots; letters, digits, '_', ':', '$').", value);
                continue;
            }

            if (result.Values.ContainsKey(key) || result.DataSources.Any(d => d.Key == key))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/value-duplicate", $"Value key '{key}' is defined more than once.", value);
                continue;
            }

            var raw = value.Attribute("Value")?.Value ?? value.Value;
            var type = (value.Attribute("Type")?.Value ?? "string").Trim().ToLowerInvariant();
            try
            {
                result.Values[key] = type switch
                {
                    "string" => JsonValues.FromObject(raw),
                    "number" => JsonValues.FromObject(decimal.Parse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture)),
                    "bool" => JsonValues.FromObject(bool.Parse(raw.Trim())),
                    "null" => JsonValues.FromObject(null),
                    "json" => ParseJson(raw),
                    _ => throw new FormatException($"Unknown Type '{type}' (use string, number, bool, json or null)."),
                };
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or JsonException)
            {
                Add(result, DiagnosticSeverity.Error, "authoring/value", $"<xr:Value Key=\"{key}\">: {ex.Message}", value);
            }
        }
    }

    private static void ReadDataBlock(XElement block, CompiledScreen result)
    {
        foreach (var node in block.Nodes())
        {
            if (node is XText text && string.IsNullOrWhiteSpace(text.Value))
            {
                continue;
            }

            if (node is not XElement source || source.Name.NamespaceName != XamlNamespaces.XamlR || source.Name.LocalName != "Source")
            {
                Add(result, DiagnosticSeverity.Error, "authoring/data-element", "<xr:Data> may only contain <xr:Source Key=\"...\" Name=\"...\" Parameters=\"a=1&amp;b=2\" />.", node);
                continue;
            }

            var key = source.Attribute("Key")?.Value?.Trim();
            var name = source.Attribute("Name")?.Value?.Trim();
            if (key is null || !ValueKeyRegex.IsMatch(key))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/data-key", $"<xr:Source Key=\"{key}\"> needs a valid value key (no dots).", source);
                continue;
            }

            if (string.IsNullOrEmpty(name) || name!.Any(c => char.IsWhiteSpace(c) || c == '/' || c == '?' || c == '&'))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/data-name", $"<xr:Source Key=\"{key}\"> needs a data source Name such as 'videos.list'.", source);
                continue;
            }

            if (result.DataSources.Any(d => d.Key == key) || result.Values.ContainsKey(key))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/data-duplicate", $"Value key '{key}' is defined more than once.", source);
                continue;
            }

            var reference = new DataSourceRef { Key = key, Name = name };
            var parameters = source.Attribute("Parameters")?.Value ?? string.Empty;
            foreach (var pair in parameters.Split(['&'], StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var parameterName = Uri.UnescapeDataString((eq < 0 ? pair : pair.Substring(0, eq)).Trim());
                var parameterValue = eq < 0 ? string.Empty : Uri.UnescapeDataString(pair.Substring(eq + 1).Trim());
                if (parameterName.Length == 0 || parameterName == XamlRConstants.DataKeyQueryKey)
                {
                    Add(result, DiagnosticSeverity.Error, "authoring/data-parameter", $"Invalid parameter '{pair}' in <xr:Source Key=\"{key}\">.", source);
                    continue;
                }

                reference.Parameters[parameterName] = parameterValue;
            }

            foreach (var attribute in source.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName is not ("Key" or "Name" or "Parameters")))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/data-attribute", $"Unknown attribute '{attribute.Name.LocalName}' on <xr:Source>.", attribute);
            }

            result.DataSources.Add(reference);
        }
    }

    private static void ReadAnimationsBlock(XElement block, CompiledScreen result)
    {
        foreach (var node in block.Nodes())
        {
            if (node is XText text && string.IsNullOrWhiteSpace(text.Value))
            {
                continue;
            }

            if (node is not XElement animation || animation.Name.NamespaceName != XamlNamespaces.XamlR || animation.Name.LocalName != "Animation")
            {
                Add(result, DiagnosticSeverity.Error, "authoring/animation-element", "<xr:Animations> may only contain <xr:Animation Name=\"...\" Value=\"...\" />.", node);
                continue;
            }

            foreach (var attribute in animation.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName is not ("Name" or "Value")))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/animation-attribute", $"Unknown attribute '{attribute.Name.LocalName}' on <xr:Animation>.", attribute);
            }

            var name = animation.Attribute("Name")?.Value?.Trim();
            var value = animation.Attribute("Value")?.Value;
            if (name is null || !AnimationNameRegex.IsMatch(name))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/animation-name", $"<xr:Animation Name=\"{name}\"> needs a name of letters, digits, '_' and '-' starting with a letter or '_'.", animation);
                continue;
            }

            if (result.Animations.ContainsKey(name))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/animation-duplicate", $"Animation '{name}' is defined more than once.", animation);
                continue;
            }

            if (value is null)
            {
                Add(result, DiagnosticSeverity.Error, "authoring/animation", $"<xr:Animation Name=\"{name}\"> needs a Value.", animation);
                continue;
            }

            if (value.IndexOf('@') >= 0)
            {
                Add(result, DiagnosticSeverity.Error, "authoring/animation-reference", $"Animation '{name}' references another animation; named animations must be literal specs.", animation);
                continue;
            }

            if (!AnimationSpec.TryParse(value, out _, out var error))
            {
                Add(result, DiagnosticSeverity.Error, "authoring/animation", $"Animation '{name}': {error}", animation);
                continue;
            }

            result.Animations[name] = value.Trim();
        }
    }

    private static void InlineAnimationReferences(XElement root, CompiledScreen result)
    {
        foreach (var element in root.DescendantsAndSelf())
        {
            foreach (var attribute in element.Attributes().Where(a => a.Name.NamespaceName == XamlNamespaces.XamlR && AnimationSpec.SpecAttributes.Contains(a.Name.LocalName)).ToList())
            {
                var value = attribute.Value.Trim();
                if (value.IndexOf('@') < 0 || value.StartsWith("{", StringComparison.Ordinal))
                {
                    continue;
                }

                var unknown = false;
                var whole = AnimationReferenceRegex.Match(value);
                var inlined = whole.Success && whole.Length == value.Length && result.Animations.TryGetValue(whole.Groups["name"].Value, out var single)
                    ? single
                    : AnimationReferenceRegex.Replace(value, m =>
                    {
                        if (result.Animations.TryGetValue(m.Groups["name"].Value, out var spec))
                        {
                            return "(" + spec + ")";
                        }

                        unknown = true;
                        Add(result, DiagnosticSeverity.Error, "authoring/animation-reference", $"xr:{attribute.Name.LocalName} references unknown animation '@{m.Groups["name"].Value}'.", attribute);
                        return m.Value;
                    });
                if (unknown)
                {
                    continue;
                }

                if (!AnimationSpec.TryParse(inlined, out _, out var error))
                {
                    Add(result, DiagnosticSeverity.Error, "authoring/animation", $"xr:{attribute.Name.LocalName} '{value}': {error}", attribute);
                    continue;
                }

                attribute.Value = inlined;
            }
        }
    }

    private static JsonElement ParseJson(string raw)
    {
        using var document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 32 });
        return document.RootElement.Clone();
    }

    private static void AddRule(CompiledScreen result, RuleKind kind, string target, string expression, string? message, XObject location)
    {
        if (!RuleExpression.TryParse(expression, out _, out var error))
        {
            Add(result, DiagnosticSeverity.Error, "rule/expression", $"{kind} rule for '{target}': {error}", location);
            return;
        }

        result.Rules.Add(new ScreenRule { Kind = kind, Target = target, Expression = expression, Message = message });
    }

    private static string? CheckVersion(string value, XObject location, List<XamlDiagnostic> diagnostics)
    {
        if (ProtocolVersion.TryParse(value, out _))
        {
            return value;
        }

        Add(diagnostics, DiagnosticSeverity.Error, "meta/app-version", $"'{value}' is not a version.", location);
        return null;
    }

    private static List<string> SplitList(string value) =>
        value.Split([','], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();

    private static void Add(CompiledScreen result, DiagnosticSeverity severity, string code, string message, XObject location)
        => Add(result.Diagnostics, severity, code, message, location);

    private static void Add(List<XamlDiagnostic> diagnostics, DiagnosticSeverity severity, string code, string message, XObject location)
    {
        var info = (IXmlLineInfo)location;
        diagnostics.Add(new XamlDiagnostic
        {
            Severity = severity,
            Code = code,
            Message = message,
            Line = info.HasLineInfo() ? info.LineNumber : 0,
            Position = info.HasLineInfo() ? info.LinePosition : 0,
        });
    }
}
