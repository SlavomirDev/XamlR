using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Server.Tests.Screens;

namespace XamlR.Server.Tests
{
    /// <summary>Server behaviour tested with purpose-built screens in an in-memory app.</summary>
    public sealed class CustomAppTests
    {
        [Fact]
        public async Task RequiresActions_renders_the_fallback_or_answers_unsupported()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync();

            var scan = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("scan")));
            Assert.Contains("Enter the code manually", scan.Xaml, StringComparison.Ordinal);

            var photo = Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("photo")));
            Assert.Equal(ErrorCodes.Unsupported, photo.Code);

            using var camera = app.CreateClient();
            await camera.HelloAsync(h => h.SupportedActions.Add("device.camera"));
            var full = Assert.IsType<ShowScreen>(Assert.Single(await camera.ScreenAsync("scan")));
            Assert.Contains("Scan with the camera", full.Xaml, StringComparison.Ordinal);
            Assert.IsType<ShowScreen>(Assert.Single(await camera.ScreenAsync("photo")));
        }

        [Fact]
        public async Task MinAppVersion_selects_the_screen_variant()
        {
            await using var app = await TestApp.StartAsync();
            using var oldApp = app.CreateClient();
            await oldApp.HelloAsync(h => h.AppVersion = "1.5.0");
            Assert.Contains("News v1", Assert.IsType<ShowScreen>(Assert.Single(await oldApp.ScreenAsync("news"))).Xaml, StringComparison.Ordinal);
            var v1Event = Assert.IsType<UpdateValues>(Assert.Single(await oldApp.EventAsync("news", "news.which")));
            Assert.Equal("v1", TestValues.Get(v1Event.Values, "variant"));

            using var newApp = app.CreateClient();
            await newApp.HelloAsync(h => h.AppVersion = "2.1");
            Assert.Contains("News v2", Assert.IsType<ShowScreen>(Assert.Single(await newApp.ScreenAsync("news"))).Xaml, StringComparison.Ordinal);
            var v2Event = Assert.IsType<UpdateValues>(Assert.Single(await newApp.EventAsync("news", "news.which")));
            Assert.Equal("v2", TestValues.Get(v2Event.Values, "variant"));
        }

        [Theory]
        [InlineData("evil-xaml")]
        [InlineData("evil-rule")]
        [InlineData("evil-key")]
        public async Task Unsafe_screens_are_never_sent(string screenId)
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync(modes: RenderMode.InteractiveClient);

            var error = Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync(screenId)));
            Assert.Equal(ErrorCodes.InvalidMarkup, error.Code);
            Assert.DoesNotContain("WebView", error.Message ?? string.Empty, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Custom_controls_are_allowed_only_when_the_client_announced_them()
        {
            await using var app = await TestApp.StartAsync();
            using var plain = app.CreateClient();
            await plain.HelloAsync();
            Assert.Equal(ErrorCodes.InvalidMarkup, Assert.IsType<ErrorMessage>(Assert.Single(await plain.ScreenAsync("rating"))).Code);

            using var rich = app.CreateClient();
            await rich.HelloAsync(h => h.SupportedControls.Add("rating"));
            Assert.IsType<ShowScreen>(Assert.Single(await rich.ScreenAsync("rating")));
        }

        [Fact]
        public async Task Authorize_attributes_protect_screens_and_actions()
        {
            await using var app = await TestApp.StartAsync();
            using var anonymous = app.CreateClient();
            await anonymous.HelloAsync();
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(await anonymous.ScreenAsync("admin"))).Code);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.LastStatus);

            using var user = app.CreateClient("alice");
            await user.HelloAsync();
            Assert.Equal(ErrorCodes.Forbidden, Assert.IsType<ErrorMessage>(Assert.Single(await user.ScreenAsync("admin"))).Code);
            Assert.Equal(HttpStatusCode.Forbidden, user.LastStatus);
            Assert.IsType<ShowScreen>(Assert.Single(await user.ScreenAsync("profile")));
            Assert.Equal(ErrorCodes.Forbidden, Assert.IsType<ErrorMessage>(Assert.Single(await user.EventAsync("profile", "profile.delete"))).Code);
            Assert.IsType<UpdateValues>(Assert.Single(await user.EventAsync("profile", "profile.rename")));

            using var admin = app.CreateClient("root", "admin");
            await admin.HelloAsync();
            Assert.IsType<ShowScreen>(Assert.Single(await admin.ScreenAsync("admin")));
            await admin.ScreenAsync("profile");
            Assert.IsType<UpdateValues>(Assert.Single(await admin.EventAsync("profile", "profile.delete")));
        }

        [Fact]
        public async Task A_session_is_bound_to_its_user()
        {
            await using var app = await TestApp.StartAsync();
            using var alice = app.CreateClient("alice");
            await alice.HelloAsync();
            await alice.ScreenAsync("profile");

            // Another user's session id is rejected with session_expired, so the caller must send hello and gets its own session.
            using var mallory = app.CreateClient("mallory");
            mallory.SessionId = alice.SessionId;
            Assert.Equal(ErrorCodes.SessionExpired, Assert.IsType<ErrorMessage>(Assert.Single(await mallory.ScreenAsync("profile"))).Code);

            using var anonymous = app.CreateClient();
            anonymous.SessionId = alice.SessionId;
            Assert.Equal(ErrorCodes.SessionExpired, Assert.IsType<ErrorMessage>(Assert.Single(await anonymous.ScreenAsync("profile"))).Code);

            // Alice's session is untouched by those attempts.
            Assert.IsType<ShowScreen>(Assert.Single(await alice.ScreenAsync("profile")));
        }

        [Fact]
        public async Task An_anonymous_session_is_not_adopted_by_a_user_that_signs_in_elsewhere()
        {
            // Session fixation: an id handed out before a sign-in must not become the signed-in user's session.
            await using var app = await TestApp.StartAsync();
            using var anonymous = app.CreateClient();
            await anonymous.HelloAsync();

            using var alice = app.CreateClient("alice");
            alice.SessionId = anonymous.SessionId;
            Assert.Equal(ErrorCodes.SessionExpired, Assert.IsType<ErrorMessage>(Assert.Single(await alice.ScreenAsync("profile"))).Code);

            await alice.HelloAsync();
            Assert.NotEqual(anonymous.SessionId, alice.SessionId);
            Assert.IsType<ShowScreen>(Assert.Single(await alice.ScreenAsync("profile")));
        }

        [Fact]
        public async Task RequireAuthenticatedUser_answers_401()
        {
            await using var app = await TestApp.StartAsync(requireAuthenticatedUser: true);
            using var anonymous = app.CreateClient();
            var (status, batch) = await anonymous.PostAsync("hello", TnClient.DefaultHello());
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);

            using var user = app.CreateClient("alice");
            Assert.IsType<HelloAck>(Assert.Single(await user.HelloAsync()));
        }

        [Fact]
        public async Task Sessions_expire_after_the_sliding_timeout()
        {
            var clock = new ManualTimeProvider();
            await using var app = await TestApp.StartAsync(services => services.AddSingleton<TimeProvider>(clock));
            using var client = app.CreateClient();
            await client.HelloAsync();
            await client.ScreenAsync("state");

            clock.Advance(TimeSpan.FromMinutes(15));
            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("state")));
            clock.Advance(TimeSpan.FromMinutes(15));
            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("state")));

            clock.Advance(TimeSpan.FromMinutes(21));
            Assert.Equal(ErrorCodes.SessionExpired, Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("state"))).Code);
            Assert.Equal(ErrorCodes.SessionExpired, Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("state", "state.inc"))).Code);
        }

        [Fact]
        public async Task SessionState_is_injected_and_persisted()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync();
            await client.ScreenAsync("state");
            await client.EventAsync("state", "state.inc");
            var second = Assert.IsType<UpdateValues>(Assert.Single(await client.EventAsync("state", "state.inc")));
            Assert.Equal(2m, TestValues.Get(second.Values, "n"));
            var reshow = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("state")));
            Assert.Equal(2m, TestValues.Get(reshow.Values, "n"));
        }

        [Fact]
        public async Task ReplaceNode_is_sanitized_and_revisioned()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync();
            var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("tree")));

            var replace = Assert.IsType<ReplaceNode>(Assert.Single(await client.EventAsync("tree", "tree.replace")));
            Assert.Equal("box", replace.NodeName);
            Assert.True(replace.Rev > show.Rev);
            Assert.Contains("Replaced", replace.Xaml, StringComparison.Ordinal);

            var evil = Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("tree", "tree.evil")));
            Assert.Equal(ErrorCodes.InvalidMarkup, evil.Code);

            // ReplaceNode does not start a new screen: events with the ShowScreen revision stay valid.
            Assert.IsType<ReplaceNode>(Assert.Single(await client.EventAsync("tree", "tree.replace", rev: show.Rev)));
        }

        [Fact]
        public async Task Show_from_an_event_starts_a_new_screen_revision()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync();
            var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("tree")));
            var reshow = Assert.IsType<ShowScreen>(Assert.Single(await client.EventAsync("tree", "tree.show")));
            Assert.True(reshow.Rev > show.Rev);
            Assert.Equal(ErrorCodes.StaleRevision, Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("tree", "tree.replace", rev: show.Rev))).Code);
        }

        [Fact]
        public async Task Exceptions_become_internal_errors_without_details()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync();

            var render = Assert.IsType<ErrorMessage>(Assert.Single(await client.ScreenAsync("boom")));
            Assert.Equal(ErrorCodes.Internal, render.Code);
            Assert.DoesNotContain("secret", render.Message ?? string.Empty, StringComparison.Ordinal);

            await client.ScreenAsync("tree");
            var handler = Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("tree", "tree.throw", eventId: "x1")));
            Assert.Equal(ErrorCodes.Internal, handler.Code);
            Assert.Equal("x1", handler.EventId);
            Assert.DoesNotContain("secret", handler.Message ?? string.Empty, StringComparison.Ordinal);
        }

        [Fact]
        public async Task ScreenMeta_sets_the_render_mode_and_the_attribute_wins()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync(modes: [RenderMode.InteractiveClient, RenderMode.InteractiveServer]);

            var meta = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("meta")));
            Assert.Equal(RenderMode.InteractiveClient, meta.RenderMode);
            Assert.Equal("Meta title", meta.Title);

            var attribute = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("tree")));
            Assert.Equal(RenderMode.Static, attribute.RenderMode);
        }

        [Fact]
        public async Task Render_mode_falls_back_to_Static_when_the_endpoint_did_not_enable_it()
        {
            await using var app = await TestApp.StartAsync(enableInteractiveServer: false);
            using var client = app.CreateClient();
            await client.HelloAsync(modes: RenderMode.InteractiveServer);
            Assert.Equal(RenderMode.Static, Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("live"))).RenderMode);
        }

        [Fact]
        public async Task Push_inside_an_event_joins_the_event_response()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync(modes: RenderMode.InteractiveServer);
            await client.ScreenAsync("live");
            var batch = await client.EventAsync("live", "live.both");
            var keys = batch.OfType<UpdateValues>().Select(u => u.Values.Keys.Single()).ToArray();
            Assert.Equal(new[] { "direct", "pushed" }, keys);
        }

        [Fact]
        public async Task Misconfiguration_is_detected_at_startup()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddXamlR();
            await using var app = builder.Build();
            Assert.Throws<InvalidOperationException>(() => app.MapXamlR<TestRoot>());

            app.UseXamlR();
            var map = app.MapXamlR<TestRoot>();
            Assert.Throws<InvalidOperationException>(() => map.AddInteractiveServerRenderMode());
            Assert.Throws<InvalidOperationException>(() => app.MapXamlR<TestRoot>());
        }
    }

    /// <summary>A started in-memory app with the test screens.</summary>
    internal sealed class TestApp(WebApplication app) : IAsyncDisposable
    {
        public static async Task<TestApp> StartAsync(
            Action<IServiceCollection>? configure = null,
            bool requireAuthenticatedUser = false,
            bool enableInteractiveServer = true,
            Action<XamlRBuilder>? configureXamlR = null,
            Action<XamlREndpointConventionBuilder>? configureMap = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddAuthentication(TestAuthHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, null);
            builder.Services.AddAuthorization();
            var xamlr = builder.Services.AddXamlR(o =>
            {
                o.RequireAuthenticatedUser = requireAuthenticatedUser;
                o.RateLimit.Enabled = false;
            })
            .AddInteractiveServer()
            .AddInteractiveClient();
            configureXamlR?.Invoke(xamlr);
            configure?.Invoke(builder.Services);

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseXamlR();
            var map = app.MapXamlR<TestRoot>()
                .AddStaticRenderMode()
                .AddInteractiveClientRenderMode()
                .AddScreen<MetaScreen>(m =>
                {
                    m.RenderMode = RenderMode.InteractiveClient;
                    m.Title = "Meta title";
                })
                .AddTemplateActions<SurveyActions>("survey");
            configureMap?.Invoke(map);
            if (enableInteractiveServer)
            {
                map.AddInteractiveServerRenderMode();
            }

            await app.StartAsync();
            app.GetTestServer().BaseAddress = SampleAppFactory.HttpsBase;
            return new TestApp(app);
        }

        public IServiceProvider Services => app.Services;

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
        }
    }

    /// <summary>Authenticates requests carrying <c>X-Test-User</c> (roles from <c>X-Test-Roles</c>).</summary>
    internal sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";
        public const string UserHeader = "X-Test-User";
        public const string RolesHeader = "X-Test-Roles";

        /// <summary>User header value that authenticates a principal without any identifying claim.</summary>
        public const string NoIdUser = "?noid";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Headers[UserHeader].ToString();
            if (user.Length == 0)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = user == NoIdUser ? new List<Claim>() : new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(ClaimTypes.Name, user) };
            claims.AddRange(Request.Headers[RolesHeader].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim(ClaimTypes.Role, r)));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
        }
    }
}

