using System.Diagnostics.CodeAnalysis;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Controls.Xaml;
using XamlR.Protocol.Xaml;

namespace XamlR.Client.Rendering;

/// <summary>Outcome of <see cref="XamlLoader.Load(string?)"/>.</summary>
public sealed class XamlLoadResult
{
    private XamlLoadResult(ContentView? view, string? sanitizedXaml, string? error, IReadOnlyList<XamlViolation> violations)
    {
        View = view;
        SanitizedXaml = sanitizedXaml;
        Error = error;
        Violations = violations;
    }

    /// <summary>The sanitized (normalized) XAML that was loaded; this is what the template cache stores.</summary>
    public string? SanitizedXaml { get; }

    /// <summary>Whether the XAML was accepted and loaded.</summary>
    [MemberNotNullWhen(true, nameof(View))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool Success => View is not null;

    /// <summary>The loaded root (a <see cref="ContentView"/>) on success.</summary>
    public ContentView? View { get; }

    /// <summary>Failure description (for logs; not shown to users verbatim).</summary>
    public string? Error { get; }

    /// <summary>Sanitizer violations, when the XAML was rejected by the allow-lists.</summary>
    public IReadOnlyList<XamlViolation> Violations { get; }

    /// <summary>Deferred parts of the screen not built yet (ARCHITECTURE §34): the content of each is built when it is first put on the page.</summary>
    internal IReadOnlyList<Xaml.Deferred> Deferred { get; private init; } = [];

    internal static XamlLoadResult Ok(ContentView view, string sanitizedXaml, IReadOnlyList<Xaml.Deferred>? deferred = null) =>
        new(view, sanitizedXaml, null, []) { Deferred = deferred ?? [] };

    internal static XamlLoadResult Fail(string error, IReadOnlyList<XamlViolation>? violations = null) => new(null, null, error, violations ?? []);
}

/// <summary>
/// Loads server XAML safely: (1) the client-side <see cref="XamlSanitizer"/> (second line of defence, allowing only
/// registered control aliases), (2) rewriting <c>c:alias</c> elements and the <c>xr</c> namespace to CLR namespaces,
/// (3) <c>LoadFromXaml</c> into a fresh <see cref="ContentView"/> root. Any failure yields an error result, never an exception.
/// </summary>
public sealed class XamlLoader
{
    /// <summary>CLR namespace of the <c>xr</c> attached properties.</summary>
    public const string XamlRClrNamespace = "clr-namespace:XamlR.Client.Xaml;assembly=XamlR.Client";

    private static readonly Lock LoadGate = new();

