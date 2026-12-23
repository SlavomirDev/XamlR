using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using XamlR.Protocol;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;
using XamlR.Server.Internal;
using XamlR.Server.Redis;
using XamlR.Server.Tests.Screens;

namespace XamlR.Server.Tests
{
    /// <summary>Server hardening: control learning, rate limits, screen policies, management preconditions, caches, sessions, errors.</summary>
    public sealed class HardeningTests
    {
        private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\"";

        // ---- 1. Control learning -------------------------------------------------------------------------------------------

        private static ControlManifestRegistry Registry(bool learn) => new(
            [],
            new ServiceCollection().BuildServiceProvider(),
            Options.Create(new XamlROptions { LearnControlsFromClients = learn }),
            NullLogger<ControlManifestRegistry>.Instance);

        private static XamlControlDescriptor Rating(string version, params string[] attributes) =>
            new() { Alias = "rating", Version = version, Attributes = [.. attributes] };

        [Fact]
        public void Controls_from_hello_are_not_learned_unless_enabled()
        {
            Assert.False(new XamlROptions().LearnControlsFromClients);
            var registry = Registry(learn: false);
            registry.Learn([Rating("1", "StarSize")]);
            Assert.Empty(registry.Learned);
            Assert.Equal(0, registry.LearnedVersion);
        }

        [Fact]
        public void A_version_bump_without_content_change_does_not_invalidate_compiled_screens()
        {
            var registry = Registry(learn: true);
            registry.Learn([Rating("1.0.0", "StarSize")]);
            Assert.Equal(1, registry.LearnedVersion);

            // Patch-version bumps with an identical descriptor do not change the compile cache key.
            for (var patch = 1; patch <= 5; patch++)
            {
                registry.Learn([Rating("1.0." + patch, "StarSize")]);
            }

            Assert.Equal(1, registry.LearnedVersion);
            Assert.Equal("1.0.5", Assert.Single(registry.Learned).Version);

            registry.Learn([Rating("2", "StarSize", "Color")]);
            Assert.Equal(2, registry.LearnedVersion);
            registry.Learn([Rating("1.5", "Other")]);
            Assert.Equal(2, registry.LearnedVersion);
            Assert.Equal(["StarSize", "Color"], Assert.Single(registry.Learned).Attributes);
        }

        [Fact]
        public async Task Hello_does_not_learn_controls_by_default()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync(h => h.Controls.Add(Rating("1", "StarSize")));
            Assert.Empty(app.Services.GetRequiredService<ControlManifestRegistry>().Learned);
        }

        // ---- 2. Rate limiting ----------------------------------------------------------------------------------------------

        private static SampleAppFactory Limited(int perAddress, int hello = 10_000) => new()
        {
            Configure = o =>
            {
                o.RateLimit.RequestPermitLimitPerAddress = perAddress;
                o.RateLimit.HelloPermitLimit = hello;
                o.RateLimit.Window = TimeSpan.FromMinutes(5);
            },
        };

        [Fact]
        public async Task Rotating_the_session_header_does_not_bypass_the_per_address_limit()
        {
            await using var factory = Limited(perAddress: 4);
            using var client = factory.CreateTnClient();
            await client.HelloAsync();

            var statuses = new List<HttpStatusCode>();
            for (var i = 0; i < 5; i++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/data/cart?key=x");
                request.Headers.Add(XamlRConstants.SessionHeader, "forged-" + i);
                statuses.Add((await client.Http.SendAsync(request)).StatusCode);
            }

            // hello + 3 requests fit in the budget of 4; the rest are refused although every session id was new.
            Assert.All(statuses.Take(3), s => Assert.NotEqual(HttpStatusCode.TooManyRequests, s));
            Assert.All(statuses.Skip(3), s => Assert.Equal(HttpStatusCode.TooManyRequests, s));
        }

