using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Management.Client;
using XamlR.Protocol;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Designer.Tests;

public class ManagementClientTests
{
    private const string Root = "/_xamlr/admin";
    private const string Xaml = "<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" />";

    private static ScreenRecord Record(string id = "home", string etag = "e1", string xaml = Xaml)
        => new() { Id = id, Xaml = xaml, ETag = etag, UpdatedAt = DateTimeOffset.UnixEpoch, UpdatedBy = "admin" };

    [Fact]
    public async Task GetManifest_reads_data_sources_and_root_screen()
    {
        var manifest = new DesignerManifest
        {
            RootScreen = "home",
            DataSources = [new DataSourceDescriptor { Name = "videos.list", Parameters = ["page"], SampleJson = "[{\"title\":\"A\"}]" }],
        };
        var handler = new FakeHttpHandler().OnJson("GET", Root + "/manifest", manifest, XamlRJsonContext.Default.DesignerManifest);

        var result = await handler.CreateClient().GetManifestAsync();

        Assert.Equal("home", result.RootScreen);
        Assert.Equal("videos.list", Assert.Single(result.DataSources).Name);
        Assert.Equal(new Uri("http://server.test/_xamlr/admin/manifest"), handler.Requests.Single().Uri);
    }

    [Fact]
    public async Task ListScreens_reads_summaries()
    {
        var list = new List<ScreenSummary> { new() { Id = "machine-info", Title = "Machine info", Version = 3, ETag = "e3" } };
        var handler = new FakeHttpHandler().OnJson("GET", Root + "/screens", list, XamlRJsonContext.Default.ListScreenSummary);

        var summary = Assert.Single(await handler.CreateClient().ListScreensAsync());

        Assert.Equal(("machine-info", 3, "e3"), (summary.Id, summary.Version, summary.ETag));
    }

    [Fact]
    public async Task GetScreen_keeps_slashes_and_maps_404_to_null()
    {
        var handler = new FakeHttpHandler().OnJson("GET", Root + "/screens/settings/profile", Record("settings/profile"), XamlRJsonContext.Default.ScreenRecord);
        var client = handler.CreateClient();

        Assert.Equal("settings/profile", (await client.GetScreenAsync("settings/profile"))!.Id);
        Assert.Null(await client.GetScreenAsync("missing"));
        Assert.EndsWith("/admin/screens/settings/profile", handler.Requests[0].Uri.AbsoluteUri, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, SaveStatus.Created)]
    [InlineData(HttpStatusCode.OK, SaveStatus.Replaced)]
    public async Task SaveScreen_puts_request_and_maps_created_and_replaced(HttpStatusCode status, SaveStatus expected)
    {
        var handler = new FakeHttpHandler().On("PUT", Root + "/screens/home", r =>
        {
            var request = JsonSerializer.Deserialize(r.Body!, XamlRJsonContext.Default.SaveScreenRequest)!;
            return FakeHttpHandler.Json(Record(xaml: request.Xaml, etag: "e2"), XamlRJsonContext.Default.ScreenRecord, status);
        });

        var result = await handler.CreateClient().SaveScreenAsync("home", Xaml, "e1");

        Assert.Equal(expected, result.Status);
        Assert.True(result.IsSuccess);
        Assert.Equal("e2", result.Value!.ETag);
        var sent = JsonSerializer.Deserialize(handler.Requests.Single().Body!, XamlRJsonContext.Default.SaveScreenRequest)!;
        Assert.Equal((Xaml, "e1"), (sent.Xaml, sent.ExpectedETag));
        Assert.Equal("\"e1\"", handler.Requests.Single().Headers["If-Match"]);
    }

    [Fact]
    public async Task SaveScreen_create_only_sends_empty_etag_without_if_match()
    {
        var handler = new FakeHttpHandler().OnJson("PUT", Root + "/screens/new-one", Record("new-one"), XamlRJsonContext.Default.ScreenRecord, HttpStatusCode.Created);

        await handler.CreateClient().SaveScreenAsync("new-one", Xaml, string.Empty);

        var request = handler.Requests.Single();
        Assert.Equal(string.Empty, JsonSerializer.Deserialize(request.Body!, XamlRJsonContext.Default.SaveScreenRequest)!.ExpectedETag);
        Assert.False(request.Headers.ContainsKey("If-Match"));
    }