    // {StaticResource Key}, also nested in another markup extension, with an optional prefix, "Extension" suffix and "Key=".
    private static readonly System.Text.RegularExpressions.Regex StaticResourceRegex = new(
        @"\{\s*(?:[^\s{}:]+:)?StaticResource(?:Extension)?\s+(?:Key\s*=\s*)?(?<key>[^\s,{}]+)\s*\}",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    // The fewest elements an element hidden by a rule must hold to be cut (ARCHITECTURE §34).
    private const int MinRulePart = 12;

    // A word of an attribute value (a name, a key, a member).
    private static readonly System.Text.RegularExpressions.Regex WordRegex = new(@"[A-Za-z_][A-Za-z0-9_]*", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private readonly ControlRegistry _registry;
    private readonly ILogger<XamlLoader> _logger;
    private string? _fingerprint;

    /// <summary>Creates the loader. Used by dependency injection.</summary>
    /// <param name="registry">Registered controls.</param>
    /// <param name="options">Client options (sanitizer extensions).</param>
    /// <param name="logger">Logger.</param>
    public XamlLoader(ControlRegistry registry, XamlRClientOptions options, ILogger<XamlLoader> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        _registry = registry;
        _logger = logger;
        Sanitizer = new XamlSanitizer(CreateOptions(XamlSanitizerOptions.CreateDefault(), "ContentView", options, registry));
        ResourceSanitizer = new XamlSanitizer(CreateOptions(XamlSanitizerOptions.CreateForResources(), "ResourceDictionary", options, registry));
    }

    /// <summary>The client-side sanitizer for screens and fragments (root <c>ContentView</c>).</summary>
    public XamlSanitizer Sanitizer { get; }

    /// <summary>The client-side sanitizer for resource packs (root <c>ResourceDictionary</c>, see <see cref="XamlSanitizerOptions.CreateForResources"/>).</summary>
    public XamlSanitizer ResourceSanitizer { get; }

    /// <summary>Sanitizes, rewrites and loads <paramref name="xaml"/>.</summary>
    /// <param name="xaml">Untrusted XAML with a <c>ContentView</c> root.</param>
    public XamlLoadResult Load(string? xaml) => Load(xaml, null);

    /// <summary>Sanitizes, rewrites and loads <paramref name="xaml"/>; the elements named in <paramref name="shownByRule"/> (targets of <c>visible</c> rules the client runs) may be built only once a rule shows them (ARCHITECTURE §34).</summary>
    /// <param name="xaml">Untrusted XAML with a <c>ContentView</c> root.</param>
    /// <param name="shownByRule">Targets of the screen's <c>visible</c> rules, when the client runs them; otherwise <see langword="null"/>.</param>
    public XamlLoadResult Load(string? xaml, IReadOnlySet<string>? shownByRule)
    {
        var started = ScreenProbe.Start();
        var sanitized = Sanitizer.Sanitize(xaml);
        ScreenProbe.Took("sanitize", started);
        if (!sanitized.IsSafe)
        {
            _logger.LogError("XamlR: server XAML rejected by the client sanitizer: {Violations}", sanitized.ToString());
            return XamlLoadResult.Fail("XAML rejected by the client sanitizer.", sanitized.Violations);
        }

        return LoadSanitized(sanitized.Xaml!, shownByRule);
    }

    /// <summary>
    /// Loads a template-cache entry. The cache lives in app data, which is not a trust boundary (rooted devices, backup restore,
    /// other apps with storage access), so the XAML is sanitized again exactly like server XAML before it is loaded.
    /// </summary>
    /// <param name="cachedXaml">XAML read from the template cache.</param>
    public XamlLoadResult LoadCached(string? cachedXaml) => LoadCached(cachedXaml, null);

    /// <summary><see cref="LoadCached(string?)"/> with the targets of the screen's <c>visible</c> rules (see <see cref="Load(string?, IReadOnlySet{string}?)"/>).</summary>
    /// <param name="cachedXaml">XAML read from the template cache.</param>
    /// <param name="shownByRule">Targets of the screen's <c>visible</c> rules, when the client runs them.</param>
    public XamlLoadResult LoadCached(string? cachedXaml, IReadOnlySet<string>? shownByRule)
    {
        var started = ScreenProbe.Start();
        var sanitized = Sanitizer.Sanitize(cachedXaml);
        ScreenProbe.Took("sanitize", started);
        if (!sanitized.IsSafe)
        {
            _logger.LogError("XamlR: cached template rejected by the client sanitizer: {Violations}", sanitized.ToString());
            return XamlLoadResult.Fail("Cached XAML rejected by the client sanitizer.", sanitized.Violations);
        }

        return LoadSanitized(sanitized.Xaml!, shownByRule);
    }

    /// <summary>
    /// Loads XAML that this process has just sanitized with <see cref="Sanitizer"/> (output of <see cref="XamlSanitizer.Sanitize"/>).
    /// Skips sanitizing, so never pass XAML read from storage or the network: use <see cref="Load(string?)"/> or <see cref="LoadCached(string?)"/>.
    /// </summary>
    /// <param name="sanitizedXaml">Output of <see cref="XamlSanitizer.Sanitize"/> (<see cref="XamlLoadResult.SanitizedXaml"/>).</param>
    public XamlLoadResult LoadSanitized(string sanitizedXaml) => LoadSanitized(sanitizedXaml, null);

    private XamlLoadResult LoadSanitized(string sanitizedXaml, IReadOnlySet<string>? shownByRule)
    {
        Prepared prepared;
        try
        {
            prepared = Prepare(sanitizedXaml, shownByRule);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Xml.XmlException or ArgumentNullException)
        {
            _logger.LogError(ex, "XamlR: XAML could not be prepared.");
            return XamlLoadResult.Fail("XAML could not be prepared: " + ex.Message);
        }

        ScreenProbe.Elements(prepared.Shell);

        // A key inside a DataTemplate is looked up only when the template is realized, during layout, where nothing can catch it.
        if (prepared.Missing is { Count: > 0 } missing)
        {
            var keys = string.Join(", ", missing);
            _logger.LogError("XamlR: server XAML refers to resources that are not there: {Keys}", keys);
            return XamlLoadResult.Fail("XAML refers to resources that are not there: " + keys);
        }

        try
        {
            var started = ScreenProbe.Start();
            var root = new ContentView();
            var deferred = LoadInto(root, prepared.Shell, prepared.Parts);
            Wire(deferred, root, prepared.Parts);
            ScreenProbe.Took("load", started);
            return XamlLoadResult.Ok(root, sanitizedXaml, deferred);
        }
        catch (Exception ex)
        {
            // XamlParseException and any converter/property failure: never let server markup crash the app.
            _logger.LogError(ex, "XamlR: server XAML failed to load.");
            return XamlLoadResult.Fail("XAML failed to load: " + ex.Message);
        }
    }

    /// <summary>
    /// A stable fingerprint of the effective allow-lists (screens and resource packs, including registered controls and
    /// <see cref="XamlRClientOptions.ConfigureSanitizer"/> extensions). Part of the template cache namespace.
    /// </summary>
    public string OptionsFingerprint => _fingerprint ??= ComputeFingerprint();

    private string ComputeFingerprint()
    {
        var text = new System.Text.StringBuilder();
        Append(Sanitizer.Options);
        Append(ResourceSanitizer.Options);
        foreach (var registration in _registry.Registrations)
        {
            text.Append("type:").Append(registration.Alias).Append('=').Append(registration.ControlType.FullName).Append('\n');
        }

        return Protocol.Caching.TemplateHash.ComputeContent(text.ToString());

        void Append(XamlSanitizerOptions o)
        {
            Set("e", o.AllowedElements);
            Set("p", o.AllowedPropertyElements);
            Set("a", o.AllowedAttributes);
            Set("t", o.AllowedXamlRAttributes);
            Set("x", o.AllowedXamlLanguageAttributes);
            Set("c", o.AllowedControls);
            Set("m", o.AllowedMarkupExtensions);
            Set("u", o.UrlAttributes);
            Set("h", o.AllowedUrlHosts);
            Set("f", o.ForbiddenStyleSetterProperties);
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"o:{o.RootElement}|{o.AllowBoundUrls}|{o.AllowBundledResourceNames}|{o.MaxLength}|{o.MaxDepth}|{o.MaxElements}\n");
            foreach (var pair in o.Controls.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var d = pair.Value;
                text.Append("d:").Append(pair.Key).Append('|').Append(d.InheritCommonAttributes)
                    .Append('|').AppendJoin(',', d.Attributes.Order(StringComparer.Ordinal))
                    .Append('|').AppendJoin(',', d.PropertyElements.Order(StringComparer.Ordinal))
                    .Append('|').AppendJoin(',', d.UrlAttributes.Order(StringComparer.Ordinal)).Append('\n');
            }
        }

        void Set(string tag, IEnumerable<string> values) =>
            text.Append(tag).Append(':').AppendJoin(',', values.Order(StringComparer.Ordinal)).Append('\n');
    }

    /// <summary>Sanitizes, rewrites and loads a resource pack (<c>ResourceDictionary</c> root). Never throws for bad input.</summary>
    /// <param name="xaml">Untrusted resource pack XAML.</param>
    /// <param name="dictionary">The loaded dictionary on success.</param>
    /// <param name="error">Failure description otherwise.</param>
    public bool TryLoadResources(string? xaml, [NotNullWhen(true)] out ResourceDictionary? dictionary, [NotNullWhen(false)] out string? error)
    {
        dictionary = null;
        if (!TryPrepare(ResourceSanitizer, xaml, out var rewritten, out error, out _))
        {
            return false;
        }

        try
        {
            var loaded = new ResourceDictionary();
            LoadInto(loaded, rewritten);
            dictionary = loaded;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "XamlR: resource pack failed to load.");
            error = "Resource pack failed to load: " + ex.Message;
            return false;
        }
    }

