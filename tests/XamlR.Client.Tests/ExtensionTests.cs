using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Controls;
using XamlR.Client.Rendering;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;
using XamlR.Sample.Controls;

namespace XamlR.Client.Tests;

/// <summary>Startup compatibility, resource packs, and control descriptors and packs (ARCHITECTURE §6–§8).</summary>
public class ExtensionTests
{
    private const string ResourceXaml =
        "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\">" +
        "<Color x:Key=\"Brand\">#512BD4</Color>" +
        "<Style x:Key=\"TitleStyle\" TargetType=\"Label\"><Setter Property=\"FontSize\" Value=\"22\" /></Style>" +
        "</ResourceDictionary>";

    // ----- Control descriptors and packs -----

    [Fact]
    public void Descriptor_attributes_and_property_elements_are_allowed_only_where_declared()
    {
        var loader = LoaderWith(
            ControlRegistration.Create<RatingView>("rating", d => d.Attributes("StarSize")),
            ControlRegistration.Create<XamlRBadge>("badge"));

        Assert.True(loader.Load(Xaml.Screen("<c:rating x:Name=\"r\" StarSize=\"30\" Value=\"3\" />")).Success);
        Assert.False(loader.Load(Xaml.Screen("<c:badge StarSize=\"30\" />")).Success);
        Assert.False(loader.Load(Xaml.Screen("<Label StarSize=\"30\" />")).Success);
        Assert.False(loader.Load(Xaml.Screen("<c:rating Clicked=\"Evil\" />")).Success);
        Assert.False(loader.Load(Xaml.Screen("<c:rating><c:rating.Secret /></c:rating>")).Success);
    }

    [Fact]
    public void Vendor_style_grid_with_property_elements_and_dashed_aliases_loads()
    {
        var loader = LoaderWith(
            ControlRegistration.Create<DataTable>("datatable", d => d.PropertyElements("Columns")),
            ControlRegistration.Create<DataTableColumn>("datatable-column", d => d.Attributes("Field")));

        var result = loader.Load(Xaml.Screen(
            "<c:datatable x:Name=\"t\" ItemsSource=\"{Binding Values[items]}\"><c:datatable.Columns>" +
            "<c:datatable-column Title=\"Name\" Field=\"name\" Width=\"2*\" /><c:datatable-column Title=\"Qty\" Field=\"qty\" Width=\"Auto\" />" +
            "</c:datatable.Columns></c:datatable>"));
        Assert.True(result.Success, result.Error);

        var vm = new DynamicViewModel("s", RenderMode.Static, (_, _, _) => Task.CompletedTask);
        vm.Values["items"] = new List<object?> { new Dictionary<string, object?> { ["name"] = "Tea", ["qty"] = 2 } };
        result.View.BindingContext = vm;

        var table = Assert.IsType<DataTable>(result.View.FindByName("t"));
        Assert.Equal(["Name", "Qty"], table.Columns.Select(c => c.Title));
        Assert.Equal(new GridLength(2, GridUnitType.Star), table.Columns[0].Width);
        Assert.Equal("qty", table.Columns[1].Field);
        var labels = ((Grid)table.Content).Children.OfType<Label>().Select(l => l.Text).ToList();
        Assert.Equal(["Name", "Qty", "Tea", "2"], labels);
    }

    [Fact]
    public async Task Control_pack_registers_its_attributed_controls_and_announces_them_in_hello()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseXamlR(o => o.BaseAddress = new Uri("https://x"))
            .AddBuiltInControls()
            .AddControlPack<SampleControlPack>();
        await using var provider = builder.Services.BuildServiceProvider();
        var registry = provider.GetRequiredService<ControlRegistry>();

        Assert.Equal(["badge", "card", "datatable", "datatable-column", "field", "rating"], registry.Aliases);
        Assert.Equal(["datatable", "datatable-column", "rating"], registry.Registrations.Where(r => r.Pack == "sample").Select(r => r.Alias));

        // There is no manifest file: descriptors come from [XamlRControl] and the bindable properties.
        Assert.True(registry.TryGet("rating", out var rating));
        Assert.Equal(("Input", "Star rating with two-way Value."), (rating.Descriptor.Category, rating.Descriptor.Description));
        Assert.Contains("StarSize", rating.Descriptor.Attributes);
        Assert.True(registry.TryGet("datatable", out var table));
        Assert.Equal(["Columns"], table.Descriptor.PropertyElements);
        Assert.True(registry.TryGet("datatable-column", out var column));
        Assert.Contains("Field", column.Descriptor.Attributes);
        var exported = JsonNode.Parse(registry.ExportManifestJson(SampleControlPack.PackName, SampleControlPack.PackVersion, SampleControlPack.PackName))!;
        Assert.Equal(3, exported["controls"]!.AsArray().Count);

