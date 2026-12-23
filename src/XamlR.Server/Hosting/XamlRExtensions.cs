using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XamlR.Protocol;
using XamlR.Protocol.Management;
using XamlR.Server;
using XamlR.Server.Internal;
using XamlR.Server.Storage;

namespace XamlR.Server
{
    /// <summary>
    /// Fluent configuration returned by <c>AddXamlR()</c>. Implements <see cref="IXamlRServerBuilder"/>, so storage packages
    /// add their own extensions (e.g. <c>.AddPostgreSqlStorage(...)</c>, <c>.AddFileSystemStorage(dir)</c>).
    /// </summary>
    public sealed class XamlRBuilder : IXamlRServerBuilder
    {
        internal XamlRBuilder(IServiceCollection services) => Services = services;

        /// <summary>The application's service collection.</summary>
        public IServiceCollection Services { get; }

        /// <summary>
        /// Enables the SignalR transport (<see cref="RenderMode.InteractiveServer"/>): the hub at <c>{prefix}/hub</c>
        /// with keep-alive, client timeout and message size limits from <see cref="XamlROptions"/>.
        /// </summary>
        /// <param name="configure">Optional extra hub options.</param>
        public XamlRBuilder AddInteractiveServer(Action<HubOptions>? configure = null)
        {
            Services.AddSignalR();
            Services.AddOptions<HubOptions<XamlRHub>>().Configure<IOptions<XamlROptions>>((hub, tn) =>
            {
                hub.KeepAliveInterval = tn.Value.KeepAliveInterval;
                hub.ClientTimeoutInterval = tn.Value.ClientTimeoutInterval;
                hub.MaximumReceiveMessageSize = tn.Value.MaxHubMessageBytes;
                hub.EnableDetailedErrors = false;
                configure?.Invoke(hub);
            });
            Services.TryAddSingleton<InteractiveServerMarker>();
            return this;
        }

        /// <summary>
        /// Enables <see cref="RenderMode.InteractiveClient"/> screens: client rules (always validated with
        /// <c>RuleExpression</c> before sending) and <c>local.*</c> actions.
        /// </summary>
        public XamlRBuilder AddInteractiveClient()
        {
            Services.TryAddSingleton<InteractiveClientMarker>();
            return this;
        }

        /// <summary>
        /// Serves a resource pack (ARCHITECTURE §7) from a <c>ResourceDictionary</c> XAML file (relative to the content root).
        /// The version is the content hash. The file is validated at startup (<c>UseXamlR</c> fails on invalid XAML).
        /// </summary>
        /// <param name="path">File path, e.g. <c>Resources/theme.xaml</c>.</param>
        public XamlRBuilder AddResourcePack(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            Services.AddSingleton(new ResourcePackSource(path));
            return this;
        }

        /// <summary>Registers third-party controls from a <c>*.controls.json</c> manifest file (relative to the content root).</summary>
        /// <param name="path">Manifest path.</param>
        /// <param name="optional">When <see langword="true"/>, a missing file is skipped instead of failing at startup.</param>
        public XamlRBuilder AddControlManifest(string path, bool optional = false)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            Services.AddSingleton(new ControlManifestSource(null, path, optional));
            return this;
        }

