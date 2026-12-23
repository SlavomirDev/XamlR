using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Controls;
using XamlR.Client.Rendering;

namespace XamlR.Client.Tests;

public class XamlLoaderTests
{
    public static TheoryData<string, string> MaliciousXaml => new()
    {
        { "x:Code", Xaml.Screen("<x:Code><![CDATA[ System.IO.File.Delete(\"/\"); ]]></x:Code>") },
        { "clr-namespace", $"<ContentView {Xaml.Header} xmlns:sys=\"clr-namespace:System;assembly=System.Runtime\"><sys:String>x</sys:String></ContentView>" },
        { "clr-namespace object provider", $"<ContentView {Xaml.Header} xmlns:io=\"clr-namespace:System.IO;assembly=System.Runtime\"><io:FileInfo /></ContentView>" },
        { "x:Static", Xaml.Screen("<Label Text=\"{x:Static System.Environment.MachineName}\" />") },
        { "x:Type", Xaml.Screen("<Label Text=\"{x:Type Button}\" />") },
        { "x:Reference", Xaml.Screen("<Label x:Name=\"a\" BindingContext=\"{x:Reference a}\" />") },
        { "x:Class", $"<ContentView {Xaml.Header} x:Class=\"Evil.Page\" />" },
        { "x:FactoryMethod", Xaml.Screen("<Label x:FactoryMethod=\"Create\" />") },
        { "x:Arguments", Xaml.Screen("<Label><x:Arguments><x:String>a</x:String></x:Arguments></Label>") },
        { "event handler", Xaml.Screen("<Button Text=\"Pay\" Clicked=\"OnPay\" />") },
        { "WebView", Xaml.Screen("<WebView Source=\"https://example.com\" />") },
        { "http image", Xaml.Screen("<Image Source=\"http://tracker.example/pixel.png\" />") },
        { "file image", Xaml.Screen("<Image Source=\"file:///data/secret.png\" />") },
        { "bound image source", Xaml.Screen("<Image Source=\"{Binding Values[img]}\" />") },
        { "DTD entity", "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]>" + Xaml.Screen("<Label Text=\"&e;\" />") },
        { "processing instruction", "<?xml-stylesheet href=\"x\"?>" + Xaml.Screen("<Label />") },
        { "unregistered control", Xaml.Screen("<c:evil />") },
        { "foreign namespace", $"<ContentView {Xaml.Header} xmlns:w=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><w:ObjectDataProvider /></ContentView>" },
        { "wrong root", $"<Grid {Xaml.Header} />" },
        { "unknown markup", Xaml.Screen("<Label Text=\"{OnPlatformEvil Android=1}\" />") },
        { "malformed", "<ContentView" },
        { "empty", "" },
    };