        var hello = provider.GetRequiredService<UiHost>().CreateHello();
        Assert.Contains("datatable-column", hello.SupportedControls);
        Assert.Contains(hello.Controls, d => d.Alias == "rating" && d.Attributes.Contains("StarSize"));
    }

    [Fact]
    public void Exported_manifests_round_trip_through_the_protocol_sanitizer()
    {
        var registry = new ControlRegistry([ControlRegistration.Create<RatingView>("rating", d => d.Attributes("StarSize").UrlAttributes("BadgeImage"))]);
        var manifest = registry.ExportManifest("p", "2.0.0");

        var options = XamlSanitizerOptions.CreateDefault().AddManifest(manifest);
        var sanitizer = new XamlSanitizer(options);
        Assert.True(sanitizer.Sanitize(Xaml.Screen("<c:rating StarSize=\"10\" BadgeImage=\"https://cdn.example.com/b.png\" />")).IsSafe);
        Assert.False(sanitizer.Sanitize(Xaml.Screen("<c:rating BadgeImage=\"http://tracker.example/b.png\" />")).IsSafe);
    }

    [Fact]
    public void Descriptor_builder_rejects_bad_names()
    {
        Assert.Throws<ArgumentException>(() => ControlRegistration.Create<RatingView>("rating", d => d.Attributes("bad name")));
        Assert.Throws<ArgumentException>(() => ControlRegistration.Create<RatingView>("rating", d => d.Attributes("x:Code")));
        Assert.Throws<ArgumentException>(() => ControlRegistration.Create<RatingView>("-rating"));
    }

    // ----- Resource packs -----

    [Fact]
    public async Task Resource_pack_from_hello_is_applied_cached_and_announced()
    {
        await using var harness = new HostHarness();
        harness.Http.OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "s1" }, new ResourcePack { Version = "v1", Xaml = ResourceXaml }] : null;
        harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1)];
        var surface = new FakeSurface("login");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        Assert.Equal("v1", harness.Host.ResourcePackVersion);
        Assert.True(harness.Host.Resources!.ContainsKey("Brand"));
        Assert.IsType<Style>(harness.Host.Resources["TitleStyle"]);
        Assert.Equal("v1", harness.ResourceCache.Stored?.Version);
        Assert.Equal("v1", harness.Host.CreateHello().ResourcePackVersion);
    }

    [Fact]
    public async Task Cached_pack_is_applied_before_the_first_hello()
    {
        await using var harness = new HostHarness();
        harness.ResourceCache.Stored = new ResourcePack { Version = "cached", Xaml = ResourceXaml };
        string? announced = null;
        harness.Http.OnSend = m =>
        {
            if (m is ClientHello hello)
            {
                announced = hello.ResourcePackVersion;
                return [new HelloAck { SessionId = "s1" }];
            }

            return null;
        };

        await harness.Host.StartAsync();

        Assert.Equal("cached", announced);
        Assert.True(harness.Host.Resources!.ContainsKey("Brand"));
        Assert.Equal(0, harness.ResourceCache.SaveCount);
    }

    [Fact]
    public async Task Malicious_or_broken_packs_are_ignored_and_the_previous_one_stays()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, new ResourcePack { Version = "v1", Xaml = ResourceXaml });

        await harness.ApplyAsync(
            new ResourcePack { Version = "v2", Xaml = ResourceXaml.Replace("<Color", "<x:Code>bad</x:Code><Color", StringComparison.Ordinal) },
            new ResourcePack { Version = "v3", Xaml = Xaml.Screen("<Label />") },
            new ResourcePack { Version = "", Xaml = ResourceXaml });

        Assert.Equal("v1", harness.Host.ResourcePackVersion);
        Assert.Equal(1, harness.ResourceCache.SaveCount);
    }

    [Fact]
    public void Resource_packs_may_contain_control_templates()
    {
        var loader = LoaderWith();
        var xaml = ResourceXaml.Replace("</ResourceDictionary>",
            "<ControlTemplate x:Key=\"CardTemplate\"><Border Padding=\"8\"><ContentPresenter /></Border></ControlTemplate></ResourceDictionary>", StringComparison.Ordinal);

        Assert.True(loader.TryLoadResources(xaml, out var dictionary, out var error), error);
        Assert.IsType<ControlTemplate>(dictionary["CardTemplate"]);
        Assert.False(loader.TryLoadResources(Xaml.Screen("<Label />"), out _, out _));
    }

    // ----- Startup compatibility -----

    [Fact]
    public async Task Update_required_blocks_screens_and_opens_the_store_through_openUrl_rules()
    {
        // The store is not the server's host, so it has to be on the openUrl allow-list.
        await using var harness = new HostHarness(configure: o => o.AllowedUrlHosts.Add("store.example.com"));
        harness.Http.OnSend = m => m is ClientHello
            ? [new HelloAck { SessionId = "s1", Compatibility = AppCompatibility.UpdateRequired, Message = "Please update", UpdateUrl = "https://store.example.com/app" }]
            : null;
        var surface = new FakeSurface("login");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.Content is UpdateRequiredView);

        Assert.Empty(harness.Http.ScreenRequests);
        Assert.Equal(AppCompatibility.UpdateRequired, harness.Host.Compatibility);
        var labels = ((Layout)((ContentView)surface.Content!).Content).Children.OfType<Label>().Select(l => l.Text);
        Assert.Contains("Please update", labels);

        var button = ((Layout)((ContentView)surface.Content!).Content).Children.OfType<Button>().Single();
        button.SendClicked();
        await Wait.UntilAsync(() => harness.Device.Calls.Count == 1);
        Assert.Equal("open:https://store.example.com/app", harness.Device.Calls[0]);

        // Attaching again (e.g. another page) still shows the update page and loads nothing.
        var other = new FakeSurface("cart");
        await harness.Host.AttachAsync(other);
        Assert.IsType<UpdateRequiredView>(other.Content);
        Assert.Empty(harness.Http.ScreenRequests);
    }

    [Fact]
    public async Task Insecure_update_url_gets_no_working_button()
    {
        await using var harness = new HostHarness();
        harness.Http.OnSend = m => m is ClientHello
            ? [new HelloAck { SessionId = "s1", Compatibility = AppCompatibility.UpdateRequired, UpdateUrl = "http://store.example.com/app" }]
            : null;
        var surface = new FakeSurface("login");
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.Content is UpdateRequiredView);

        ((Layout)((ContentView)surface.Content!).Content).Children.OfType<Button>().Single().SendClicked();
        await Task.Delay(100);

        Assert.Empty(harness.Device.Calls);
    }

    [Fact]
    public async Task Update_required_error_switches_to_the_update_page()
    {
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (_, _) => [new ErrorMessage { Code = ErrorCodes.UpdateRequired, Message = "Too old" }];
        var surface = new FakeSurface("cart");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.Content is UpdateRequiredView);

        Assert.Equal(AppCompatibility.UpdateRequired, harness.Host.Compatibility);
    }

    [Fact]
    public async Task Update_recommended_raises_UpdateAvailable_on_the_client_facade_and_screens_still_load()
    {
        await using var harness = new HostHarness();
        var client = new XamlRClient(harness.Host);
        XamlRUpdateEventArgs? raised = null;
        client.UpdateAvailable += (_, e) => raised = e;
        harness.Http.OnSend = m => m is ClientHello
            ? [new HelloAck { SessionId = "s1", Compatibility = AppCompatibility.UpdateRecommended, LatestAppVersion = "2.0.0", UpdateUrl = "https://store.example.com/app" }]
            : null;
        harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1)];
        var surface = new FakeSurface("login");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        Assert.Equal(AppCompatibility.UpdateRecommended, raised?.Compatibility);
        Assert.Equal("2.0.0", raised?.LatestAppVersion);
        Assert.Equal(AppCompatibility.UpdateRecommended, client.Compatibility);
    }

    [Fact]
    public void Hello_announces_dialect_and_maui_versions()
    {
        var hello = new HostHarness().Host.CreateHello();
        Assert.Equal(XamlDialect.Version, hello.DialectVersion);
        Assert.False(string.IsNullOrEmpty(hello.MauiVersion));
        Assert.StartsWith("10.", hello.MauiVersion, StringComparison.Ordinal);
    }

    private static XamlLoader LoaderWith(params ControlRegistration[] registrations) =>
        new(new ControlRegistry(registrations), new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);

    private static string RepoRoot()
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