        /// <summary>
        /// Registers third-party controls (ARCHITECTURE §8). Outgoing XAML may use <c>&lt;c:alias&gt;</c> with the descriptor's
        /// attributes and property elements when the client announced the alias in <c>SupportedControls</c>.
        /// </summary>
        /// <param name="manifest">The control pack.</param>
        public XamlRBuilder AddControlManifest(Protocol.Xaml.ControlManifest manifest)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            Services.AddSingleton(new ControlManifestSource(manifest, null, false));
            return this;
        }
        /// <summary>
        /// Registers an upload handler (ARCHITECTURE §19) that screens can target with <c>device.pickFile</c>
        /// <c>upload=</c><paramref name="name"/>. The server re-validates size, type (with magic-byte sniffing) and count.
        /// </summary>
        /// <typeparam name="THandler">Handler type.</typeparam>
        /// <param name="name">Unique name, e.g. <c>avatar.upload</c>.</param>
        /// <param name="configure">Limits: <see cref="UploadHandlerOptions.MaxSize"/>, <see cref="UploadHandlerOptions.AllowedTypes"/>, <see cref="UploadHandlerOptions.MaxCount"/>.</param>
        public XamlRBuilder AddUploadHandler<THandler>(string name, Action<UploadHandlerOptions>? configure = null)
            where THandler : class, IUploadHandler
        {
            UploadRegistration.Add(Services, typeof(THandler), name, configure);
            return this;
        }

        /// <summary>
        /// Registers a data source (ARCHITECTURE §13) that screens can declare by <paramref name="name"/>
        /// (<c>&lt;xr:Source Name="…"&gt;</c> or <see cref="ScreenView.WithData"/>). The source is created per load from a DI scope;
        /// <c>[Authorize]</c> attributes on <typeparamref name="TSource"/> apply.
        /// </summary>
        /// <typeparam name="TSource">Source type.</typeparam>
        /// <param name="name">Unique name, e.g. <c>videos.list</c>.</param>
        /// <param name="describe">Description, parameters and sample data for the designer.</param>
        public XamlRBuilder AddDataSource<TSource>(string name, Action<DataSourceBuilder>? describe = null)
            where TSource : class, IScreenDataSource
        {
            DataSourceRegistration.Add(Services, typeof(TSource), name, describe);
            return this;
        }

        /// <summary>Replaces the session store (default <see cref="InMemorySessionStore"/>).</summary>
        /// <typeparam name="TStore">Store type, created as a singleton through DI.</typeparam>
        public XamlRBuilder AddSessionStore<TStore>()
            where TStore : class, ISessionStore
        {
            Services.RemoveAll<ISessionStore>();
            Services.AddSingleton<ISessionStore, TStore>();
            return this;
        }
    }

    /// <summary>
    /// Returned by <c>MapXamlR&lt;TRoot&gt;()</c>: enables render modes, registers extra screens and applies
    /// endpoint conventions (e.g. <c>RequireAuthorization()</c>) to all XamlR endpoints.
    /// </summary>
    public sealed class XamlREndpointConventionBuilder : IEndpointConventionBuilder
    {
        private readonly IEndpointConventionBuilder _inner;
        private readonly ScreenRegistry _registry;
        private readonly IServiceProvider _services;

        internal XamlREndpointConventionBuilder(IEndpointConventionBuilder inner, ScreenRegistry registry, IServiceProvider services)
        {
            _inner = inner;
            _registry = registry;
            _services = services;
        }

        /// <inheritdoc />
        public void Add(Action<EndpointBuilder> convention) => _inner.Add(convention);

        /// <inheritdoc />
        public void Finally(Action<EndpointBuilder> finallyConvention) => _inner.Finally(finallyConvention);

        /// <summary>Enables <see cref="RenderMode.Static"/> (always available; it is the fallback of the other modes).</summary>
        public XamlREndpointConventionBuilder AddStaticRenderMode()
        {
            _registry.EnableMode(RenderMode.Static);
            return this;
        }

        /// <summary>Enables <see cref="RenderMode.InteractiveServer"/>; requires <c>AddXamlR().AddInteractiveServer()</c>.</summary>
        public XamlREndpointConventionBuilder AddInteractiveServerRenderMode()
        {
            if (_services.GetService<InteractiveServerMarker>() is null)
            {
                throw new InvalidOperationException("Call builder.Services.AddXamlR().AddInteractiveServer() before AddInteractiveServerRenderMode().");
            }

            _registry.EnableMode(RenderMode.InteractiveServer);
            return this;
        }

        /// <summary>Enables <see cref="RenderMode.InteractiveClient"/>; requires <c>AddXamlR().AddInteractiveClient()</c>.</summary>
        public XamlREndpointConventionBuilder AddInteractiveClientRenderMode()
        {
            if (_services.GetService<InteractiveClientMarker>() is null)
            {
                throw new InvalidOperationException("Call builder.Services.AddXamlR().AddInteractiveClient() before AddInteractiveClientRenderMode().");
            }

            _registry.EnableMode(RenderMode.InteractiveClient);
            return this;
        }

        /// <summary>Registers a screen (or configures an already scanned one). The id comes from its <see cref="ScreenAttribute"/>.</summary>
        /// <typeparam name="TScreen">Screen type.</typeparam>
        /// <param name="configure">Optional metadata; attributes on the screen take precedence.</param>
        public XamlREndpointConventionBuilder AddScreen<TScreen>(Action<ScreenMeta>? configure = null)
            where TScreen : Screen
        {
            _registry.Add(typeof(TScreen), null, configure);
            return this;
        }

        /// <summary>
        /// Handles the events of a template-only screen (a screen that exists only as published store templates) with the
        /// <see cref="OnActionAttribute"/> methods of <typeparamref name="THandler"/>. Its <c>RenderAsync</c> is not used.
        /// Without a handler such events fail with <c>not_found</c>.
        /// </summary>
        /// <typeparam name="THandler">Screen class carrying the action methods.</typeparam>
        /// <param name="screenId">Template screen id.</param>
        public XamlREndpointConventionBuilder AddTemplateActions<THandler>(string screenId)
            where THandler : Screen
        {
            _registry.AddTemplateActions(typeof(THandler), screenId);
            return this;
        }

        /// <summary>Registers a screen under an explicit id (for screens without <see cref="ScreenAttribute"/>).</summary>
        /// <typeparam name="TScreen">Screen type.</typeparam>
        /// <param name="id">Screen id.</param>
        /// <param name="configure">Optional metadata; attributes on the screen take precedence.</param>
        public XamlREndpointConventionBuilder AddScreen<TScreen>(string id, Action<ScreenMeta>? configure = null)
            where TScreen : Screen
        {
            _registry.Add(typeof(TScreen), id, configure);
            return this;
        }
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registers XamlR server services.</summary>
    public static class XamlRServiceCollectionExtensions
    {
        /// <summary>
        /// Adds the XamlR server: options, in-memory session store, XAML template engine, sanitizer, rate
        /// limiting, metrics and authorization services. Chain <c>.AddInteractiveServer()</c>,
        /// <c>.AddInteractiveClient()</c> and <c>.AddSessionStore&lt;T&gt;()</c> as needed.
        /// </summary>
        /// <param name="services">Service collection.</param>
        /// <param name="configure">Configures <see cref="XamlROptions"/>.</param>
        public static XamlRBuilder AddXamlR(this IServiceCollection services, Action<XamlROptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            var options = services.AddOptions<XamlROptions>();
            if (configure is not null)
            {
                options.Configure(configure);
            }

            if (services.Any(d => d.ServiceType == typeof(XamlRMarker)))
            {
                return new XamlRBuilder(services);
            }

            services.AddSingleton<XamlRMarker>();
            services.AddLogging();
            services.AddMetrics();
            services.AddAuthorizationCore();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ISessionStore, InMemorySessionStore>();
            services.TryAddSingleton<IXamlTemplateEngine, ScribanXamlTemplateEngine>();
            services.TryAddSingleton<ScreenRegistry>();
            services.TryAddSingleton<SessionManager>();
            services.TryAddSingleton<ViewCompiler>();
            services.TryAddSingleton<ScreenActivator>();
            services.TryAddSingleton<ConnectionTracker>();
            services.TryAddSingleton<HubPushSender>();
            services.TryAddSingleton<XamlRRateLimiter>();
            services.TryAddSingleton<XamlRMetrics>();
            services.TryAddSingleton<XamlREngine>();
            services.TryAddSingleton<OfflineReceipts>();
            services.TryAddSingleton<ControlManifestRegistry>();
            services.TryAddSingleton<IResourcePackProvider, ResourcePackProvider>();
            services.TryAddSingleton<IXamlStore>(sp => new InMemoryXamlStore(sp.GetService<TimeProvider>()));
            services.TryAddSingleton<StoredScreenCache>();
            services.TryAddSingleton<TemplateContentCache>();
            services.TryAddSingleton<DataSourceRegistry>();
            services.TryAddSingleton<DataSourceLoader>();
            services.TryAddSingleton<UploadRegistry>();
            services.TryAddSingleton<UploadProcessor>();
            services.TryAddSingleton<ScreenFileCatalog>();
            services.TryAddSingleton<GlobalActionRegistry>();
            services.TryAddSingleton<XamlRTicketIssuer>();
            services.AddHttpContextAccessor();
            AuthorizationResultHandlerDecoration.Apply(services);
            services.TryAddScoped<SessionScopeHolder>();
            services.TryAddScoped<ISessionState>(sp => new SessionStateBag(sp.GetRequiredService<SessionScopeHolder>()));
            return new XamlRBuilder(services);
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Adds the XamlR middleware and endpoints.</summary>
    public static class XamlRApplicationBuilderExtensions
    {
        private const string UseXamlRKey = "XamlR.UseXamlR";

        /// <summary>
        /// Adds the XamlR middleware for requests under the prefix: authentication requirement
        /// (<see cref="XamlROptions.RequireAuthenticatedUser"/>), protocol version check, request size limit and
        /// rate limiting. Call after <c>UseAuthentication()</c> and before <c>MapXamlR</c>.
        /// </summary>
        /// <param name="app">Application builder.</param>
        public static IApplicationBuilder UseXamlR(this IApplicationBuilder app)
        {
            ArgumentNullException.ThrowIfNull(app);
            if (app.ApplicationServices.GetService<XamlRMarker>() is null)
            {
                throw new InvalidOperationException("Call builder.Services.AddXamlR() before app.UseXamlR().");
            }

            // Resolving these loads the control manifests and resource pack now, so invalid files fail at startup.
            // The stored-screen snapshot is dropped so the first request reads the store afresh.
            app.ApplicationServices.GetRequiredService<ControlManifestRegistry>();
            app.ApplicationServices.GetRequiredService<IResourcePackProvider>();
            app.ApplicationServices.GetRequiredService<StoredScreenCache>().Invalidate();
            XamlRStartupChecks.ValidatePolicies(app.ApplicationServices);
            if (!app.ApplicationServices.GetRequiredService<IOptions<XamlROptions>>().Value.RequireHttps)
            {
                app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("XamlR")
                    .LogWarning("XamlR RequireHttps is off: hello/screen/event/hub accept plain HTTP. Use this only for local development.");
            }

            if (app.ApplicationServices.GetService<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler>() is not XamlRAuthorizationResultHandler)
            {
                app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("XamlR")
                    .LogWarning("An IAuthorizationMiddlewareResultHandler was registered after AddXamlR(), so it replaces XamlR's decorator: "
                        + "endpoint authorization failures on XamlR paths will not get protocol-shaped 401/403 answers. Register your handler before AddXamlR(); XamlR then wraps it and calls it for everything else.");
            }

            app.Properties[UseXamlRKey] = true;
            return app.UseMiddleware<XamlRMiddleware>();
        }

        /// <summary>
        /// Maps <c>POST {prefix}/hello</c>, <c>GET {prefix}/screen/{**id}</c>, <c>POST {prefix}/event</c> and (with
        /// <c>AddInteractiveServer()</c>) the hub <c>{prefix}/hub</c>, and registers every <see cref="Screen"/> with a
        /// <see cref="ScreenAttribute"/> found in the assembly of <typeparamref name="TRoot"/>.
        /// </summary>
        /// <typeparam name="TRoot">Screen root; its assembly is scanned for screens.</typeparam>
        /// <param name="endpoints">Endpoint route builder (the <c>WebApplication</c>).</param>
        public static XamlREndpointConventionBuilder MapXamlR<TRoot>(this IEndpointRouteBuilder endpoints)
            where TRoot : IScreenRoot
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            var services = endpoints.ServiceProvider;
            if (services.GetService<XamlRMarker>() is null)
            {
                throw new InvalidOperationException("Call builder.Services.AddXamlR() before app.MapXamlR<TRoot>().");
            }

            if (endpoints is IApplicationBuilder app && !app.Properties.ContainsKey(UseXamlRKey))
            {
                throw new InvalidOperationException("Call app.UseXamlR() before app.MapXamlR<TRoot>().");
            }

            return MapCore(endpoints, [typeof(TRoot).Assembly], enableRegisteredModes: false);
        }

        /// <summary>
        /// The short form of <see cref="MapXamlR{TRoot}"/>: maps the XamlR endpoints and finds the screens without a root type
        /// (ARCHITECTURE §20). Scans the application assembly (<c>IHostEnvironment.ApplicationName</c>), or the given assemblies, for
        /// screen classes and embedded <c>Screens/*.xaml</c>, reads <c>Screens/*.xaml</c> from the content root, calls
        /// <c>app.UseXamlR()</c> if it was not called yet, and enables the render modes whose services were added
        /// (<c>AddInteractiveClient()</c> / <c>AddInteractiveServer()</c>; Static is always on). Interactive modes stay off unless added.
        /// <code>
        /// builder.Services.AddXamlR(o =&gt; o.RootScreen = "home");
        /// var app = builder.Build();
        /// app.MapXamlR();   // Screens/Home.xaml → screen "home"
        /// </code>
        /// </summary>
        /// <param name="endpoints">Endpoint route builder (the <c>WebApplication</c>).</param>
        /// <param name="assemblies">Assemblies with screens; none = the application assembly.</param>
        public static XamlREndpointConventionBuilder MapXamlR(this IEndpointRouteBuilder endpoints, params System.Reflection.Assembly[] assemblies)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            ArgumentNullException.ThrowIfNull(assemblies);
            var services = endpoints.ServiceProvider;
            if (services.GetService<XamlRMarker>() is null)
            {
                throw new InvalidOperationException("Call builder.Services.AddXamlR() before app.MapXamlR().");
            }

            if (endpoints is IApplicationBuilder app && !app.Properties.ContainsKey(UseXamlRKey))
            {
                app.UseXamlR();
            }

            return MapCore(endpoints, assemblies.Length > 0 ? assemblies : [ApplicationAssembly(services)], enableRegisteredModes: true);
        }

        private static System.Reflection.Assembly ApplicationAssembly(IServiceProvider services)
        {
            var name = services.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>()?.ApplicationName;
            if (!string.IsNullOrEmpty(name))
            {
                try
                {
                    return System.Reflection.Assembly.Load(new System.Reflection.AssemblyName(name));
                }
                catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
                {
                    // Fall through to the entry assembly.
                }
            }

            return System.Reflection.Assembly.GetEntryAssembly()
                ?? throw new InvalidOperationException("XamlR could not find the application assembly; pass it to MapXamlR(assembly).");
        }

        private static XamlREndpointConventionBuilder MapCore(IEndpointRouteBuilder endpoints, IReadOnlyList<System.Reflection.Assembly> assemblies, bool enableRegisteredModes)
        {
            var services = endpoints.ServiceProvider;
            var registry = services.GetRequiredService<ScreenRegistry>();
            registry.MarkMapped();
            foreach (var assembly in assemblies)
            {
                registry.AddAssembly(assembly);
            }

            var options = services.GetRequiredService<IOptions<XamlROptions>>().Value;
            var group = endpoints.MapGroup(XamlRPaths.Normalize(options.PathPrefix).Value ?? string.Empty);
            HttpEndpoints.Map(group);
            if (services.GetService<InteractiveServerMarker>() is not null)
            {
                // A connection opened with a ticket is closed when the ticket expires; the client reconnects with its current one.
                group.MapHub<XamlRHub>("/" + XamlRConstants.HubPath, hub => hub.CloseOnAuthenticationExpiration = true);
            }

            var builder = new XamlREndpointConventionBuilder(group, registry, services);
            if (enableRegisteredModes)
            {
                if (services.GetService<InteractiveClientMarker>() is not null)
                {
                    builder.AddInteractiveClientRenderMode();
                }

                if (services.GetService<InteractiveServerMarker>() is not null)
                {
                    builder.AddInteractiveServerRenderMode();
                }
            }

            ReportScreenFiles(services);
            XamlRStartupChecks.WarnAboutAnonymousScreens(services);
            return builder;
        }

        /// <summary>Compiles every Screens/ file once at startup and logs the ones that would not be served.</summary>
        private static void ReportScreenFiles(IServiceProvider services)
        {
            var files = services.GetRequiredService<ScreenFileCatalog>();
            var stored = services.GetRequiredService<StoredScreenCache>();
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("XamlR");
            var registry = services.GetRequiredService<ScreenRegistry>();
            foreach (var file in files.All)
            {
                if (registry.Contains(file.Id))
                {
                    logger.LogInformation("Screen file '{Source}' is shadowed by the screen class with id '{Id}'.", file.Source, file.Id);
                    continue;
                }

                var compiled = stored.Compile(file.Record);
                if (!compiled.Success)
                {
                    // Custom controls described by clients in hello can make the file compile later, so this is a warning, not a startup failure.
                    logger.LogWarning(
                        "Screen file '{Source}' does not compile yet (it is served once it does): {Diagnostics}",
                        file.Source,
                        string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code} {d.Message} ({d.Line}:{d.Position})")));
                }
                else if (compiled.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning))
                {
                    // Served, but part of it will not work as written (for example a rule inside an item template).
                    logger.LogWarning(
                        "Screen file '{Source}' compiles with warnings: {Diagnostics}",
                        file.Source,
                        string.Join("; ", compiled.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning).Select(d => $"{d.Code} {d.Message} ({d.Line}:{d.Position})")));
                }
            }
        }
    }
}