    private static XamlSanitizerOptions CreateOptions(XamlSanitizerOptions baseOptions, string root, XamlRClientOptions options, ControlRegistry registry)
    {
        options.ConfigureSanitizer?.Invoke(baseOptions);
        baseOptions.RootElement = root;
        foreach (var registration in registry.Registrations)
        {
            baseOptions.AddControl(registration.Descriptor);
        }

        return baseOptions;
    }

    private bool TryPrepare(XamlSanitizer sanitizer, string? xaml, [NotNullWhen(true)] out string? rewritten, [NotNullWhen(false)] out string? error, out IReadOnlyList<XamlViolation> violations)
    {
        rewritten = null;
        error = null;
        var sanitized = sanitizer.Sanitize(xaml);
        violations = sanitized.Violations;
        if (!sanitized.IsSafe)
        {
            _logger.LogError("XamlR: server XAML rejected by the client sanitizer: {Violations}", sanitized.ToString());
            error = "XAML rejected by the client sanitizer.";
            return false;
        }

        try
        {
            rewritten = Rewrite(sanitized.Xaml!);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Xml.XmlException)
        {
            _logger.LogError(ex, "XamlR: server XAML could not be prepared.");
            error = "XAML could not be prepared: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Rewrites sanitized XAML for <c>LoadFromXaml</c>: registered <c>c:alias</c> elements become their CLR types and the
    /// <c>xr</c> namespace becomes <see cref="XamlRClrNamespace"/>. The input must already be sanitized.
    /// </summary>
    /// <remarks>
    /// The generated <c>xmlns</c> prefixes never reuse a prefix declared anywhere in the document: markup extension text such as
    /// <c>{p:Binding}</c> was validated against the document's own prefix mapping, and re-pointing <c>p</c> at a CLR namespace
    /// would make the loader resolve types the sanitizer never saw.
    /// </remarks>
    /// <param name="sanitizedXaml">Output of <see cref="XamlSanitizer.Sanitize"/>.</param>
    public string Rewrite(string sanitizedXaml) => Rename(sanitizedXaml, null).ToString(SaveOptions.DisableFormatting);

    // A screen ready to load: the rewritten shell, its deferred parts by key, and the resource keys nothing defines.
    private sealed record Prepared(string Shell, Dictionary<string, Part> Parts, IReadOnlyList<string> Missing);

    // The content of a deferred property element, cut out of its screen: a ContentView of its own with the screen's namespaces.
    internal sealed record Part(string Xaml, IReadOnlySet<string> Names);

    // Rewrite, the resource keys nothing defines (on the whole screen), then the deferred property elements cut out (ARCHITECTURE §34).
    private Prepared Prepare(string sanitizedXaml, IReadOnlySet<string>? shownByRule)
    {
        var started = ScreenProbe.Start();
        var candidates = new List<XElement>();
        var root = Rename(sanitizedXaml, candidates);
        ScreenProbe.Took("rewrite", started);
        started = ScreenProbe.Start();
        var missing = MissingResources(root);
        ScreenProbe.Took("resources", started);
        started = ScreenProbe.Start();
        var parts = new Dictionary<string, Part>(StringComparer.Ordinal);
        if ((candidates.Count > 0 || shownByRule is { Count: > 0 }) && missing.Count == 0)
        {
            Cut(root, candidates, shownByRule, parts);
        }

        var shell = root.ToString(SaveOptions.DisableFormatting);
        ScreenProbe.Took("cut", started);
        return new Prepared(shell, parts, missing);
    }

    // x:Reference never reaches here (the sanitizer rejects it), so no name of one part is referenced from another.
    // Cuts the content of deferred property elements out of the screen. Inner ones first (a later element in document order is never
    // an ancestor of an earlier one), so an outer part carries the placeholder of an inner one. Left in place: anything inside a
    // template (built per item, later, outside this load) and content using a StaticResource defined somewhere other than itself, the screen's own resources or the app's.
    // An element a visible rule hides (shownByRule) is cut whole and stands as a Deferred with its name, hidden until the rule shows it;
    // left in place when it sets IsVisible itself or its name is used anywhere else in the screen (xr:Scroll.Source…), which would then
    // find the stand-in instead.
    private static void Cut(XElement root, List<XElement> candidates, IReadOnlySet<string>? shownByRule, Dictionary<string, Part> parts)
    {
        XNamespace x = XamlNamespaces.Xaml2009;
        XNamespace txClr = XamlRClrNamespace;
        var screenKeys = new HashSet<string>(
            root.Elements().Where(e => e.Name.LocalName == root.Name.LocalName + ".Resources").DescendantsAndSelf().Attributes(x + "Key").Select(static a => a.Value),
            StringComparer.Ordinal);
        var app = Application.Current?.Resources;
        var properties = new HashSet<XElement>(candidates);
        // How often each word is used in the attribute values of the whole screen, and every name defined in it: a part must neither hold a
        // name used outside it nor use a name defined outside it (a name scope of its own would not find it, nor be found).
        var words = Words(root.DescendantsAndSelf(), x);
        var defined = new HashSet<string>(root.DescendantsAndSelf().Attributes(x + "Name").Select(static a => a.Value), StringComparer.Ordinal);
        var partWords = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var cuts = root.Descendants()
            .Where(e => properties.Contains(e) || (shownByRule is { Count: > 0 } && e.Attribute(x + "Name")?.Value is { } name && shownByRule.Contains(name) && !words.ContainsKey(name)))
            .ToList();
        for (var i = cuts.Count - 1; i >= 0; i--)
        {
            var cut = cuts[i];
            var byRule = !properties.Contains(cut);
            if (cut.Parent is null || cut.Ancestors().Any(static a => a.Name.LocalName is "DataTemplate" or "ControlTemplate"))
            {
                continue;
            }

            XElement content;
            if (byRule)
            {
                // A small one is not worth a load of its own: when shown, every part is one more LoadFromXaml.
                // What cannot move to the stand-in keeps the element in place: an animation of its own coming and going (the rule shows the
                // stand-in), how touches pass it, an attached property a parent may read.
                if (cut.Attribute("IsVisible") is not null || cut.Name.LocalName.Contains('.', StringComparison.Ordinal) || !Movable(cut)
                    || cut.DescendantsAndSelf().Count(static e => !e.Name.LocalName.Contains('.', StringComparison.Ordinal)) < MinRulePart)
                {
                    continue;
                }

                content = cut;
            }
            else
            {
                if (cut.Elements().Take(2).Count() != 1 || cut.Nodes().OfType<XText>().Any(static t => !string.IsNullOrWhiteSpace(t.Value)))
                {
                    continue;
                }

                content = cut.Elements().Single();
            }

            var own = new HashSet<string>(content.DescendantsAndSelf().Attributes(x + "Key").Select(static a => a.Value), StringComparer.Ordinal);
            if (StaticKeys(content).Any(key => !own.Contains(key) && !screenKeys.Contains(key) && app?.TryGetValue(key, out _) != true))
            {
                continue;
            }

            // The names inside, those of inner parts too: asking for one builds this part. A hidden element's own name goes to its stand-in.
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in content.DescendantsAndSelf())
            {
                if (element.Attribute(x + "Name")?.Value is { Length: > 0 } name && !(byRule && element == content))
                {
                    names.Add(name);
                }

                if (element.Name == txClr + nameof(Xaml.Deferred) && element.Attribute(nameof(Xaml.Deferred.Part))?.Value is { } inner && parts.TryGetValue(inner, out var nested))
                {
                    names.UnionWith(nested.Names);
                }
            }

            var inside = Words(content.DescendantsAndSelf(), x);
            foreach (var placeholder in content.DescendantsAndSelf().Where(e => e.Name == txClr + nameof(Xaml.Deferred)))
            {
                if (placeholder.Attribute(nameof(Xaml.Deferred.Part))?.Value is { } inner && partWords.TryGetValue(inner, out var nestedWords))
                {
                    foreach (var (word, count) in nestedWords)
                    {
                        inside[word] = inside.GetValueOrDefault(word) + count;
                    }
                }
            }

            if (names.Any(n => words.GetValueOrDefault(n) > inside.GetValueOrDefault(n)) || inside.Keys.Any(w => defined.Contains(w) && !names.Contains(w)))
            {
                continue;
            }

            // Every namespace the content can use, the nearest declaration of a prefix winning: markup extensions name types by prefix
            // inside attribute values, where the serializer would not see them.
            var declarations = new Dictionary<XName, string>();
            foreach (var ancestor in content.Parent!.AncestorsAndSelf().Reverse())
            {
                foreach (var declaration in ancestor.Attributes().Where(static a => a.IsNamespaceDeclaration))
                {
                    declarations[declaration.Name] = declaration.Value;
                }
            }

            var key = parts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var standIn = new XElement(txClr + nameof(Xaml.Deferred), new XAttribute(nameof(Xaml.Deferred.Part), key));
            if (byRule)
            {
                // The stand-in takes the hidden element's place: its name (the rule's target), hidden until the rule runs, where it stands in a
                // Grid, AbsoluteLayout or FlexLayout, its order over its siblings, its margin and alignment (so the stand-in's frame is the
                // element's own). Everything else stays on the element inside.
                var name = content.Attribute(x + "Name")!;
                standIn.Add(new XAttribute(x + "Name", name.Value), new XAttribute("IsVisible", "False"), new XAttribute(nameof(Xaml.Deferred.UntilShown), "True"), new XAttribute(nameof(Xaml.Deferred.For), name.Value));
                name.Remove();
                foreach (var attached in content.Attributes()
                    .Where(static a => !a.IsNamespaceDeclaration && a.Name.Namespace == XNamespace.None && Moves(a.Name.LocalName))
                    .ToList())
                {
                    standIn.Add(new XAttribute(attached));
                    attached.Remove();
                }
            }

            var wrapper = new XElement(XName.Get("Grid", root.Name.NamespaceName));
            foreach (var declaration in declarations)
            {
                wrapper.SetAttributeValue(declaration.Key, declaration.Value);
            }

            wrapper.Add(new XElement(content));
            parts[key] = new Part(wrapper.ToString(SaveOptions.DisableFormatting), names);
            partWords[key] = inside;
            content.ReplaceWith(standIn);
            ScreenProbe.Count("part.cut");
        }
    }

    // How often each word is used in the attribute values of these elements other than x:Name: a name among them is referred to.
    private static Dictionary<string, int> Words(IEnumerable<XElement> elements, XNamespace x)
    {
        var words = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var attribute in elements.Attributes())
        {
            if (attribute.IsNamespaceDeclaration || attribute.Name == x + "Name")
            {
                continue;
            }

            foreach (System.Text.RegularExpressions.Match word in WordRegex.Matches(attribute.Value))
            {
                words[word.Value] = words.GetValueOrDefault(word.Value) + 1;
            }
        }

        return words;
    }

