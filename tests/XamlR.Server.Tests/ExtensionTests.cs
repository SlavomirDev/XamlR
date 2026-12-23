using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using XamlR.Protocol;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Protocol.Authoring;
using XamlR.Server.Storage;
using XamlR.Server.Tests.Screens;

namespace XamlR.Server.Tests
{
    /// <summary>App-version compatibility and XAML dialect (ARCHITECTURE §6).</summary>
    public sealed class CompatibilityTests
    {
        private static SampleAppFactory Create() => new()
        {
            Configure = o =>
            {
                o.Compatibility.MinAppVersion = "1.0";
                o.Compatibility.LatestAppVersion = "1.5";
                o.Compatibility.UpdateUrl = "https://example.com/store";
                o.Compatibility.Message = "Please update.";
                o.Compatibility.Platforms["iOS"] = new XamlRAppVersionRule { MinAppVersion = "1.2" };
            },
        };

        [Fact]
        public async Task Hello_reports_compatibility_and_old_apps_get_update_required()
        {
            await using var factory = Create();

            using var old = factory.CreateTnClient();
            var ack = (await old.HelloAsync(h => { h.AppVersion = "0.9"; h.Platform = "Android"; })).OfType<HelloAck>().Single();
            Assert.Equal(AppCompatibility.UpdateRequired, ack.Compatibility);
            Assert.Equal("1.0", ack.MinAppVersion);
            Assert.Equal("https://example.com/store", ack.UpdateUrl);
            Assert.Equal("Please update.", ack.Message);
            var screen = Assert.IsType<ErrorMessage>(Assert.Single(await old.ScreenAsync("login")));
            Assert.Equal(ErrorCodes.UpdateRequired, screen.Code);
            Assert.Equal(ErrorCodes.UpdateRequired, Assert.IsType<ErrorMessage>(Assert.Single(await old.EventAsync("login", "auth.login"))).Code);

            using var recommended = factory.CreateTnClient();
            var ack2 = (await recommended.HelloAsync(h => { h.AppVersion = "1.1"; h.Platform = "Android"; })).OfType<HelloAck>().Single();
            Assert.Equal(AppCompatibility.UpdateRecommended, ack2.Compatibility);
            Assert.IsType<ShowScreen>(Assert.Single(await recommended.ScreenAsync("login")));

            using var ios = factory.CreateTnClient();
            var ack3 = (await ios.HelloAsync(h => { h.AppVersion = "1.1"; h.Platform = "iOS"; })).OfType<HelloAck>().Single();
            Assert.Equal(AppCompatibility.UpdateRequired, ack3.Compatibility);
            Assert.Equal("1.2", ack3.MinAppVersion);

            using var current = factory.CreateTnClient();
            var ack4 = (await current.HelloAsync(h => h.AppVersion = "2.0")).OfType<HelloAck>().Single();
            Assert.Equal(AppCompatibility.Compatible, ack4.Compatibility);
            Assert.Null(ack4.Message);
        }

        [Fact]
        public async Task A_client_with_an_incompatible_dialect_gets_fallbacks_or_unsupported()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            var ack = (await client.HelloAsync(h => h.DialectVersion = "2.0")).OfType<HelloAck>().Single();
            Assert.Equal("2.0", ack.DialectVersion);

