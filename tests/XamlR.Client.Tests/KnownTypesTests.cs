using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Controls;
using XamlR.Client.Rendering;

namespace XamlR.Client.Tests;

/// <summary>The types of a screen written by their exact names (ARCHITECTURE §36) build what they built before.</summary>
public class KnownTypesTests
{
    private const string Controls = "clr-namespace:Microsoft.Maui.Controls;assembly=Microsoft.Maui.Controls";
    private const string Shapes = "clr-namespace:Microsoft.Maui.Controls.Shapes;assembly=Microsoft.Maui.Controls";

    private static XamlLoader Loader() =>
        new(new ControlRegistry([ControlRegistration.Create<XamlRCard>("card")]), new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);

    private static XElement Rewritten(string body)
    {
        var loader = Loader();
        var sanitized = loader.Sanitizer.Sanitize(Xaml.Screen(body));
        Assert.True(sanitized.IsSafe, sanitized.ToString());
        return XDocument.Parse(loader.Rewrite(sanitized.Xaml!)).Root!;
    }

    [Fact]
    public void Elements_and_their_property_elements_get_the_exact_namespace_and_the_root_keeps_its_own()
    {
        var root = Rewritten("<Border><Border.StrokeShape><RoundRectangle CornerRadius=\"8\" /></Border.StrokeShape><Label /></Border>");

        Assert.Equal(Protocol.Xaml.XamlNamespaces.Maui, root.Name.NamespaceName);
        var border = root.Element(XName.Get("Border", Controls));
        Assert.NotNull(border);
        Assert.NotNull(border.Element(XName.Get("Border.StrokeShape", Controls))?.Element(XName.Get("RoundRectangle", Shapes)));
        Assert.NotNull(border.Element(XName.Get("Label", Controls)));
    }

    [Fact]
    public void What_the_inflater_knows_by_the_maui_namespace_itself_stays_in_it()
    {
        var root = Rewritten("<ContentView><ContentView.Resources><Style x:Key=\"s\" TargetType=\"Label\"><Setter Property=\"FontSize\" Value=\"9\" /></Style></ContentView.Resources></ContentView>");

        Assert.Single(root.Descendants(XName.Get("Style", Protocol.Xaml.XamlNamespaces.Maui)));
        Assert.Single(root.Descendants(XName.Get("Setter", Protocol.Xaml.XamlNamespaces.Maui)));
    }

    [Fact]
    public void A_template_makes_the_same_views_with_live_bindings()
    {
        var result = Loader().Load(Xaml.Screen(
            """
            <CollectionView x:Name="list">
              <CollectionView.ItemTemplate>
                <DataTemplate>
                  <Grid ColumnDefinitions="Auto,*">
                    <Grid.GestureRecognizers><TapGestureRecognizer CommandParameter="{Binding [id]}" /></Grid.GestureRecognizers>
                    <Label Text="{Binding [name], StringFormat='- {0}'}" />
                    <VerticalStackLayout Grid.Column="1" IsVisible="{Binding [open]}"><Label Text="{Binding [note], TargetNullValue='none'}" /></VerticalStackLayout>
                  </Grid>
                </DataTemplate>
              </CollectionView.ItemTemplate>
            </CollectionView>
            """));
        Assert.True(result.Success, result.Error);
        var template = Assert.IsType<CollectionView>(result.View.FindByName("list")).ItemTemplate;

        var row = Assert.IsType<Grid>(template.CreateContent());
        row.BindingContext = new Dictionary<string, object?> { ["id"] = 7, ["name"] = "Tea", ["open"] = false, ["note"] = null };

        Assert.Equal("- Tea", Assert.IsType<Label>(row.Children[0]).Text);
        var side = Assert.IsType<VerticalStackLayout>(row.Children[1]);
        Assert.Equal(1, Grid.GetColumn(side));
        Assert.False(side.IsVisible);
        Assert.Equal("none", Assert.IsType<Label>(side.Children[0]).Text);
        Assert.Equal(7, Assert.IsType<TapGestureRecognizer>(row.GestureRecognizers[0]).CommandParameter);

        row.BindingContext = new Dictionary<string, object?> { ["id"] = 8, ["name"] = "Coffee", ["open"] = true, ["note"] = "hot" };
        Assert.Equal("- Coffee", ((Label)row.Children[0]).Text);
        Assert.True(side.IsVisible);
        Assert.NotSame(row, template.CreateContent());
    }

    [Fact]
    public void Implicit_styles_still_find_their_elements()
    {
        var result = Loader().Load(Xaml.Screen("<ContentView><ContentView.Resources><Style TargetType=\"Label\"><Setter Property=\"FontSize\" Value=\"31\" /></Style></ContentView.Resources><Label x:Name=\"text\" /></ContentView>"));

        Assert.True(result.Success, result.Error);
        Assert.Equal(31, Assert.IsType<Label>(result.View.FindByName("text")).FontSize);
    }
}
