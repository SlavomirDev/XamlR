using System.Net;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Server.Internal;
using XamlR.Server.Tests.Screens;

namespace XamlR.Server.Tests
{
    /// <summary>
    /// XamlR must not take over the application's <see cref="IAuthorizationMiddlewareResultHandler"/>: it decorates it, handles
    /// only authorization failures on its own paths (responding in the protocol format), and passes everything else to the app's handler.
    /// </summary>
    public sealed class AuthorizationHandlerDecorationTests
    {
        [Fact]
        public async Task App_handler_registered_before_AddXamlR_keeps_handling_other_endpoints()
        {
            var appHandler = new AppResultHandler();
            await using var app = await StartAsync(services => services.AddSingleton<IAuthorizationMiddlewareResultHandler>(appHandler), registerAfter: null);
            using var http = app.GetTestServer().CreateClient();

            var response = await http.GetAsync("/private");

            Assert.Equal((HttpStatusCode)418, response.StatusCode);
            Assert.Equal(1, appHandler.Failures);
        }

        [Fact]
        public async Task XamlR_paths_still_get_protocol_401_and_successes_reach_the_app_handler()
        {
            var appHandler = new AppResultHandler();
            await using var app = await StartAsync(services => services.AddSingleton<IAuthorizationMiddlewareResultHandler>(appHandler), registerAfter: null);
            using var anonymous = app.GetTestServer().CreateClient();

            var denied = await HelloAsync(anonymous);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            var error = Assert.IsType<ErrorMessage>(Assert.Single(ProtocolSerializer.DeserializeBatch(await denied.Content.ReadAsStringAsync())));
            Assert.Equal(ErrorCodes.Unauthorized, error.Code);
            Assert.Equal(0, appHandler.Failures);

            using var user = app.GetTestServer().CreateClient();
            user.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "alice");
            var allowed = await HelloAsync(user);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.Equal(1, appHandler.Successes);
        }

        [Fact]
        public async Task The_resolved_handler_wraps_the_app_handler()
        {
            var appHandler = new AppResultHandler();
            await using var app = await StartAsync(services => services.AddSingleton<IAuthorizationMiddlewareResultHandler>(appHandler), registerAfter: null);

            var resolved = Assert.IsType<XamlRAuthorizationResultHandler>(app.Services.GetRequiredService<IAuthorizationMiddlewareResultHandler>());
            Assert.Same(appHandler, resolved.Inner);
        }

        [Fact]
        public async Task Without_an_app_handler_the_default_one_is_wrapped()
        {
            await using var app = await StartAsync(registerBefore: null, registerAfter: null);

            var resolved = Assert.IsType<XamlRAuthorizationResultHandler>(app.Services.GetRequiredService<IAuthorizationMiddlewareResultHandler>());
            Assert.IsType<AuthorizationMiddlewareResultHandler>(resolved.Inner);
            using var http = app.GetTestServer().CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/private")).StatusCode);
        }

        [Fact]
        public async Task App_handler_registered_after_AddXamlR_wins_and_UseXamlR_warns()
        {
            var appHandler = new AppResultHandler();
            var logs = new ListLoggerProvider();
            await using var app = await StartAsync(registerBefore: null, services => services.AddSingleton<IAuthorizationMiddlewareResultHandler>(appHandler), logs);

            Assert.Same(appHandler, app.Services.GetRequiredService<IAuthorizationMiddlewareResultHandler>());
            Assert.Contains(logs.Messages, m => m.Contains("registered after AddXamlR()", StringComparison.Ordinal));
            using var http = app.GetTestServer().CreateClient();
            Assert.Equal((HttpStatusCode)418, (await http.GetAsync("/private")).StatusCode);
        }

        [Fact]
        public async Task Calling_AddXamlR_twice_does_not_stack_decorators()
        {
            var appHandler = new AppResultHandler();
            await using var app = await StartAsync(
                services => services.AddSingleton<IAuthorizationMiddlewareResultHandler>(appHandler),
                registerAfter: services => services.AddXamlR(),
                logs: null);

            var resolved = Assert.IsType<XamlRAuthorizationResultHandler>(app.Services.GetRequiredService<IAuthorizationMiddlewareResultHandler>());
            Assert.Same(appHandler, resolved.Inner);
        }

        private static Task<HttpResponseMessage> HelloAsync(HttpClient http)
        {
            var body = ProtocolSerializer.Serialize(new ClientHello { AppVersion = "1.0.0", Platform = "Test", Locale = "en-US" });
            var request = new HttpRequestMessage(HttpMethod.Post, XamlRConstants.DefaultPathPrefix + "/" + XamlRConstants.HelloPath)
            {
                Content = new StringContent(body, Encoding.UTF8, XamlRConstants.JsonMediaType),
            };
            request.Headers.Add(XamlRConstants.ProtocolHeader, ProtocolVersion.Current);
            return http.SendAsync(request);
        }

        private static async Task<WebApplication> StartAsync(Action<IServiceCollection>? registerBefore, Action<IServiceCollection>? registerAfter, ListLoggerProvider? logs = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            if (logs is not null)
            {
                builder.Logging.AddProvider(logs);
            }

            builder.Services.AddAuthentication(TestAuthHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, null);
            builder.Services.AddAuthorization();
            registerBefore?.Invoke(builder.Services);
            builder.Services.AddXamlR(o => o.RateLimit.Enabled = false);
            registerAfter?.Invoke(builder.Services);

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseXamlR();
            app.MapXamlR<TestRoot>().AddStaticRenderMode().RequireAuthorization();
            app.MapGet("/private", () => "secret").RequireAuthorization();
            await app.StartAsync();
            app.GetTestServer().BaseAddress = SampleAppFactory.HttpsBase;
            return app;
        }

        /// <summary>An application's own handler: responds to failures with 418 and counts calls.</summary>
        private sealed class AppResultHandler : IAuthorizationMiddlewareResultHandler
        {
            private int _failures;
            private int _successes;

            public int Failures => _failures;

            public int Successes => _successes;

            public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
            {
                if (authorizeResult.Succeeded)
                {
                    Interlocked.Increment(ref _successes);
                    await next(context);
                    return;
                }

                Interlocked.Increment(ref _failures);
                context.Response.StatusCode = 418;
            }
        }

        private sealed class ListLoggerProvider : ILoggerProvider
        {
            public List<string> Messages { get; } = [];

            public ILogger CreateLogger(string categoryName) => new ListLogger(Messages);

            public void Dispose()
            {
            }

            private sealed class ListLogger(List<string> messages) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state)
                    where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (messages)
                    {
                        messages.Add(formatter(state, exception));
                    }
                }
            }
        }
    }
}
