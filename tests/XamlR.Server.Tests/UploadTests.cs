using System.Net;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Server.Tests.Screens;

namespace XamlR.Server.Tests
{
    /// <summary><c>POST upload/{screenId}?key=&amp;handler=</c> on the sample profile screen (ARCHITECTURE §19).</summary>
    public sealed class SampleUploadTests(SampleAppFactory factory) : IClassFixture<SampleAppFactory>
    {
        private const string Handler = "avatar.upload";

        internal static byte[] Png(int size = 64)
        {
            var data = new byte[size];
            byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            signature.CopyTo(data, 0);
            return data;
        }

        private async Task<TnClient> ProfileAsync()
        {
            var client = factory.CreateTnClient();
            await client.HelloAsync(null, RenderMode.InteractiveClient);
            await client.SignInToSampleAsync();
            var show = (await client.ScreenAsync("profile")).OfType<ShowScreen>().Single();
            Assert.Contains("upload=avatar.upload", show.Xaml, StringComparison.Ordinal);
            Assert.Equal("No avatar yet.", show.Values["avatarStatus"].GetString());
            return client;
        }

        private static ErrorMessage SingleError(IReadOnlyList<ServerMessage> batch) => Assert.IsType<ErrorMessage>(Assert.Single(batch));

        [Fact]
        public async Task Avatar_upload_replies_with_the_result_and_extra_values_and_persists_them()
        {
            using var client = await ProfileAsync();
            var (status, batch) = await client.UploadAsync("profile", "avatar", Handler, ("../me.png", "image/png", Png(2048)));

            Assert.Equal(HttpStatusCode.OK, status);
            var update = Assert.IsType<UpdateValues>(Assert.Single(batch));
            Assert.Equal("profile", update.ScreenId);
            Assert.Equal("me.png", update.Values["avatar"].GetProperty("name").GetString());
            Assert.Equal(2048, update.Values["avatar"].GetProperty("size").GetInt64());
            Assert.StartsWith("Uploaded me.png (", update.Values["avatarStatus"].GetString(), StringComparison.Ordinal);

            var again = (await client.ScreenAsync("profile")).OfType<ShowScreen>().Single();
            Assert.Equal(update.Values["avatarStatus"].GetString(), again.Values["avatarStatus"].GetString());
            Assert.Equal("me.png", again.Values["avatar"].GetProperty("name").GetString());
        }

        [Fact]
        public async Task Content_that_does_not_match_its_claimed_type_is_415()
        {
            using var client = await ProfileAsync();
            var (status, batch) = await client.UploadAsync("profile", "avatar", Handler, ("me.png", "image/png", Encoding.UTF8.GetBytes("not really an image")));

            Assert.Equal(HttpStatusCode.UnsupportedMediaType, status);
            Assert.Equal(ErrorCodes.UnsupportedMediaType, SingleError(batch).Code);
        }

        [Fact]
        public async Task Content_the_server_cannot_verify_is_not_accepted_through_a_wildcard()
        {
            // image/* must not let a client label arbitrary bytes (an SVG with a script) as an image.
            using var client = await ProfileAsync();
            var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
            var (status, _) = await client.UploadAsync("profile", "avatar", Handler, ("me.svg", "image/svg+xml", svg));

            Assert.Equal(HttpStatusCode.UnsupportedMediaType, status);
        }

        [Fact]
        public async Task A_type_outside_the_allow_list_is_415()
        {
            using var client = await ProfileAsync();
            var (status, _) = await client.UploadAsync("profile", "avatar", Handler, ("notes.txt", "text/plain", Encoding.UTF8.GetBytes("hello")));

            Assert.Equal(HttpStatusCode.UnsupportedMediaType, status);
        }