    [Fact]
    public async Task SaveScreen_conflict_returns_the_current_record()
    {
        var handler = new FakeHttpHandler().OnJson("PUT", Root + "/screens/home", Record(etag: "theirs"), XamlRJsonContext.Default.ScreenRecord, HttpStatusCode.Conflict);

        var result = await handler.CreateClient().SaveScreenAsync("home", Xaml, "mine");

        Assert.Equal(SaveStatus.Conflict, result.Status);
        Assert.False(result.IsSuccess);
        Assert.Equal("theirs", result.Current!.ETag);
    }

    [Fact]
    public async Task SaveScreen_conflict_without_body_has_no_current()
    {
        var handler = new FakeHttpHandler().On("PUT", Root + "/screens/home", _ => FakeHttpHandler.Status(HttpStatusCode.Conflict));

        var result = await handler.CreateClient().SaveScreenAsync("home", Xaml, "mine");

        Assert.Equal(SaveStatus.Conflict, result.Status);
        Assert.Null(result.Current);
    }

    [Fact]
    public async Task SaveScreen_422_returns_the_report()
    {
        var handler = new FakeHttpHandler().OnReport("PUT", Root + "/screens/home", new XamlDiagnostic { Code = "authoring/content", Line = 2, Position = 5 });

        var result = await handler.CreateClient().SaveScreenAsync("home", Xaml, null);

        Assert.Equal(SaveStatus.Invalid, result.Status);
        Assert.False(result.Report!.IsValid);
        Assert.Equal("authoring/content", result.Report.Diagnostics.Single().Code);
    }

    [Fact]
    public async Task A_422_without_a_report_body_still_yields_a_report()
    {
        var handler = new FakeHttpHandler().On("PUT", Root + "/screens/home", _ => FakeHttpHandler.Status(HttpStatusCode.UnprocessableEntity, "not json"));

        var result = await handler.CreateClient().SaveScreenAsync("home", Xaml, null);

        Assert.Equal("server/rejected", result.Report!.Diagnostics.Single().Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, DeleteStatus.Deleted)]
    [InlineData(HttpStatusCode.NotFound, DeleteStatus.NotFound)]
    [InlineData(HttpStatusCode.Conflict, DeleteStatus.Conflict)]
    [InlineData(HttpStatusCode.PreconditionFailed, DeleteStatus.Conflict)]
    public async Task DeleteScreen_sends_if_match_and_maps_status(HttpStatusCode status, DeleteStatus expected)
    {
        var handler = new FakeHttpHandler().On("DELETE", Root + "/screens/home", _ => FakeHttpHandler.Status(status));

        var result = await handler.CreateClient().DeleteScreenAsync("home", "e7");

        Assert.Equal(expected, result);
        Assert.Equal("\"e7\"", handler.Requests.Single().Headers["If-Match"]);
    }

    [Fact]
    public async Task Validate_posts_validate_request()
    {
        var handler = new FakeHttpHandler().OnJson("POST", Root + "/validate", new ValidationReport { IsValid = true, Rules = [new ScreenRule { Kind = RuleKind.Calc, Target = "t", Expression = "1" }] }, XamlRJsonContext.Default.ValidationReport);

        var report = await handler.CreateClient().ValidateAsync(Xaml, isResourcePack: true);

        Assert.True(report.IsValid);
        Assert.Single(report.Rules);
        var sent = JsonSerializer.Deserialize(handler.Requests.Single().Body!, XamlRJsonContext.Default.ValidateScreenRequest)!;
        Assert.True(sent.IsResourcePack);
        Assert.Equal(Xaml, sent.Xaml);
    }

