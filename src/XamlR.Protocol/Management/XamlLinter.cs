using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using XamlR.Protocol.Expressions;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Management;

/// <summary>
/// Validates screen templates beyond security: runs the <see cref="XamlSanitizer"/> (all violations are errors) and
/// then lints XamlR-specific mistakes that would otherwise surface only at runtime on a device: dotted value/action keys in
/// bindings, malformed <c>xr:Action.*</c> values, duplicate <c>x:Name</c>s, rules that do not parse or point at
/// missing elements (or, a warning, at elements inside a template, which rules never reach), invalid version constraints. Used by the server before saving/publishing and by the designer
/// for live feedback.
/// </summary>
public static class XamlLinter
{
    private static readonly Regex BagIndexRegex = new(@"\b(?<bag>Values|Actions)\[(?<key>[^\]]*)\]", RegexOptions.CultureInvariant);
    private static readonly Regex ActionNameRegex = new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$", RegexOptions.CultureInvariant);
    private static readonly Regex SharedKeyRegex = new(@"^[A-Za-z0-9_\-.:]{1,128}\z", RegexOptions.CultureInvariant);
    private static readonly Regex NameRegex = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ValueKeyRegex = new(@"^[A-Za-z_$][A-Za-z0-9_:$]*$", RegexOptions.CultureInvariant);