        [Fact]
        public async Task A_file_over_the_declared_size_is_413()
        {
            using var client = await ProfileAsync();
            var (status, batch) = await client.UploadAsync("profile", "avatar", Handler, ("big.png", "image/png", Png((5 * 1024 * 1024) + 1)));

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
            Assert.Equal(ErrorCodes.PayloadTooLarge, SingleError(batch).Code);
        }

        [Fact]
        public async Task More_files_than_declared_is_413()
        {
            using var client = await ProfileAsync();
            var (status, batch) = await client.UploadAsync("profile", "avatar", Handler, ("a.png", "image/png", Png()), ("b.png", "image/png", Png()));

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
            Assert.Equal(ErrorCodes.PayloadTooLarge, SingleError(batch).Code);
        }

        [Fact]
        public async Task The_designer_manifest_lists_upload_handlers()
        {
            using var admin = Management.Admin(factory);
            var manifest = await Management.ReadAsync(await admin.GetAsync("/_xamlr/admin/manifest"), XamlR.Protocol.Serialization.XamlRJsonContext.Default.DesignerManifest);

            var avatar = Assert.Single(manifest.UploadHandlers, h => h.Name == Handler);
            Assert.Equal(["image/*"], avatar.AllowedTypes);
            Assert.Equal(5 * 1024 * 1024, avatar.MaxSizeBytes);
            Assert.Equal(1, avatar.MaxCount);
            Assert.False(string.IsNullOrEmpty(avatar.Description));
        }

        [Fact]
        public async Task A_key_or_handler_the_screen_does_not_declare_is_rejected()
        {
            using var client = await ProfileAsync();

            var (wrongKey, _) = await client.UploadAsync("profile", "photo", Handler, ("a.png", "image/png", Png()));
            Assert.Equal(HttpStatusCode.BadRequest, wrongKey);

            var (unknown, batch) = await client.UploadAsync("profile", "avatar", "nope.upload", ("a.png", "image/png", Png()));
            Assert.Equal(HttpStatusCode.OK, unknown);
            Assert.Equal(ErrorCodes.NotFound, SingleError(batch).Code);
        }

        [Fact]
        public async Task Uploads_go_only_to_the_current_screen_and_need_a_session()
        {
            using var client = await ProfileAsync();
            await client.ScreenAsync("login");

            var (_, stale) = await client.UploadAsync("profile", "avatar", Handler, ("a.png", "image/png", Png()));
            Assert.Equal(ErrorCodes.StaleRevision, SingleError(stale).Code);

            var (undeclared, _) = await client.UploadAsync("login", "avatar", Handler, ("a.png", "image/png", Png()));
            Assert.Equal(HttpStatusCode.BadRequest, undeclared);

            client.SessionId = null;
            var (_, expired) = await client.UploadAsync("profile", "avatar", Handler, ("a.png", "image/png", Png()));
            Assert.Equal(ErrorCodes.SessionExpired, SingleError(expired).Code);
        }

        [Fact]
        public async Task Plain_http_is_rejected_when_https_is_required()
        {
            using var https = await ProfileAsync();
            var http = factory.CreateClient(new() { BaseAddress = new Uri("http://localhost/") });
            using var client = new TnClient(http) { SessionId = https.SessionId };

            var (status, _) = await client.UploadAsync("profile", "avatar", Handler, ("a.png", "image/png", Png()));
            Assert.Equal(HttpStatusCode.BadRequest, status);
        }
    }

    /// <summary>Sample screens on dialect 1.1 (ARCHITECTURE §16–§18): animated login card, reorderable wishlist.</summary>
    public sealed class SampleDialectTests(SampleAppFactory factory) : IClassFixture<SampleAppFactory>
    {
        [Fact]
        public async Task Failed_logins_bump_the_attempt_counter_that_shakes_the_card()
        {
            using var client = factory.CreateTnClient();
            await client.HelloAsync();
            var show = (await client.ScreenAsync("login")).OfType<ShowScreen>().Single();
            Assert.Contains("xr:Animate.OnChange=\"Shake(ms=360)\"", show.Xaml, StringComparison.Ordinal);
            Assert.Equal(0, show.Values["attempt"].GetInt32());

            for (var expected = 1; expected <= 2; expected++)
            {
                var update = (await client.EventAsync("login", "auth.login", values: new { email = "a@b.c", password = "wrong" })).OfType<UpdateValues>().Single();
                Assert.Equal(expected, update.Values["attempt"].GetInt32());
                Assert.Equal("Invalid email or password.", update.Values["error"].GetString());
            }
        }

