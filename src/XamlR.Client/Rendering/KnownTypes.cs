using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Xml.Linq;
using XamlR.Protocol.Xaml;

namespace XamlR.Client.Rendering;

/// <summary>
/// Writes the MAUI types of a screen by their exact CLR namespace before it is loaded (ARCHITECTURE §36). In the MAUI xmlns the
/// inflater asks every namespace mapped to it for every use of a type, first with the suffix "Extension", and keeps no answers: that
/// was the largest part of building a screen and of every item of a template, which is inflated anew each time.
/// </summary>
internal static class KnownTypes
{
    private static readonly XNamespace Maui = XamlNamespaces.Maui;
    private static readonly string Extensions = Clr(typeof(Microsoft.Maui.Controls.Xaml.BindingExtension));
    private static readonly string[] Namespaces = ["Microsoft.Maui.Controls", "Microsoft.Maui.Controls.Shapes"];

    private static readonly XName DataType = XName.Get("DataType", "http://schemas.microsoft.com/winfx/2009/xaml");

    // The CLR namespace of each name asked for; null: left in the MAUI xmlns.
    private static readonly ConcurrentDictionary<string, string?> Known = new(StringComparer.Ordinal);

    /// <summary>Rewrites the name of <paramref name="element"/>, its attached properties and its plain bindings.</summary>
    /// <param name="element">An element of a sanitized screen; its ancestors have been rewritten.</param>
    /// <param name="prefix">Gives the prefix of a CLR namespace, declared on the root.</param>
    public static void Exact(XElement element, Func<string, string> prefix)
    {
        if (element.Name.Namespace == Maui)
        {
            var local = element.Name.LocalName;
            var dot = local.IndexOf('.', StringComparison.Ordinal);
            if (dot < 0)
            {
                Rename(Find(local));
            }
            else if (element.Parent is { } owner && owner.Name.Namespace != Maui && owner.Name.LocalName == local[..dot])
            {
                // A property element belongs to its owner only under the same prefix.
                Rename(owner.Name.NamespaceName);
            }

            void Rename(string? clr)
            {
                if (clr is not null)
                {
                    prefix(clr);
                    element.Name = XName.Get(local, clr);
                }
            }
        }

        var bound = false;
        foreach (var attribute in element.Attributes().ToList())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                continue;
            }

            if (attribute.Value.StartsWith("{Binding", StringComparison.Ordinal) && attribute.Value.Length > 8 && attribute.Value[8] is ' ' or '}')
            {
                attribute.Value = "{" + prefix(Extensions) + ":" + attribute.Value[1..];
                bound = true;
            }
        }

        // Screens have no x:DataType, but for every binding the inflater looks for it on all elements up to the root; this is where it stops.
        if (bound)
        {
            element.SetAttributeValue(DataType, "{" + prefix(Extensions) + ":Null}");
        }
    }

    private static string Clr(Type type) => $"clr-namespace:{type.Namespace};assembly={type.Assembly.GetName().Name}";

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "The types a screen may name are rooted by the shipped ILLink descriptor; one that is not found stays in the MAUI xmlns.")]
    private static string? Find(string name) => Known.GetOrAdd(name, static name =>
    {
        foreach (var space in Namespaces)
        {
            // Only elements: the inflater knows templates, setters and resource dictionaries by the MAUI xmlns itself.
            if (typeof(Element).Assembly.GetType(space + "." + name) is { IsPublic: true } type && typeof(Element).IsAssignableFrom(type))
            {
                return Clr(type);
            }
        }

        return null;
    });
}