        [Fact]
        public async Task Screen_and_template_requests_are_rate_limited_per_address()
        {
            await using var factory = Limited(perAddress: 3);
            using var client = factory.CreateTnClient();
            await client.HelloAsync();
            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("login")));
            using var template = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/template/" + TemplateHash.ComputeContent("x"));
            template.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            Assert.Equal(HttpStatusCode.NotFound, (await client.Http.SendAsync(template)).StatusCode);

            var limited = await client.ScreenAsync("login");
            Assert.Equal(HttpStatusCode.TooManyRequests, client.LastStatus);
            Assert.Equal(ErrorCodes.RateLimited, Assert.IsType<ErrorMessage>(Assert.Single(limited)).Code);
            using var again = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/template/" + TemplateHash.ComputeContent("x"));
            again.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await client.Http.SendAsync(again)).StatusCode);
        }

        [Fact]
        public async Task Hub_resume_and_events_are_rate_limited_by_remote_address()
        {
            await using var factory = Limited(perAddress: 10_000, hello: 2);
            await using var hub = factory.CreateHub();
            await hub.StartAsync();
            var ack = (await hub.InvokeAsync("Hello", TnClient.DefaultHello(RenderMode.InteractiveServer))).OfType<HelloAck>().Single();
            Assert.IsType<ResumeAck>((await hub.InvokeAsync("Resume", new Resume { SessionId = ack.SessionId }))[0]);
            var limited = await hub.InvokeAsync("Resume", new Resume { SessionId = ack.SessionId });
            Assert.Equal(ErrorCodes.RateLimited, Assert.IsType<ErrorMessage>(Assert.Single(limited)).Code);

            await using var events = Limited(perAddress: 2);
            await using var eventHub = events.CreateHub();
            await eventHub.StartAsync();
            await eventHub.InvokeAsync("Hello", TnClient.DefaultHello(RenderMode.InteractiveServer));
            await eventHub.InvokeAsync("Event", new ClientEvent { SessionId = "forged-1", EventId = "e1", ScreenId = "clock", Action = "x" });
            var refused = await eventHub.InvokeAsync("Event", new ClientEvent { SessionId = "forged-2", EventId = "e2", ScreenId = "clock", Action = "x" });
            Assert.Equal(ErrorCodes.RateLimited, Assert.IsType<ErrorMessage>(Assert.Single(refused)).Code);
        }

        // ---- 3. Screen policies --------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("admin/*", "admin", true)]
        [InlineData("admin/*", "admin/users/1", true)]
        [InlineData("admin/*", "administrator", false)]
        [InlineData("admin*", "administrator", true)]
        [InlineData("admin*", "admin", true)]
        [InlineData("admin*", "admin/users", true)]
        [InlineData("admin", "admin/users", false)]
        [InlineData("*/edit", "orders/edit", true)]
        public void Patterns_match_as_documented(string pattern, string screenId, bool matches) =>
            Assert.Equal(matches, ScreenPolicyMatcher.Matches(pattern, screenId));

        [Fact]
        public void The_most_specific_pattern_wins_independent_of_order()
        {
            string[][] orders = [["a*c", "ab*"], ["ab*", "a*c"]];
            foreach (var order in orders)
            {
                var policies = order.ToDictionary(p => p, p => "P:" + p, StringComparer.Ordinal);
                Assert.Equal("P:a*c", ScreenPolicyMatcher.Find(policies, "abc"));
            }

            var nested = new Dictionary<string, string>(StringComparer.Ordinal) { ["admin/*"] = "Area", ["admin"] = "Exact", ["admin/users/*"] = "Users", ["*"] = "All" };
            Assert.Equal("Exact", ScreenPolicyMatcher.Find(nested, "admin"));
            Assert.Equal("Users", ScreenPolicyMatcher.Find(nested, "admin/users/1"));
            Assert.Equal("Area", ScreenPolicyMatcher.Find(nested, "admin/settings"));
            Assert.Equal("All", ScreenPolicyMatcher.Find(nested, "administrator"));

            // Same literal count: the longer pattern wins.
            var longer = new Dictionary<string, string>(StringComparer.Ordinal) { ["a*"] = "Short", ["a**"] = "Long" };
            Assert.Equal("Long", ScreenPolicyMatcher.Find(longer, "abc"));
        }

        [Fact]
        public async Task Unknown_screen_policy_names_fail_at_startup()
        {
            var pattern = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                TestApp.StartAsync(configure: s => s.Configure<XamlROptions>(o => o.ScreenPolicies["admin/*"] = "Missing")));
            Assert.Contains("ScreenPolicies[\"admin/*\"] = \"Missing\"", pattern.Message, StringComparison.Ordinal);

            var stored = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                TestApp.StartAsync(configure: s => s.Configure<XamlROptions>(o => o.StoredScreenPolicy = "Nope")));
            Assert.Contains("StoredScreenPolicy = \"Nope\"", stored.Message, StringComparison.Ordinal);

            await using var fine = await TestApp.StartAsync(configure: s =>
            {
                s.AddAuthorizationBuilder().AddPolicy("Admins", p => p.RequireRole("admin"));
                s.Configure<XamlROptions>(o => o.ScreenPolicies["admin/*"] = "Admins");
            });
        }

        [Fact]
        public async Task Screen_policies_apply_to_AllowAnonymous_code_screens()
        {
            await using var open = await TestApp.StartAsync(configureMap: m => m.AddScreen<AnonymousToolsScreen>("admin/tools"));
            using var anyone = open.CreateClient();
            await anyone.HelloAsync();
            Assert.IsType<ShowScreen>(Assert.Single(await anyone.ScreenAsync("admin/tools")));

            await using var app = await TestApp.StartAsync(
                configure: s =>
                {
                    s.AddAuthorizationBuilder().AddPolicy("Admins", p => p.RequireRole("admin"));
                    s.Configure<XamlROptions>(o => o.ScreenPolicies["admin/*"] = "Admins");
                },
                configureMap: m => m.AddScreen<AnonymousToolsScreen>("admin/tools"));

            using var anonymous = app.CreateClient();
            await anonymous.HelloAsync();
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(await anonymous.ScreenAsync("admin/tools"))).Code);
            using var alice = app.CreateClient("alice");
            await alice.HelloAsync();
            Assert.Equal(ErrorCodes.Forbidden, Assert.IsType<ErrorMessage>(Assert.Single(await alice.ScreenAsync("admin/tools"))).Code);
            using var root = app.CreateClient("root", "admin");
            await root.HelloAsync();
            Assert.IsType<ShowScreen>(Assert.Single(await root.ScreenAsync("admin/tools")));
            Assert.Equal(true, TestValues.Get(Assert.IsType<UpdateValues>(Assert.Single(await root.EventAsync("admin/tools", "tools.run"))).Values, "ran"));
        }

        // ---- 4. Startup warning --------------------------------------------------------------------------------------------

        [Fact]
        public void Anonymous_screens_under_sensitive_prefixes_are_reported_at_startup()
        {
            var (warnings, services) = WarningServices(o => { });
            var registry = services.GetRequiredService<ScreenRegistry>();
            registry.Add(typeof(AnonymousToolsScreen), "admin/tools", null);
            registry.Add(typeof(AdminScreen), null, null);
            registry.Add(typeof(TreeScreen), null, null);
            XamlRStartupChecks.WarnAboutAnonymousScreens(services);
            var warning = Assert.Single(warnings);
            Assert.Contains("admin/tools", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("tree", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("admin,", warning, StringComparison.Ordinal);

            var (none, covered) = WarningServices(o => o.ScreenPolicies["admin/*"] = "Admins");
            covered.GetRequiredService<ScreenRegistry>().Add(typeof(AnonymousToolsScreen), "admin/tools", null);
            XamlRStartupChecks.WarnAboutAnonymousScreens(covered);
            Assert.Empty(none);

            Assert.True(XamlRStartupChecks.LooksSensitive("admin"));
            Assert.True(XamlRStartupChecks.LooksSensitive("debug/state"));
            Assert.False(XamlRStartupChecks.LooksSensitive("administrator"));
        }

        private static (ConcurrentQueue<string> Warnings, ServiceProvider Services) WarningServices(Action<XamlROptions> configure)
        {
            var warnings = new ConcurrentQueue<string>();
            var options = new XamlROptions { ScreensPath = "no-such-folder-" + Guid.NewGuid().ToString("N") };
            configure(options);
            var services = new ServiceCollection()
                .AddSingleton(Options.Create(options))
                .AddSingleton<ScreenRegistry>()
                .AddSingleton<ScreenFileCatalog>()
                .AddSingleton(TimeProvider.System)
                .AddLogging(b => b.AddProvider(new CapturingLoggerProvider(warnings)))
                .BuildServiceProvider();
            return (warnings, services);
        }

        // ---- 5. Management preconditions -----------------------------------------------------------------------------------

        private const string Promo = $"<ContentView {Ns} xr:Meta.Title=\"Promo\"><Label Text=\"Hi\" /></ContentView>";

        private static StringContent Save(string xaml, string? expectedETag = null) =>
            Management.Json(new SaveScreenRequest { Xaml = xaml, ExpectedETag = expectedETag }, XamlRJsonContext.Default.SaveScreenRequest);

        [Fact]
        public async Task Changing_an_existing_record_without_an_etag_is_428()
        {
            await using var factory = new SampleAppFactory();
            using var admin = Management.Admin(factory);

            var created = await admin.PutAsync("/_xamlr/admin/screens/promo-428", Save(Promo));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var etag = created.Headers.ETag!.Tag;

            Assert.Equal((HttpStatusCode)428, (await admin.PutAsync("/_xamlr/admin/screens/promo-428", Save(Promo))).StatusCode);
            using var delete = new HttpRequestMessage(HttpMethod.Delete, "/_xamlr/admin/screens/promo-428");
            Assert.Equal((HttpStatusCode)428, (await admin.SendAsync(delete)).StatusCode);

            var replaced = await admin.PutAsync("/_xamlr/admin/screens/promo-428", Save(Promo, etag.Trim('"')));
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
            var forced = await admin.PutAsync("/_xamlr/admin/screens/promo-428", Save(Promo, "*"));
            Assert.Equal(HttpStatusCode.OK, forced.StatusCode);

            using var conditional = new HttpRequestMessage(HttpMethod.Delete, "/_xamlr/admin/screens/promo-428");
            conditional.Headers.IfMatch.Add(forced.Headers.ETag!);
            Assert.Equal(HttpStatusCode.NoContent, (await admin.SendAsync(conditional)).StatusCode);

            const string Pack = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\"><Color x:Key=\"Brand\">#112233</Color></ResourceDictionary>";
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/_xamlr/admin/resources", Save(Pack))).StatusCode);
            Assert.Equal((HttpStatusCode)428, (await admin.PutAsync("/_xamlr/admin/resources", Save(Pack))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/_xamlr/admin/resources", Save(Pack, "*"))).StatusCode);
        }

        // ---- 6. Template cache ---------------------------------------------------------------------------------------------

        [Fact]
        public void Template_cache_evicts_the_least_recently_used_entry_only()
        {
            var cache = new TemplateContentCache(Options.Create(new XamlROptions { TemplateCacheSize = 16 }));
            var hashes = Enumerable.Range(0, 17).Select(i => TemplateHash.ComputeContent("t" + i)).ToList();
            for (var i = 0; i < 16; i++)
            {
                cache.Add(new TemplateContent { Hash = hashes[i], Xaml = "t" + i });
            }

            Assert.NotNull(cache.Get(hashes[0]));   // touch the oldest
            cache.Add(new TemplateContent { Hash = hashes[16], Xaml = "t16" });

            Assert.Equal(16, cache.Count);
            Assert.NotNull(cache.Get(hashes[0]));
            Assert.Null(cache.Get(hashes[1]));      // the least recently used one went, nothing else
            Assert.All(hashes.Skip(2), h => Assert.NotNull(cache.Get(h)));
        }

        [Fact]
        public async Task Template_responses_are_private()
        {
            await using var factory = new SampleAppFactory();
            using var client = factory.CreateTnClient();
            await client.HelloAsync();
            var show = Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("login")));
            using var request = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/template/" + show.XamlHash);
            request.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            var cacheControl = (await client.Http.SendAsync(request)).Headers.CacheControl!;
            Assert.True(cacheControl.Private);
            Assert.False(cacheControl.Public);
            Assert.Contains(cacheControl.Extensions, e => e.Name == "immutable");
        }

        // ---- 7. Session concurrency ----------------------------------------------------------------------------------------

        [Fact]
        public async Task A_concurrent_session_change_answers_stale_rev_over_http_and_the_hub()
        {
            var store = new ConflictingSessionStore();
            await using var factory = new SampleAppFactory();
            using var configured = factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
            {
                s.RemoveAll<ISessionStore>();
                s.AddSingleton<ISessionStore>(store);
            }));
            using var client = new TnClient(configured.CreateClient());
            await client.HelloAsync();
            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("login")));

            store.Conflict = true;
            var batch = await client.ScreenAsync("login");
            Assert.Equal(HttpStatusCode.OK, client.LastStatus);
            Assert.Equal(ErrorCodes.StaleRevision, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);

            store.Conflict = false;
            await using var hub = Hubs.Create(configured.Server);
            await hub.StartAsync();
            var ack = (await hub.InvokeAsync("Hello", TnClient.DefaultHello(RenderMode.InteractiveServer))).OfType<HelloAck>().Single();
            store.Conflict = true;
            var resumed = await hub.InvokeAsync("Resume", new Resume { SessionId = ack.SessionId });
            Assert.Equal(ErrorCodes.StaleRevision, Assert.IsType<ErrorMessage>(Assert.Single(resumed)).Code);
        }

        [Fact]
        public void Redis_envelope_carries_the_version_and_reads_legacy_values()
        {
            Assert.Equal((7L, "{\"id\":\"a\"}"), RedisSessionStore.ParseEnvelope("v7\n{\"id\":\"a\"}"));
            Assert.Equal((0L, "{\"id\":\"a\"}"), RedisSessionStore.ParseEnvelope("{\"id\":\"a\"}"));
            Assert.Equal((0L, "vx\n{}"), RedisSessionStore.ParseEnvelope("vx\n{}"));
        }

        [Fact]
        public async Task Redis_store_detects_a_save_from_another_node_when_a_server_is_configured()
        {
            var configuration = Environment.GetEnvironmentVariable("XAMLR_REDIS");
            if (string.IsNullOrEmpty(configuration))
            {
                return; // Set XAMLR_REDIS=localhost:6379 to run against a real Redis.
            }

            using var redis = await ConnectionMultiplexer.ConnectAsync(configuration);
            var options = Options.Create(new RedisSessionStoreOptions { KeyPrefix = "xamlr-test:" + Guid.NewGuid().ToString("N") + ":" });
            var nodeA = new RedisSessionStore(redis, options);
            var nodeB = new RedisSessionStore(redis, options);
            await nodeA.SaveAsync(new SessionData { Id = "s1", Rev = 1 }, TimeSpan.FromMinutes(1), default);

            var onA = (await nodeA.LoadAsync("s1", default))!;
            var onB = (await nodeB.LoadAsync("s1", default))!;
            onA.Rev = 2;
            await nodeA.SaveAsync(onA, TimeSpan.FromMinutes(1), default);
            onB.Rev = 3;
            var conflict = await Assert.ThrowsAsync<SessionConcurrencyException>(() => nodeB.SaveAsync(onB, TimeSpan.FromMinutes(1), default));
            Assert.Equal((1L, 2L), (conflict.ExpectedVersion, conflict.ActualVersion));
            Assert.Equal(2, (await nodeB.LoadAsync("s1", default))!.Rev);

            // The same instance keeps saving after its own save (its version advanced), with and without sliding.
            onA.Rev = 4;
            await nodeA.SaveAsync(onA, expiry: null, default);
            onA.Rev = 5;
            await nodeA.SaveAsync(onA, TimeSpan.FromMinutes(1), default);
            Assert.Equal(5, (await nodeB.LoadAsync("s1", default))!.Rev);

            // A loaded session that was removed meanwhile is not recreated.
            await nodeB.RemoveAsync("s1", default);
            onA.Rev = 6;
            await nodeA.SaveAsync(onA, TimeSpan.FromMinutes(1), default);
            Assert.Null(await nodeB.LoadAsync("s1", default));
        }

        // ---- 8. Error details ----------------------------------------------------------------------------------------------

        [Fact]
        public async Task Binding_errors_do_not_reveal_parameter_names()
        {
            await using var app = await ConventionTests.ConventionApp.StartAsync(
                files: new() { ["Form.xaml"] = $"<ContentView {Ns}><Label Text=\"x\" /></ContentView>" },
                map: a => a.MapXamlRAction("conv.secret", (int internalAccountId, IUiResponder ui) => ui.Update("ok", internalAccountId)));
            using var client = app.CreateClient();
            await client.HelloAsync();
            await client.ScreenAsync("form");
            foreach (var parameter in new[] { "otherName=1", "not-a-number" })
            {
                var error = Assert.IsType<ErrorMessage>(Assert.Single(await client.EventAsync("form", "conv.secret", parameter)));
                Assert.Equal(ErrorCodes.BadRequest, error.Code);
                Assert.DoesNotContain("internalAccountId", error.Message, StringComparison.OrdinalIgnoreCase);
            }
        }

        // ---- 9. RequireAuthenticatedUser and the management API ------------------------------------------------------------

        [Fact]
        public async Task RequireAuthenticatedUser_leaves_the_management_api_to_its_own_policy()
        {
            await using var app = await ConventionTests.ConventionApp.StartAsync(
                configure: s =>
                {
                    s.Configure<XamlROptions>(o => o.RequireAuthenticatedUser = true);
                    s.AddAuthentication().AddScheme<AuthenticationSchemeOptions, KeyHandler>(KeyHandler.SchemeName, null);
                    s.AddAuthorizationBuilder().AddPolicy("Mgmt", p => p.AddAuthenticationSchemes(KeyHandler.SchemeName).RequireAuthenticatedUser());
                },
                map: a => a.MapXamlRManagement("Mgmt"));

            using var withKey = app.CreateClient();
            withKey.Http.DefaultRequestHeaders.Add(KeyHandler.Header, KeyHandler.Key);
            Assert.Equal(HttpStatusCode.OK, (await withKey.Http.GetAsync("/_xamlr/admin/screens")).StatusCode);

            using var anonymous = app.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.Http.GetAsync("/_xamlr/admin/screens")).StatusCode);

            // The XamlR protocol endpoints still require an authenticated user (default scheme).
            var (status, batch) = await withKey.PostAsync(XamlRConstants.HelloPath, TnClient.DefaultHello());
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);
        }
    }

    /// <summary>An in-memory session store that can pretend another node saved the session in between.</summary>
    internal sealed class ConflictingSessionStore : ISessionStore
    {
        private readonly ConcurrentDictionary<string, string> _sessions = new(StringComparer.Ordinal);
        private volatile bool _conflict;

        public bool Conflict
        {
            get => _conflict;
            set => _conflict = value;
        }

        public Task<SessionData?> LoadAsync(string sessionId, CancellationToken cancellationToken) =>
            Task.FromResult(_sessions.TryGetValue(sessionId, out var json) ? SessionDataSerializer.Deserialize(json) : null);

        public Task SaveAsync(SessionData session, TimeSpan? expiry, CancellationToken cancellationToken)
        {
            if (Conflict)
            {
                throw new SessionConcurrencyException(1, 2);
            }

            _sessions[session.Id] = SessionDataSerializer.Serialize(session);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string sessionId, CancellationToken cancellationToken)
        {
            _sessions.TryRemove(sessionId, out _);
            return Task.CompletedTask;
        }
    }

    /// <summary>Authenticates <c>X-Key: k</c> under its own (non-default) scheme.</summary>
    internal sealed class KeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestKey";
        public const string Header = "X-Key";
        public const string Key = "k";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[Header].ToString() != Key)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "designer")], SchemeName));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
        }
    }

    /// <summary>Collects warning messages.</summary>
    internal sealed class CapturingLoggerProvider(ConcurrentQueue<string> warnings) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(warnings);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                {
                    warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}

namespace XamlR.Server.Tests.Screens
{
    /// <summary>An <c>[AllowAnonymous]</c> code screen registered under an admin id (no <c>[Screen]</c>, so it is added explicitly).</summary>
    [AllowAnonymous]
    public sealed class AnonymousToolsScreen : Screen
    {
        /// <inheritdoc />
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("Tools"));

        /// <summary>An action on the screen.</summary>
        [OnAction("tools.run")]
        public Task Run(IUiResponder ui) => ui.Update("ran", true);
    }
}