        [Fact]
        public async Task Wishlist_reorder_is_validated_and_persisted()
        {
            using var client = factory.CreateTnClient();
            await client.HelloAsync(null, RenderMode.InteractiveClient);
            var show = (await client.ScreenAsync("wishlist")).OfType<ShowScreen>().Single();
            Assert.Equal(RenderMode.InteractiveClient, show.RenderMode);
            Assert.Contains("CanReorderItems=\"True\"", show.Xaml, StringComparison.Ordinal);
            Assert.Contains("local.add", show.Xaml, StringComparison.Ordinal);
            Assert.Equal(3, show.Values["items"].GetArrayLength());
            Assert.Contains(show.Rules, r => r.Kind == RuleKind.Calc && r.Target == "count" && r.Expression == "len(Values.items)");

            var bad = (await client.EventAsync("wishlist", "wishlist.reorder", values: new { items = Items("Mug", " ") })).OfType<UpdateValues>().Single();
            Assert.False(string.IsNullOrEmpty(bad.Values["error"].GetString()));

            var ok = (await client.EventAsync("wishlist", "wishlist.reorder", values: new { items = Items("Tea", "Mug") })).OfType<UpdateValues>().Single();
            Assert.Equal(2, ok.Values["count"].GetInt32());

            var again = (await client.ScreenAsync("wishlist", cacheMiss: true)).OfType<ShowScreen>().Single();
            Assert.Equal(["Tea", "Mug"], again.Values["items"].EnumerateArray().Select(i => i.GetProperty("title").GetString()!).ToArray());
        }

        private static List<Dictionary<string, object?>> Items(params string[] titles) =>
            [.. titles.Select(t => new Dictionary<string, object?>(StringComparer.Ordinal) { ["title"] = t })];
    }

    /// <summary>Upload limits and authorization with custom handlers.</summary>
    public sealed class UploadHandlerTests
    {
        private static Task<TestApp> StartAsync() =>
            TestApp.StartAsync(
                configureXamlR: tn => tn
                    .AddUploadHandler<DocsUploadHandler>("docs.upload", o =>
                    {
                        o.MaxCount = 3;
                        o.AllowedTypes.Add(".pdf");
                    })
                    .AddUploadHandler<SecretUploadHandler>("secret.upload"));

        private static (string, string, byte[]) Pdf(string name, int size = 100)
        {
            var data = new byte[size];
            Encoding.ASCII.GetBytes("%PDF-1.7").CopyTo(data, 0);
            return (name, "application/pdf", data);
        }

        private static async Task<TnClient> OpenAsync(TestApp app, string? user = null, params string[] roles)
        {
            var client = app.CreateClient(user, roles);
            await client.HelloAsync();
            Assert.IsType<ShowScreen>((await client.ScreenAsync("docs-upload")).Single());
            return client;
        }

        [Fact]
        public async Task Several_files_reply_with_a_list_and_the_stricter_limits_win()
        {
            await using var app = await StartAsync();
            using var client = await OpenAsync(app);

            var (ok, batch) = await client.UploadAsync("docs-upload", "docs", "docs.upload", Pdf("a.pdf"), Pdf("b.pdf"));
            Assert.Equal(HttpStatusCode.OK, ok);
            var names = Assert.IsType<UpdateValues>(Assert.Single(batch)).Values["docs"].EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(["a.pdf:0/2", "b.pdf:1/2"], names);

            // The screen declares maxCount=2 and maxSize=1KB; the handler allows 3 files of 10 MB: the stricter limit wins.
            var (tooMany, tooManyBatch) = await client.UploadAsync("docs-upload", "docs", "docs.upload", Pdf("a.pdf"), Pdf("b.pdf"), Pdf("c.pdf"));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooMany);
            Assert.Equal(ErrorCodes.PayloadTooLarge, Assert.IsType<ErrorMessage>(Assert.Single(tooManyBatch)).Code);