    /// <summary>Validates XAML and optional rules.</summary>
    /// <param name="xaml">Template XAML.</param>
    /// <param name="rules">Rules that will be sent with it.</param>
    /// <param name="options">Sanitizer options (default allow-lists when <see langword="null"/>).</param>
    public static ValidationReport Validate(string xaml, IEnumerable<ScreenRule>? rules = null, XamlSanitizerOptions? options = null)
    {
        var report = new ValidationReport();
        var sanitized = new XamlSanitizer(options).Sanitize(xaml);
        foreach (var v in sanitized.Violations)
        {
            Add(report, DiagnosticSeverity.Error, "sanitizer/" + v.Rule, v.Message, v.Line, v.Position);
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var templateNames = new Dictionary<string, string>(StringComparer.Ordinal);
        if (sanitized.IsSafe)
        {
            report.NormalizedXaml = sanitized.Xaml;
            LintDocument(xaml, report, names, templateNames);
        }

        LintRules(rules, report, names, templateNames, checkTargets: sanitized.IsSafe);
        report.IsValid = report.Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        return report;
    }

    /// <summary>
    /// Validates authoring XAML (the stored format, see <see cref="Authoring.AuthoringXaml"/>): compiles it, then lints the
    /// compiled wire XAML and rules, and warns about custom controls missing from <c>xr:Meta.RequiresControls</c>.
    /// </summary>
    /// <param name="authoringXaml">Stored XAML.</param>
    /// <param name="options">Sanitizer options (default allow-lists when <see langword="null"/>).</param>
    public static ValidationReport ValidateAuthoring(string authoringXaml, XamlSanitizerOptions? options = null)
    {
        var compiled = Authoring.AuthoringXaml.Compile(authoringXaml, options);
        ValidationReport report;
        if (compiled.Success)
        {
            report = Validate(compiled.Xaml!, compiled.Rules, options);

            // Compile already reported missing validate messages (with the authoring location); avoid duplicates.
            report.Diagnostics.RemoveAll(d => d.Code is "rule/message" or Authoring.AuthoringXaml.RuleInTemplateCode);
            report.Diagnostics.InsertRange(0, compiled.Diagnostics);
            foreach (var requirement in compiled.Meta.RequiresControls)
            {
                if (!ControlRequirement.TryParse(requirement, out _, out _))
                {
                    Add(report, DiagnosticSeverity.Error, "meta/requires-controls", $"xr:Meta.RequiresControls entry '{requirement}' is not 'alias' or 'alias@version'.");
                }
            }

            var required = compiled.Meta.RequiresControls.Select(ControlRequirement.AliasOf).ToList();
            foreach (var alias in UsedControlAliases(compiled.Xaml!))
            {
                if (!required.Contains(alias, StringComparer.Ordinal))
                {
                    Add(report, DiagnosticSeverity.Warning, "meta/requires-controls", $"Control '{alias}' is used but not listed in xr:Meta.RequiresControls; apps without it would fail to render this screen.");
                }
            }
        }
        else
        {
            report = new ValidationReport { Diagnostics = compiled.Diagnostics };
        }

        report.Meta = compiled.Meta;
        report.Rules = compiled.Rules;
        report.DataSources = compiled.DataSources;
        report.IsValid = compiled.Success && report.Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        return report;
    }

    /// <summary>Validates a resource pack (<c>ResourceDictionary</c> root, <see cref="XamlSanitizerOptions.CreateForResources"/> allow-lists plus control packs from <paramref name="options"/>).</summary>
    /// <param name="xaml">ResourceDictionary XAML.</param>
    /// <param name="options">Screen sanitizer options whose control descriptors are carried over; <see langword="null"/> = defaults.</param>
    public static ValidationReport ValidateResourcePack(string xaml, XamlSanitizerOptions? options = null)
    {
        var resources = XamlSanitizerOptions.CreateForResources();
        if (options is not null)
        {
            foreach (var control in options.Controls.Values)
            {
                resources.AddControl(control);
            }

            resources.AllowedControls.UnionWith(options.AllowedControls);
            resources.AllowedUrlHosts.UnionWith(options.AllowedUrlHosts);
        }

        var report = new ValidationReport();
        var sanitized = new XamlSanitizer(resources).Sanitize(xaml);
        foreach (var v in sanitized.Violations)
        {
            Add(report, DiagnosticSeverity.Error, "sanitizer/" + v.Rule, v.Message, v.Line, v.Position);
        }

        report.NormalizedXaml = sanitized.Xaml;
        report.IsValid = sanitized.IsSafe;
        return report;
    }

    /// <summary>Returns the custom control aliases (elements in the controls namespace) used by sanitized XAML.</summary>
    /// <param name="xaml">Well-formed XAML.</param>
    public static IReadOnlyList<string> GetUsedControlAliases(string xaml) => UsedControlAliases(xaml);

    private static List<string> UsedControlAliases(string xaml)
    {
        var doc = XDocument.Parse(xaml);
        return doc.Descendants()
            .Where(e => e.Name.NamespaceName == XamlNamespaces.Controls && e.Name.LocalName.IndexOf('.') < 0)
            .Select(e => e.Name.LocalName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <param name="xaml">Sanitized XAML.</param>
    /// <param name="report">Report to add findings to.</param>
    /// <param name="names">Receives every <c>x:Name</c>.</param>
    /// <param name="templateNames">Receives the <c>x:Name</c>s declared only inside templates, with the template element's name.</param>
    private static void LintDocument(string xaml, ValidationReport report, HashSet<string> names, Dictionary<string, string> templateNames)
    {
        var outsideTemplates = new HashSet<string>(StringComparer.Ordinal);
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xaml, LoadOptions.SetLineInfo);
        }
        catch (XmlException)
        {
            return;
        }

        foreach (var element in doc.Descendants())
        {
            var (line, pos) = LineOf(element);
            foreach (var attribute in element.Attributes())
            {
                if (attribute.IsNamespaceDeclaration)
                {
                    continue;
                }

                var (aLine, aPos) = LineOf(attribute);
                if (attribute.Name.NamespaceName == XamlNamespaces.Xaml2009 && attribute.Name.LocalName == "Name")
                {
                    if (!names.Add(attribute.Value))
                    {
                        Add(report, DiagnosticSeverity.Error, "lint/duplicate-name", $"x:Name '{attribute.Value}' is used more than once.", aLine, aPos);
                    }

                    if (XamlTemplateScope.TemplateAncestor(element) is { } template)
                    {
                        templateNames[attribute.Value] = template.Name.LocalName;
                    }
                    else
                    {
                        outsideTemplates.Add(attribute.Value);
                    }
                }

                foreach (Match m in BagIndexRegex.Matches(attribute.Value))
                {
                    var key = m.Groups["key"].Value.Trim();
                    if (key.IndexOf('.') >= 0)
                    {
                        var hint = m.Groups["bag"].Value == "Actions" ? $" Use Actions[{key.Replace('.', ':')}] or xr:Action.Name." : " Value keys must not contain dots.";
                        Add(report, DiagnosticSeverity.Error, "lint/dotted-key", $"Binding key '{m.Groups["bag"].Value}[{key}]' contains '.', which MAUI cannot parse.{hint}", aLine, aPos);
                    }
                    else if (key.Length == 0)
                    {
                        Add(report, DiagnosticSeverity.Error, "lint/empty-key", $"Empty key in '{m.Value}'.", aLine, aPos);
                    }
                }

                if (attribute.Name.NamespaceName == XamlNamespaces.XamlR)
                {
                    LintXamlRAttribute(attribute, report, aLine, aPos);
                }
            }

            if (element.Attribute(XName.Get("Action.Debounce", XamlNamespaces.XamlR)) is not null
                && element.Attribute(XName.Get("Action.Name", XamlNamespaces.XamlR)) is null)
            {
                Add(report, DiagnosticSeverity.Warning, "lint/debounce-without-action", "xr:Action.Debounce has no effect without xr:Action.Name.", line, pos);
            }

            // xr:Hold stands on what is seen and touched: a gesture recognizer or a swipe item has no place of its own under the finger.
            if (element.Attribute(XName.Get("Hold.Name", XamlNamespaces.XamlR)) is null)
            {
                if (element.Attribute(XName.Get("Hold.Parameter", XamlNamespaces.XamlR)) is not null)
                {
                    Add(report, DiagnosticSeverity.Warning, "lint/hold-without-name", "xr:Hold.Parameter has no effect without xr:Hold.Name, the action a hold runs.", line, pos);
                }
            }
            else if (element.Name.LocalName.EndsWith("GestureRecognizer", StringComparison.Ordinal) || element.Name.LocalName is "SwipeItem" or "MenuFlyoutItem")
            {
                Add(report, DiagnosticSeverity.Warning, "lint/hold-target", $"xr:Hold works on a visual element; on {element.Name.LocalName} it has no effect (put it on the element the recognizer belongs to).", line, pos);
            }

            if (element.Attribute(XName.Get("Action.Name", XamlNamespaces.XamlR)) is not null && element.Attribute("Command") is not null)
            {
                Add(report, DiagnosticSeverity.Warning, "lint/double-action", "Element has both xr:Action.Name and Command; both will fire.", line, pos);
            }

            LintElementActions(element, report, line, pos);
        }

        // The screen finds a name declared both outside and inside a template (outside wins), so only the rest count.
        foreach (var name in outsideTemplates)
        {
            templateNames.Remove(name);
        }

        LintScrollLinks(doc, report);
    }

    // xr:Scroll.Source names a ScrollView or CollectionView of the screen itself; xr:Scroll.Snap and xr:Scroll.Pull stand on a ScrollView.
    private static void LintScrollLinks(XDocument doc, ValidationReport report)
    {
        var scrollers = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var element in doc.Descendants())
        {
            if (element.Attribute(XName.Get("Name", XamlNamespaces.Xaml2009))?.Value is { } name && XamlTemplateScope.TemplateAncestor(element) is null)
            {
                scrollers.TryAdd(name, element);
            }
        }

        foreach (var element in doc.Descendants())
        {
            var (line, pos) = LineOf(element);
            var source = element.Attribute(XName.Get("Scroll.Source", XamlNamespaces.XamlR))?.Value.Trim();
            var effect = element.Attribute(XName.Get("Scroll.Effect", XamlNamespaces.XamlR));
            if (effect is not null && source is null)
            {
                Add(report, DiagnosticSeverity.Warning, "lint/scroll-effect-without-source", "xr:Scroll.Effect has no effect without xr:Scroll.Source naming the scroller it follows.", line, pos);
            }
            else if (source is not null && effect is null)
            {
                Add(report, DiagnosticSeverity.Warning, "lint/scroll-source-without-effect", "xr:Scroll.Source has no effect without xr:Scroll.Effect.", line, pos);
            }

            if (source is not null && !source.StartsWith("{", StringComparison.Ordinal))
            {
                if (!scrollers.TryGetValue(source, out var scroller))
                {
                    Add(report, DiagnosticSeverity.Warning, "lint/scroll-source", $"xr:Scroll.Source: no element of the screen (outside templates) has x:Name '{source}'; the effect never runs.", line, pos);
                }
                else if (scroller.Name.LocalName is not ("ScrollView" or "CollectionView"))
                {
                    Add(report, DiagnosticSeverity.Warning, "lint/scroll-source", $"xr:Scroll.Source '{source}' is a {scroller.Name.LocalName}; only a ScrollView or a CollectionView scrolls.", line, pos);
                }
            }

            if (element.Attribute(XName.Get("Scroll.Snap", XamlNamespaces.XamlR)) is not null && element.Name.LocalName != "ScrollView")
            {
                Add(report, DiagnosticSeverity.Warning, "lint/scroll-snap-target", $"xr:Scroll.Snap stops only a ScrollView; on {element.Name.LocalName} it has no effect.", line, pos);
            }

            if (element.Attribute(XName.Get("Scroll.Pull", XamlNamespaces.XamlR)) is not null)
            {
                if (element.Name.LocalName != "ScrollView")
                {
                    Add(report, DiagnosticSeverity.Warning, "lint/scroll-pull-target", $"xr:Scroll.Pull works on a ScrollView; on {element.Name.LocalName} it has no effect.", line, pos);
                }
                else if (element.Attribute(XName.Get("Action.Name", XamlNamespaces.XamlR)) is null)
                {
                    Add(report, DiagnosticSeverity.Warning, "lint/scroll-pull-without-action", "xr:Scroll.Pull has no effect without xr:Action.Name, the action a pull runs.", line, pos);
                }
            }
        }
    }