    [Fact]
    public async Task Resource_pack_get_uses_etag_header_and_put_handles_all_outcomes()
    {
        // Like the server: GET carries the store's concurrency token in the ETag header, PUT responses do not.
        var current = (Version: "v1", Tag: "tag1");
        var handler = new FakeHttpHandler()
            .On("GET", Root + "/resources", _ =>
            {
                var response = FakeHttpHandler.Json(new ResourcePack { Version = current.Version, Xaml = "<ResourceDictionary />" }, XamlRJsonContext.Default.ResourcePack);
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"" + current.Tag + "\"");
                return response;
            })
            .On("PUT", Root + "/resources", r =>
            {
                var request = JsonSerializer.Deserialize(r.Body!, XamlRJsonContext.Default.SaveScreenRequest)!;
                if (request.ExpectedETag != current.Tag)
                {
                    return FakeHttpHandler.Json(new ResourcePack { Version = current.Version, Xaml = "<ResourceDictionary />" }, XamlRJsonContext.Default.ResourcePack, HttpStatusCode.Conflict);
                }

                current = ("v2", "tag2");
                return FakeHttpHandler.Json(new ResourcePack { Version = "v2", Xaml = request.Xaml }, XamlRJsonContext.Default.ResourcePack);
            });
        var client = handler.CreateClient();

        var pack = await client.GetResourcePackAsync();
        Assert.Equal(("v1", "tag1"), (pack!.Version, pack.ETag));

        var saved = await client.PutResourcePackAsync("<ResourceDictionary />", pack.ETag);
        Assert.Equal(SaveStatus.Replaced, saved.Status);
        Assert.Equal(("v2", "tag2"), (saved.Value!.Version, saved.Value.ETag));

        var conflict = await client.PutResourcePackAsync("<ResourceDictionary />", "stale");
        Assert.Equal(SaveStatus.Conflict, conflict.Status);
        Assert.Equal(("v2", "tag2"), (conflict.Current!.Version, conflict.Current.ETag));

