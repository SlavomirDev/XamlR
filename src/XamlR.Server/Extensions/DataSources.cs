using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XamlR.Protocol.Messages;
using XamlR.Server.Internal;

namespace XamlR.Server
{
    /// <summary>
    /// A named backend data source a screen can declare (ARCHITECTURE §13). It is loaded on the server (BFF) while rendering and
    /// the result goes into <c>Values[key]</c>. Register with <c>AddXamlR(...).AddDataSource&lt;T&gt;("name")</c>; an instance is
    /// created per call from a DI scope. Standard <c>[Authorize]</c>/<c>[AllowAnonymous]</c> attributes on the class apply.
    /// </summary>
    public interface IScreenDataSource
    {
        /// <summary>Loads the data. The result is serialized to JSON (POCOs use camelCase property names).</summary>
        /// <param name="context">Parameters, user, screen and services.</param>
        Task<object?> LoadAsync(DataSourceContext context);
    }

    /// <summary>Everything a <see cref="IScreenDataSource"/> gets for one load.</summary>
    public sealed class DataSourceContext
    {
        internal DataSourceContext(
            string name,
            ClaimsPrincipal user,
            IReadOnlyDictionary<string, string> parameters,
            string screenId,
            string? screenParameter,
            IReadOnlyDictionary<string, JsonElement> values,
            IServiceProvider services,
            HttpContext? httpContext,
            CancellationToken cancellationToken)
        {
            Name = name;
            User = user;
            Parameters = parameters;
            ScreenId = screenId;
            ScreenParameter = screenParameter;
            Values = values;
            Services = services;
            HttpContext = httpContext;
            CancellationToken = cancellationToken;
        }

        /// <summary>Registered source name, e.g. <c>videos.list</c>.</summary>
        public string Name { get; }

        /// <summary>The authenticated user of the request.</summary>
        public ClaimsPrincipal User { get; }

        /// <summary>Parameters (the screen's declared defaults, <c>$parameter</c> resolved, overridden by a client reload). Untrusted.</summary>
        public IReadOnlyDictionary<string, string> Parameters { get; }

        /// <summary>The screen being rendered or reloaded.</summary>
        public string ScreenId { get; }

        /// <summary>The screen's navigation parameter.</summary>
        public string? ScreenParameter { get; }

        /// <summary>The screen's initial values (render) or an empty set (client reload).</summary>
        public IReadOnlyDictionary<string, JsonElement> Values { get; }

        /// <summary>Services of the source's DI scope.</summary>
        public IServiceProvider Services { get; }

        /// <summary>The HTTP context of the request or hub connection, when there is one.</summary>
        public HttpContext? HttpContext { get; }

        /// <summary>Cancelled when the request is aborted.</summary>
        public CancellationToken CancellationToken { get; }
    }

    /// <summary>Describes a data source for the designer (<c>DesignerManifest.DataSources</c>).</summary>
    public sealed class DataSourceBuilder
    {
        internal DataSourceBuilder(string name) => Descriptor = new DataSourceDescriptor { Name = name };

        internal DataSourceDescriptor Descriptor { get; }

        /// <summary>Sets a human-readable description.</summary>
        /// <param name="description">Description.</param>
        public DataSourceBuilder Description(string description)
        {
            Descriptor.Description = description;
            return this;
        }

        /// <summary>
        /// Marks the source as shared (ARCHITECTURE §28): its value depends only on the user, the source name and the parameters, not on
        /// the screen, its values or the request, so the client caches one copy for all screens. Class sources are not shared unless marked here.
        /// </summary>
        public DataSourceBuilder Shared()
        {
            IsShared = true;
            return this;
        }

        internal bool IsShared { get; private set; }

        /// <summary>Declares the parameter names the source understands.</summary>
        /// <param name="names">Parameter names.</param>
        public DataSourceBuilder Parameters(params string[] names)
        {
            ArgumentNullException.ThrowIfNull(names);
            Descriptor.Parameters = names.Distinct(StringComparer.Ordinal).ToList();
            return this;
        }

