using System.Xml.Linq;
using XamlR.Designer.Model;
using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Tests;

public class XamlDocumentModelTests
{
    private const string Ns = "xmlns=\"" + XamlNamespaces.Maui + "\" xmlns:x=\"" + XamlNamespaces.Xaml2009 + "\"";

    private static readonly string Sample =
        "<ContentView " + Ns + ">\n" +
        "  <VerticalStackLayout>\n" +
        "    <Label x:Name=\"title\" Text=\"Hi\" />\n" +
        "    <Button Text=\"Go\" />\n" +
        "  </VerticalStackLayout>\n" +
        "</ContentView>";

    private static XName M(string local) => XName.Get(local, XamlNamespaces.Maui);

    private static string[] Children(XElement e) => e.Elements().Select(c => c.Name.LocalName).ToArray();

    [Fact]
    public void Parses_text_and_keeps_it_verbatim()
    {
        var model = new XamlDocumentModel(Sample);

        Assert.True(model.IsInSync);
        Assert.Equal(Sample, model.Text);
        Assert.Equal(["Label", "Button"], Children(model.Root!.Elements().Single()));
    }

    [Fact]
    public void AddChild_updates_text_and_returns_the_new_element_in_the_reparsed_tree()
    {
        var model = new XamlDocumentModel(Sample);
        var stack = model.Root!.Elements().Single();

        var entry = model.AddChild(stack, M("Entry"));

        Assert.Equal("Entry", entry.Name.LocalName);
        Assert.Same(model.Document, entry.Document);
        Assert.Contains("<Entry />", model.Text, StringComparison.Ordinal);
        Assert.Equal(["Label", "Button", "Entry"], Children(model.Root!.Elements().Single()));
        Assert.Equal([0, 2], XamlDocumentModel.PathOf(entry));
        Assert.True(XamlDocumentModel.LineOf(entry) > 0);
    }

    [Fact]
    public void AddChild_at_index_inserts_before_existing_children()
    {
        var model = new XamlDocumentModel(Sample);

        model.AddChild(model.Root!.Elements().Single(), M("Image"), 0);

        Assert.Equal(["Image", "Label", "Button"], Children(model.Root!.Elements().Single()));
    }

    [Fact]
    public void Tree_edits_round_trip_through_text()
    {
        var model = new XamlDocumentModel(Sample);
        var label = model.Root!.Descendants(M("Label")).Single();
        model.SetAttribute(label, "TextColor", "Red");

        var reparsed = new XamlDocumentModel(model.Text);

        Assert.Equal(model.Text, XamlDocumentModel.Format(reparsed.Root!));
        Assert.Equal("Red", reparsed.Root!.Descendants(M("Label")).Single().Attribute("TextColor")!.Value);
        Assert.True(XNode.DeepEquals(model.Root, reparsed.Root));
    }

    [Fact]
    public void MoveUp_and_MoveDown_reorder_siblings()
    {
        var model = new XamlDocumentModel(Sample);
        var button = model.Root!.Descendants(M("Button")).Single();

        button = model.MoveUp(button);
        Assert.Equal(["Button", "Label"], Children(model.Root!.Elements().Single()));
        Assert.Equal([0, 0], XamlDocumentModel.PathOf(button));

        model.MoveDown(button);
        Assert.Equal(["Label", "Button"], Children(model.Root!.Elements().Single()));
    }

    [Fact]
    public void Delete_removes_element_and_returns_parent()
    {
        var model = new XamlDocumentModel(Sample);

        var parent = model.Delete(model.Root!.Descendants(M("Label")).Single());

        Assert.Equal("VerticalStackLayout", parent.Name.LocalName);
        Assert.DoesNotContain("Label", model.Text, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => model.Delete(model.Root!));
    }