            var (tooBig, _) = await client.UploadAsync("docs-upload", "docs", "docs.upload", Pdf("big.pdf", 2048));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooBig);

            var (png, pngBatch) = await client.UploadAsync("docs-upload", "docs", "docs.upload", ("a.pdf", "application/pdf", SampleUploadTests.Png()));
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, png);
            Assert.Equal(ErrorCodes.UnsupportedMediaType, Assert.IsType<ErrorMessage>(Assert.Single(pngBatch)).Code);
        }

        [Fact]
        public async Task Authorize_on_the_handler_maps_to_401_and_403()
        {
            await using var app = await StartAsync();

            using (var anonymous = await OpenAsync(app))
            {
                var (status, batch) = await anonymous.UploadAsync("docs-upload", "secret", "secret.upload", Pdf("a.pdf"));
                Assert.Equal(HttpStatusCode.Unauthorized, status);
                Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);
            }

            using (var user = await OpenAsync(app, "bob"))
            {
                var (status, _) = await user.UploadAsync("docs-upload", "secret", "secret.upload", Pdf("a.pdf"));
                Assert.Equal(HttpStatusCode.Forbidden, status);
            }

            using var admin = await OpenAsync(app, "alice", "admin");
            var (adminStatus, adminBatch) = await admin.UploadAsync("docs-upload", "secret", "secret.upload", Pdf("a.pdf"));
            Assert.Equal(HttpStatusCode.OK, adminStatus);
            Assert.Equal("stored", Assert.IsType<UpdateValues>(Assert.Single(adminBatch)).Values["secret"].GetString());
        }

        [Fact]
        public void Invalid_handler_registrations_fail_fast()
        {
            var builder = new ServiceCollection().AddXamlR();
            Assert.ThrowsAny<ArgumentException>(() => builder.AddUploadHandler<DocsUploadHandler>("docs.upload", o => o.MaxCount = 0));
            Assert.ThrowsAny<ArgumentException>(() => builder.AddUploadHandler<DocsUploadHandler>("docs.upload", o => o.AllowedTypes.Add("not a type")));
        }
    }
}

namespace XamlR.Server.Tests.Screens
{
    [Screen("docs-upload")]
    public sealed class DocsUploadScreen : Screen
    {
        public const string Markup = """
            <ContentView xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2009/xaml"
                         xmlns:xr="http://schemas.xamlr.dev/xaml/2026">
              <VerticalStackLayout>
                <Button Text="Docs" xr:Action.Name="device.pickFile"
                        xr:Action.Parameter="docs?types=.pdf,application/pdf&amp;maxSize=1KB&amp;maxCount=2&amp;upload=docs.upload" />
                <Button Text="Secret" xr:Action.Name="device.pickFile" xr:Action.Parameter="secret?upload=secret.upload" />
              </VerticalStackLayout>
            </ContentView>
            """;

        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(new ScreenView(Markup));
    }

    public sealed class DocsUploadHandler : IUploadHandler
    {
        public Task<object?> HandleAsync(UploadContext context) =>
            Task.FromResult<object?>($"{context.FileName}:{context.Index}/{context.Count}");
    }

    [Authorize(Roles = "admin")]
    public sealed class SecretUploadHandler : IUploadHandler
    {
        public Task<object?> HandleAsync(UploadContext context) => Task.FromResult<object?>("stored");
    }
}