        /// <summary>Sets a sample result (JSON text) for designer previews.</summary>
        /// <param name="json">JSON text.</param>
        /// <exception cref="JsonException">The text is not valid JSON.</exception>
        public DataSourceBuilder Sample(string json)
        {
            using (JsonDocument.Parse(json))
            {
            }

            Descriptor.SampleJson = json;
            return this;
        }
    }

    /// <summary>
    /// Thrown by <see cref="ScreenContext.LoadDataAsync"/> when the user may not use a data source; XamlR responds
    /// with 401 (<see cref="IsAuthenticated"/> false) or 403.
    /// </summary>
    public sealed class ScreenAuthorizationException : Exception
    {
        /// <summary>Creates the exception.</summary>
        /// <param name="isAuthenticated">Whether the caller was authenticated (403) or not (401).</param>
        /// <param name="message">Description (not sent to the client).</param>
        public ScreenAuthorizationException(bool isAuthenticated, string message)
            : base(message)
        {
            IsAuthenticated = isAuthenticated;
        }

        /// <summary><see langword="true"/> when the caller was authenticated but denied (forbidden).</summary>
        public bool IsAuthenticated { get; }
    }
}

namespace XamlR.Server.Internal
{
    /// <summary>Result of an authorization check.</summary>
    internal enum AuthOutcome
    {
        Allowed,
        Unauthenticated,
        Forbidden,
    }

    /// <summary>Evaluates <c>[Authorize]</c> data and named policies with the standard <see cref="IAuthorizationService"/>.</summary>
    internal static class Authorizer
    {
        public static AuthOutcome Classify(ClaimsPrincipal? user) =>
            user?.Identity?.IsAuthenticated == true ? AuthOutcome.Forbidden : AuthOutcome.Unauthenticated;

        public static async Task<AuthOutcome> AuthorizeAsync(IServiceProvider services, ClaimsPrincipal user, IReadOnlyList<IAuthorizeData> data, string? policyName, object? resource)
        {
            if (data.Count == 0 && policyName is null)
            {
                return AuthOutcome.Allowed;
            }

            var provider = services.GetRequiredService<IAuthorizationPolicyProvider>();
            var policy = data.Count > 0 ? await AuthorizationPolicy.CombineAsync(provider, data).ConfigureAwait(false) : null;
            if (policyName is not null)
            {
                var named = await provider.GetPolicyAsync(policyName).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Authorization policy '{policyName}' is not registered.");
                policy = policy is null ? named : AuthorizationPolicy.Combine(policy, named);
            }

            if (policy is null)
            {
                return AuthOutcome.Allowed;
            }

            var result = await services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(user, resource, policy).ConfigureAwait(false);
            return result.Succeeded ? AuthOutcome.Allowed : Classify(user);
        }
    }

    /// <summary>A data source registered with <c>AddDataSource</c> (a class) or <c>MapXamlRData</c> (a delegate).</summary>
    internal sealed class DataSourceRegistration
    {
        public DataSourceRegistration(string name, Type type, DataSourceDescriptor descriptor)
        {
            Name = name;
            Type = type;
            Descriptor = descriptor;
            Authorize = [.. type.GetCustomAttributes(inherit: true).OfType<IAuthorizeData>()];
            AllowAnonymous = type.GetCustomAttributes(inherit: true).OfType<IAllowAnonymous>().Any();
        }

        public DataSourceRegistration(string name, DelegateHandler handler)
        {
            Name = name;
            Handler = handler;
            Descriptor = new DataSourceDescriptor { Name = name, Parameters = [.. handler.ParameterNames] };
            Authorize = [.. handler.AuthorizeData];
            AllowAnonymous = handler.AllowAnonymous;
            Shared = !handler.SeesScreen;
        }

        public string Name { get; }

        /// <summary>The value is the same on every screen: true by default for a delegate that does not bind the screen or the request; class sources opt in with <see cref="DataSourceBuilder.Shared"/>.</summary>
        public bool Shared { get; set; }

