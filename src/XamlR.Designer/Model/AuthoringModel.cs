using System.Xml.Linq;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Model;

/// <summary>A rule in the root's <c>&lt;xr:Rules&gt;</c> block.</summary>
/// <param name="Kind">Rule kind (<c>xr:Calc</c>, <c>xr:Validate</c>, <c>xr:Visible</c>, <c>xr:Enabled</c>).</param>
/// <param name="Target">Value key (calc/validate) or <c>x:Name</c> (visible/enabled).</param>
/// <param name="Expression">Rule expression.</param>
/// <param name="Message">Validation message (validate rules only).</param>
public sealed record RuleEntry(RuleKind Kind, string Target, string Expression, string? Message = null);

/// <summary>A <c>xr:Rule.Visible</c>/<c>xr:Rule.Enabled</c> attribute on an element.</summary>
/// <param name="Element">The element carrying the attribute.</param>
/// <param name="Kind">Visible or enabled.</param>
/// <param name="Expression">Rule expression.</param>
public sealed record InlineRule(XElement Element, RuleKind Kind, string Expression);

/// <summary>An initial value in the root's <c>&lt;xr:Values&gt;</c> block.</summary>
/// <param name="Key">Value key.</param>
/// <param name="Type"><c>string</c> (default), <c>number</c>, <c>bool</c>, <c>json</c> or <c>null</c>.</param>
/// <param name="Value">Value text.</param>
public sealed record ValueEntry(string Key, string? Type, string Value);

/// <summary>A data source reference in the root's <c>&lt;xr:Data&gt;</c> block (ARCHITECTURE §13).</summary>
/// <param name="Key">Value key that receives the data.</param>
/// <param name="Name">Registered data source name, e.g. <c>videos.list</c>.</param>
/// <param name="Parameters">Query-style parameters, e.g. <c>page=1&amp;id=$parameter</c>.</param>
public sealed record DataSourceEntry(string Key, string Name, string Parameters);

/// <summary>Result of <c>&lt;NewScreenDialog&gt;</c>: the id derived from the name and the title for <c>xr:Meta.Title</c>.</summary>
/// <param name="Id">Screen id (<see cref="Protocol.Authoring.ScreenIds"/>).</param>
/// <param name="Title">Page title.</param>
public sealed record NewScreenRequest(string Id, string Title);

/// <summary>
/// Reads and writes the authoring constructs of a stored screen (ARCHITECTURE §11) directly in its XAML:
/// <c>xr:Meta.*</c> attributes on the root and the <c>&lt;xr:Rules&gt;</c>, <c>&lt;xr:Values&gt;</c> and
/// <c>&lt;xr:Data&gt;</c> blocks. Writes go through <see cref="XamlDocumentModel.Apply"/>, so the text stays the single
/// source of truth.
/// </summary>
public static class AuthoringModel
{
    /// <summary>Metadata attribute names without the <c>Meta.</c> prefix, in display order.</summary>
    public static IReadOnlyList<string> MetaNames { get; } =
        ["Title", "Description", "Version", "RenderMode", "MinAppVersion", "MaxAppVersion", "Platforms", "RequiresActions", "RequiresControls", "Dialect"];

    /// <summary>Value types accepted by <c>xr:Value Type</c>.</summary>
    public static IReadOnlyList<string> ValueTypes { get; } = ["string", "number", "bool", "json", "null"];

    /// <summary>Name in the XamlR namespace.</summary>
    /// <param name="localName">Local name (e.g. <c>Rules</c> or <c>Meta.Title</c>).</param>
    public static XName Tx(string localName) => XName.Get(localName, XamlNamespaces.XamlR);

    /// <summary><see langword="true"/> for authoring elements (<c>xr:Rules</c>, <c>xr:Values</c>, <c>xr:Data</c> and their children), which are not part of the UI.</summary>
    /// <param name="element">Element.</param>
    public static bool IsAuthoringElement(XElement element) => element.Name.NamespaceName == XamlNamespaces.XamlR;

    /// <summary><see langword="true"/> for elements that form the UI content (neither property elements nor authoring elements).</summary>
    /// <param name="element">Element.</param>
    public static bool IsContentElement(XElement element) => !IsAuthoringElement(element) && !XamlDocumentModel.IsPropertyElement(element);

    /// <summary>Starter XAML for a new screen.</summary>
    /// <param name="title">Page title written to <c>xr:Meta.Title</c>.</param>
    public static string NewScreenXaml(string? title)
    {
        var root = XamlDocumentModel.Parse(XamlDocumentModel.StarterXaml).Root!;
        root.SetAttributeValue(Tx("Meta.Title"), string.IsNullOrWhiteSpace(title) ? null : title.Trim());
        return XamlDocumentModel.Format(root);
    }

    /// <summary>Reads <c>xr:Meta.{name}</c> from the root.</summary>
    /// <param name="root">Root element.</param>
    /// <param name="name">Meta name without prefix (e.g. <c>Title</c>).</param>
    public static string? GetMeta(XElement root, string name) => root.Attribute(Tx("Meta." + name))?.Value;

    /// <summary>Sets (or removes, when empty) <c>xr:Meta.{name}</c> on the root.</summary>
    /// <param name="model">Document model.</param>
    /// <param name="name">Meta name without prefix.</param>
    /// <param name="value">Value.</param>
    public static void SetMeta(XamlDocumentModel model, string name, string? value)
    {
        ArgumentNullException.ThrowIfNull(model);
        model.Apply(root =>
        {
            model.EnsureNamespace(XamlNamespaces.XamlR);
            root.SetAttributeValue(Tx("Meta." + name), string.IsNullOrWhiteSpace(value) ? null : value.Trim());
            return root;
        });
    }