            Assert.Equal(ErrorCodes.Unsupported, Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("tree"))).Code);
            Assert.Contains("Enter the code manually", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("scan"))).Xaml, StringComparison.Ordinal);

            using var newer = app.CreateClient();
            var ack2 = (await newer.HelloAsync(h => h.DialectVersion = "1.5")).OfType<HelloAck>().Single();
            Assert.Equal(XamlDialect.Version, ack2.DialectVersion);
            Assert.IsType<ShowScreen>(Assert.Single(await newer.ScreenAsync("tree")));
        }
    }

    /// <summary>Resource packs (ARCHITECTURE §7).</summary>
    public sealed class ResourcePackTests(SampleAppFactory factory) : IClassFixture<SampleAppFactory>
    {
        [Fact]
        public async Task Hello_sends_the_pack_only_when_the_client_version_differs()
        {
            using var client = factory.CreateTnClient();
            var batch = await client.HelloAsync();
            Assert.IsType<HelloAck>(batch[0]);
            var pack = Assert.IsType<ResourcePack>(Assert.Single(batch.Skip(1)));
            Assert.Equal(TemplateHash.ComputeContent(pack.Xaml), pack.Version);
            Assert.Contains("TitleLabel", pack.Xaml, StringComparison.Ordinal);
            Assert.True(new XamlSanitizer(XamlSanitizerOptions.CreateForResources()).Sanitize(pack.Xaml).IsSafe);

            using var cached = factory.CreateTnClient();
            Assert.IsType<HelloAck>(Assert.Single(await cached.HelloAsync(h => h.ResourcePackVersion = pack.Version)));

            var login = (await cached.ScreenAsync("login")).OfType<ShowScreen>().Single();
            Assert.Contains("{StaticResource TitleLabel}", login.Xaml, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Updating_the_pack_validates_and_pushes_it_to_connected_clients()
        {
            await using var isolated = new SampleAppFactory();
            using var admin = Management.Admin(isolated);

            var hub = isolated.CreateHub();
            var pushed = new ConcurrentQueue<ServerMessage>();
            hub.On<string>(XamlRConstants.HubMethods.Receive, json =>
            {
                foreach (var m in ProtocolSerializer.DeserializeBatch(json))
                {
                    pushed.Enqueue(m);
                }
            });
            await hub.StartAsync();
            await using var lifetime = hub;
            await hub.InvokeAsync("Hello", TnClient.DefaultHello());

            var bad = await admin.PutAsync("/_xamlr/admin/resources", Management.Json(new SaveScreenRequest { Xaml = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\"><WebView /></ResourceDictionary>" }, XamlRJsonContext.Default.SaveScreenRequest));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
            Assert.False((await Management.ReadAsync(bad, XamlRJsonContext.Default.ValidationReport)).IsValid);

            const string xaml = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\"><Color x:Key=\"Brand\">#FF0000</Color></ResourceDictionary>";
            var ok = await admin.PutAsync("/_xamlr/admin/resources", Management.Json(new SaveScreenRequest { Xaml = xaml }, XamlRJsonContext.Default.SaveScreenRequest));
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var updated = await Management.ReadAsync(ok, XamlRJsonContext.Default.ResourcePack);
            Assert.Equal(TemplateHash.ComputeContent(updated.Xaml), updated.Version);

            var push = await TestValues.WaitForAsync(() => pushed.OfType<ResourcePack>().FirstOrDefault(), TimeSpan.FromSeconds(5));
            Assert.Equal(updated.Version, push.Version);

            var get = await admin.GetAsync("/_xamlr/admin/resources");
            Assert.Equal(updated.Version, (await Management.ReadAsync(get, XamlRJsonContext.Default.ResourcePack)).Version);
            using var conditional = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/admin/resources");
            conditional.Headers.IfNoneMatch.Add(get.Headers.ETag!);
            Assert.Equal(HttpStatusCode.NotModified, (await admin.SendAsync(conditional)).StatusCode);

            var manifest = await Management.ReadAsync(await admin.GetAsync("/_xamlr/admin/manifest"), XamlRJsonContext.Default.DesignerManifest);
            Assert.Equal(["Brand"], manifest.ResourceKeys);
        }
    }

    /// <summary>Third-party control manifests (ARCHITECTURE §8).</summary>
    public sealed class ControlManifestTests
    {
        private static ControlManifest Pack() => new()
        {
            Name = "vendor",
            Controls =
            [
                new XamlControlDescriptor { Alias = "stars", Attributes = ["StarSize"] },
                new XamlControlDescriptor { Alias = "data-grid", PropertyElements = ["Columns"] },
                new XamlControlDescriptor { Alias = "data-grid-column", Attributes = ["Field"] },
            ],
        };

        [Fact]
        public async Task Controls_use_their_manifest_allow_lists_when_the_client_announced_them()
        {
            await using var app = await TestApp.StartAsync(configureXamlR: tn => tn.AddControlManifest(Pack()));
            using var client = app.CreateClient();
            await client.HelloAsync(h => h.SupportedControls.AddRange(["stars", "data-grid", "data-grid-column"]));

            var stars = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("vendor-stars")));
            Assert.Contains("StarSize=\"3\"", stars.Xaml, StringComparison.Ordinal);
            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("vendor-grid")));
            Assert.Equal(ErrorCodes.InvalidMarkup, Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("vendor-bad"))).Code);

            using var plain = app.CreateClient();
            await plain.HelloAsync();
            Assert.Equal(ErrorCodes.InvalidMarkup, Assert.IsType<ErrorMessage>(Assert.Single(await plain.ScreenAsync("vendor-stars"))).Code);
        }

        [Fact]
        public async Task Without_a_manifest_an_announced_control_gets_common_attributes_only()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync(h => h.SupportedControls.Add("stars"));
            Assert.Equal(ErrorCodes.InvalidMarkup, Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("vendor-stars"))).Code);
        }

        [Fact]
        public async Task The_sample_learns_the_apps_controls_from_hello_without_a_manifest_file()
        {
            await using var factory = new SampleAppFactory();
            using var admin = Management.Admin(factory);
            var before = await Management.ReadAsync(await admin.GetAsync("/_xamlr/admin/manifest"), XamlRJsonContext.Default.DesignerManifest);
            Assert.Empty(before.ControlPacks);

            using var client = factory.CreateTnClient();
            await client.HelloAsync(h =>
            {
                h.SupportedControls.Add("rating");
                h.Controls.Add(new XamlControlDescriptor { Alias = "rating", Version = "2", Attributes = ["StarSize"] });
            });

            var after = await Management.ReadAsync(await admin.GetAsync("/_xamlr/admin/manifest"), XamlRJsonContext.Default.DesignerManifest);
            var rating = Assert.Single(Assert.Single(after.ControlPacks).Controls);
            Assert.Equal(("rating", "2", "StarSize"), (rating.Alias, rating.Version, Assert.Single(rating.Attributes)));
        }
    }

    /// <summary>Management API v2 and stored screens in the sample (ARCHITECTURE §11).</summary>
    public sealed class ManagementV2Tests
    {
        private const string Promo =
            "<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\" xr:Meta.Title=\"Promo\">"
            + "<xr:Values><xr:Value Key=\"headline\" Value=\"Hello\" /></xr:Values>"
            + "<VerticalStackLayout><Label Text=\"{Binding Values[headline]}\" /></VerticalStackLayout></ContentView>";

        private static StringContent Save(string xaml, string? expectedETag = null) =>
            Management.Json(new SaveScreenRequest { Xaml = xaml, ExpectedETag = expectedETag }, XamlRJsonContext.Default.SaveScreenRequest);

        [Fact]
        public async Task Management_requires_the_api_key()
        {
            await using var factory = new SampleAppFactory();
            using var anonymous = factory.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/_xamlr/admin/manifest")).StatusCode);
            using var bearer = factory.CreateClient();
            bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "dev-designer-key");
            Assert.Equal(HttpStatusCode.OK, (await bearer.GetAsync("/_xamlr/admin/screens")).StatusCode);
        }

        [Fact]
        public async Task Manifest_lists_data_sources_root_screen_and_stored_screens()
        {
            await using var factory = new SampleAppFactory();
            using var admin = Management.Admin(factory);
            var response = await admin.GetAsync("/_xamlr/admin/manifest");
            var manifest = await Management.ReadAsync(response, XamlRJsonContext.Default.DesignerManifest);
            Assert.Equal("login", manifest.RootScreen);
            var source = Assert.Single(manifest.DataSources, d => d.Name == "catalog.items");
            Assert.Equal(["q"], source.Parameters);
            Assert.Contains("catalog", manifest.ScreenIds);
            Assert.Contains("cart.setQty", manifest.KnownActions);
            Assert.Contains("data.load", manifest.KnownActions);
            using var conditional = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/admin/manifest");
            conditional.Headers.IfNoneMatch.Add(response.Headers.ETag!);
            Assert.Equal(HttpStatusCode.NotModified, (await admin.SendAsync(conditional)).StatusCode);
        }

        [Fact]
        public async Task Screens_are_created_versioned_guarded_by_etags_served_and_deleted()
        {
            await using var factory = new SampleAppFactory();
            using var admin = Management.Admin(factory);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PutAsync("/_xamlr/admin/screens/promo", Save("<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\"><WebView /></ContentView>"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsync("/_xamlr/admin/screens/Bad Id", Save(Promo))).StatusCode);

            var created = await admin.PutAsync("/_xamlr/admin/screens/promo", Save(Promo, expectedETag: string.Empty));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var v1 = await Management.ReadAsync(created, XamlRJsonContext.Default.ScreenRecord);
            Assert.Equal(1, AuthoringXaml.ReadMeta(v1.Xaml).Version);
            Assert.Equal("designer", v1.UpdatedBy);
            Assert.Equal("\"" + v1.ETag + "\"", created.Headers.ETag!.Tag);

            Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsync("/_xamlr/admin/screens/promo", Save(Promo, expectedETag: string.Empty))).StatusCode);
            var replaced = await admin.PutAsync("/_xamlr/admin/screens/promo", Save(Promo.Replace("Promo", "Promo 2", StringComparison.Ordinal), v1.ETag));
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
            var v2 = await Management.ReadAsync(replaced, XamlRJsonContext.Default.ScreenRecord);
            Assert.Equal(2, AuthoringXaml.ReadMeta(v2.Xaml).Version);

            var stale = await admin.PutAsync("/_xamlr/admin/screens/promo", Save(Promo, v1.ETag));
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(v2.ETag, (await Management.ReadAsync(stale, XamlRJsonContext.Default.ScreenRecord)).ETag);
            using (var ifMatch = new HttpRequestMessage(HttpMethod.Put, "/_xamlr/admin/screens/promo") { Content = Save(Promo) })
            {
                ifMatch.Headers.IfMatch.Add(new EntityTagHeaderValue("\"" + v1.ETag + "\""));
                Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(ifMatch)).StatusCode);
            }

            var get = await admin.GetAsync("/_xamlr/admin/screens/promo");
            Assert.Equal(v2.ETag, (await Management.ReadAsync(get, XamlRJsonContext.Default.ScreenRecord)).ETag);
            using (var conditional = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/admin/screens/promo"))
            {
                conditional.Headers.IfNoneMatch.Add(get.Headers.ETag!);
                Assert.Equal(HttpStatusCode.NotModified, (await admin.SendAsync(conditional)).StatusCode);
            }

            var list = await Management.ReadAsync(await admin.GetAsync("/_xamlr/admin/screens"), XamlRJsonContext.Default.ListScreenSummary);
            var summary = Assert.Single(list, s => s.Id == "promo");
            Assert.Equal((2, "Promo 2"), (summary.Version, summary.Title));

            using var client = factory.CreateTnClient();
            await client.HelloAsync();
            var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("promo")));
            Assert.Equal("Promo 2", show.Title);
            Assert.Equal("Hello", TestValues.Get(show.Values, "headline"));
            Assert.DoesNotContain("xr:Meta", show.Xaml, StringComparison.Ordinal);
            Assert.DoesNotContain("xr:Values", show.Xaml, StringComparison.Ordinal);

            using (var wrongDelete = new HttpRequestMessage(HttpMethod.Delete, "/_xamlr/admin/screens/promo"))
            {
                wrongDelete.Headers.IfMatch.Add(new EntityTagHeaderValue("\"" + v1.ETag + "\""));
                Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(wrongDelete)).StatusCode);
            }

            // Deleting an existing record needs a condition (HTTP 428 otherwise); "*" deletes whatever version is stored.
            Assert.Equal((HttpStatusCode)428, (await admin.DeleteAsync("/_xamlr/admin/screens/promo")).StatusCode);
            using (var anyVersion = new HttpRequestMessage(HttpMethod.Delete, "/_xamlr/admin/screens/promo"))
            {
                anyVersion.Headers.IfMatch.Add(EntityTagHeaderValue.Any);
                Assert.Equal(HttpStatusCode.NoContent, (await admin.SendAsync(anyVersion)).StatusCode);
            }

            Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync("/_xamlr/admin/screens/promo")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/_xamlr/admin/screens/promo")).StatusCode);
            Assert.Equal(ErrorCodes.NotFound, Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("promo"))).Code);
        }

        [Fact]
        public async Task Validate_always_answers_200_with_the_report()
        {
            await using var factory = new SampleAppFactory();
            using var admin = Management.Admin(factory);
            var bad = await admin.PostAsync("/_xamlr/admin/validate", Management.Json(new ValidateScreenRequest { Xaml = Promo.Replace("headline]", "a.b]", StringComparison.Ordinal) }, XamlRJsonContext.Default.ValidateScreenRequest));
            Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
            Assert.False((await Management.ReadAsync(bad, XamlRJsonContext.Default.ValidationReport)).IsValid);

            var contentRoot = ((Microsoft.Extensions.Hosting.IHostEnvironment)factory.Services.GetService(typeof(Microsoft.Extensions.Hosting.IHostEnvironment))!).ContentRootPath;
            var catalogXaml = File.ReadAllText(Path.Combine(contentRoot, "Screens", "Catalog.xaml"));
            var good = await Management.ReadAsync(await admin.PostAsync("/_xamlr/admin/validate", Management.Json(new ValidateScreenRequest { Xaml = catalogXaml }, XamlRJsonContext.Default.ValidateScreenRequest)), XamlRJsonContext.Default.ValidationReport);
            Assert.True(good.IsValid);
            Assert.Equal("items", Assert.Single(good.DataSources).Key);

            var pack = await Management.ReadAsync(await admin.PostAsync("/_xamlr/admin/validate", Management.Json(new ValidateScreenRequest { Xaml = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" />", IsResourcePack = true }, XamlRJsonContext.Default.ValidateScreenRequest)), XamlRJsonContext.Default.ValidationReport);
            Assert.True(pack.IsValid);
        }

        [Fact]
        public async Task The_seeded_catalog_renders_server_data_and_reloads_declared_parameters_only()
        {
            await using var factory = new SampleAppFactory();
            using var client = factory.CreateTnClient();
            await client.HelloAsync(modes: RenderMode.InteractiveClient);
            var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("catalog")));
            Assert.Equal("Catalog", show.Title);
            Assert.Equal(RenderMode.InteractiveClient, show.RenderMode);
            Assert.Equal(3, show.Values["items"].GetArrayLength());
            Assert.Equal("items", Assert.Single(show.DataSources).Key);
            Assert.Contains(show.Rules, r => r.Target == "count");

            var reload = await client.Http.SendAsync(Data(client, "catalog", "key=items&q=mug&undeclared=1"));
            var update = Assert.IsType<UpdateValues>(Assert.Single(ProtocolSerializer.DeserializeBatch(await reload.Content.ReadAsStringAsync())));
            var item = Assert.Single(update.Values["items"].EnumerateArray());
            Assert.Equal("Ceramic mug", item.GetProperty("name").GetString());

            // Screens/Catalog.xaml has no class: its button goes to app.MapXamlRAction("catalog.pick", ...).
            var picked = Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("catalog", "catalog.pick", item.GetProperty("index").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture))));
            Assert.Equal("Picked: Ceramic mug", TestValues.Get(picked.Values, "picked"));

            var undeclared = await client.Http.SendAsync(Data(client, "catalog", "key=other"));
            Assert.Equal(ErrorCodes.BadRequest, Assert.IsType<ErrorMessage>(Assert.Single(ProtocolSerializer.DeserializeBatch(await undeclared.Content.ReadAsStringAsync()))).Code);
            var otherScreen = await client.Http.SendAsync(Data(client, "cart", "key=items"));
            Assert.Equal(ErrorCodes.StaleRevision, Assert.IsType<ErrorMessage>(Assert.Single(ProtocolSerializer.DeserializeBatch(await otherScreen.Content.ReadAsStringAsync()))).Code);
        }

        [Fact]
        public async Task A_stored_variant_of_a_code_screens_template_is_gated_by_its_meta()
        {
            await using var factory = new SampleAppFactory();
            using var admin = Management.Admin(factory);
            const string xaml = "<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\" xr:Meta.MinAppVersion=\"9.0\"><Label Text=\"Stored login\" /></ContentView>";
            Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/_xamlr/admin/screens/login", Save(xaml))).StatusCode);

            using var oldApp = factory.CreateTnClient();
            await oldApp.HelloAsync();
            var fallback = Assert.IsType<ShowScreen>(Assert.Single(await oldApp.ScreenAsync("login")));
            Assert.Contains("XamlR demo", fallback.Xaml, StringComparison.Ordinal);

            using var newApp = factory.CreateTnClient();
            await newApp.HelloAsync(h => h.AppVersion = "9.1");
            var stored = Assert.IsType<ShowScreen>(Assert.Single(await newApp.ScreenAsync("login")));
            Assert.Contains("Stored login", stored.Xaml, StringComparison.Ordinal);
            Assert.Equal("Sign in", stored.Title);
            Assert.IsType<Navigate>((await newApp.EventAsync("login", "auth.login", values: new { email = "a@b.c", password = "demo" })).Last());
        }

        [Fact]
        public async Task The_resource_pack_is_saved_in_the_store_with_etags()
        {
            await using var factory = new SampleAppFactory();
            using var admin = Management.Admin(factory);
            const string xaml = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\"><Color x:Key=\"Brand\">#FF0000</Color></ResourceDictionary>";
            var put = await admin.PutAsync("/_xamlr/admin/resources", Save(xaml));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            var etag = put.Headers.ETag!.Tag.Trim('"');
            var store = (IXamlStore)factory.Services.GetService(typeof(IXamlStore))!;
            Assert.Equal(etag, (await store.GetAsync(ScreenIds.ResourcePackKey))!.ETag);

            Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsync("/_xamlr/admin/resources", Save(xaml, expectedETag: "stale"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/_xamlr/admin/resources", Save(xaml, expectedETag: etag))).StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PutAsync("/_xamlr/admin/resources", Save("<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" />"))).StatusCode);
        }

        private static HttpRequestMessage Data(TnClient client, string screenId, string query)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/_xamlr/data/{screenId}?{query}");
            request.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            return request;
        }
    }

    /// <summary>401/403 and response hooks, policies, data sources, stored screens and the root screen, with purpose-built screens (ARCHITECTURE §12–§14).</summary>
    public sealed class AuthDataRootTests
    {
        private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\"";

        private static Task<TestApp> Start(Action<XamlROptions>? options = null, Action<XamlREndpointConventionBuilder>? map = null) =>
            TestApp.StartAsync(
                configure: services =>
                {
                    services.Configure<XamlROptions>(o =>
                    {
                        o.StoreCacheTtl = TimeSpan.Zero;
                        options?.Invoke(o);
                    });
                    services.AddAuthorizationBuilder().AddPolicy("Admins", p => p.RequireRole("admin"));
                },
                configureXamlR: tn => tn
                    .AddDataSource<NumbersSource>("numbers", d => d.Parameters("count"))
                    .AddDataSource<SecretSource>("secret"),
                configureMap: map);

        private static async Task SeedAsync(TestApp app, string id, string xaml)
        {
            var store = (IXamlStore)app.Services.GetService(typeof(IXamlStore))!;
            await store.SaveAsync(id, xaml, null, "test");
        }

        [Fact]
        public async Task Stored_screens_compile_load_data_and_route_events_to_registered_handlers()
        {
            await using var app = await Start();
            await SeedAsync(app, "survey", $"<ContentView {Ns} xr:Meta.Title=\"Survey\" xr:Meta.RenderMode=\"InteractiveClient\">"
                + "<xr:Data><xr:Source Key=\"nums\" Name=\"numbers\" Parameters=\"count=2\" /></xr:Data>"
                + "<xr:Values><xr:Value Key=\"greeting\" Value=\"hi\" /></xr:Values>"
                + "<xr:Rules><xr:Calc Target=\"total\" Expression=\"1 + 1\" /></xr:Rules>"
                + "<VerticalStackLayout><Label Text=\"{Binding Values[greeting]}\" /><Button Text=\"Vote\" xr:Action.Name=\"survey.vote\" /></VerticalStackLayout></ContentView>");
            await SeedAsync(app, "gated", $"<ContentView {Ns} xr:Meta.MinAppVersion=\"9.0\"><Label Text=\"x\" /></ContentView>");

            using var client = app.CreateClient();
            await client.HelloAsync(modes: RenderMode.InteractiveClient);
            var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("survey")));
            Assert.Equal("Survey", show.Title);
            Assert.Equal("hi", TestValues.Get(show.Values, "greeting"));
            Assert.Equal(new[] { 1, 2 }, show.Values["nums"].EnumerateArray().Select(e => e.GetInt32()).ToArray());
            Assert.Contains(show.Rules, r => r.Target == "total");
            Assert.Equal(TemplateHash.Compute(show.Xaml, show.Rules), show.XamlHash);
            Assert.Equal(true, TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("survey", "survey.vote"))).Values, "voted"));

            var reload = await client.Http.SendAsync(Get(client, "/_xamlr/data/survey?key=nums&count=3"));
            var update = Assert.IsType<UpdateValues>(Assert.Single(ProtocolSerializer.DeserializeBatch(await reload.Content.ReadAsStringAsync())));
            Assert.Equal(3, update.Values["nums"].GetArrayLength());

            Assert.Equal(ErrorCodes.Unsupported, Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("gated"))).Code);
        }

        [Fact]
        public async Task Forbidden_data_sources_deny_the_whole_screen_with_401_or_403()
        {
            await using var app = await Start();
            await SeedAsync(app, "vault", $"<ContentView {Ns}><xr:Data><xr:Source Key=\"s\" Name=\"secret\" /></xr:Data><Label Text=\"{{Binding Values[s]}}\" /></ContentView>");

            using var anonymous = app.CreateClient();
            await anonymous.HelloAsync();
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(await anonymous.ScreenAsync("vault"))).Code);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.LastStatus);

            using var alice = app.CreateClient("alice");
            await alice.HelloAsync();
            Assert.Equal(ErrorCodes.Forbidden, Assert.IsType<ErrorMessage>(Assert.Single(await alice.ScreenAsync("vault"))).Code);
            Assert.Equal(HttpStatusCode.Forbidden, alice.LastStatus);

            using var root = app.CreateClient("root", "admin");
            await root.HelloAsync();
            Assert.Equal("top secret", TestValues.Get(Assert.IsType<ShowScreen>(Assert.Single(await root.ScreenAsync("vault"))).Values, "s"));
        }

        [Fact]
        public async Task Screen_policies_protect_stored_screens()
        {
            await using var app = await Start(o => o.ScreenPolicies["secure/*"] = "Admins");
            await SeedAsync(app, "secure/report", $"<ContentView {Ns}><Label Text=\"Report\" /></ContentView>");

            using var alice = app.CreateClient("alice");
            await alice.HelloAsync();
            Assert.Equal(ErrorCodes.Forbidden, Assert.IsType<ErrorMessage>(Assert.Single(await alice.ScreenAsync("secure/report"))).Code);

            using var root = app.CreateClient("root", "admin");
            await root.HelloAsync();
            Assert.IsType<ShowScreen>(Assert.Single(await root.ScreenAsync("secure/report")));
        }

        [Fact]
        public async Task Response_hooks_replace_the_default_answers()
        {
            await using var app = await Start(o =>
            {
                o.Responses.OnUnauthorized = ctx => ValueTask.FromResult<IReadOnlyList<ServerMessage>?>([ctx.Error, new Navigate { ScreenId = "tree", Mode = NavigateMode.Root }]);
                o.Responses.OnForbidden = _ => ValueTask.FromResult<IReadOnlyList<ServerMessage>?>(null);
                o.Responses.OnNotFound = ctx => ValueTask.FromResult<IReadOnlyList<ServerMessage>?>([ctx.Error, new Back()]);
            });

            using var anonymous = app.CreateClient();
            await anonymous.HelloAsync();
            var batch = await anonymous.ScreenAsync("admin");
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.LastStatus);
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(batch[0]).Code);
            Assert.Equal("tree", Assert.IsType<Navigate>(batch[1]).ScreenId);

            using var alice = app.CreateClient("alice");
            await alice.HelloAsync();
            Assert.Equal(ErrorCodes.Forbidden, Assert.IsType<ErrorMessage>(Assert.Single(await alice.ScreenAsync("admin"))).Code);
            Assert.IsType<Back>((await alice.ScreenAsync("missing"))[1]);
        }

        [Fact]
        public async Task RequireAuthorization_on_MapXamlR_answers_with_protocol_messages()
        {
            await using var app = await Start(map: m => m.RequireAuthorization());
            using var anonymous = app.CreateClient();
            var (status, batch) = await anonymous.PostAsync("hello", TnClient.DefaultHello());
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);

            using var alice = app.CreateClient("alice");
            Assert.IsType<HelloAck>((await alice.HelloAsync())[0]);
        }

        [Fact]
        public async Task The_root_screen_is_announced_and_served_for_the_empty_id()
        {
            await using var app = await Start(o => o.RootScreen = "tree");
            using var client = app.CreateClient();
            var ack = (await client.HelloAsync()).OfType<HelloAck>().Single();
            Assert.Equal("tree", ack.RootScreen);
            Assert.Equal("tree", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync(string.Empty))).ScreenId);
        }

        [Fact]
        public async Task Code_screens_can_load_data_from_context_with_authorization()
        {
            await using var app = await Start();
            using var alice = app.CreateClient("alice");
            await alice.HelloAsync();
            var show = Assert.IsType<ShowScreen>(Assert.Single(await alice.ScreenAsync("numbers-code")));
            Assert.Equal(4, show.Values["nums"].GetArrayLength());
            Assert.Equal(1m, TestValues.Get(show.Values, "first"));
            Assert.Equal(ErrorCodes.Forbidden, Assert.IsType<ErrorMessage>(Assert.Single(await alice.ScreenAsync("secret-code"))).Code);
        }

        private static HttpRequestMessage Get(TnClient client, string url)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            return request;
        }
    }

    /// <summary>Template hashes, omission of known templates and the template endpoint (ARCHITECTURE §10).</summary>
    public sealed class TemplateCacheTests(SampleAppFactory factory) : IClassFixture<SampleAppFactory>
    {
        [Fact]
        public async Task Shows_carry_the_hash_and_known_templates_are_sent_without_xaml()
        {
            using var client = factory.CreateTnClient();
            await client.HelloAsync();
            var first = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("login")));
            Assert.NotEmpty(first.Xaml);
            Assert.Equal(TemplateHash.Compute(first.Xaml, first.Rules), first.XamlHash);

            var second = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("login")));
            Assert.Equal(first.XamlHash, second.XamlHash);
            Assert.Empty(second.Xaml);
            Assert.Empty(second.Rules);
            Assert.NotEmpty(second.Values);

            var miss = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("login", cacheMiss: true)));
            Assert.Equal(first.Xaml, miss.Xaml);
            var afterMiss = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("login")));
            Assert.NotEmpty(afterMiss.Xaml);
        }

        [Fact]
        public async Task Hashes_announced_in_hello_are_not_resent_and_rules_are_part_of_the_hash()
        {
            using var first = factory.CreateTnClient();
            await first.HelloAsync(modes: RenderMode.InteractiveClient);
            var cart = Assert.IsType<ShowScreen>(Assert.Single(await first.ScreenAsync("cart")));
            Assert.NotEmpty(cart.Rules);
            Assert.Equal(TemplateHash.Compute(cart.Xaml, cart.Rules), cart.XamlHash);

            using var second = factory.CreateTnClient();
            await second.HelloAsync(h => h.CachedTemplateHashes = [cart.XamlHash!, "not-a-hash"], RenderMode.InteractiveClient);
            var cached = Assert.IsType<ShowScreen>(Assert.Single(await second.ScreenAsync("cart")));
            Assert.Equal(cart.XamlHash, cached.XamlHash);
            Assert.Empty(cached.Xaml);
            Assert.Empty(cached.Rules);
        }

        [Fact]
        public async Task Template_endpoint_serves_immutable_content_with_etags()
        {
            using var client = factory.CreateTnClient();
            await client.HelloAsync();
            var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("login")));

            var response = await GetTemplate(client, show.XamlHash!);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("\"" + show.XamlHash + "\"", response.Headers.ETag!.Tag);
            Assert.Contains("immutable", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            var content = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), XamlRJsonContext.Default.TemplateContent)!;
            Assert.True(TemplateHash.Verify(content));
            Assert.Equal(show.Xaml, content.Xaml);

            using var conditional = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/template/" + show.XamlHash);
            conditional.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            conditional.Headers.IfNoneMatch.Add(response.Headers.ETag);
            Assert.Equal(HttpStatusCode.NotModified, (await client.Http.SendAsync(conditional)).StatusCode);

            Assert.Equal(HttpStatusCode.NotFound, (await GetTemplate(client, TemplateHash.ComputeContent("unknown"))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await GetTemplate(client, "not-a-hash")).StatusCode);
            using var noSession = new TnClient(factory.CreateClient());
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetTemplate(noSession, show.XamlHash!)).StatusCode);
        }

        [Fact]
        public async Task Screen_responses_are_not_cacheable_and_compression_is_opt_in()
        {
            using var client = factory.CreateTnClient();
            await client.HelloAsync();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/screen/login");
            request.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
            var response = await client.Http.SendAsync(request);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Empty(response.Content.Headers.ContentEncoding);

            await using var compressing = new SampleAppFactory { Configure = o => o.EnableResponseCompression = true };
            using var compressed = compressing.CreateTnClient();
            await compressed.HelloAsync();
            using var gzip = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/screen/login");
            gzip.Headers.Add(XamlRConstants.SessionHeader, compressed.SessionId);
            gzip.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
            var zipped = await compressed.Http.SendAsync(gzip);
            Assert.Equal("gzip", Assert.Single(zipped.Content.Headers.ContentEncoding));
            await using var stream = new System.IO.Compression.GZipStream(await zipped.Content.ReadAsStreamAsync(), System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(stream);
            Assert.IsType<ShowScreen>(Assert.Single(ProtocolSerializer.DeserializeBatch(await reader.ReadToEndAsync())));
        }

        private static Task<HttpResponseMessage> GetTemplate(TnClient client, string hash)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/template/" + hash);
            if (client.SessionId is not null)
            {
                request.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            }

            return client.Http.SendAsync(request);
        }
    }

    /// <summary><c>RequireHttps</c> (ARCHITECTURE §5).</summary>
    public sealed class RequireHttpsTests
    {
        private static readonly Uri Http = new("http://localhost/");

        [Fact]
        public async Task Plain_http_is_rejected_on_every_endpoint_when_https_is_required()
        {
            await using var factory = new SampleAppFactory();
            using var http = new TnClient(factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = Http }));

            var (status, batch) = await http.PostAsync("hello", TnClient.DefaultHello());
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = Assert.IsType<ErrorMessage>(Assert.Single(batch));
            Assert.Equal((ErrorCodes.BadRequest, "HTTPS required"), (error.Code, error.Message));

            Assert.Equal(HttpStatusCode.BadRequest, (await http.Http.GetAsync("/_xamlr/screen/login")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostRawAsync("event", "{}")).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await http.Http.GetAsync("/_xamlr/template/" + TemplateHash.ComputeContent("x"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await http.Http.PostAsync("/_xamlr/hub/negotiate?negotiateVersion=1", null)).StatusCode);

            using var admin = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = Http });
            admin.DefaultRequestHeaders.Add("XamlR-Api-Key", "dev-designer-key");
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/_xamlr/admin/manifest")).StatusCode);

            await using var hub = Hubs.Create(factory.Server, baseAddress: Http);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => hub.StartAsync());

            // Non-XamlR paths are the host's business (no redirects, no rejection).
            Assert.Equal(HttpStatusCode.OK, (await http.Http.GetAsync("/")).StatusCode);

            using var https = factory.CreateTnClient();
            Assert.IsType<HelloAck>((await https.HelloAsync())[0]);
        }

        [Fact]
        public async Task Plain_http_works_when_https_is_not_required()
        {
            await using var factory = new SampleAppFactory { Configure = o => o.RequireHttps = false };
            using var http = new TnClient(factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = Http }));
            Assert.IsType<HelloAck>((await http.HelloAsync())[0]);
            Assert.IsType<ShowScreen>(Assert.Single(await http.ScreenAsync("login")));

            await using var hub = Hubs.Create(factory.Server, baseAddress: Http);
            await hub.StartAsync();
            Assert.IsType<HelloAck>((await hub.InvokeAsync("Hello", TnClient.DefaultHello()))[0]);
        }

        [Fact]
        public void Https_is_required_by_default()
        {
            Assert.True(new XamlROptions().RequireHttps);
        }
    }

    internal static class Management
    {
        public static HttpClient Admin(SampleAppFactory factory)
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("XamlR-Api-Key", "dev-designer-key");
            return client;
        }

        public static StringContent Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
            new(JsonSerializer.Serialize(value, typeInfo), Encoding.UTF8, "application/json");


        public static async Task<T> ReadAsync<T>(HttpResponseMessage response, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
            JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), typeInfo)!;
    }
}