namespace XamlR.Server.Tests.Screens
{
    /// <summary>Root of the test screens.</summary>
    public sealed class TestRoot : IScreenRoot;

    internal static class Views
    {
        public static ScreenView Text(string text) =>
            new(Xaml.ContentView(Xaml.VerticalStackLayout(Xaml.Label(text).AutomationId("text"))).ToXaml());
    }

    [Screen("scan")]
    [RequiresActions("device.camera")]
    public sealed class ScanScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("Scan with the camera"));

        public override Task<ScreenView?> RenderFallbackAsync(ScreenContext ctx) => Task.FromResult<ScreenView?>(Views.Text("Enter the code manually"));
    }

    [Screen("photo")]
    [RequiresActions("device.camera")]
    public sealed class PhotoScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("Take a photo"));
    }

    [Screen("news")]
    public sealed class NewsV1Screen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("News v1"));

        [OnAction("news.which")]
        public Task Which(IUiResponder ui) => ui.Update("variant", "v1");
    }

    [Screen("news")]
    [MinAppVersion("2.0")]
    public sealed class NewsV2Screen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("News v2"));

        [OnAction("news.which")]
        public Task Which(IUiResponder ui) => ui.Update("variant", "v2");
    }

    [Screen("evil-xaml")]
    public sealed class EvilXamlScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(new ScreenView(
            "<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\"><WebView Source=\"https://evil.example\" /></ContentView>"));
    }

    [Screen("evil-rule")]
    [RenderMode(RenderMode.InteractiveClient)]
    public sealed class EvilRuleScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("rules").Calc("total", "Values.a + (("));
    }

    [Screen("evil-key")]
    public sealed class EvilKeyScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("keys").WithValue("user.name", "x"));
    }

    [Screen("rating")]
    public sealed class RatingScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) =>
            Task.FromResult(new ScreenView(Xaml.ContentView(Xaml.Control("rating")).ToXaml()));
    }

    [Screen("admin")]
    [Authorize(Roles = "admin")]
    public sealed class AdminScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("Admin"));
    }

    [Screen("profile")]
    [Authorize]
    public sealed class ProfileScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("Profile of " + ctx.User.Identity?.Name));

        [OnAction("profile.rename")]
        public Task Rename(IUiResponder ui) => ui.Update("renamed", true);

        [OnAction("profile.delete")]
        [Authorize(Roles = "admin")]
        public Task Delete(IUiResponder ui) => ui.Update("deleted", true);
    }

    [Screen("state")]
    public sealed class StateScreen(ISessionState state) : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("state").WithValue("n", state.Get<int>("n")));

        [OnAction("state.inc")]
        public Task Inc(IUiResponder ui)
        {
            var n = state.Get<int>("n") + 1;
            state.Set("n", n);
            return ui.Update("n", n);
        }
    }

    [Screen("tree")]
    [RenderMode(RenderMode.Static)]
    public sealed class TreeScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) =>
            Task.FromResult(new ScreenView(Xaml.ContentView(Xaml.VerticalStackLayout(Xaml.Label("Original").XName("box"))).ToXaml()));

        [OnAction("tree.replace")]
        public Task Replace(IUiResponder ui) => ui.ReplaceNode("box", Xaml.ContentView(Xaml.Label("Replaced")).ToXaml());

        [OnAction("tree.evil")]
        public Task Evil(IUiResponder ui) =>
            ui.ReplaceNode("box", "<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\"><Label Text=\"{x:Static Sys.Secret}\" /></ContentView>");

        [OnAction("tree.show")]
        public async Task Show(UiEvent e, IUiResponder ui) => await ui.Show(await RenderAsync(e.Context));

        [OnAction("tree.throw")]
        public Task Throw() => throw new InvalidOperationException("secret connection string");
    }

    [Screen("boom")]
    public sealed class BoomScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => throw new InvalidOperationException("secret details");
    }

    [Screen("meta")]
    public sealed class MetaScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("meta"));
    }

    [Screen("live")]
    [RenderMode(RenderMode.InteractiveServer)]
    public sealed class LiveScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("live"));

        [OnAction("live.both")]
        public async Task Both(UiEvent e, IUiResponder ui)
        {
            await ui.Update("direct", 1);
            await e.Context.Push.Update("pushed", 2);
        }
    }
}