    // The attributes of an element hidden by a rule that its stand-in takes over (ARCHITECTURE §34).
    private static bool Moves(string name) =>
        name is "ZIndex" or "Margin" or "HorizontalOptions" or "VerticalOptions" || name.Split('.') is ["Grid" or "AbsoluteLayout" or "FlexLayout", _];

    // Whether an element hidden by a rule can stand behind a stand-in as it is: none of its attributes is read from the element itself by
    // what is around it, except those the stand-in takes over. Its own xr:Animate (the rule shows and hides the stand-in, which has no
    // animation), InputTransparent (the stand-in would take the touches) and any other attached property keep it in place.
    private static bool Movable(XElement element)
    {
        XNamespace txClr = XamlRClrNamespace;
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                continue;
            }

            var name = attribute.Name.LocalName;
            if (attribute.Name.Namespace == txClr)
            {
                if (name.StartsWith("Animate.", StringComparison.Ordinal))
                {
                    return false;
                }

                continue;
            }

            if (attribute.Name.Namespace == XNamespace.None && (name is "InputTransparent" or "CascadeInputTransparent" || (name.Contains('.', StringComparison.Ordinal) && !Moves(name))))
            {
                return false;
            }
        }

        return true;
    }

    // The StaticResource keys an element and its descendants use.
    private static IEnumerable<string> StaticKeys(XElement element)
    {
        foreach (var e in element.DescendantsAndSelf())
        {
            if (e.Name.LocalName is "StaticResource" or "StaticResourceExtension" && e.Attribute("Key")?.Value is { Length: > 0 } elementKey)
            {
                yield return elementKey;
            }

            foreach (var attribute in e.Attributes())
            {
                if (attribute.Value.Contains("StaticResource", StringComparison.Ordinal))
                {
                    foreach (System.Text.RegularExpressions.Match match in StaticResourceRegex.Matches(attribute.Value))
                    {
                        yield return match.Groups["key"].Value;
                    }
                }
            }
        }
    }

    // The rewrite itself; with deferredProperties, the property elements of registered controls marked deferred are collected there.
    private XElement Rename(string sanitizedXaml, List<XElement>? deferredProperties)
    {
        var document = XDocument.Parse(sanitizedXaml, LoadOptions.None);
        var root = document.Root ?? throw new InvalidOperationException("XAML has no root.");
        XNamespace controls = XamlNamespaces.Controls;
        XNamespace xr = XamlNamespaces.XamlR;
        XNamespace txClr = XamlRClrNamespace;
        var clrPrefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedPrefixes = new HashSet<string>(
            root.DescendantsAndSelf().SelectMany(e => e.Attributes()).Where(a => a.IsNamespaceDeclaration).Select(a => a.Name.LocalName),
            StringComparer.Ordinal);

        foreach (var element in root.DescendantsAndSelf().ToList())
        {
            if (element.Name.Namespace == controls)
            {
                // <c:alias> or the property element <c:alias.Property>.
                var local = element.Name.LocalName;
                var dot = local.IndexOf('.', StringComparison.Ordinal);
                var alias = dot < 0 ? local : local.Substring(0, dot);
                if (!_registry.TryGet(alias, out var registration))
                {
                    throw new InvalidOperationException($"Control '{alias}' is not registered.");
                }

                var type = registration.ControlType;
                var clr = $"clr-namespace:{type.Namespace};assembly={type.Assembly.GetName().Name}";
                Prefix(clr);
                element.Name = XName.Get(dot < 0 ? type.Name : type.Name + local.Substring(dot), clr);
                if (dot >= 0 && deferredProperties is not null && registration.Deferred.Contains(local.Substring(dot + 1)))
                {
                    deferredProperties.Add(element);
                }
                else if (dot < 0 && deferredProperties is not null && registration.Deferred.Count > 0 && registration.ContentProperty is { Length: > 0 } content
                    && registration.Deferred.Contains(content) && element.Elements().Where(static e => !e.Name.LocalName.Contains('.', StringComparison.Ordinal)).Take(2).ToList() is [var only]
                    && !element.Elements().Any(e => e.Name.LocalName.EndsWith("." + content, StringComparison.Ordinal)))
                {
                    // Implicit content of a deferred content property: written as its property element, which XAML reads the same way.
                    only.Remove();
                    var property = new XElement(XName.Get(type.Name + "." + content, clr), only);
                    element.Add(property);
                    deferredProperties.Add(property);
                }
            }

            // The names of types are written exactly (KnownTypes): everything below the root, whose own tag the inflater never resolves.
            if (element != root)
            {
                KnownTypes.Exact(element, clr => Prefix(clr));
            }

            var attributes = element.Attributes().ToList();
            foreach (var attribute in attributes)
            {
                if (attribute.IsNamespaceDeclaration)
                {
                    if (attribute.Value == XamlNamespaces.Controls || attribute.Value == XamlNamespaces.XamlR)
                    {
                        attribute.Remove();
                    }

                    continue;
                }

                if (attribute.Name.Namespace == xr)
                {
                    var value = attribute.Value;
                    attribute.Remove();
                    // xr:Shared has no owner type in its name; it is the attached property SharedFlight.Key.
                    var local = attribute.Name.LocalName == Xaml.SharedFlight.XamlAttribute ? Xaml.SharedFlight.ClrAttribute : attribute.Name.LocalName;
                    element.SetAttributeValue(txClr + local, value);
                }
            }
        }

        root.SetAttributeValue(XNamespace.Xmlns + UniquePrefix("tnx", usedPrefixes), XamlRClrNamespace);
        foreach (var pair in clrPrefixes)
        {
            root.SetAttributeValue(XNamespace.Xmlns + pair.Value, pair.Key);
        }

        return root;

        string Prefix(string clr)
        {
            if (!clrPrefixes.TryGetValue(clr, out var prefix))
            {
                clrPrefixes[clr] = prefix = UniquePrefix("tnc" + clrPrefixes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), usedPrefixes);
            }

            return prefix;
        }
    }

    /// <summary>
    /// The <c>{StaticResource Key}</c> keys of a screen that neither the screen itself nor the application's resources (where the
    /// resource pack is merged) define. MAUI resolves such a key at load time outside templates and only when the template is
    /// realized inside one, so a screen shown before its pack arrived would fail later, out of reach of the loader.
    /// </summary>
    /// <param name="xaml">Sanitized (and possibly rewritten) screen XAML.</param>
    internal static IReadOnlyList<string> MissingResources(string xaml)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(xaml, LoadOptions.None);
        }
        catch (System.Xml.XmlException)
        {
            return [];
        }

        return document.Root is { } root ? MissingResources(root) : [];
    }

    private static IReadOnlyList<string> MissingResources(XElement root)
    {
        XNamespace x = XamlNamespaces.Xaml2009;
        var own = new HashSet<string>(StringComparer.Ordinal);
        var used = new List<string>();
        foreach (var element in root.DescendantsAndSelf())
        {
            if (element.Name.LocalName is "StaticResource" or "StaticResourceExtension" && element.Attribute("Key")?.Value is { Length: > 0 } elementKey)
            {
                used.Add(elementKey);
            }

            foreach (var attribute in element.Attributes())
            {
                if (attribute.Name == x + "Key")
                {
                    own.Add(attribute.Value);
                }
                else if (attribute.Value.Contains("StaticResource", StringComparison.Ordinal))
                {
                    foreach (System.Text.RegularExpressions.Match match in StaticResourceRegex.Matches(attribute.Value))
                    {
                        used.Add(match.Groups["key"].Value);
                    }
                }
            }
        }

        var app = Application.Current?.Resources;
        var missing = new List<string>();
        foreach (var key in used)
        {
            if (!own.Contains(key) && app?.TryGetValue(key, out _) != true && !missing.Contains(key))
            {
                missing.Add(key);
            }
        }

        return missing;
    }

    private static string UniquePrefix(string preferred, HashSet<string> used)
    {
        var prefix = preferred;
        for (var i = 1; used.Contains(prefix); i++)
        {
            prefix = preferred + "_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        used.Add(prefix);
        return prefix;
    }

    // LoadFromXaml is the runtime XAML inflater: it resolves element types, BindableProperty fields, CLR properties,
    // markup extensions and type converters by reflection. It is the single, unavoidable reflection entry point of the
    // client, so both trimming warnings are suppressed here and nowhere else. (MAUI 10.0.101: the net10.0 reference assembly
    // only carries [RequiresDynamicCode]; the platform implementation assemblies that ILLink trims also carry
    // [RequiresUnreferencedCode], reported as IL2026 when an app is trimmed.)
    // Why it is safe: only what server XAML can reach is needed, and that is preserved explicitly. The sanitizer admits only the
    // elements/attributes/markup extensions of XamlSanitizerOptions.CreateDefault(); those MAUI types and their base types are
    // rooted by buildTransitive/XamlR.Client.ILLink.Descriptors.xml (imported automatically into consuming apps by
    // buildTransitive/XamlR.Client.targets, kept in sync by TrimmingDescriptorTests); XamlR's own bindable types carry
    // [DynamicDependency]; custom controls are preserved by the [DynamicallyAccessedMembers] annotation on AddControl<T>.
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Every type and member reachable from sanitized server XAML is preserved by the shipped ILLink descriptor, [DynamicDependency] and the AddControl<T> annotation (see comment above).")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Sanitized server XAML can only instantiate non-generic, preserved MAUI/XamlR types and registered controls; no generic instantiation over value types or Reflection.Emit is needed by the inflater for that subset.")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicMethods, typeof(Xaml.Action))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicMethods, typeof(Xaml.Animate))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicMethods, typeof(Xaml.SharedFlight))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicMethods, typeof(Xaml.Scroll))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods, typeof(ValueList))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods, typeof(ValueBag))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods, typeof(ActionBag))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DynamicViewModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields, typeof(Xaml.Deferred))]
    private static void LoadInto<TXaml>(TXaml root, string xaml)
        where TXaml : notnull
    {
        // MAUI's runtime XAML parser fills static caches lazily without synchronization; concurrent loads (several hosts,
        // or loads off the UI thread) can corrupt them, so loads are serialized.
        lock (LoadGate)
        {
            root.LoadFromXaml(xaml);
        }
    }

    // The deferred parts claimed by the load running on this thread (Deferred.Part is set while LoadFromXaml runs).
    [ThreadStatic]
    private static List<Xaml.Deferred>? _claimed;

    // Loads a screen or a part: what it claims are the deferred parts in it, each to be wired to build its own content.
    private static List<Xaml.Deferred> LoadInto<TXaml>(TXaml root, string xaml, Dictionary<string, Part> parts)
        where TXaml : notnull
    {
        var outer = _claimed;
        var claimed = _claimed = [];
        try
        {
            LoadInto(root, xaml);
        }
        finally
        {
            _claimed = outer;
        }

        foreach (var deferred in claimed)
        {
            deferred.Names = parts.TryGetValue(deferred.Part ?? "", out var part) ? part.Names : new HashSet<string>(StringComparer.Ordinal);
        }

        return claimed;
    }

    // A Deferred got its Part while a load runs on this thread: it belongs to that load.
    internal static void Claim(Xaml.Deferred deferred, string? part)
    {
        if (part is not null)
        {
            _claimed?.Add(deferred);
        }
    }

    // Each claimed part builds its content from the screen's parts, with the screen's own resources at hand.
    private void Wire(List<Xaml.Deferred> claimed, ContentView screen, Dictionary<string, Part> parts)
    {
        foreach (var deferred in claimed)
        {
            if (deferred.Part is { } key && parts.TryGetValue(key, out var part))
            {
                deferred.Ready(() => LoadPart(part, screen, parts, deferred.UntilShown));
            }
        }
    }

    // Builds a deferred part: a Grid of its own (its own name scope) that sees the screen's resources while it loads.
    private (View Content, IReadOnlyList<Xaml.Deferred> Inner) LoadPart(Part part, ContentView screen, Dictionary<string, Part> parts, bool letThrough)
    {
        var probe = ScreenProbe.Begin("part", "built");
        var started = ScreenProbe.Start();
        // A wrapper that adds nothing: no safe-area insets of its own and, around an element a rule shows, no touches of its own.
        var wrapper = new Grid { SafeAreaEdges = SafeAreaEdges.None, CascadeInputTransparent = !letThrough, InputTransparent = letThrough };
        try
        {
            using (probe)
            {
                wrapper.Resources.MergedDictionaries.Add(screen.Resources);
                var inner = LoadInto(wrapper, part.Xaml, parts);
                Wire(inner, screen, parts);
                ScreenProbe.Took("load", started);
                ScreenProbe.Elements(part.Xaml);
                if (probe.Record is { } record)
                {
                    _logger.LogInformation("{Probe}", record.Line());
                }

                return (wrapper, inner);
            }
        }
        catch (Exception ex)
        {
            // The screen was accepted whole; a part that still fails (a converter, a property) is left empty, never a crash.
            _logger.LogError(ex, "XamlR: a deferred part of the screen failed to load.");
            return (new Grid { InputTransparent = true }, []);
        }
    }
}