        Assert.Null(await new FakeHttpHandler().CreateClient().GetResourcePackAsync());
    }

    [Fact]
    public async Task Resource_pack_put_returns_report_on_422()
    {
        var handler = new FakeHttpHandler().OnReport("PUT", Root + "/resources", new XamlDiagnostic { Code = "sanitizer/root" });

        var result = await handler.CreateClient().PutResourcePackAsync("<x/>");

        Assert.Equal("sanitizer/root", result.Report!.Diagnostics.Single().Code);
    }

    [Fact]
    public async Task Sends_api_key_bearer_token_and_protocol_headers()
    {
        var handler = new FakeHttpHandler().OnJson("GET", Root + "/manifest", new DesignerManifest(), XamlRJsonContext.Default.DesignerManifest);
        var client = handler.CreateClient(o =>
        {
            o.ApiKey = "secret";
            o.AccessTokenProvider = _ => ValueTask.FromResult<string?>("tok");
        });

        await client.GetManifestAsync();

        var headers = handler.Requests.Single().Headers;
        Assert.Equal("secret", headers[XamlRManagementClientOptions.DefaultApiKeyHeader]);
        Assert.Equal("Bearer tok", headers["Authorization"]);
        Assert.Equal(ProtocolVersion.Current, headers[XamlRConstants.ProtocolHeader]);
    }

    [Fact]
    public async Task Without_credentials_no_auth_headers_are_sent()
    {
        var handler = new FakeHttpHandler().OnJson("GET", Root + "/screens", new List<ScreenSummary>(), XamlRJsonContext.Default.ListScreenSummary);

        await handler.CreateClient().ListScreensAsync();

        var headers = handler.Requests.Single().Headers;
        Assert.False(headers.ContainsKey("Authorization"));
        Assert.False(headers.ContainsKey(XamlRManagementClientOptions.DefaultApiKeyHeader));
    }

    [Fact]
    public async Task Custom_prefix_and_base_path_are_honoured()
    {
        var handler = new FakeHttpHandler().OnJson("GET", "/app/api/tn/admin/manifest", new DesignerManifest(), XamlRJsonContext.Default.DesignerManifest);
        var client = handler.CreateClient(o =>
        {
            o.BaseAddress = new Uri("http://server.test/app");
            o.PathPrefix = "api/tn/";
        });

        await client.GetManifestAsync();

        Assert.Equal(new Uri("http://server.test/app/api/tn/"), client.EndpointRoot);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Non_validation_failures_throw_with_status(HttpStatusCode status)
    {
        var handler = new FakeHttpHandler().On("PUT", Root + "/screens/home", _ => FakeHttpHandler.Status(status, "nope"));

        var ex = await Assert.ThrowsAsync<XamlRManagementException>(() => handler.CreateClient().SaveScreenAsync("home", Xaml, null));

        Assert.Equal(status, ex.StatusCode);
        Assert.Equal("nope", ex.ResponseBody);
    }

    [Fact]
    public async Task Transport_failure_is_wrapped()
    {
        var handler = new FakeHttpHandler().On("GET", Root + "/manifest", _ => throw new HttpRequestException("refused"));

        var ex = await Assert.ThrowsAsync<XamlRManagementException>(() => handler.CreateClient().GetManifestAsync());

        Assert.Null(ex.StatusCode);
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Empty_screen_id_is_rejected(string id) => Assert.Throws<ArgumentException>(() => XamlRManagementClient.ScreenPath(id));

    [Fact]
    public void Screen_path_escapes_segments_but_keeps_slashes()
        => Assert.Equal("admin/screens/a%20b/c", XamlRManagementClient.ScreenPath("/a b/c/"));

    [Fact]
    public void Missing_base_address_is_reported()
        => Assert.Throws<InvalidOperationException>(() => new XamlRManagementClient(new HttpClient(new FakeHttpHandler())).EndpointRoot);

    [Fact]
    public async Task DI_registration_resolves_a_configured_client()
    {
        var handler = new FakeHttpHandler().OnJson("GET", "/_xamlr/admin/manifest", new DesignerManifest { KnownActions = ["a.b"] }, XamlRJsonContext.Default.DesignerManifest);
        var services = new ServiceCollection();
        services.AddXamlRManagementClient(o =>
        {
            o.BaseAddress = new Uri("http://di.test");
            o.ApiKey = "di-key";
        }).ConfigurePrimaryHttpMessageHandler(() => handler);

        using var provider = services.BuildServiceProvider();
        var manifest = await provider.GetRequiredService<XamlRManagementClient>().GetManifestAsync();

        Assert.Equal(["a.b"], manifest.KnownActions);
        Assert.Equal("di-key", handler.Requests.Single().Headers[XamlRManagementClientOptions.DefaultApiKeyHeader]);
    }

    [Fact]
    public async Task Designer_registration_registers_only_client_and_session()
    {
        var handler = new FakeHttpHandler().OnJson("GET", "/custom/admin/manifest", new DesignerManifest(), XamlRJsonContext.Default.DesignerManifest);
        var services = new ServiceCollection();
        services.AddXamlRDesigner(o =>
        {
            o.ServerUrl = "http://designer.test";
            o.PathPrefix = "/custom";
        }).ConfigurePrimaryHttpMessageHandler(() => handler);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<XamlR.Designer.Model.DesignerSession>();

        Assert.True(await session.EnsureLoadedAsync());
        Assert.NotNull(session.Catalog);
        Assert.Equal("designer.test", handler.Requests.Single().Uri.Host);
        Assert.DoesNotContain(services, d => d.ServiceType.FullName?.Contains("RazorComponents", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Designer_without_server_url_uses_the_http_client_base_address()
    {
        var handler = new FakeHttpHandler().OnJson("GET", "/_xamlr/admin/manifest", new DesignerManifest(), XamlRJsonContext.Default.DesignerManifest);
        var services = new ServiceCollection();
        services.AddXamlRDesigner()
            .ConfigureHttpClient(http => http.BaseAddress = new Uri("http://same-origin.test/"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<XamlRManagementClient>().GetManifestAsync();

        Assert.Equal("same-origin.test", handler.Requests.Single().Uri.Host);
    }
}
