using System.Xml.Linq;
using XamlR.Designer.Components;
using XamlR.Designer.Model;
using XamlR.Protocol.Authoring;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Tests;

public class AuthoringModelTests
{
    private const string Plain =
        "<ContentView xmlns=\"" + XamlNamespaces.Maui + "\" xmlns:x=\"" + XamlNamespaces.Xaml2009 + "\">\n" +
        "  <VerticalStackLayout>\n" +
        "    <Label x:Name=\"total\" Text=\"{Binding Values[sum]}\" />\n" +
        "  </VerticalStackLayout>\n" +
        "</ContentView>";

    [Fact]
    public void Meta_is_written_to_the_root_and_compiles()
    {
        var model = new XamlDocumentModel(Plain);

        AuthoringModel.SetMeta(model, "Title", "Machine info");
        AuthoringModel.SetMeta(model, "RenderMode", "InteractiveClient");
        AuthoringModel.SetMeta(model, "Platforms", "Android,iOS");

        Assert.Contains("xmlns:xr=\"" + XamlNamespaces.XamlR + "\"", model.Text, StringComparison.Ordinal);
        var meta = AuthoringXaml.ReadMeta(model.Text);
        Assert.Equal("Machine info", meta.Title);
        Assert.Equal(XamlR.Protocol.RenderMode.InteractiveClient, meta.RenderMode);
        Assert.Equal(["Android", "iOS"], meta.Platforms);
        Assert.Equal("Machine info", AuthoringModel.GetMeta(model.Root!, "Title"));

        AuthoringModel.SetMeta(model, "Title", "  ");
        Assert.Null(AuthoringModel.GetMeta(model.Root!, "Title"));
    }

    [Fact]
    public void Rules_values_and_data_round_trip_through_the_xaml_and_the_compiler()
    {
        var model = new XamlDocumentModel(Plain);

        AuthoringModel.SetRules(model, [new RuleEntry(RuleKind.Calc, "sum", "Values.a + Values.b"), new RuleEntry(RuleKind.Validate, "a", "Values.a > 0", "Enter a")]);
        AuthoringModel.SetValues(model, [new ValueEntry("a", "number", "1"), new ValueEntry("b", "number", "2"), new ValueEntry("name", null, "x")]);
        AuthoringModel.SetDataSources(model, [new DataSourceEntry("videos", "videos.list", "page=1&size=20")]);

        var root = model.Root!;
        Assert.Equal(["Rules", "Values", "Data", "VerticalStackLayout"], root.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(2, AuthoringModel.GetRules(root).Count);
        Assert.Equal("Enter a", AuthoringModel.GetRules(root)[1].Message);
        Assert.Equal(new ValueEntry("a", "number", "1"), AuthoringModel.GetValues(root)[0]);
        Assert.Equal(new DataSourceEntry("videos", "videos.list", "page=1&size=20"), AuthoringModel.GetDataSources(root).Single());

        var compiled = AuthoringXaml.Compile(model.Text);
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        Assert.Equal(2, compiled.Rules.Count);
        Assert.Equal(1m, compiled.Values["a"].GetDecimal());
        Assert.Equal("x", compiled.Values["name"].GetString());
        var source = compiled.DataSources.Single();
        Assert.Equal(("videos", "videos.list", "20"), (source.Key, source.Name, source.Parameters["size"]));
        Assert.DoesNotContain("xr:", compiled.Xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Replacing_a_block_keeps_its_position_and_empty_removes_it()
    {
        var model = new XamlDocumentModel(Plain);
        AuthoringModel.SetValues(model, [new ValueEntry("a", null, "1")]);
        AuthoringModel.SetRules(model, [new RuleEntry(RuleKind.Calc, "sum", "1")]);

        Assert.Equal(["Rules", "Values", "VerticalStackLayout"], model.Root!.Elements().Select(e => e.Name.LocalName));

        AuthoringModel.SetValues(model, [new ValueEntry("a", null, "2")]);
        Assert.Equal("2", AuthoringModel.GetValues(model.Root!).Single().Value);

        AuthoringModel.SetRules(model, []);
        AuthoringModel.SetValues(model, []);
        Assert.Equal(["VerticalStackLayout"], model.Root!.Elements().Select(e => e.Name.LocalName));
    }

    [Fact]
    public void Inline_rules_are_listed_with_their_elements()
    {
        var xaml = Plain.Replace("<Label ", "<Label xmlns:xr=\"" + XamlNamespaces.XamlR + "\" xr:Rule.Visible=\"Values.sum > 0\" ", StringComparison.Ordinal);

        var rule = Assert.Single(AuthoringModel.GetInlineRules(new XamlDocumentModel(xaml).Root!));

        Assert.Equal((RuleKind.Visible, "Values.sum > 0", "Label"), (rule.Kind, rule.Expression, rule.Element.Name.LocalName));
    }

    [Fact]
    public void New_screen_xaml_carries_the_title_and_is_valid()
    {
        var xaml = AuthoringModel.NewScreenXaml("Machine info");

        Assert.Equal("Machine info", AuthoringXaml.ReadMeta(xaml).Title);
        Assert.True(XamlLinter.ValidateAuthoring(xaml).IsValid);
        Assert.Null(AuthoringXaml.ReadMeta(AuthoringModel.NewScreenXaml(null)).Title);
    }

    [Theory]
    [InlineData("HomePage", "home", "Home")]
    [InlineData("MachineInfoPage", "machine-info", "Machine info")]
    [InlineData("Settings/ProfileScreen", "settings/profile", "Profile")]
    [InlineData("Machine info", "machine-info", "Machine info")]
    public void Name_to_id_and_default_title(string name, string id, string title)
    {
        Assert.Equal(id, ScreenIds.FromName(name));
        Assert.True(ScreenIds.IsValid(id));
        Assert.Equal(title, NewScreenDialog.Humanize(id));
    }

    [Fact]
    public void Authoring_elements_are_not_content()
    {
        var model = new XamlDocumentModel(AuthoringModel.NewScreenXaml("x"));
        var values = model.Root!.Element(AuthoringModel.Tx("Values"))!;

        Assert.True(AuthoringModel.IsAuthoringElement(values));
        Assert.False(AuthoringModel.IsContentElement(values));
        Assert.Single(model.Root.Elements(), AuthoringModel.IsContentElement);
    }
}