namespace XamlR.Server.Tests.Screens
{
    [Screen("vendor-stars")]
    public sealed class VendorStarsScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) =>
            Task.FromResult(new ScreenView(Xaml.ContentView(Xaml.Control("stars").Set("StarSize", 3)).ToXaml()));
    }

    [Screen("vendor-grid")]
    public sealed class VendorGridScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) =>
            Task.FromResult(new ScreenView(Xaml.ContentView(
                Xaml.Control("data-grid").Property("Columns", Xaml.Control("data-grid-column").Set("Field", "name"))).ToXaml()));
    }

    [Screen("vendor-bad")]
    public sealed class VendorBadScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) =>
            Task.FromResult(new ScreenView(Xaml.ContentView(Xaml.Control("stars").Set("Bogus", 1)).ToXaml()));
    }

    /// <summary>Action handlers of the template-only screen "survey".</summary>
    public sealed class SurveyActions : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => throw new NotSupportedException();

        [OnAction("survey.vote")]
        public Task Vote(IUiResponder ui) => ui.Update("voted", true);
    }

    /// <summary>Data source <c>numbers</c>: 1..count.</summary>
    public sealed class NumbersSource : IScreenDataSource
    {
        public Task<object?> LoadAsync(DataSourceContext context) =>
            Task.FromResult<object?>(Enumerable.Range(1, context.Parameters.TryGetValue("count", out var c) && int.TryParse(c, out var n) ? Math.Clamp(n, 0, 100) : 2).ToList());
    }

    /// <summary>Data source <c>secret</c>: admins only.</summary>
    [Authorize(Roles = "admin")]
    public sealed class SecretSource : IScreenDataSource
    {
        public Task<object?> LoadAsync(DataSourceContext context) => Task.FromResult<object?>("top secret");
    }

    [Screen("numbers-code")]
    public sealed class NumbersCodeScreen : Screen
    {
        public override async Task<ScreenView> RenderAsync(ScreenContext ctx)
        {
            var first = (IEnumerable<int>)(await ctx.LoadDataAsync("numbers", new Dictionary<string, string> { ["count"] = "1" }))!;
            return Views.Text("numbers").WithValue("first", first.First()).WithData("nums", "numbers", new Dictionary<string, string> { ["count"] = "4" });
        }
    }

    [Screen("secret-code")]
    public sealed class SecretCodeScreen : Screen
    {
        public override async Task<ScreenView> RenderAsync(ScreenContext ctx) =>
            Views.Text("secret").WithValue("s", await ctx.LoadDataAsync("secret"));
    }
}
