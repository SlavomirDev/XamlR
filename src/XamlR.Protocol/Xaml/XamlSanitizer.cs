using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace XamlR.Protocol.Xaml;

/// <summary>
/// Allow-list validator for server-driven XAML. Runs on the server before sending and again on the client
/// before loading (defence in depth). Any violation rejects the whole document; nothing is silently removed.
/// DTDs, processing instructions, <c>x:Code</c>, <c>x:Static</c>, <c>x:Type</c>, <c>x:Reference</c>,
/// <c>x:Arguments</c>, <c>x:FactoryMethod</c>, <c>clr-namespace</c> xmlns, event handlers and non-https
/// sources are rejected by construction because they are not on the allow-lists.
/// </summary>
public sealed class XamlSanitizer
{
    // The MAUI markup parser takes everything after "{" (and spaces) up to the next space or "}" as the
    // extension type token "[prefix:]Name" and resolves the prefix through the XML namespace scope, so we
    // capture exactly that token instead of guessing which characters a prefix may contain.
    private static readonly Regex MarkupNameRegex = new(@"\{\s*(?<token>[^\s{}]*)", RegexOptions.CultureInvariant);
    // "\z", not "$": "$" also matches before a final "\n", so "a&#10;" would pass as an identifier.
    private static readonly Regex NameRegex = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex BundledResourceRegex = new(@"^[A-Za-z0-9_\-]{1,128}(\.[A-Za-z0-9]{1,8})?\z", RegexOptions.CultureInvariant);

    // Font family names, file aliases ("fa.ttf#FontAwesome") and resource/OnPlatform markup over them; no ':' or '/', so no URL.
    private static readonly Regex FontFamilyRegex = new(@"^[A-Za-z0-9 _\-.#{}=,]{0,256}\z", RegexOptions.CultureInvariant);

    // TextType="Html": every tag must be a plain formatting tag without attributes (no src/href/style, so nothing is fetched).
    private static readonly Regex HtmlTagRegex = new(@"<[A-Za-z/!?][^>]*>?", RegexOptions.CultureInvariant);
    private static readonly Regex AllowedHtmlTagRegex = new(
        @"^</?(b|i|u|s|em|strong|br|p|span|div|small|big|sub|sup|ul|ol|li|h[1-6]|strike|del|ins|tt|code|pre|blockquote)\s*/?>\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex DangerousHtmlRegex = new(@"<\s*(img|a|link|iframe)|(src|href)\s*=", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // BasedOn="{StaticResource Key}" (or DynamicResource, optional "Key=", optional prefix / "Extension" suffix).
    private static readonly Regex ResourceReferenceRegex = new(
        @"^\s*\{\s*(?:[^\s{}:]+:)?(?:Static|Dynamic)Resource(?:Extension)?\s+(?:Key\s*=\s*)?(?<key>[^\s,{}]+)\s*\}\s*\z",
        RegexOptions.CultureInvariant);

    private readonly XamlSanitizerOptions _options;

    /// <summary>Creates a sanitizer with the given options (a defensive copy is taken).</summary>
    /// <param name="options">Allow-lists and limits; <see langword="null"/> uses <see cref="XamlSanitizerOptions.CreateDefault"/>.</param>
    public XamlSanitizer(XamlSanitizerOptions? options = null)
    {
        _options = (options ?? XamlSanitizerOptions.CreateDefault()).Clone();
    }

    /// <summary>A sanitizer with the default allow-lists.</summary>
    public static XamlSanitizer Default { get; } = new();

    /// <summary>
    /// A copy of the options in effect. Mutating it does not change this sanitizer (the shared
    /// <see cref="Default"/> instance must not be widenable process-wide).
    /// </summary>
    public XamlSanitizerOptions Options => _options.Clone();

    /// <summary>Validates <paramref name="xaml"/>.</summary>
    /// <param name="xaml">XAML text from an untrusted source.</param>
    /// <returns>
    /// A result whose <see cref="XamlSanitizationResult.Xaml"/> is the normalized document (comments removed)
    /// when <see cref="XamlSanitizationResult.IsSafe"/> is <see langword="true"/>.
    /// </returns>
    public XamlSanitizationResult Sanitize(string? xaml)
    {
        var violations = new List<XamlViolation>();
        if (xaml is null || xaml.Length == 0)
        {
            violations.Add(new XamlViolation("empty", "XAML is empty.", 0, 0));
            return XamlSanitizationResult.Fail(violations);
        }

        if (xaml.Length > _options.MaxLength)
        {
            violations.Add(new XamlViolation("too-large", $"XAML length {xaml.Length} exceeds {_options.MaxLength}.", 0, 0));
            return XamlSanitizationResult.Fail(violations);
        }

        XDocument document;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = false,
                MaxCharactersInDocument = _options.MaxLength,
                MaxCharactersFromEntities = 0,
            };
            using var stringReader = new StringReader(xaml);
            using var reader = XmlReader.Create(stringReader, settings);
            document = XDocument.Load(reader, LoadOptions.SetLineInfo);
        }
        catch (XmlException ex)
        {
            violations.Add(new XamlViolation("malformed", "XAML is not well-formed or uses a DTD: " + ex.Message, ex.LineNumber, ex.LinePosition));
            return XamlSanitizationResult.Fail(violations);
        }