    [Fact]
    public void Wrap_and_Unwrap_are_inverse()
    {
        var model = new XamlDocumentModel(Sample);
        var label = model.Root!.Descendants(M("Label")).Single();

        var border = model.Wrap(label, M("Border"));

        Assert.Equal("Border", border.Name.LocalName);
        Assert.Equal("Label", border.Elements().Single().Name.LocalName);
        Assert.Equal(["Border", "Button"], Children(model.Root!.Elements().Single()));

        model.Unwrap(border);
        Assert.Equal(["Label", "Button"], Children(model.Root!.Elements().Single()));
    }

    [Fact]
    public void Duplicate_drops_x_Name_to_keep_names_unique()
    {
        var model = new XamlDocumentModel(Sample);

        var copy = model.Duplicate(model.Root!.Descendants(M("Label")).Single());

        Assert.Null(copy.Attribute(XName.Get("Name", XamlNamespaces.Xaml2009)));
        Assert.Equal("Hi", copy.Attribute("Text")!.Value);
        Assert.Equal(["title"], model.ElementNames());
    }

    [Fact]
    public void SetAttribute_declares_missing_namespaces_with_preferred_prefixes()
    {
        var model = new XamlDocumentModel("<ContentView xmlns=\"" + XamlNamespaces.Maui + "\"><Button /></ContentView>");
        var button = model.Root!.Elements().Single();

        button = model.SetAttribute(button, XName.Get("Action.Name", XamlNamespaces.XamlR), "cart.checkout");
        model.AddChild(model.Root!, XName.Get("rating", XamlNamespaces.Controls));

        Assert.Contains("xmlns:xr=\"" + XamlNamespaces.XamlR + "\"", model.Text, StringComparison.Ordinal);
        Assert.Contains("xr:Action.Name=\"cart.checkout\"", model.Text, StringComparison.Ordinal);
        Assert.Contains("<c:rating />", model.Text, StringComparison.Ordinal);
        Assert.True(XamlLinter.Validate(model.Text, null, WithRating()).IsValid);
    }

    [Fact]
    public void SetAttribute_with_empty_value_removes_it()
    {
        var model = new XamlDocumentModel(Sample);

        var label = model.SetAttribute(model.Root!.Descendants(M("Label")).Single(), "Text", "");

        Assert.Null(label.Attribute("Text"));
    }

    [Fact]
    public void SetTextContent_replaces_direct_text()
    {
        var model = new XamlDocumentModel("<ContentView " + Ns + "><Label>old</Label></ContentView>");

        var label = model.SetTextContent(model.Root!.Elements().Single(), "new");

        Assert.Equal("new", XamlDocumentModel.GetTextContent(label));
    }

    [Fact]
    public void Invalid_text_keeps_the_last_tree_and_blocks_tree_edits()
    {
        var model = new XamlDocumentModel(Sample);
        var before = model.Root;

        var ok = model.SetText("<ContentView " + Ns + "><Label></ContentView>");

        Assert.False(ok);
        Assert.False(model.IsInSync);
        Assert.NotNull(model.ParseError);
        Assert.Equal(1, model.ParseErrorLine);
        Assert.Same(before, model.Root);
        Assert.Throws<InvalidOperationException>(() => model.AddChild(model.Root!, M("Label")));

        Assert.True(model.SetText(Sample));
        Assert.True(model.IsInSync);
    }

    [Fact]
    public void Elements_from_an_old_tree_are_rejected()
    {
        var model = new XamlDocumentModel(Sample);
        var stale = model.Root!.Descendants(M("Label")).Single();
        model.SetAttribute(stale, "Text", "x");

        Assert.Throws<InvalidOperationException>(() => model.SetAttribute(stale, "Text", "y"));
    }

    [Fact]
    public void DTDs_are_refused()
    {
        var model = new XamlDocumentModel("<!DOCTYPE x [<!ENTITY a \"b\">]><ContentView " + Ns + ">&a;</ContentView>");

        Assert.False(model.IsInSync);
    }

