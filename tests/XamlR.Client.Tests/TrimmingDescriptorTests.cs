using System.Xml.Linq;
using XamlR.Protocol.Xaml;

namespace XamlR.Client.Tests;

/// <summary>
/// Keeps buildTransitive/XamlR.Client.ILLink.Descriptors.xml in sync with the sanitizer allow-list: every element server XAML
/// may use, and every base type up to BindableObject, must be rooted, and every listed type must exist.
/// </summary>
public class TrimmingDescriptorTests
{
    private static readonly string[] XamlClrNamespaces = ["Microsoft.Maui.Controls", "Microsoft.Maui.Controls.Shapes", "Microsoft.Maui.Graphics"];

    [Fact]
    public void Every_allowed_element_and_its_base_types_are_rooted()
    {
        var rooted = LoadDescriptor().Select(t => t.FullName).ToHashSet(StringComparer.Ordinal);
        var missing = new SortedSet<string>(StringComparer.Ordinal);

        // Resource packs allow a superset of the screen elements (ControlTemplate, ContentPresenter).
        foreach (var element in XamlSanitizerOptions.CreateForResources().AllowedElements)
        {
            var type = ResolveXamlType(element);
            Assert.True(type is not null, $"Allowed element <{element}> does not resolve to a MAUI type.");
            for (var t = type; t is not null && t != typeof(object); t = t.BaseType)
            {
                var name = t.IsGenericType ? t.GetGenericTypeDefinition().FullName! : t.FullName!;
                if (!rooted.Contains(name))
                {
                    missing.Add(name);
                }
            }
        }

        Assert.True(missing.Count == 0, "Not rooted in the ILLink descriptor: " + string.Join(", ", missing));
    }

    [Fact]
    public void Every_listed_type_exists()
    {
        foreach (var (assembly, fullName) in LoadDescriptor())
        {
            var type = Type.GetType($"{fullName}, {assembly}", throwOnError: false);
            Assert.True(type is not null, $"{fullName} ({assembly}) does not exist; ILLink would warn IL2008.");
        }
    }

    private static Type? ResolveXamlType(string element)
    {
        foreach (var ns in XamlClrNamespaces)
        {
            foreach (var assembly in new[] { typeof(Label).Assembly, typeof(Microsoft.Maui.Graphics.Color).Assembly })
            {
                if (assembly.GetType($"{ns}.{element}") is { } type)
                {
                    return type;
                }
            }
        }

        return null;
    }

    private static List<(string Assembly, string FullName)> LoadDescriptor()
    {
        var path = Path.Combine(FindRepoRoot(), "src", "XamlR.Client", "buildTransitive", "XamlR.Client.ILLink.Descriptors.xml");
        var document = XDocument.Load(path);
        return document.Root!.Elements("assembly")
            .SelectMany(a => a.Elements("type").Select(t => ((string)a.Attribute("fullname")!, (string)t.Attribute("fullname")!)))
            .ToList();
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "XamlR.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