    private static void LintXamlRAttribute(XAttribute attribute, ValidationReport report, int line, int pos)
    {
        var value = attribute.Value.Trim();
        var isBinding = value.StartsWith("{", StringComparison.Ordinal);
        switch (attribute.Name.LocalName)
        {
            case "Action.Name" or "Action.Optimistic" or "Hold.Name":
                if (!isBinding && !ActionNameRegex.IsMatch(value))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/action-name", $"xr:{attribute.Name.LocalName} '{value}' is not a valid action name (e.g. 'cart.setQty'; no ':').", line, pos);
                }

                if (attribute.Name.LocalName == "Action.Optimistic" && !isBinding && !value.StartsWith(XamlRConstants.Actions.LocalPrefix, StringComparison.Ordinal))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/optimistic-local", "xr:Action.Optimistic must be a local.* action.", line, pos);
                }

                break;
            case "Action.Debounce":
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) || ms > 60000)
                {
                    Add(report, DiagnosticSeverity.Error, "lint/debounce", $"xr:Action.Debounce '{value}' must be an integer number of milliseconds between 0 and 60000.", line, pos);
                }

                break;
            case "Animate.Appear" or "Animate.Disappear" or "Animate.Tap" or "Animate.OnChange":
                if (isBinding)
                {
                    break;
                }

                if (value.IndexOf('@') >= 0)
                {
                    Add(report, DiagnosticSeverity.Error, "lint/animation-reference", $"xr:{attribute.Name.LocalName} '{value}' references a named animation; '@name' is only resolved when compiling authoring XAML with <xr:Animations>.", line, pos);
                }
                else if (!Animation.AnimationSpec.TryParse(value, out _, out var animationError))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/animation", $"xr:{attribute.Name.LocalName}: {animationError}", line, pos);
                }

                break;
            case "Animate.Easing":
                if (!isBinding && !Animation.AnimationSpec.TryParseEasing(value, out _))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/animation-easing", $"xr:Animate.Easing '{value}' must be one of {string.Join(", ", Animation.AnimationSpec.EasingNames)}.", line, pos);
                }

                break;
            case "Animate.Delay":
                if (!isBinding && (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var delay) || delay > Animation.AnimationSpec.MaxStepDurationMs))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/animation-delay", $"xr:Animate.Delay '{value}' must be a whole number of milliseconds from 0 to {Animation.AnimationSpec.MaxStepDurationMs}.", line, pos);
                }

                break;
            case "Scroll.Effect":
                if (!isBinding && !Animation.ScrollEffect.TryParse(value, out _, out var effectError))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/scroll-effect", $"xr:Scroll.Effect: {effectError}", line, pos);
                }

                break;
            case "Scroll.Snap":
                if (!isBinding && !Animation.ScrollSnap.TryParse(value, out _, out var snapError))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/scroll-snap", $"xr:Scroll.Snap: {snapError}", line, pos);
                }

                break;
            case "Scroll.Pull":
                if (!isBinding && !Animation.ScrollPull.TryParse(value, out _, out var pullError))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/scroll-pull", $"xr:Scroll.Pull: {pullError}", line, pos);
                }

                break;
            case "Scroll.Source":
                if (!isBinding && !NameRegex.IsMatch(value))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/scroll-source", $"xr:Scroll.Source '{value}' is not an x:Name (letters, digits, '_').", line, pos);
                }

                break;
            case "Shared":
                if (!isBinding && !SharedKeyRegex.IsMatch(value))
                {
                    Add(report, DiagnosticSeverity.Error, "lint/shared-key", $"xr:Shared '{value}' is not a valid shared-element key (letters, digits, '_', '-', '.', ':'; at most 128; e.g. 'dev_42' or 'dev_42:title').", line, pos);
                }

                break;
        }
    }

    private static void LintElementActions(XElement element, ValidationReport report, int line, int pos)
    {
        var onChange = element.Attribute(XName.Get("Animate.OnChange", XamlNamespaces.XamlR)) is not null;
        var when = element.Attribute(XName.Get("Animate.When", XamlNamespaces.XamlR));
        if (onChange && when is null)
        {
            Add(report, DiagnosticSeverity.Warning, "lint/animate-onchange-without-when", "xr:Animate.OnChange needs xr:Animate.When=\"{Binding Values[key]}\" to know which value to watch.", line, pos);
        }
        else if (when is not null && !onChange)
        {
            Add(report, DiagnosticSeverity.Warning, "lint/animate-when-without-onchange", "xr:Animate.When has no effect without xr:Animate.OnChange.", line, pos);
        }

        if (when is not null && !when.Value.TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            Add(report, DiagnosticSeverity.Warning, "lint/animate-when-literal", "xr:Animate.When should be a binding; a literal value never changes.", line, pos);
        }

        var actionName = element.Attribute(XName.Get("Action.Name", XamlNamespaces.XamlR))?.Value.Trim();
        if (actionName is null || actionName.StartsWith("{", StringComparison.Ordinal))
        {
            return;
        }

        var parameterAttribute = element.Attribute(XName.Get("Action.Parameter", XamlNamespaces.XamlR));
        var parameter = parameterAttribute?.Value;
        if (parameter is not null && parameter.TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            return; // bound parameters are checked by the client at run time
        }

        string? error = null;
        if (Actions.LocalListAction.IsListAction(actionName))
        {
            Actions.LocalListAction.TryParse(actionName, parameter, out _, out error);
        }
        else if (actionName is XamlRConstants.Actions.DevicePickFile or XamlRConstants.Actions.DeviceCamera && parameter is not null)
        {
            Files.FilePickOptions.TryParse(parameter, out _, out error);
        }
        else if (actionName == XamlRConstants.Actions.DevicePickFile)
        {
            error = "device.pickFile needs xr:Action.Parameter=\"key?types=…\".";
        }

        if (error is not null)
        {
            Add(report, DiagnosticSeverity.Error, "lint/action-parameter", $"xr:Action.Parameter of '{actionName}': {error}", line, pos);
        }
    }

    private static void LintRules(IEnumerable<ScreenRule>? rules, ValidationReport report, HashSet<string> names, Dictionary<string, string> templateNames, bool checkTargets)
    {
        if (rules is null)
        {
            return;
        }

        var index = 0;
        foreach (var rule in rules)
        {
            index++;
            var where = $"Rule #{index} ({rule.Kind} → '{rule.Target}')";
            if (!RuleExpression.TryParse(rule.Expression, out _, out var error))
            {
                Add(report, DiagnosticSeverity.Error, "rule/expression", $"{where}: {error}");
            }

            switch (rule.Kind)
            {
                case RuleKind.Visible or RuleKind.Enabled:
                    if (checkTargets && !names.Contains(rule.Target))
                    {
                        Add(report, DiagnosticSeverity.Error, "rule/target", $"{where}: no element has x:Name '{rule.Target}'.");
                    }
                    else if (checkTargets && templateNames.TryGetValue(rule.Target, out var template))
                    {
                        Add(report, DiagnosticSeverity.Warning, Authoring.AuthoringXaml.RuleInTemplateCode, $"{where}: the element is inside <{template}> and the rule has no effect. {XamlTemplateScope.Advice}");
                    }

                    break;
                case RuleKind.Calc or RuleKind.Validate:
                    if (!ValueKeyRegex.IsMatch(rule.Target))
                    {
                        Add(report, DiagnosticSeverity.Error, "rule/target", $"{where}: '{rule.Target}' is not a valid value key (no dots).");
                    }

                    if (rule.Kind == RuleKind.Validate && string.IsNullOrWhiteSpace(rule.Message))
                    {
                        Add(report, DiagnosticSeverity.Warning, "rule/message", $"{where}: validate rule has no message.");
                    }

                    break;
            }
        }
    }

    private static (int Line, int Position) LineOf(XObject node)
    {
        var info = (IXmlLineInfo)node;
        return info.HasLineInfo() ? (info.LineNumber, info.LinePosition) : (0, 0);
    }

    private static void Add(ValidationReport report, DiagnosticSeverity severity, string code, string message, int line = 0, int position = 0)
        => report.Diagnostics.Add(new XamlDiagnostic { Severity = severity, Code = code, Message = message, Line = line, Position = position });
}
