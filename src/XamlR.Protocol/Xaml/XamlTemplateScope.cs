using System.Xml.Linq;

namespace XamlR.Protocol.Xaml;

/// <summary>
/// Finds elements that live inside a template: a <c>DataTemplate</c>, a <c>ControlTemplate</c> or a <c>*Template</c> property
/// element such as <c>CollectionView.ItemTemplate</c> or <c>BindableLayout.ItemTemplate</c>. MAUI creates the content of a
/// template once per item (or per control) in a name scope of its own, so the screen cannot find such an element by
/// <c>x:Name</c>: <c>visible</c>/<c>enabled</c> rules (and <c>xr:Rule.*</c> attributes, which compile to them) never reach it.
/// </summary>
internal static class XamlTemplateScope
{
    /// <summary>
    /// Text appended to diagnostics and logs about rules that target template content: what to do instead.
    /// </summary>
    public const string Advice =
        "Rules find their target by x:Name in the screen, and the content of a template is created per item in a name scope of its own, " +
        "so the rule never runs. Bind the property to a field of the item instead, e.g. IsVisible=\"{Binding [flag]}\", and fill that " +
        "field on the server or with a calc rule (map/merge).";

    /// <summary>Returns the nearest template ancestor of <paramref name="element"/>, or <see langword="null"/> when it is not inside one.</summary>
    /// <param name="element">Element to check (the element itself is not considered).</param>
    public static XElement? TemplateAncestor(XElement element)
    {
        for (var parent = element.Parent; parent is not null; parent = parent.Parent)
        {
            if (IsTemplate(parent))
            {
                return parent;
            }
        }

        return null;
    }

    private static bool IsTemplate(XElement element) =>
        element.Name.NamespaceName != XamlNamespaces.XamlR && element.Name.LocalName.EndsWith("Template", StringComparison.Ordinal);
}
