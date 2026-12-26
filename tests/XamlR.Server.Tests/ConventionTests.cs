using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XamlR.Protocol;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;
using XamlR.Server.Internal;
using XamlR.Server.Storage;

namespace XamlR.Server.Tests
{
    /// <summary>Convention-based apps (ARCHITECTURE §20): screens from Screens/ files, MapXamlR() without a root, minimal-API data and actions, controls from hello.</summary>
    public sealed class ConventionTests
    {
        private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\" xmlns:c=\"http://schemas.xamlr.dev/xaml/2026/controls\"";

        private static string Screen(string body, string meta = "") => $"<ContentView {Ns} {meta}>{body}</ContentView>";

        [Fact]
        public async Task File_screens_are_served_by_convention_with_ids_from_file_names()
        {
            await using var app = await ConventionApp.StartAsync(files: new()
            {
                ["MachineInfo.xaml"] = Screen("<xr:Values><xr:Value Key=\"greeting\" Value=\"Hi\" /></xr:Values><Label Text=\"{Binding Values[greeting]}\" />", "xr:Meta.Title=\"Machine\""),
                ["Settings/ProfilePage.xaml"] = Screen("<Label Text=\"Profile\" />"),
                ["_Partial.xaml"] = Screen("<Label Text=\"Not a screen\" />"),
                ["_theme.xaml"] = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\"><Color x:Key=\"Brand\">#3366FF</Color></ResourceDictionary>",
            });
            using var client = app.CreateClient();

            var hello = await client.HelloAsync();
            Assert.Contains("Brand", Assert.Single(hello.OfType<ResourcePack>()).Xaml, StringComparison.Ordinal);

            var machine = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("machine-info")));
            Assert.Equal("Machine", machine.Title);
            Assert.Equal("Hi", TestValues.Get(machine.Values, "greeting"));
            Assert.DoesNotContain("xr:Values", machine.Xaml, StringComparison.Ordinal);

            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("settings/profile")));
            Assert.Equal(ErrorCodes.NotFound, Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("partial"))).Code);
        }

        [Fact]
        public async Task A_store_record_overrides_a_file_and_deleting_it_restores_the_file()
        {
            await using var app = await ConventionApp.StartAsync(files: new() { ["Promo.xaml"] = Screen("<Label Text=\"from file\" />") });
            using var client = app.CreateClient();
            await client.HelloAsync();
            Assert.Contains("from file", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("promo"))).Xaml, StringComparison.Ordinal);

            var store = app.Services.GetRequiredService<IXamlStore>();
            await store.SaveAsync("promo", Screen("<Label Text=\"from store\" />"), null, "admin", CancellationToken.None);
            Assert.Contains("from store", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("promo"))).Xaml, StringComparison.Ordinal);

            await store.DeleteAsync("promo", null, CancellationToken.None);
            Assert.Contains("from file", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("promo", cacheMiss: true))).Xaml, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_rule_inside_an_item_template_is_logged_at_startup_and_the_screen_is_still_served()
        {
            var warnings = new System.Collections.Concurrent.ConcurrentQueue<string>();
            await using var app = await ConventionApp.StartAsync(
                files: new()
                {
                    ["Rows.xaml"] = Screen("<CollectionView ItemsSource=\"{Binding Values[rows]}\"><CollectionView.ItemTemplate><DataTemplate><Label xr:Rule.Visible=\"Values.on\" /></DataTemplate></CollectionView.ItemTemplate></CollectionView>"),
                    ["Clean.xaml"] = Screen("<Label xr:Rule.Visible=\"Values.on\" />"),
                },
                configure: s => s.AddLogging(b => b.AddProvider(new CapturingLoggerProvider(warnings))));

            var warning = Assert.Single(warnings, w => w.Contains("compiles with warnings", StringComparison.Ordinal));
            Assert.Contains("Rows.xaml", warning, StringComparison.Ordinal);
            Assert.Contains("rule/in-template", warning, StringComparison.Ordinal);
            Assert.DoesNotContain(warnings, w => w.Contains("Clean.xaml", StringComparison.Ordinal));

            using var client = app.CreateClient();
            await client.HelloAsync();
            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("rows")));
        }

        [Fact]
        public async Task A_screen_class_wins_over_a_file_with_the_same_id()
        {
            await using var app = await ConventionApp.StartAsync(files: new() { ["ConvClass.xaml"] = Screen("<Label Text=\"from file\" />") });
            using var client = app.CreateClient();
            await client.HelloAsync();
            Assert.Contains("from class", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("conv-class"))).Xaml, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Editing_a_content_root_file_is_picked_up_without_a_restart()
        {
            await using var app = await ConventionApp.StartAsync(files: new() { ["Edited.xaml"] = Screen("<Label Text=\"v1\" />", "xr:Meta.Title=\"One\"") });
            using var client = app.CreateClient();
            await client.HelloAsync();
            Assert.Equal("One", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("edited"))).Title);

            var path = Path.Combine(app.ContentRoot, "Screens", "Edited.xaml");
            await File.WriteAllTextAsync(path, Screen("<Label Text=\"v2\" />", "xr:Meta.Title=\"Two\""));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            Assert.Equal("Two", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("edited"))).Title);
        }

        [Fact]
        public async Task Embedded_screens_come_from_the_package_build_targets()
        {
            // tests/XamlR.Server.Tests/ConventionScreens/*.xaml are embedded by buildTransitive/XamlR.Server.targets
            // (XamlRScreensFolder=ConventionScreens); the content root of this app has no such files.
            await using var app = await ConventionApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync();
            var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("embedded-hello")));
            Assert.Equal("Embedded", show.Title);
            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("nested/inner")));
        }

        [Fact]
        public async Task MapXamlR_enables_only_the_render_modes_whose_services_were_added()
        {
            await using var app = await ConventionApp.StartAsync(
                files: new()
                {
                    ["Local.xaml"] = Screen("<Label Text=\"x\" />", "xr:Meta.RenderMode=\"InteractiveClient\""),
                    ["Pushed.xaml"] = Screen("<Label Text=\"x\" />", "xr:Meta.RenderMode=\"InteractiveServer\""),
                },
                services: tn => tn.AddInteractiveClient());
            using var client = app.CreateClient();
            await client.HelloAsync(modes: [RenderMode.InteractiveClient, RenderMode.InteractiveServer]);
            Assert.Equal(RenderMode.InteractiveClient, Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("local"))).RenderMode);
            Assert.Equal(RenderMode.Static, Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("pushed"))).RenderMode);
        }

        [Fact]
        public async Task MapXamlRData_binds_parameters_services_and_the_user()
        {
            await using var app = await ConventionApp.StartAsync(
                files: new() { ["Videos.xaml"] = Screen("<xr:Data><xr:Source Key=\"page\" Name=\"conv.page\" Parameters=\"page=2&amp;q=\" /></xr:Data><Label Text=\"x\" />") },
                configure: s => s.AddSingleton(new ConvService("svc")),
                map: a => a.MapXamlRData("conv.page", (int page, string? q, ConvService service, ClaimsPrincipal user, int size = 10) =>
                    Task.FromResult(new { page, q, size, service = service.Name, user = user.Identity?.Name })));
            using var client = app.CreateClient("ann");
            await client.HelloAsync();
            var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("videos")));
            var value = show.Values["page"];
            Assert.Equal(2, value.GetProperty("page").GetInt32());
            Assert.Equal(string.Empty, value.GetProperty("q").GetString());
            Assert.Equal(10, value.GetProperty("size").GetInt32());
            Assert.Equal("svc", value.GetProperty("service").GetString());
            Assert.Equal("ann", value.GetProperty("user").GetString());

            using var reload = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/data/videos?key=page&page=3&q=cats");
            reload.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            var update = Assert.IsType<UpdateValues>(Assert.Single(ProtocolSerializer.DeserializeBatch(await (await client.Http.SendAsync(reload)).Content.ReadAsStringAsync())));
            Assert.Equal((3, "cats"), (update.Values["page"].GetProperty("page").GetInt32(), update.Values["page"].GetProperty("q").GetString()));

            var source = app.Services.GetRequiredService<DataSourceRegistry>().Find("conv.page")!;
            Assert.Equal(["page", "q", "size"], source.Descriptor.Parameters);
        }

        [Fact]
        public async Task MapXamlRData_applies_RequireAuthorization()
        {
            await using var app = await ConventionApp.StartAsync(
                files: new() { ["Secret.xaml"] = Screen("<xr:Data><xr:Source Key=\"v\" Name=\"conv.secret\" /></xr:Data><Label Text=\"x\" />") },
                map: a => a.MapXamlRData("conv.secret", () => "42").RequireAuthorization("Admin"));

            using (var anonymous = app.CreateClient())
            {
                await anonymous.HelloAsync();
                Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(await anonymous.ScreenAsync("secret"))).Code);
                Assert.Equal(HttpStatusCode.Unauthorized, anonymous.LastStatus);
            }

            using (var user = app.CreateClient("bob"))
            {
                await user.HelloAsync();
                Assert.Equal(ErrorCodes.Forbidden, Assert.IsType<ErrorMessage>(Assert.Single(await user.ScreenAsync("secret"))).Code);
            }

            using var admin = app.CreateClient("eve", "admin");
            await admin.HelloAsync();
            Assert.Equal("42", TestValues.Get(Assert.IsType<ShowScreen>(Assert.Single(await admin.ScreenAsync("secret"))).Values, "v"));
        }

        [Fact]
        public async Task MapXamlRData_rejects_parameters_it_cannot_bind_at_mapping_time()
        {
            Exception? error = null;
            await using var app = await ConventionApp.StartAsync(map: a => error = Record.Exception(() => a.MapXamlRData("conv.bad", (ConvService notRegistered) => 1)));
            Assert.IsType<InvalidOperationException>(error);
        }

        [Fact]
        public async Task MapXamlRAction_binds_the_raw_parameter_a_query_and_values()
        {
            await using var app = await ConventionApp.StartAsync(
                files: new() { ["Form.xaml"] = Screen("<Label Text=\"x\" />") },
                map: a =>
                {
                    a.MapXamlRAction("conv.add", (int id, IUiResponder ui) => ui.Update("added", id));
                    a.MapXamlRAction("conv.sum", async (int a1, int b, IUiResponder ui) => await ui.Update("sum", a1 + b));
                    a.MapXamlRAction("conv.greet", (string name, ScreenContext ctx, IUiResponder ui) => ui.Update("greeting", $"Hi {name} on {ctx.ScreenId}"));
                });
            using var client = app.CreateClient();
            await client.HelloAsync();
            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("form")));

            Assert.Equal(7m, TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("form", "conv.add", "7"))).Values, "added"));
            Assert.Equal(5m, TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("form", "conv.sum", "a1=2&b=3"))).Values, "sum"));
            Assert.Equal("Hi Ann on form", TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("form", "conv.greet", values: new { name = "Ann" }))).Values, "greeting"));

            Assert.Equal(ErrorCodes.BadRequest, Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("form", "conv.sum", "a1=2"))).Code);
            Assert.Equal(ErrorCodes.BadRequest, Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("form", "conv.add", "seven"))).Code);
            Assert.Equal(ErrorCodes.NotFound, Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("form", "conv.unknown"))).Code);
        }

        [Fact]
        public async Task Screen_handlers_win_over_mapped_actions()
        {
            await using var app = await ConventionApp.StartAsync(
                files: new() { ["Plain.xaml"] = Screen("<Label Text=\"x\" />") },
                map: a =>
                {
                    a.MapXamlRAction("conv.shared", (IUiResponder ui) => ui.Update("who", "global"));
                    a.MapXamlRAction("conv.only-global", (IUiResponder ui) => ui.Update("who", "global"));
                });
            using var client = app.CreateClient();
            await client.HelloAsync();

            await client.ScreenAsync("conv-class");
            Assert.Equal("screen", TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("conv-class", "conv.shared"))).Values, "who"));
            Assert.Equal("global", TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("conv-class", "conv.only-global"))).Values, "who"));

            await client.ScreenAsync("plain");
            Assert.Equal("global", TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("plain", "conv.shared"))).Values, "who"));
        }

        [Fact]
        public async Task MapXamlRAction_applies_RequireAuthorization()
        {
            await using var app = await ConventionApp.StartAsync(
                files: new() { ["Plain.xaml"] = Screen("<Label Text=\"x\" />") },
                map: a => a.MapXamlRAction("conv.admin", (IUiResponder ui) => ui.Update("ok", true)).RequireAuthorization("Admin"));
            using var anonymous = app.CreateClient();
            await anonymous.HelloAsync();
            await anonymous.ScreenAsync("plain");
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(await anonymous.EventAsync("plain", "conv.admin"))).Code);

            using var admin = app.CreateClient("eve", "admin");
            await admin.HelloAsync();
            await admin.ScreenAsync("plain");
            Assert.Equal(true, TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(await admin.EventAsync("plain", "conv.admin"))).Values, "ok"));
        }

        [Fact]
        public async Task Control_descriptors_from_hello_extend_only_that_sessions_sanitizer()
        {
            // A file screen that uses a control known only from client descriptors compiles once the server learns it (LearnControlsFromClients, off by default).
            await using var app = await ConventionApp.StartAsync(
                files: new() { ["Stars.xaml"] = Screen("<c:stars StarCount=\"5\" />") },
                configure: s => s.Configure<XamlROptions>(o => o.LearnControlsFromClients = true));

            using var described = app.CreateClient();
            await described.HelloAsync(h =>
            {
                h.SupportedControls.Add("stars");
                h.Controls.Add(new XamlControlDescriptor { Alias = "stars", Attributes = ["StarCount"] });
            });
            Assert.Contains("StarCount", Assert.IsType<ShowScreen>(Assert.Single(await described.ScreenAsync("stars"))).Xaml, StringComparison.Ordinal);

            using var bare = app.CreateClient();
            await bare.HelloAsync(h => h.SupportedControls.Add("stars"));
            Assert.Equal(ErrorCodes.InvalidMarkup, Assert.IsType<ErrorMessage>(Assert.Single(await bare.ScreenAsync("stars"))).Code);
        }

        [Fact]
        public async Task RequiresControls_with_a_version_gates_screens_and_falls_back_to_the_file()
        {
            await using var app = await ConventionApp.StartAsync(files: new()
            {
                ["Gated.xaml"] = Screen("<Label Text=\"basic\" />"),
                ["Newest.xaml"] = Screen("<Label Text=\"x\" />", "xr:Meta.RequiresControls=\"stars@2\""),
            });
            await app.Services.GetRequiredService<IXamlStore>().SaveAsync("gated", Screen("<Label Text=\"rich\" />", "xr:Meta.RequiresControls=\"stars@2\""), null, "admin", CancellationToken.None);

            static Action<ClientHello> Stars(string version) => h =>
            {
                h.SupportedControls.Add("stars");
                h.Controls.Add(new XamlControlDescriptor { Alias = "stars", Version = version });
            };

            using var v1 = app.CreateClient();
            await v1.HelloAsync(Stars("1.4"));
            Assert.Contains("basic", Assert.IsType<ShowScreen>(Assert.Single(await v1.ScreenAsync("gated"))).Xaml, StringComparison.Ordinal);
            Assert.Equal(ErrorCodes.Unsupported, Assert.IsType<ErrorMessage>(Assert.Single(await v1.ScreenAsync("newest"))).Code);

            using var v2 = app.CreateClient();
            await v2.HelloAsync(Stars("2"));
            Assert.Contains("rich", Assert.IsType<ShowScreen>(Assert.Single(await v2.ScreenAsync("gated"))).Xaml, StringComparison.Ordinal);
            Assert.IsType<ShowScreen>(Assert.Single(await v2.ScreenAsync("newest")));
        }

        [Fact]
        public void Client_control_descriptors_are_validated_and_capped()
        {
            var many = Enumerable.Range(0, 300).Select(i => new XamlControlDescriptor { Alias = "c" + i }).ToList();
            Assert.Equal(256, ControlManifestRegistry.NormalizeClientControls(many).Count);

            var normalized = ControlManifestRegistry.NormalizeClientControls(
            [
                new XamlControlDescriptor { Alias = "ok", Description = new string('d', 1000), Attributes = ["A", "A"] },
                new XamlControlDescriptor { Alias = "ok", Attributes = ["Other"] },
                new XamlControlDescriptor { Alias = "1bad" },
                new XamlControlDescriptor { Alias = "spaced", Attributes = ["Has space"] },
                new XamlControlDescriptor { Alias = "wide", Attributes = [.. Enumerable.Range(0, 65).Select(i => "A" + i)] },
                new XamlControlDescriptor { Alias = "versioned", Version = "not-a-version" },
            ]);
            var ok = Assert.Single(normalized);
            Assert.Equal(("ok", 256), (ok.Alias, ok.Description!.Length));
            Assert.Equal(["A"], ok.Attributes);
        }

        [Fact]
        public async Task Management_lists_file_screens_and_saving_one_creates_a_store_override()
        {
            await using var app = await ConventionApp.StartAsync(
                files: new() { ["Promo.xaml"] = Screen("<Label Text=\"from file\" />", "xr:Meta.Title=\"Promo\"") },
                map: a =>
                {
                    a.MapXamlRAction("conv.ping", (IUiResponder ui) => ui.Update("pong", true));
                    a.MapXamlRManagement("Admin");
                });
            using var admin = app.CreateClient("eve", "admin");
            var list = await Management.ReadAsync(await admin.Http.GetAsync("/_xamlr/admin/screens"), XamlRJsonContext.Default.ListScreenSummary);
            var summary = Assert.Single(list, s => s.Id == "promo");
            Assert.Equal(("Promo", "Screens/Promo.xaml", string.Empty), (summary.Title, summary.Source, summary.ETag));

            var record = await Management.ReadAsync(await admin.Http.GetAsync("/_xamlr/admin/screens/promo"), XamlRJsonContext.Default.ScreenRecord);
            Assert.Equal((string.Empty, "Screens/Promo.xaml"), (record.ETag, record.Source));

            var manifest = await Management.ReadAsync(await admin.Http.GetAsync("/_xamlr/admin/manifest"), XamlRJsonContext.Default.DesignerManifest);
            Assert.Contains("promo", manifest.ScreenIds);
            Assert.Contains("conv.ping", manifest.KnownActions);

            var saved = await admin.Http.PutAsync("/_xamlr/admin/screens/promo", Management.Json(new SaveScreenRequest { Xaml = record.Xaml.Replace("from file", "edited", StringComparison.Ordinal), ExpectedETag = record.ETag }, XamlRJsonContext.Default.SaveScreenRequest));
            Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
            await admin.HelloAsync();
            Assert.Contains("edited", Assert.IsType<ShowScreen>(Assert.Single(await admin.ScreenAsync("promo"))).Xaml, StringComparison.Ordinal);
        }

        /// <summary>A minimal app built like a user's Program.cs: <c>AddXamlR()</c> + <c>MapXamlR()</c> over a temporary content root.</summary>
        [Fact]
        public async Task Queued_offline_actions_are_replayed_once_with_their_time_and_only_when_the_screen_allows_them()
        {
            var calls = new List<(int Amount, DateTimeOffset? At)>();
            await using var app = await ConventionApp.StartAsync(
                files: new()
                {
                    ["Water.xaml"] = Screen("<Label Text=\"x\" />", "xr:Meta.OfflineActions=\"water.add\""),
                    ["Plain.xaml"] = Screen("<Label Text=\"y\" />"),
                },
                map: a => a.MapXamlRAction("water.add", (int amount, UiEvent e) => { lock (calls) { calls.Add((amount, e.QueuedAt)); } }));
            using var client = app.CreateClient();
            await client.HelloAsync();

            var shown = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("water")));
            Assert.Equal(["water.add"], shown.OfflineActions);

            var at = new DateTimeOffset(2026, 11, 30, 8, 15, 0, TimeSpan.Zero);
            QueuedEvent Queued(string id, string screen, string amount) => new() { EventId = id, ScreenId = screen, Action = "water.add", Parameter = amount, QueuedAt = at };
            var (status, batch) = await client.PostAsync(XamlRConstants.ReplayPath, new ClientReplay
            {
                SessionId = client.SessionId!,
                Events = [Queued("q1", "water", "250"), Queued("q1", "water", "250"), Queued("q2", "plain", "100"), Queued("q3", "water", "two")],
            });

            Assert.Equal(System.Net.HttpStatusCode.OK, status);
            var ack = Assert.IsType<ReplayAck>(Assert.Single(batch));
            Assert.Equal([true, true, false, false], ack.Results.Select(r => r.Ok));
            Assert.Equal(ErrorCodes.Forbidden, ack.Results[2].Code);
            Assert.Equal(ErrorCodes.BadRequest, ack.Results[3].Code);
            Assert.Equal([(250, (DateTimeOffset?)at)], calls);

            // The response was lost: the app resends the same event, which is acknowledged and not applied twice.
            var again = Assert.IsType<ReplayAck>(Assert.Single((await client.PostAsync(XamlRConstants.ReplayPath, new ClientReplay { SessionId = client.SessionId!, Events = [Queued("q1", "water", "250")] })).Batch));
            Assert.True(Assert.Single(again.Results).Ok);
            Assert.Single(calls);
        }

        [Theory]
        [InlineData(8, true)]
        [InlineData(5, false)]
        public async Task The_size_of_a_queue_the_server_takes_is_the_apps_option(int limitMegabytes, bool taken)
        {
            await using var app = await ConventionApp.StartAsync(
                files: new() { ["Water.xaml"] = Screen("<Label Text=\"x\" />", "xr:Meta.OfflineActions=\"water.add\"") },
                services: b => b.Services.Configure<XamlROptions>(o => o.MaxRequestBodyBytes = limitMegabytes * 1024 * 1024),
                map: a => a.MapXamlRAction("water.add", () => { }));
            using var client = app.CreateClient();
            await client.HelloAsync();
            await client.ScreenAsync("water");
            var large = System.Text.Json.JsonSerializer.SerializeToElement(new string((char)120, 6 * 1024 * 1024));

            var (status, batch) = await client.PostAsync(XamlRConstants.ReplayPath, new ClientReplay
            {
                SessionId = client.SessionId!,
                Events = [new QueuedEvent { EventId = "q1", ScreenId = "water", Action = "water.add", Values = { ["v"] = large } }],
            });

            Assert.Equal(taken ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.RequestEntityTooLarge, status);
            Assert.Equal(taken, batch is [ReplayAck { Results: [{ Ok: true }] }]);
        }

        internal sealed class ConventionApp(WebApplication app, string contentRoot) : IAsyncDisposable
        {
            public string ContentRoot { get; } = contentRoot;

            public IServiceProvider Services => app.Services;

            public static async Task<ConventionApp> StartAsync(
                Dictionary<string, string>? files = null,
                Action<XamlRBuilder>? services = null,
                Action<IServiceCollection>? configure = null,
                Action<WebApplication>? map = null)
            {
                var root = Directory.CreateTempSubdirectory("xamlr-conventions-").FullName;
                foreach (var (relative, content) in files ?? [])
                {
                    var path = Path.Combine(root, "Screens", relative.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllTextAsync(path, content, Encoding.UTF8);
                }

                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    ContentRootPath = root,
                    EnvironmentName = "Development",
                    ApplicationName = typeof(ConventionTests).Assembly.GetName().Name,
                });
                builder.WebHost.UseTestServer();
                builder.Logging.ClearProviders();
                builder.Services.AddAuthentication(TestAuthHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, null);
                builder.Services.AddAuthorizationBuilder().AddPolicy("Admin", p => p.RequireRole("admin"));
                var xamlr = builder.Services.AddXamlR(o =>
                {
                    o.RateLimit.Enabled = false;
                    o.StoreCacheTtl = TimeSpan.Zero;
                });
                services?.Invoke(xamlr);
                configure?.Invoke(builder.Services);

                var app = builder.Build();
                app.MapXamlR();
                map?.Invoke(app);
                await app.StartAsync();
                app.GetTestServer().BaseAddress = SampleAppFactory.HttpsBase;
                return new ConventionApp(app, root);
            }

            public TnClient CreateClient(string? user = null, params string[] roles)
            {
                var http = app.GetTestServer().CreateClient();
                if (user is not null)
                {
                    http.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, user);
                    http.DefaultRequestHeaders.Add(TestAuthHandler.RolesHeader, string.Join(',', roles));
                }

                return new TnClient(http);
            }

            public async ValueTask DisposeAsync()
            {
                await app.StopAsync();
                await app.DisposeAsync();
                try
                {
                    Directory.Delete(ContentRoot, recursive: true);
                }
                catch (IOException)
                {
                    // Best effort: the temporary folder may still be in use.
                }
            }
        }
    }

    /// <summary>A service for delegate binding tests.</summary>
    public sealed record ConvService(string Name);
}

namespace XamlR.Server.Tests.Screens
{
    /// <summary>Code screen sharing its id with a Screens/ file (the class wins) and handling one action itself.</summary>
    [Screen("conv-class")]
    public sealed class ConventionClassScreen : Screen
    {
        /// <inheritdoc />
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) =>
            Task.FromResult(new ScreenView("<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\"><Label Text=\"from class\" /></ContentView>"));

        /// <summary>Handled here, so the mapped action of the same name is not used on this screen.</summary>
        [OnAction("conv.shared")]
        public Task SharedAsync(IUiResponder ui) => ui.Update("who", "screen");
    }
}