        /// <summary>The <see cref="IScreenDataSource"/> class, or <see langword="null"/> for a delegate source.</summary>
        public Type? Type { get; }

        /// <summary>The delegate of a <c>MapXamlRData</c> source.</summary>
        public DelegateHandler? Handler { get; }

        public DataSourceDescriptor Descriptor { get; }

        public List<IAuthorizeData> Authorize { get; }

        public bool AllowAnonymous { get; set; }

        public static void Add(IServiceCollection services, Type type, string name, Action<DataSourceBuilder>? describe)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (!typeof(IScreenDataSource).IsAssignableFrom(type) || type.IsAbstract)
            {
                throw new ArgumentException($"{type} does not implement {nameof(IScreenDataSource)}.", nameof(type));
            }

            var builder = new DataSourceBuilder(name);
            describe?.Invoke(builder);
            services.AddSingleton(new DataSourceRegistration(name, type, builder.Descriptor) { Shared = builder.IsShared });
        }
    }

    /// <summary>All registered data sources by name.</summary>
    internal sealed class DataSourceRegistry(IEnumerable<DataSourceRegistration> registrations)
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DataSourceRegistration> _byName = new(
            registrations.GroupBy(r => r.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal),
            StringComparer.Ordinal);

        public IEnumerable<DataSourceDescriptor> Descriptors => _byName.Values.OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => r.Descriptor);

        public DataSourceRegistration? Find(string name) => _byName.TryGetValue(name, out var registration) ? registration : null;

        /// <summary>Adds a source mapped after the container was built (<c>MapXamlRData</c>); names must be unique.</summary>
        public void Add(DataSourceRegistration registration)
        {
            if (!_byName.TryAdd(registration.Name, registration))
            {
                throw new InvalidOperationException($"XamlR data source '{registration.Name}' is already registered.");
            }
        }
    }

    /// <summary>Inputs shared by the sources of one render or reload.</summary>
    internal sealed record DataLoadRequest(
        ClaimsPrincipal User,
        string ScreenId,
        string? ScreenParameter,
        IReadOnlyDictionary<string, JsonElement> Values,
        HttpContext? Http,
        CancellationToken CancellationToken);

    /// <summary>Loads data sources (in parallel, each in its own DI scope and with its own authorization).</summary>
    internal sealed class DataSourceLoader(DataSourceRegistry registry, IServiceScopeFactory scopes, ILogger<DataSourceLoader> logger)
    {
        public const string ParameterPlaceholder = "$parameter";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public IEnumerable<DataSourceDescriptor> Descriptors => registry.Descriptors;

        public DataSourceRegistration? Find(string name) => registry.Find(name);

        /// <summary>Loads every reference; on any authorization failure returns that outcome (the screen is denied).</summary>
        public async Task<(Dictionary<string, JsonElement> Values, HashSet<string> Failed, AuthOutcome Outcome)> LoadAllAsync(IReadOnlyList<DataSourceRef> references, DataLoadRequest request)
        {
            var results = await Task.WhenAll(references.Select(r => TryLoadAsync(r, request, null))).ConfigureAwait(false);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var failed = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < references.Count; i++)
            {
                if (results[i].Outcome != AuthOutcome.Allowed)
                {
                    return (values, failed, results[i].Outcome);
                }

                values[references[i].Key] = results[i].Value;
                if (results[i].Failed)
                {
                    failed.Add(references[i].Key);
                }
            }

            return (values, failed, AuthOutcome.Allowed);
        }

        /// <summary>Loads one reference. Failures (other than authorization) give a JSON <c>null</c> and a warning.</summary>
        public async Task<(JsonElement Value, AuthOutcome Outcome)> LoadAsync(DataSourceRef reference, DataLoadRequest request, IReadOnlyDictionary<string, string>? overrides)
        {
            var (value, _, outcome) = await TryLoadAsync(reference, request, overrides).ConfigureAwait(false);
            return (value, outcome);
        }

        /// <summary>Loads one reference and reports whether it failed (the value is then a JSON <c>null</c>).</summary>
        public async Task<(JsonElement Value, bool Failed, AuthOutcome Outcome)> TryLoadAsync(DataSourceRef reference, DataLoadRequest request, IReadOnlyDictionary<string, string>? overrides)
        {
            var parameters = ResolveParameters(reference, request.ScreenParameter, overrides);
            try
            {
                var (result, outcome) = await InvokeAsync(reference.Name, parameters, request).ConfigureAwait(false);
                return (outcome == AuthOutcome.Allowed ? ToJson(result) : Null(), false, outcome);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Data source '{Source}' for key '{Key}' on screen '{ScreenId}' failed; the value is null.", reference.Name, reference.Key, request.ScreenId);
                return (Null(), true, AuthOutcome.Allowed);
            }
        }

        /// <summary>Loads a source by name for screen code; throws <see cref="ScreenAuthorizationException"/> when denied.</summary>
        public async Task<object?> LoadRawAsync(string name, IReadOnlyDictionary<string, string>? parameters, DataLoadRequest request)
        {
            var (result, outcome) = await InvokeAsync(name, parameters ?? new Dictionary<string, string>(StringComparer.Ordinal), request).ConfigureAwait(false);
            return outcome == AuthOutcome.Allowed
                ? result
                : throw new ScreenAuthorizationException(outcome == AuthOutcome.Forbidden, $"Access to data source '{name}' was denied.");
        }

        /// <summary>The screen's declared parameters with <c>$parameter</c> resolved; only declared names may be overridden.</summary>
        public static Dictionary<string, string> ResolveParameters(DataSourceRef reference, string? screenParameter, IReadOnlyDictionary<string, string>? overrides)
        {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in reference.Parameters)
            {
                parameters[name] = value == ParameterPlaceholder ? screenParameter ?? string.Empty : value;
                if (overrides is not null && overrides.TryGetValue(name, out var overridden))
                {
                    parameters[name] = overridden;
                }
            }

            return parameters;
        }

        private async Task<(object? Result, AuthOutcome Outcome)> InvokeAsync(string name, IReadOnlyDictionary<string, string> parameters, DataLoadRequest request)
        {
            var registration = registry.Find(name)
                ?? throw new InvalidOperationException($"Data source '{name}' is not registered (AddDataSource).");
            await using var scope = scopes.CreateAsyncScope();
            if (!registration.AllowAnonymous)
            {
                var outcome = await Authorizer.AuthorizeAsync(scope.ServiceProvider, request.User, registration.Authorize, null, name).ConfigureAwait(false);
                if (outcome != AuthOutcome.Allowed)
                {
                    return (null, outcome);
                }
            }

            var context = new DataSourceContext(name, request.User, parameters, request.ScreenId, request.ScreenParameter, request.Values, scope.ServiceProvider, request.Http, request.CancellationToken);
            if (registration.Handler is { } handler)
            {
                var bound = await handler.InvokeAsync(new BindingSource
                {
                    Services = scope.ServiceProvider,
                    User = request.User,
                    CancellationToken = request.CancellationToken,
                    HttpContext = request.Http,
                    Lookup = key => parameters.TryGetValue(key, out var value) ? value
                        : parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value,
                    DataContext = context,
                }).ConfigureAwait(false);
                return (bound, AuthOutcome.Allowed);
            }

            var source = (IScreenDataSource)ActivatorUtilities.GetServiceOrCreateInstance(scope.ServiceProvider, registration.Type!);
            var result = await source.LoadAsync(context).ConfigureAwait(false);
            return (result, AuthOutcome.Allowed);
        }

        private static JsonElement ToJson(object? value) => value switch
        {
            null => Null(),
            JsonElement element => element.Clone(),
            _ => JsonSerializer.SerializeToElement(value, value.GetType(), Json),
        };

        private static JsonElement Null() => JsonSerializer.SerializeToElement<object?>(null, Json);
    }
}
