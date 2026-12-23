using System.Xml.Linq;
using XamlR.Designer.Model;
using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Tests;

public class ElementCatalogTests
{
    internal static DesignerManifest ManifestWithControls()
    {
        var manifest = DesignerManifest.FromSanitizerOptions(XamlSanitizerOptions.CreateDefault());
        manifest.KnownActions = ["cart.checkout", "promo.apply"];
        manifest.ResourceKeys = ["CardStyle", "Primary"];
        manifest.ControlPacks.Add(new ControlManifest
        {
            Name = "Sample.Controls",
            Version = "1.0.0",
            Controls =
            [
                new XamlControlDescriptor { Alias = "rating", Category = "Input", Attributes = ["Value", "Maximum", "StarColor"], Description = "Star rating" },
                new XamlControlDescriptor { Alias = "datatable", Category = "Data", InheritCommonAttributes = false, Attributes = ["ItemsSource", "IconUrl"], UrlAttributes = ["IconUrl"], PropertyElements = ["Columns"] },
                new XamlControlDescriptor { Alias = "datatable-text-column", Category = "Data", InheritCommonAttributes = false, Attributes = ["Header", "Field"] },
            ],
        });
        return manifest;
    }

    private static readonly ElementCatalog Catalog = new(ManifestWithControls());

    private static XName M(string local) => ElementCatalog.Maui(local);

    [Fact]
    public void Label_offers_suggested_text_attributes_first_then_tx_x_and_common()
    {
        var attributes = Catalog.GetAttributes(M("Label"));

        Assert.Equal("Text", attributes[0].Name.LocalName);
        Assert.Equal(AttributeGroup.Suggested, attributes[0].Group);
        Assert.Contains(attributes, a => a.Name == XName.Get("Action.Name", XamlNamespaces.XamlR) && a.Group == AttributeGroup.XamlR);
        Assert.Contains(attributes, a => a.Name == XName.Get("Name", XamlNamespaces.Xaml2009) && a.Group == AttributeGroup.Language);
        Assert.Contains(attributes, a => a.Name.LocalName == "Placeholder" && a.Group == AttributeGroup.Common);
        Assert.Equal(attributes.Count, attributes.Select(a => a.Name).Distinct().Count());
    }

    [Fact]
    public void Url_attributes_are_flagged()
    {
        Assert.True(Catalog.GetAttributes(M("Image")).Single(a => a.Name.LocalName == "Source").IsUrl);
        Assert.True(Catalog.GetAttributes(ElementCatalog.Control("datatable")).Single(a => a.Name.LocalName == "IconUrl").IsUrl);
    }

    [Fact]
    public void Control_that_inherits_common_attributes_offers_descriptor_and_common()
    {
        var attributes = Catalog.GetAttributes(ElementCatalog.Control("rating"));

        Assert.Equal(["Value", "Maximum", "StarColor"], attributes.Where(a => a.Group == AttributeGroup.Control).Select(a => a.Name.LocalName));
        Assert.Contains(attributes, a => a.Name.LocalName == "Margin");
    }

    [Fact]
    public void Control_without_common_attributes_offers_only_descriptor_tx_and_x()
    {
        var attributes = Catalog.GetAttributes(ElementCatalog.Control("datatable"));

        Assert.All(attributes.Where(a => a.Name.NamespaceName.Length == 0), a => Assert.Equal(AttributeGroup.Control, a.Group));
        Assert.DoesNotContain(attributes, a => a.Name.LocalName == "Margin");
        Assert.False(Catalog.IsAllowedAttribute(ElementCatalog.Control("datatable"), "Margin"));
        Assert.True(Catalog.IsAllowedAttribute(ElementCatalog.Control("datatable"), "ItemsSource"));
    }

    [Fact]
    public void Disallowed_and_property_elements_offer_no_attributes()
    {
        Assert.Empty(Catalog.GetAttributes(M("WebView")));
        Assert.Empty(Catalog.GetAttributes(ElementCatalog.Control("unknown")));
        Assert.Empty(Catalog.GetAttributes(M("Grid.RowDefinitions")));
    }

    [Fact]
    public void Server_restricted_allow_lists_restrict_the_offer()
    {
        var manifest = new DesignerManifest { Elements = ["ContentView", "Label"], Attributes = ["Text"], PropertyElements = ["Resources"] };
        var catalog = new ElementCatalog(manifest);

        Assert.Equal(["ContentView", "Label"], catalog.Palette.SelectMany(g => g.Items).Select(i => i.Label).OrderBy(x => x));
        Assert.Equal(["Text"], catalog.GetAttributes(M("Label")).Where(a => a.Name.NamespaceName.Length == 0).Select(a => a.Name.LocalName));
        Assert.Empty(catalog.GetAttributes(M("Button")));
        Assert.Equal(["Label.Resources"], catalog.GetPropertyElements(M("Label")).Select(p => p.Label));
    }