    [Fact]
    public void ElementAt_maps_diagnostic_locations_to_elements()
    {
        var model = new XamlDocumentModel(Sample);

        Assert.Equal("Label", model.ElementAt(3, 0)!.Name.LocalName);
        Assert.Equal("Button", model.ElementAt(4, 13)!.Name.LocalName);
        Assert.Equal("Label", model.ElementAt(3, 30)!.Name.LocalName);
        Assert.Equal("ContentView", model.ElementAt(1, 1)!.Name.LocalName);
        Assert.Null(model.ElementAt(0, 0));
    }

    [Fact]
    public void Linter_diagnostics_point_at_the_offending_element()
    {
        var model = new XamlDocumentModel(Sample);
        var button = model.Root!.Descendants(M("Button")).Single();
        model.SetAttribute(button, "Text", "{Binding Values[a.b]}");

        var diagnostic = XamlLinter.Validate(model.Text).Diagnostics.Single(d => d.Code == "lint/dotted-key");

        Assert.Equal("Button", model.ElementAt(diagnostic.Line, diagnostic.Position)!.Name.LocalName);
    }

    [Fact]
    public void Undo_and_redo_restore_text()
    {
        var model = new XamlDocumentModel(Sample);
        model.Delete(model.Root!.Descendants(M("Button")).Single());
        var afterDelete = model.Text;

        model.Undo();
        Assert.Equal(Sample, model.Text);
        Assert.True(model.CanRedo);

        model.Redo();
        Assert.Equal(afterDelete, model.Text);
    }

    [Fact]
    public void Path_resolution_survives_reparse()
    {
        var model = new XamlDocumentModel(Sample);
        var path = XamlDocumentModel.PathOf(model.Root!.Descendants(M("Button")).Single());

        model.SetText(model.Text.Replace("Go", "Next", StringComparison.Ordinal));

        Assert.Equal("Next", model.Resolve(path)!.Attribute("Text")!.Value);
        Assert.Null(model.Resolve([5, 5]));
    }

    [Fact]
    public void Collects_names_binding_keys_aliases_and_actions()
    {
        var xaml = "<ContentView " + Ns + " xmlns:xr=\"" + XamlNamespaces.XamlR + "\" xmlns:c=\"" + XamlNamespaces.Controls + "\">" +
                   "<VerticalStackLayout x:Name=\"root\">" +
                   "<Label Text=\"{Binding Values[title]}\" />" +
                   "<c:rating Value=\"{Binding Values[stars]}\"><c:rating.Items /></c:rating>" +
                   "<Button xr:Action.Name=\"device.camera\" xr:Action.Optimistic=\"local.inc\" />" +
                   "<Button Command=\"{Binding Actions[nav:push]}\" />" +
                   "</VerticalStackLayout></ContentView>";
        var model = new XamlDocumentModel(xaml);

        Assert.Equal(["root"], model.ElementNames());
        Assert.Equal(["title", "stars"], model.BindingKeys());
        Assert.Equal(["rating"], model.UsedControlAliases());
        Assert.Equal(["device.camera", "local.inc", "nav.push"], model.UsedActions());
    }

    [Fact]
    public void Display_names_use_prefixes()
    {
        var model = new XamlDocumentModel("<ContentView xmlns=\"" + XamlNamespaces.Maui + "\" xmlns:c=\"" + XamlNamespaces.Controls + "\"><c:rating /></ContentView>");

        Assert.Equal("c:rating", XamlDocumentModel.DisplayName(model.Root!.Elements().Single()));
        Assert.Equal("xr:Action.Name", XamlDocumentModel.DisplayName(XName.Get("Action.Name", XamlNamespaces.XamlR)));
        Assert.Equal("Text", XamlDocumentModel.DisplayName(XName.Get("Text")));
    }

    private static XamlSanitizerOptions WithRating() => XamlSanitizerOptions.CreateDefault().AddControl(new XamlControlDescriptor { Alias = "rating" });
}