        foreach (var node in document.Nodes())
        {
            if (node is XProcessingInstruction or XDocumentType)
            {
                violations.Add(At(node, "processing-instruction", "Processing instructions and document types are not allowed."));
            }
        }

        var root = document.Root;
        if (root is null)
        {
            violations.Add(new XamlViolation("empty", "XAML has no root element.", 0, 0));
            return XamlSanitizationResult.Fail(violations);
        }

        if (root.Name.NamespaceName != XamlNamespaces.Maui || root.Name.LocalName != _options.RootElement)
        {
            violations.Add(At(root, "root", $"Root element must be <{_options.RootElement}> in the MAUI namespace, got <{root.Name.LocalName}> ({root.Name.NamespaceName})."));
        }

        var elementCount = 0;
        VisitElement(root, 1, ref elementCount, violations);
        if (violations.Count == 0)
        {
            CheckHtmlTextSetters(root, violations);
            CheckStyleSetters(root, violations);
        }

        if (violations.Count > 0)
        {
            return XamlSanitizationResult.Fail(violations);
        }

        return XamlSanitizationResult.Ok(root.ToString(SaveOptions.DisableFormatting | SaveOptions.OmitDuplicateNamespaces));
    }

    private void VisitElement(XElement element, int depth, ref int elementCount, List<XamlViolation> violations)
    {
        elementCount++;
        if (elementCount > _options.MaxElements)
        {
            if (elementCount == _options.MaxElements + 1)
            {
                violations.Add(At(element, "too-many-elements", $"More than {_options.MaxElements} elements."));
            }

            return;
        }

        if (depth > _options.MaxDepth)
        {
            violations.Add(At(element, "too-deep", $"Nesting deeper than {_options.MaxDepth}."));
            return;
        }

        if (element.Name.NamespaceName == XamlNamespaces.Xaml2009)
        {
            CheckValueResource(element, violations);
            return;
        }

        var isPropertyElement = CheckElementName(element, violations);
        CheckAttributes(element, isPropertyElement, violations);

        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XElement child:
                    VisitElement(child, depth + 1, ref elementCount, violations);
                    break;
                case XText text:
                    CheckMarkup(element, text.Value, "text content", violations, node);
                    break;
                case XProcessingInstruction:
                    violations.Add(At(node, "processing-instruction", "Processing instructions are not allowed."));
                    break;
            }
        }
    }

    private static readonly HashSet<string> ValueResourceTypes = new(StringComparer.Ordinal) { "String", "Double", "Int32", "Boolean" };

    /// <summary>
    /// A value resource: <c>&lt;x:String x:Key="Key"&gt;text&lt;/x:String&gt;</c> (also <c>x:Double</c>, <c>x:Int32</c>, <c>x:Boolean</c>) directly
    /// inside a <c>ResourceDictionary</c> or a <c>*.Resources</c> property element. It carries a key and literal text only; the text is data
    /// (XAML does not read markup extensions in element content), numbers and booleans must parse. Screens refer to it with
    /// <c>{StaticResource Key}</c>, which the URL attributes already refuse.
    /// </summary>
    private void CheckValueResource(XElement element, List<XamlViolation> violations)
    {
        var local = element.Name.LocalName;
        if (!ValueResourceTypes.Contains(local))
        {
            violations.Add(At(element, "element-namespace", $"Element <{local}> in namespace '{element.Name.NamespaceName}' is not allowed."));
            return;
        }

        var parent = element.Parent;
        var inResources = parent is not null && parent.Name.NamespaceName == XamlNamespaces.Maui
            && (parent.Name.LocalName == "ResourceDictionary" || parent.Name.LocalName.EndsWith(".Resources", StringComparison.Ordinal));
        if (!inResources)
        {
            violations.Add(At(element, "value-resource", $"<x:{local}> is only allowed as a keyed resource."));
            return;
        }

        string? key = null;
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                continue;
            }

            if (attribute.Name.NamespaceName == XamlNamespaces.Xaml2009 && attribute.Name.LocalName == "Key")
            {
                key = attribute.Value;
                continue;
            }

            violations.Add(At(attribute, "value-resource", $"<x:{local}> takes x:Key only."));
        }

        if (key is null || key.Length == 0 || key.Length > 128 || !(char.IsLetter(key[0]) || key[0] == '_') || !key.All(static c => char.IsLetterOrDigit(c) || c is '_' or '.'))
        {
            violations.Add(At(element, "value-resource", $"<x:{local}> needs an x:Key that is an identifier."));
        }

        if (element.HasElements || element.Nodes().Any(static n => n is XProcessingInstruction))
        {
            violations.Add(At(element, "value-resource", $"<x:{local}> holds text only."));
            return;
        }

        var text = element.Value;
        if (text.Length > _options.MaxValueResourceLength)
        {
            violations.Add(At(element, "value-resource", $"<x:{local}> is longer than {_options.MaxValueResourceLength} characters."));
            return;
        }

        var parses = local switch
        {
            "Double" => double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) && !double.IsNaN(number) && !double.IsInfinity(number),
            "Int32" => int.TryParse(text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _),
            "Boolean" => text.Trim() is "True" or "False" or "true" or "false",
            _ => true,
        };
        if (!parses)
        {
            violations.Add(At(element, "value-resource", $"'{text}' is not a valid x:{local}."));
        }
    }

    /// <returns><see langword="true"/> when the element is a property element (<c>Owner.Property</c>).</returns>
    private bool CheckElementName(XElement element, List<XamlViolation> violations)
    {
        var ns = element.Name.NamespaceName;
        var local = element.Name.LocalName;

        if (ns == XamlNamespaces.Maui)
        {
            var dot = local.IndexOf('.');
            if (dot < 0)
            {
                if (!_options.AllowedElements.Contains(local))
                {
                    violations.Add(At(element, "element", $"Element <{local}> is not allowed."));
                }

                return false;
            }

            var owner = local.Substring(0, dot);
            var property = local.Substring(dot + 1);
            if (!_options.AllowedElements.Contains(owner) || !_options.AllowedPropertyElements.Contains(property))
            {
                violations.Add(At(element, "property-element", $"Property element <{local}> is not allowed."));
            }

            return true;
        }

        if (ns == XamlNamespaces.Controls)
        {
            var dot = local.IndexOf('.');
            if (dot < 0)
            {
                if (!_options.AllowedControls.Contains(local) && !_options.Controls.ContainsKey(local))
                {
                    violations.Add(At(element, "control", $"Custom control <{local}> is not registered."));
                }

                return false;
            }

            var owner = local.Substring(0, dot);
            var property = local.Substring(dot + 1);
            if (!_options.Controls.TryGetValue(owner, out var descriptor) || !descriptor.PropertyElements.Contains(property, StringComparer.Ordinal))
            {
                violations.Add(At(element, "property-element", $"Property element <{local}> is not allowed."));
            }

            return true;
        }

        violations.Add(At(element, "element-namespace", $"Element <{local}> in namespace '{ns}' is not allowed."));
        return false;
    }

    private void CheckAttributes(XElement element, bool isPropertyElement, List<XamlViolation> violations)
    {
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                var uri = attribute.Value;
                if (uri != XamlNamespaces.Maui && uri != XamlNamespaces.Xaml2009 && uri != XamlNamespaces.XamlR && uri != XamlNamespaces.Controls)
                {
                    violations.Add(At(attribute, "xmlns", $"Namespace '{uri}' is not allowed."));
                }

                continue;
            }

            var ns = attribute.Name.NamespaceName;
            var local = attribute.Name.LocalName;

            if (isPropertyElement)
            {
                violations.Add(At(attribute, "attribute", $"Attributes are not allowed on property element <{element.Name.LocalName}>."));
                continue;
            }

            if (ns.Length == 0)
            {
                if (local == "Source" && element.Name.NamespaceName == XamlNamespaces.Maui && element.Name.LocalName == "ResourceDictionary")
                {
                    // ResourceDictionary.Source loads another XAML file into the dictionary, past the sanitizer.
                    violations.Add(At(attribute, "resource-source", "'Source' is not allowed on <ResourceDictionary>."));
                    continue;
                }

                XamlControlDescriptor? descriptor = null;
                if (element.Name.NamespaceName == XamlNamespaces.Controls)
                {
                    _options.Controls.TryGetValue(element.Name.LocalName, out descriptor);
                }

                var common = descriptor is null || descriptor.InheritCommonAttributes;
                var allowed = (common && _options.AllowedAttributes.Contains(local))
                    || (descriptor is not null && descriptor.Attributes.Contains(local, StringComparer.Ordinal));
                if (!allowed)
                {
                    violations.Add(At(attribute, "attribute", $"Attribute '{local}' is not allowed on <{element.Name.LocalName}>."));
                    continue;
                }

                CheckAttributeValue(element, attribute, local, violations);
                if (descriptor is not null && descriptor.UrlAttributes.Contains(local, StringComparer.Ordinal) && !_options.UrlAttributes.Contains(local))
                {
                    CheckUrl(element, attribute.Value, IsMarkupExtension(attribute.Value), local, violations, attribute);
                }

                continue;
            }

            if (ns == XamlNamespaces.Xaml2009)
            {
                if (!_options.AllowedXamlLanguageAttributes.Contains(local))
                {
                    violations.Add(At(attribute, "x-attribute", $"Attribute 'x:{local}' is not allowed."));
                    continue;
                }

                if (!NameRegex.IsMatch(attribute.Value))
                {
                    violations.Add(At(attribute, "x-name", $"Value of 'x:{local}' must be an identifier."));
                }

                continue;
            }

            if (ns == XamlNamespaces.XamlR)
            {
                if (!_options.AllowedXamlRAttributes.Contains(local))
                {
                    violations.Add(At(attribute, "xr-attribute", $"Attribute 'xr:{local}' is not allowed."));
                    continue;
                }

                CheckMarkup(element, attribute.Value, "xr:" + local, violations, attribute);
                if (local is "Action.Parameter" or "Action.OptimisticParameter")
                {
                    CheckNoAppResource(element, attribute.Value, "xr:" + local, violations, attribute);
                }

                continue;
            }

            violations.Add(At(attribute, "attribute-namespace", $"Attribute '{local}' in namespace '{ns}' is not allowed."));
        }
    }

    private void CheckAttributeValue(XElement element, XAttribute attribute, string name, List<XamlViolation> violations)
    {
        var value = attribute.Value;
        var isMarkup = IsMarkupExtension(value);
        CheckMarkup(element, value, name, violations, attribute);

        if (_options.UrlAttributes.Contains(name))
        {
            CheckUrl(element, value, isMarkup, name, violations, attribute);
        }

        var elementName = element.Name.LocalName;
        if (name == "TargetType" && (isMarkup || !_options.AllowedElements.Contains(value.Trim())))
        {
            violations.Add(At(attribute, "target-type", $"TargetType '{value}' is not an allowed element."));
        }

        if (name == "FontFamily")
        {
            CheckFontFamily(value, violations, attribute);
        }

        if (name.EndsWith("CommandParameter", StringComparison.Ordinal))
        {
            CheckNoAppResource(element, value, name, violations, attribute);
        }

        if (name == "TextType")
        {
            CheckTextType(element, value, isMarkup, violations, attribute);
        }

        if (name == "Property" && (elementName == "Setter" || elementName == "Trigger"))
        {
            var property = value.Trim();
            if (isMarkup || !_options.AllowedAttributes.Contains(property))
            {
                violations.Add(At(attribute, "setter-property", $"{elementName} property '{value}' is not allowed."));
            }
            else if (elementName == "Setter")
            {
                // Value is Setter's content property: <Setter Property="Source">file:///…</Setter> sets it too.
                var setterValue = element.Attribute("Value")?.Value ?? string.Empty;
                var content = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value));
                if (_options.UrlAttributes.Contains(property))
                {
                    CheckUrl(element, setterValue, IsMarkupExtension(setterValue), property, violations, attribute);
                    CheckUrl(element, content, IsMarkupExtension(content), property, violations, attribute);
                }

                if (property == "FontFamily")
                {
                    CheckFontFamily(setterValue, violations, attribute);
                    CheckFontFamily(content, violations, attribute);
                }

                if (property.EndsWith("CommandParameter", StringComparison.Ordinal))
                {
                    CheckNoAppResource(element, setterValue, property, violations, attribute);
                    CheckNoAppResource(element, content, property, violations, attribute);
                }

                if (property == "TextType" && (!IsPlainTextType(setterValue) || !IsPlainTextType(content)))
                {
                    // A style could otherwise switch a label with a bound Text to HTML.
                    violations.Add(At(attribute, "text-type", "A Setter may only set TextType to 'Text'."));
                }
            }
        }
    }

    private static bool IsPlainTextType(string value) =>
        value.Trim().Length == 0 || string.Equals(value.Trim(), "Text", StringComparison.OrdinalIgnoreCase);

    private static bool IsHtmlTextType(string? value) =>
        value is not null && string.Equals(value.Trim(), "Html", StringComparison.OrdinalIgnoreCase);

    private static void CheckFontFamily(string value, List<XamlViolation> violations, XObject location)
    {
        if (!FontFamilyRegex.IsMatch(value))
        {
            violations.Add(At(location, "font-family", "FontFamily must be a font name or alias (letters, digits, space, '-', '_', '.', '#'), or a resource reference."));
        }
    }

    /// <summary>
    /// <c>TextType</c> must be the literal <c>Text</c> or <c>Html</c> (a binding or a numeric enum value could switch to HTML
    /// at runtime). With <c>Html</c>, iOS/Android render the text with the platform HTML parser, which fetches <c>img</c>
    /// sources and follows links, so the text must be a literal with plain formatting tags only, never a binding (a bound
    /// value could be placed into a URL and leak to a third party).
    /// </summary>
    private static void CheckTextType(XElement element, string value, bool isMarkup, List<XamlViolation> violations, XAttribute attribute)
    {
        if (isMarkup || !(IsPlainTextType(value) || IsHtmlTextType(value)) || value.Trim().Length == 0)
        {
            violations.Add(At(attribute, "text-type", $"TextType must be the literal 'Text' or 'Html', got '{value}'."));
            return;
        }

        if (!IsHtmlTextType(value))
        {
            return;
        }

        if (element.Attribute("Text") is { } text)
        {
            CheckHtmlLiteral(text.Value, violations, text);
        }

        var content = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value));
        CheckHtmlLiteral(content, violations, attribute);
    }

    private static void CheckHtmlLiteral(string text, List<XamlViolation> violations, XObject location)
    {
        if (text.IndexOf('{') >= 0 && IsMarkupExtension(text))
        {
            violations.Add(At(location, "html-text", "Text of a TextType=\"Html\" element must be a literal; bindings are not allowed."));
            return;
        }

        if (DangerousHtmlRegex.IsMatch(text))
        {
            violations.Add(At(location, "html-text", "HTML text must not contain img/a/link/iframe tags or src/href attributes."));
            return;
        }

        foreach (Match tag in HtmlTagRegex.Matches(text))
        {
            if (!AllowedHtmlTagRegex.IsMatch(tag.Value))
            {
                violations.Add(At(location, "html-text", $"HTML tag '{tag.Value}' is not allowed; use plain formatting tags without attributes."));
                return;
            }
        }
    }

    /// <summary>
    /// When the document has a <c>TextType="Html"</c> element, a style setter for <c>Text</c> could reach it with a binding,
    /// so every <c>Text</c> setter must then pass the same literal check.
    /// </summary>
    private static void CheckHtmlTextSetters(XElement root, List<XamlViolation> violations)
    {
        if (!root.DescendantsAndSelf().Any(e => IsHtmlTextType(e.Attribute("TextType")?.Value)))
        {
            return;
        }

        foreach (var setter in root.DescendantsAndSelf().Where(e => e.Name.NamespaceName == XamlNamespaces.Maui && e.Name.LocalName == "Setter"))
        {
            if (setter.Attribute("Property")?.Value.Trim() != "Text")
            {
                continue;
            }

            CheckHtmlLiteral(setter.Attribute("Value")?.Value ?? string.Empty, violations, setter);
            CheckHtmlLiteral(string.Concat(setter.Nodes().OfType<XText>().Select(t => t.Value)), violations, setter);
        }
    }

    /// <summary>
    /// <see cref="XamlSanitizerOptions.ForbiddenStyleSetterProperties"/>: styles without <c>x:Key</c> (implicit and
    /// <c>Class</c> styles) apply to every matching control in scope, which for a resource pack includes the host app's own
    /// pages; their setters (also inside triggers) and the setters of keyed styles they name in <c>BasedOn</c> must not set
    /// those properties. Keyed styles only apply where a screen references them. (An <c>x:Key</c> equal to a type's full name
    /// would act as an implicit style, but keys must be identifiers, so they cannot contain dots.)
    /// </summary>
    private void CheckStyleSetters(XElement root, List<XamlViolation> violations)
    {
        if (_options.ForbiddenStyleSetterProperties.Count == 0)
        {
            return;
        }

        XNamespace x = XamlNamespaces.Xaml2009;
        var styles = root.DescendantsAndSelf().Where(e => e.Name.NamespaceName == XamlNamespaces.Maui && e.Name.LocalName == "Style").ToList();
        var keyed = styles.Where(s => s.Attribute(x + "Key") is not null).ToLookup(s => s.Attribute(x + "Key")!.Value.Trim(), StringComparer.Ordinal);
        var visited = new HashSet<XElement>();
        foreach (var style in styles.Where(s => s.Attribute(x + "Key") is null))
        {
            CheckStyle(style, "an implicit style");
        }

        void CheckStyle(XElement style, string what)
        {
            if (!visited.Add(style))
            {
                return;
            }

            foreach (var setter in style.Descendants().Where(e => e.Name.NamespaceName == XamlNamespaces.Maui && e.Name.LocalName == "Setter"))
            {
                var property = setter.Attribute("Property")?.Value.Trim();
                if (property is not null && _options.ForbiddenStyleSetterProperties.Contains(property))
                {
                    violations.Add(At(setter, "style-setter", $"'{property}' must not be set by {what} here: it would also apply to the host app's own controls."));
                }
            }

            if (style.Attribute("BasedOn") is not { } basedOn)
            {
                return;
            }

            var match = ResourceReferenceRegex.Match(basedOn.Value);
            if (!match.Success)
            {
                violations.Add(At(basedOn, "style-based-on", "BasedOn of an implicit style must be '{StaticResource Key}'."));
                return;
            }

            foreach (var parent in keyed[match.Groups["key"].Value])
            {
                CheckStyle(parent, $"style '{match.Groups["key"].Value}' (BasedOn of an implicit style)");
            }
        }
    }

    /// <summary>
    /// Values that are sent to the server (action and command parameters) must not read the host app's resources
    /// (<c>{StaticResource}</c>/<c>{DynamicResource}</c>), otherwise a screen could send the contents of the app's
    /// <c>Application.Resources</c> to the server.
    /// </summary>
    private static void CheckNoAppResource(XElement element, string value, string where, List<XamlViolation> violations, XObject location)
    {
        if (value.IndexOf('{') < 0)
        {
            return;
        }

        foreach (Match match in MarkupNameRegex.Matches(value))
        {
            var parts = match.Groups["token"].Value.Split(':');
            if (parts.Length > 2)
            {
                continue;
            }

            var name = parts[parts.Length - 1];
            if (name.EndsWith("Extension", StringComparison.Ordinal))
            {
                name = name.Substring(0, name.Length - "Extension".Length);
            }

            var ns = parts.Length == 1 ? element.GetDefaultNamespace().NamespaceName : element.GetNamespaceOfPrefix(parts[0])?.NamespaceName;
            if (ns == XamlNamespaces.Maui && name is "StaticResource" or "DynamicResource")
            {
                violations.Add(At(location, "parameter-resource", $"{where} must not reference app resources ({{{name}}}); its value is sent to the server."));
                return;
            }
        }
    }

    private void CheckUrl(XElement element, string value, bool isMarkup, string name, List<XamlViolation> violations, XObject location)
    {
        if (isMarkup)
        {
            if (!_options.AllowBoundUrls)
            {
                violations.Add(At(location, "url-binding", $"'{name}' on <{element.Name.LocalName}> must be a literal https URL; bindings are not allowed."));
            }

            return;
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            if (!IsHostAllowed(uri.Host))
            {
                violations.Add(At(location, "url-host", $"Host '{uri.Host}' in '{name}' is not allow-listed."));
            }

            return;
        }

        if (_options.AllowBundledResourceNames && BundledResourceRegex.IsMatch(trimmed))
        {
            return;
        }

        violations.Add(At(location, "url-scheme", $"'{name}' must be an https URL{(_options.AllowBundledResourceNames ? " or a bundled resource name" : string.Empty)}."));
    }

    private bool IsHostAllowed(string host)
    {
        if (_options.AllowedUrlHosts.Count == 0)
        {
            return true;
        }

        foreach (var allowed in _options.AllowedUrlHosts)
        {
            if (allowed.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = allowed.Substring(1);
                if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || string.Equals(host, allowed.Substring(2), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void CheckMarkup(XElement element, string value, string where, List<XamlViolation> violations, XObject location)
    {
        if (value.IndexOf('{') < 0)
        {
            return;
        }

        // Strict: every "{Name" anywhere in the value must be an allowed markup extension, including inside
        // "{}"-escaped literals and nested bindings. Tokens starting with a digit or ASCII punctuation (format
        // items such as "{0:C}", JSON-like text) cannot name a type and are skipped; anything else, including
        // an empty prefix ("{:Static}") or a non-ASCII prefix ("{π:Static}"), is resolved like MAUI does.
        foreach (Match match in MarkupNameRegex.Matches(value))
        {
            var token = match.Groups["token"].Value;
            if (token.Length == 0)
            {
                continue;
            }

            var first = token[0];
            if (first < 0x80 && first != ':' && first != '_' && !char.IsLetter(first))
            {
                continue;
            }

            var parts = token.Split(':');
            if (parts.Length > 2)
            {
                violations.Add(At(location, "markup", $"Markup extension '{token}' in {where} is not allowed."));
                continue;
            }

            var prefix = parts.Length == 2 ? parts[0] : string.Empty;
            var name = parts[parts.Length - 1];
            if (name.EndsWith("Extension", StringComparison.Ordinal) && name.Length > "Extension".Length)
            {
                name = name.Substring(0, name.Length - "Extension".Length);
            }

            var ns = prefix.Length == 0 ? element.GetDefaultNamespace().NamespaceName : element.GetNamespaceOfPrefix(prefix)?.NamespaceName;
            string key;
            if (ns == XamlNamespaces.Maui)
            {
                key = name;
            }
            else if (ns == XamlNamespaces.Xaml2009)
            {
                key = "x:" + name;
            }
            else
            {
                violations.Add(At(location, "markup-namespace", $"Markup extension '{(prefix.Length > 0 ? prefix + ":" : string.Empty)}{name}' in {where} uses a namespace that is not allowed."));
                continue;
            }

            if (!_options.AllowedMarkupExtensions.Contains(key))
            {
                violations.Add(At(location, "markup", $"Markup extension '{key}' in {where} is not allowed."));
            }
        }
    }

    private static bool IsMarkupExtension(string value)
    {
        var trimmed = value.TrimStart();
        return trimmed.StartsWith("{", StringComparison.Ordinal) && !trimmed.StartsWith("{}", StringComparison.Ordinal);
    }

    private static XamlViolation At(XObject node, string rule, string message)
    {
        var info = (IXmlLineInfo)node;
        return new XamlViolation(rule, message, info.HasLineInfo() ? info.LineNumber : 0, info.HasLineInfo() ? info.LinePosition : 0);
    }
}

/// <summary>Outcome of <see cref="XamlSanitizer.Sanitize(string)"/>.</summary>
public sealed class XamlSanitizationResult
{
    private XamlSanitizationResult(bool isSafe, string? xaml, IReadOnlyList<XamlViolation> violations)
    {
        IsSafe = isSafe;
        Xaml = xaml;
        Violations = violations;
    }

    /// <summary><see langword="true"/> when the document passed every check.</summary>
    public bool IsSafe { get; }

    /// <summary>Normalized XAML (comments stripped) when <see cref="IsSafe"/>; otherwise <see langword="null"/>.</summary>
    public string? Xaml { get; }

    /// <summary>Every violation found (empty when safe).</summary>
    public IReadOnlyList<XamlViolation> Violations { get; }

    internal static XamlSanitizationResult Ok(string xaml) => new(true, xaml, []);

    internal static XamlSanitizationResult Fail(List<XamlViolation> violations) => new(false, null, violations);

    /// <inheritdoc />
    public override string ToString() => IsSafe ? "safe" : string.Join("; ", Violations.Select(v => v.ToString()));
}

/// <summary>A single sanitizer finding.</summary>
public sealed class XamlViolation
{
    /// <summary>Creates a violation.</summary>
    /// <param name="rule">Short rule id, e.g. <c>element</c>, <c>markup</c>, <c>url-scheme</c>.</param>
    /// <param name="message">Description.</param>
    /// <param name="line">1-based line, or 0 when unknown.</param>
    /// <param name="position">1-based column, or 0 when unknown.</param>
    public XamlViolation(string rule, string message, int line, int position)
    {
        Rule = rule;
        Message = message;
        Line = line;
        Position = position;
    }

    /// <summary>Short rule id.</summary>
    public string Rule { get; }

    /// <summary>Description.</summary>
    public string Message { get; }

    /// <summary>1-based line, or 0 when unknown.</summary>
    public int Line { get; }

    /// <summary>1-based column, or 0 when unknown.</summary>
    public int Position { get; }

    /// <inheritdoc />
    public override string ToString() => $"[{Rule}] {Message} ({Line}:{Position})";
}