    [Theory]
    [MemberData(nameof(MaliciousXaml))]
    public void Malicious_xaml_is_rejected_without_throwing(string name, string xaml)
    {
        var loader = CreateLoader();

        var result = loader.Load(xaml);

        Assert.False(result.Success, name);
        Assert.Null(result.View);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void Too_large_xaml_is_rejected()
    {
        var body = string.Concat(Enumerable.Repeat("<Label Text=\"padding padding padding\" />", 20000));
        Assert.False(CreateLoader().Load(Xaml.Screen(body)).Success);
    }

    [Fact]
    public void Valid_xaml_loads_into_a_content_view()
    {
        var result = CreateLoader().Load(Xaml.Screen(
            "<Grid RowDefinitions=\"Auto,*\"><Label x:Name=\"title\" Text=\"Hi\" TextColor=\"#FF0000\" FontSize=\"18\" />" +
            "<Image Grid.Row=\"1\" Source=\"https://cdn.example.com/a.png\" /><Image Source=\"logo.png\" /></Grid>"));

        Assert.True(result.Success, result.Error);
        var title = Assert.IsType<Label>(result.View.FindByName("title"));
        Assert.Equal("Hi", title.Text);
    }

    [Fact]
    public void Registered_aliases_are_rewritten_to_clr_types()
    {
        var registry = new ControlRegistry([ControlRegistration.Create<XamlRCard>("card"), ControlRegistration.Create<XamlRBadge>("badge")]);
        var loader = new XamlLoader(registry, new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);
        var sanitized = loader.Sanitizer.Sanitize(Xaml.Screen("<c:card x:Name=\"k\" Title=\"Order\"><c:badge Text=\"3\" /></c:card>"));
        Assert.True(sanitized.IsSafe, sanitized.ToString());

        var rewrittenText = loader.Rewrite(sanitized.Xaml!);
        var rewritten = XDocument.Parse(rewrittenText);

        XNamespace clr = "clr-namespace:XamlR.Client.Controls;assembly=XamlR.Client";
        Assert.True(rewritten.Root!.Element(clr + nameof(XamlRCard)) is not null, rewrittenText);
        Assert.Single(rewritten.Descendants(clr + nameof(XamlRBadge)));
        Assert.DoesNotContain(rewritten.Root.Attributes(), a => a.Value == Protocol.Xaml.XamlNamespaces.Controls);

        var result = loader.Load(Xaml.Screen("<c:card x:Name=\"k\" Title=\"Order\"><c:badge Text=\"3\" /></c:card>"));
        Assert.True(result.Success, result.Error);
        var card = Assert.IsType<XamlRCard>(result.View.FindByName("k"));
        Assert.Equal("Order", card.Title);
        Assert.IsType<XamlRBadge>(card.Body);
    }

    [Fact]
    public void Tx_namespace_is_rewritten_and_attached_properties_load()
    {
        var loader = CreateLoader();
        var xaml = Xaml.Screen("<Button x:Name=\"b\" Text=\"+\" xr:Action.Name=\"cart.setQty\" xr:Action.Parameter=\"qty1\" xr:Action.Debounce=\"300\" xr:Action.Optimistic=\"local.inc\" xr:Action.OptimisticParameter=\"qty1,1\" />");

        var rewritten = loader.Rewrite(loader.Sanitizer.Sanitize(xaml).Xaml!);
        Assert.Contains(XamlLoader.XamlRClrNamespace, rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain(Protocol.Xaml.XamlNamespaces.XamlR + "\"", rewritten, StringComparison.Ordinal);

        var result = loader.Load(xaml);
        Assert.True(result.Success, result.Error);
        var button = (Button)result.View.FindByName("b");
        Assert.Equal("cart.setQty", Client.Xaml.Action.GetName(button));
        Assert.Equal("qty1", Client.Xaml.Action.GetParameter(button));
        Assert.Equal(300, Client.Xaml.Action.GetDebounce(button));
        Assert.Equal("local.inc", Client.Xaml.Action.GetOptimistic(button));
        Assert.Equal("qty1,1", Client.Xaml.Action.GetOptimisticParameter(button));
    }

    [Fact]
    public void Generated_prefixes_never_retarget_prefixes_declared_by_the_document()
    {
        var registry = new ControlRegistry([ControlRegistration.Create<XamlRCard>("card")]);
        var loader = new XamlLoader(registry, new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);
        const string Maui = "http://schemas.microsoft.com/dotnet/2021/maui";

        // The document binds the rewriter's preferred prefixes (tnc0, tnx, tnc0_1) to the MAUI namespace. The sanitizer
        // validated "{tnc0:Binding}" and "{tnx:Binding}" against that mapping, so the rewriter must not re-point them.
        var xaml = $"<ContentView {Xaml.Header} xmlns:tnc0=\"{Maui}\" xmlns:tnx=\"{Maui}\" xmlns:tnc0_1=\"{Maui}\">" +
            "<c:card x:Name=\"k\" Title=\"{tnc0:Binding Values[t]}\"><tnx:Label x:Name=\"l\" Text=\"{tnx:Binding Values[n]}\" " +
            "xr:Action.Name=\"cart.go\" /></c:card></ContentView>";
        var sanitized = loader.Sanitizer.Sanitize(xaml);
        Assert.True(sanitized.IsSafe, sanitized.ToString());

        var rewritten = XDocument.Parse(loader.Rewrite(sanitized.Xaml!));
        var root = rewritten.Root!;
        foreach (var prefix in new[] { "tnc0", "tnx", "tnc0_1" })
        {
            Assert.Equal(Maui, root.GetNamespaceOfPrefix(prefix)?.NamespaceName);
        }

        var declared = root.Attributes().Where(a => a.IsNamespaceDeclaration).ToDictionary(a => a.Name.LocalName, a => a.Value);
        Assert.Contains(declared, d => d.Value == XamlLoader.XamlRClrNamespace && d.Key.StartsWith("tnx", StringComparison.Ordinal) && d.Key != "tnx");
        Assert.Contains(declared, d => d.Value.StartsWith("clr-namespace:XamlR.Client.Controls", StringComparison.Ordinal) && d.Key is not ("tnc0" or "tnc0_1"));

        var result = loader.Load(xaml);
        Assert.True(result.Success, result.Error);
        Assert.IsType<Label>(result.View.FindByName("l"));
    }

    [Fact]
    public void Cached_xaml_is_sanitized_again_before_loading()
    {
        var loader = CreateLoader();

        // ClassId is a real MAUI property but not on the allow-list: LoadSanitized would load it, LoadCached must not.
        var planted = Xaml.Screen("<Label x:Name=\"evil\" Text=\"x\" ClassId=\"planted\" />");
        Assert.True(loader.LoadSanitized(planted).Success);

        var result = loader.LoadCached(planted);
        Assert.False(result.Success);
        Assert.Contains(result.Violations, v => v.Rule == "attribute");
        Assert.False(loader.LoadCached(Xaml.Screen("<Label Text=\"{x:Static System.Environment.MachineName}\" />")).Success);
        Assert.False(loader.LoadCached(null).Success);

        var ok = loader.LoadCached(Xaml.Screen("<Label x:Name=\"fine\" Text=\"x\" />"));
        Assert.True(ok.Success, ok.Error);
    }

    [Fact]
    public void Unregistered_alias_is_rejected_even_if_the_type_exists()
    {
        Assert.False(CreateLoader().Load(Xaml.Screen("<c:card Title=\"x\" />")).Success);
    }

    [Fact]
    public void Control_registration_validates_alias_and_type()
    {
        Assert.Throws<ArgumentException>(() => ControlRegistration.Create<XamlRCard>("1bad"));
        Assert.Throws<ArgumentException>(() => ControlRegistration.Create<XamlRCard>("has.dot"));
        Assert.Throws<ArgumentException>(() => ControlRegistration.Create<NestedControl>("nested"));
        Assert.Throws<InvalidOperationException>(() => new ControlRegistry([ControlRegistration.Create<XamlRCard>("x"), ControlRegistration.Create<XamlRBadge>("x")]));
    }

    [Fact]
    public void A_key_inside_a_template_that_nothing_defines_fails_the_load_instead_of_the_layout()
    {
        // MAUI looks such a key up only when the template is realized: without the check the screen loads and throws during layout.
        var result = CreateLoader().Load(Xaml.Screen(
            "<CollectionView><CollectionView.ItemTemplate><DataTemplate><Label Style=\"{StaticResource PackTitle}\" /></DataTemplate></CollectionView.ItemTemplate></CollectionView>"));

        Assert.False(result.Success);
        Assert.Contains("PackTitle", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_key_the_screen_defines_itself_is_not_missing()
    {
        var result = CreateLoader().Load(Xaml.Screen(
            "<ContentView.Resources><Style x:Key=\"Own\" TargetType=\"Label\"><Setter Property=\"FontSize\" Value=\"18\" /></Style></ContentView.Resources>" +
            "<CollectionView><CollectionView.ItemTemplate><DataTemplate><Label Style=\"{StaticResource Own}\" /></DataTemplate></CollectionView.ItemTemplate></CollectionView>"));

        Assert.True(result.Success, result.Error);
    }

    [Theory]
    [InlineData("<Label Style=\"{StaticResource A}\" />", "A")]
    [InlineData("<Label Style=\"{StaticResource Key=A}\" />", "A")]
    [InlineData("<Label Text=\"{Binding Values[x], FallbackValue={StaticResource A}}\" TextColor=\"{StaticResource B}\" />", "A,B")]
    [InlineData("<Label Style=\"{StaticResource A}\" /><Label Style=\"{StaticResource A}\" />", "A")]
    [InlineData("<Label Style=\"{DynamicResource A}\" Text=\"StaticResource\" />", "")]
    public void Missing_resources_are_the_static_keys_nothing_defines(string body, string expected)
    {
        Assert.Equal(expected, string.Join(",", XamlLoader.MissingResources(Xaml.Screen(body))));
    }

    private static XamlLoader CreateLoader() => new(new ControlRegistry([]), new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);

    public sealed class NestedControl : ContentView
    {
    }
}