    [Fact]
    public void Every_offered_attribute_passes_the_sanitizer()
    {
        // The property grid must never offer something the client would reject.
        var options = Catalog.SanitizerOptions;
        var special = new HashSet<string> { "TargetType", "Property" };
        foreach (var element in options.AllowedElements.Where(e => e != "ContentView"))
        {
            foreach (var attribute in Catalog.GetAttributes(M(element)).Where(a => !special.Contains(a.Name.LocalName)))
            {
                var local = attribute.Name.LocalName;
                // TextType only accepts its enum names (the catalog offers Text/Html).
                var value = local == "Action.Debounce" ? "100" : local == "TextType" ? "Text" : local.StartsWith("Action", StringComparison.Ordinal) ? "a.b" : local.StartsWith("Rule.", StringComparison.Ordinal) ? "Values.a > 0" : "x";
                var el = new XElement(M(element), new XAttribute(attribute.Name, value));
                var root = new XElement(M("ContentView"),
                    new XAttribute(XNamespace.Xmlns + "x", XamlNamespaces.Xaml2009),
                    new XAttribute(XNamespace.Xmlns + "xr", XamlNamespaces.XamlR),
                    el);

                // Authoring attributes (xr:Rule.*) are compiled away; everything else must pass the sanitizer as is.
                var compiled = XamlR.Protocol.Authoring.AuthoringXaml.Compile(root.ToString(), options);
                Assert.True(compiled.Success, $"<{element} {attribute.DisplayName}>: {string.Join("; ", compiled.Diagnostics.Select(d => d.Message))}");
            }
        }
    }

    [Fact]
    public void Property_elements_are_offered_per_owner()
    {
        var grid = Catalog.GetPropertyElements(M("Grid")).Select(p => p.Label).ToList();

        Assert.Contains("Grid.RowDefinitions", grid);
        Assert.Contains("Grid.ColumnDefinitions", grid);
        Assert.DoesNotContain("Grid.ItemTemplate", grid);
        Assert.Contains("CollectionView.ItemTemplate", Catalog.GetPropertyElements(M("CollectionView")).Select(p => p.Label));
        Assert.Empty(Catalog.GetPropertyElements(M("RowDefinition")));

        var columns = Assert.Single(Catalog.GetPropertyElements(ElementCatalog.Control("datatable")));
        Assert.Equal(XName.Get("datatable.Columns", XamlNamespaces.Controls), columns.Name);
        Assert.Empty(Catalog.GetPropertyElements(ElementCatalog.Control("rating")));
    }

    [Fact]
    public void Offered_property_elements_pass_the_sanitizer()
    {
        var options = Catalog.SanitizerOptions;
        foreach (var owner in options.AllowedElements.Select(M).Concat(options.Controls.Keys.Select(ElementCatalog.Control)))
        {
            foreach (var property in Catalog.GetPropertyElements(owner))
            {
                var root = new XElement(M("ContentView"), new XAttribute(XNamespace.Xmlns + "c", XamlNamespaces.Controls), new XElement(owner, new XElement(property.Name)));
                var result = new XamlSanitizer(options).Sanitize(root.ToString());
                Assert.True(result.IsSafe, $"{property.Label}: {result}");
            }
        }
    }

    [Fact]
    public void Palette_groups_maui_categories_and_control_packs()
    {
        var titles = Catalog.Palette.Select(g => g.Title).ToList();

        Assert.Equal("Layouts", titles[0]);
        Assert.Contains("Sample.Controls · Input", titles);
        Assert.Contains("Sample.Controls · Data", titles);
        var rating = Catalog.Palette.SelectMany(g => g.Items).Single(i => i.Label == "c:rating");
        Assert.Equal(PaletteItemKind.Control, rating.Kind);
        Assert.Equal("Star rating", rating.Description);

        var allMaui = Catalog.Palette.SelectMany(g => g.Items).Where(i => i.Kind == PaletteItemKind.Element).Select(i => i.Label);
        Assert.Equal(XamlSanitizerOptions.DefaultElements.OrderBy(e => e), allMaui.OrderBy(e => e));
    }

    [Fact]
    public void Known_actions_merge_server_and_builtin_client_actions()
    {
        Assert.Contains("cart.checkout", Catalog.KnownActions);
        Assert.Contains("nav.push", Catalog.KnownActions);
        Assert.Equal(["local.inc", "local.set", "local.toggle"], Catalog.GetValueSuggestions(XName.Get("Action.Optimistic", XamlNamespaces.XamlR)).OrderBy(a => a));
    }

    [Fact]
    public void Value_suggestions_cover_enums_booleans_and_resources()
    {
        Assert.Contains("Center", Catalog.GetValueSuggestions("HorizontalOptions"));
        Assert.Equal(["True", "False"], Catalog.GetValueSuggestions("IsVisible"));
        Assert.Contains("{StaticResource CardStyle}", Catalog.GetValueSuggestions("Style"));
        Assert.Contains("{StaticResource Primary}", Catalog.GetValueSuggestions("TextColor"));
    }

    [Theory]
    [InlineData("Grid", ChildPolicy.Many)]
    [InlineData("Border", ChildPolicy.Single)]
    [InlineData("Label", ChildPolicy.None)]
    [InlineData("Grid.RowDefinitions", ChildPolicy.Many)]
    public void Child_policy(string element, ChildPolicy expected)
        => Assert.Equal(expected, ElementCatalog.GetChildPolicy(M(element)));

    [Fact]
    public void Action_trigger_elements_follow_the_dialect_table()
    {
        Assert.True(ElementCatalog.SupportsActions(M("Button")));
        Assert.True(ElementCatalog.SupportsActions(M("TapGestureRecognizer")));
        Assert.False(ElementCatalog.SupportsActions(M("Label")));
    }
}