    /// <summary>Rules of the <c>&lt;xr:Rules&gt;</c> block, in document order.</summary>
    /// <param name="root">Root element.</param>
    public static IReadOnlyList<RuleEntry> GetRules(XElement root)
        => Block(root, "Rules")?.Elements()
            .Where(e => e.Name.NamespaceName == XamlNamespaces.XamlR && Enum.TryParse<RuleKind>(e.Name.LocalName, out _))
            .Select(e => new RuleEntry(
                Enum.Parse<RuleKind>(e.Name.LocalName),
                e.Attribute("Target")?.Value ?? string.Empty,
                e.Attribute("Expression")?.Value ?? string.Empty,
                e.Attribute("Message")?.Value))
            .ToList() ?? [];

    /// <summary><c>xr:Rule.Visible</c>/<c>xr:Rule.Enabled</c> attributes anywhere in the document.</summary>
    /// <param name="root">Root element.</param>
    public static IReadOnlyList<InlineRule> GetInlineRules(XElement root)
        => root.DescendantsAndSelf()
            .SelectMany(e => e.Attributes()
                .Where(a => a.Name.NamespaceName == XamlNamespaces.XamlR && a.Name.LocalName is "Rule.Visible" or "Rule.Enabled")
                .Select(a => new InlineRule(e, a.Name.LocalName == "Rule.Visible" ? RuleKind.Visible : RuleKind.Enabled, a.Value)))
            .ToList();

    /// <summary>Replaces the <c>&lt;xr:Rules&gt;</c> block (removed when <paramref name="rules"/> is empty).</summary>
    /// <param name="model">Document model.</param>
    /// <param name="rules">Rules.</param>
    public static void SetRules(XamlDocumentModel model, IEnumerable<RuleEntry> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var elements = rules.Select(r => new XElement(
            Tx(r.Kind.ToString()),
            new XAttribute("Target", r.Target.Trim()),
            new XAttribute("Expression", r.Expression),
            r.Kind == RuleKind.Validate && !string.IsNullOrWhiteSpace(r.Message) ? new XAttribute("Message", r.Message) : null)).ToList();
        ReplaceBlock(model, "Rules", elements);
    }

    /// <summary>Values of the <c>&lt;xr:Values&gt;</c> block.</summary>
    /// <param name="root">Root element.</param>
    public static IReadOnlyList<ValueEntry> GetValues(XElement root)
        => Block(root, "Values")?.Elements(Tx("Value"))
            .Select(e => new ValueEntry(
                e.Attribute("Key")?.Value ?? string.Empty,
                e.Attribute("Type")?.Value,
                e.Attribute("Value")?.Value ?? XamlDocumentModel.GetTextContent(e)))
            .ToList() ?? [];

    /// <summary>Replaces the <c>&lt;xr:Values&gt;</c> block (removed when empty).</summary>
    /// <param name="model">Document model.</param>
    /// <param name="values">Values.</param>
    public static void SetValues(XamlDocumentModel model, IEnumerable<ValueEntry> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var elements = values.Select(v => new XElement(
            Tx("Value"),
            new XAttribute("Key", v.Key.Trim()),
            string.IsNullOrWhiteSpace(v.Type) || v.Type == "string" ? null : new XAttribute("Type", v.Type),
            v.Type == "null" ? null : new XAttribute("Value", v.Value))).ToList();
        ReplaceBlock(model, "Values", elements);
    }

    /// <summary>Data sources of the <c>&lt;xr:Data&gt;</c> block.</summary>
    /// <param name="root">Root element.</param>
    public static IReadOnlyList<DataSourceEntry> GetDataSources(XElement root)
        => Block(root, "Data")?.Elements(Tx("Source"))
            .Select(e => new DataSourceEntry(e.Attribute("Key")?.Value ?? string.Empty, e.Attribute("Name")?.Value ?? string.Empty, e.Attribute("Parameters")?.Value ?? string.Empty))
            .ToList() ?? [];

    /// <summary>Replaces the <c>&lt;xr:Data&gt;</c> block (removed when empty).</summary>
    /// <param name="model">Document model.</param>
    /// <param name="sources">Data sources.</param>
    public static void SetDataSources(XamlDocumentModel model, IEnumerable<DataSourceEntry> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var elements = sources.Select(s => new XElement(
            Tx("Source"),
            new XAttribute("Key", s.Key.Trim()),
            new XAttribute("Name", s.Name.Trim()),
            string.IsNullOrWhiteSpace(s.Parameters) ? null : new XAttribute("Parameters", s.Parameters.Trim()))).ToList();
        ReplaceBlock(model, "Data", elements);
    }

    private static XElement? Block(XElement root, string name) => root.Element(Tx(name));

    private static void ReplaceBlock(XamlDocumentModel model, string name, List<XElement> children)
    {
        ArgumentNullException.ThrowIfNull(model);
        model.Apply(root =>
        {
            var existing = Block(root, name);
            if (children.Count == 0)
            {
                existing?.Remove();
                return root;
            }

            model.EnsureNamespace(XamlNamespaces.XamlR);
            var block = new XElement(Tx(name), children);
            if (existing is not null)
            {
                existing.ReplaceWith(block);
                return root;
            }

            // Keep the blocks first, in the order Rules, Values, Data, before the UI content.
            var order = new[] { "Rules", "Values", "Data" };
            var after = root.Elements().LastOrDefault(e => e.Name.NamespaceName == XamlNamespaces.XamlR && Array.IndexOf(order, e.Name.LocalName) is var i && i >= 0 && i < Array.IndexOf(order, name));
            if (after is not null)
            {
                after.AddAfterSelf(block);
            }
            else
            {
                root.AddFirst(block);
            }

            return root;
        });
    }
}
