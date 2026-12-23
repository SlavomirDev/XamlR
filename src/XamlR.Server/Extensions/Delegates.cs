using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Protocol;
using XamlR.Server;
using XamlR.Server.Internal;

namespace XamlR.Server
{
    /// <summary>
    /// Returned by <c>app.MapXamlRData("name", handler)</c>: authorization and designer metadata of a delegate data source.
    /// </summary>
    public sealed class XamlRDataSourceBuilder
    {
        private readonly DataSourceRegistration _registration;

        internal XamlRDataSourceBuilder(DataSourceRegistration registration) => _registration = registration;

        /// <summary>
        /// Requires the named policies (all of them), or an authenticated user (the default policy) when none are given.
        /// Combined with <c>[Authorize]</c> attributes on the handler.
        /// </summary>
        /// <param name="policies">Policy names.</param>
        public XamlRDataSourceBuilder RequireAuthorization(params string[] policies)
        {
            DelegateAuthorization.Require(_registration.Authorize, policies);
            return this;
        }

        /// <summary>Allows anonymous callers even when the handler carries <c>[Authorize]</c>.</summary>
        public XamlRDataSourceBuilder AllowAnonymous()
        {
            _registration.AllowAnonymous = true;
            return this;
        }

        /// <summary>
        /// Marks the source as not shared (ARCHITECTURE §28): its value differs per screen or must not be reused on another screen, so
        /// each screen gets its own value from the server. By default a handler that takes neither <see cref="DataSourceContext"/> nor
        /// <see cref="HttpContext"/> is shared.
        /// </summary>
        public XamlRDataSourceBuilder NotShared()
        {
            _registration.Shared = false;
            return this;
        }

        /// <summary>Marks the source as shared regardless of the handler's parameters: its value depends only on the user, the source name and the parameters.</summary>
        public XamlRDataSourceBuilder Shared()
        {
            _registration.Shared = true;
            return this;
        }

        /// <summary>Sets the description shown in the designer.</summary>
        /// <param name="description">Description.</param>
        public XamlRDataSourceBuilder WithDescription(string description)
        {
            _registration.Descriptor.Description = description;
            return this;
        }

        /// <summary>Overrides the parameter names shown in the designer (by default the handler's simple parameters).</summary>
        /// <param name="names">Parameter names.</param>
        public XamlRDataSourceBuilder WithParameters(params string[] names)
        {
            ArgumentNullException.ThrowIfNull(names);
            _registration.Descriptor.Parameters = names.Distinct(StringComparer.Ordinal).ToList();
            return this;
        }

        /// <summary>Sets a sample result (JSON text) for designer previews.</summary>
        /// <param name="json">JSON text.</param>
        /// <exception cref="JsonException">The text is not valid JSON.</exception>
        public XamlRDataSourceBuilder WithSample(string json)
        {
            using (JsonDocument.Parse(json))
            {
            }

            _registration.Descriptor.SampleJson = json;
            return this;
        }
    }

    /// <summary>Returned by <c>app.MapXamlRAction("name", handler)</c>: authorization of a delegate action.</summary>
    public sealed class XamlRActionBuilder
    {
        private readonly ActionRegistration _registration;

        internal XamlRActionBuilder(ActionRegistration registration) => _registration = registration;

        /// <summary>
        /// Requires the named policies (all of them), or an authenticated user (the default policy) when none are given.
        /// Combined with <c>[Authorize]</c> attributes on the handler and the screen's own policy.
        /// </summary>
        /// <param name="policies">Policy names.</param>
        public XamlRActionBuilder RequireAuthorization(params string[] policies)
        {
            DelegateAuthorization.Require(_registration.Authorize, policies);
            return this;
        }

        /// <summary>
        /// Declares the data sources this action changes (ARCHITECTURE §28): after it runs, the client that ran it reloads them.
        /// For sources that depend on the event's input, call <see cref="IUiResponder.Stale"/> inside the handler.
        /// </summary>
        /// <param name="sources">Source names; a trailing <c>*</c> matches any ending (<c>shop.*</c>).</param>
        public XamlRActionBuilder Stales(params string[] sources)
        {
            ArgumentNullException.ThrowIfNull(sources);
            _registration.Stales.AddRange(sources.Where(static s => !string.IsNullOrWhiteSpace(s)).Except(_registration.Stales, StringComparer.Ordinal).ToList());
            return this;
        }

        /// <summary>Allows anonymous callers even when the handler carries <c>[Authorize]</c> (screen policies are skipped too).</summary>
        public XamlRActionBuilder AllowAnonymous()
        {
            _registration.AllowAnonymous = true;
            return this;
        }
    }
}

namespace XamlR.Server.Internal
{
    /// <summary>A server action registered with <c>MapXamlRAction</c>: handles the action on every screen without its own handler for it.</summary>
    internal sealed class ActionRegistration(string name, DelegateHandler handler)
    {
        public string Name { get; } = name;

        public DelegateHandler Handler { get; } = handler;

        public List<IAuthorizeData> Authorize { get; } = [.. handler.AuthorizeData];

        public bool AllowAnonymous { get; set; } = handler.AllowAnonymous;

        /// <summary>The data sources the action changes (ARCHITECTURE §28).</summary>
        public List<string> Stales { get; } = [];
    }

    /// <summary>Actions registered with <c>MapXamlRAction</c>, by name.</summary>
    internal sealed class GlobalActionRegistry
    {
        private readonly ConcurrentDictionary<string, ActionRegistration> _byName = new(StringComparer.Ordinal);

        public IEnumerable<string> Names => _byName.Keys.Order(StringComparer.Ordinal);

        public ActionRegistration? Find(string name) => _byName.TryGetValue(name, out var registration) ? registration : null;

        public void Add(ActionRegistration registration)
        {
            if (!_byName.TryAdd(registration.Name, registration))
            {
                throw new InvalidOperationException($"XamlR action '{registration.Name}' is already mapped.");
            }
        }
    }

    internal static class DelegateAuthorization
    {
        public static void Require(List<IAuthorizeData> target, string[] policies)
        {
            ArgumentNullException.ThrowIfNull(policies);
            if (policies.Length == 0)
            {
                target.Add(new AuthorizeAttribute());
                return;
            }

            foreach (var policy in policies)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(policy);
                target.Add(new AuthorizeAttribute(policy));
            }
        }
    }

    /// <summary>Thrown when a handler parameter cannot be bound; reported as <c>bad_request</c>.</summary>
    internal sealed class DelegateBindingException(string message) : Exception(message);

    /// <summary>Everything a delegate's parameters can bind to.</summary>
    internal sealed class BindingSource
    {
        public required IServiceProvider Services { get; init; }

        public required ClaimsPrincipal User { get; init; }

        public CancellationToken CancellationToken { get; init; }

        public HttpContext? HttpContext { get; init; }

        /// <summary>Named value: a <see cref="string"/>, a <see cref="JsonElement"/> or <see langword="null"/>.</summary>
        public required Func<string, object?> Lookup { get; init; }

        /// <summary>The raw action parameter (actions only).</summary>
        public string? RawParameter { get; init; }

        public UiEvent? Event { get; init; }

        public IUiResponder? Ui { get; init; }

        public DataSourceContext? DataContext { get; init; }
    }

    /// <summary>
    /// A minimal-API-style handler: parameters bind from the source/action parameters (by name), the action's values, the user,
    /// the cancellation token, protocol objects and DI services; the result is awaited when it is a task.
    /// </summary>
    internal sealed class DelegateHandler
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowReadingFromString };

        private readonly Delegate _delegate;
        private readonly Func<BindingSource, object?>[] _binders;
        private readonly Func<object?, Task<object?>> _unwrap;

        private DelegateHandler(Delegate handler, Func<BindingSource, object?>[] binders, IReadOnlyList<string> parameterNames)
        {
            _delegate = handler;
            _binders = binders;
            ParameterNames = parameterNames;
            _unwrap = CreateUnwrap(handler.Method.ReturnType);
            var attributes = handler.Method.GetCustomAttributes(inherit: true);
            AuthorizeData = attributes.OfType<IAuthorizeData>().ToArray();
            AllowAnonymous = attributes.OfType<IAllowAnonymous>().Any();
            SeesScreen = handler.Method.GetParameters().Any(static p => p.ParameterType == typeof(DataSourceContext) || p.ParameterType == typeof(HttpContext));
        }

        /// <summary>The handler takes the screen's context or the request: its value may differ from screen to screen.</summary>
        public bool SeesScreen { get; }

        /// <summary>Names of the parameters bound from source/action parameters.</summary>
        public IReadOnlyList<string> ParameterNames { get; }

        public IReadOnlyList<IAuthorizeData> AuthorizeData { get; }

        public bool AllowAnonymous { get; }

        /// <summary>Builds the binders; fails at mapping time for parameters that cannot be bound.</summary>
        /// <param name="handler">The delegate.</param>
        /// <param name="isAction"><see langword="true"/> for actions (raw parameter, values, responder), else a data source.</param>
        /// <param name="isService">DI service check (<see langword="null"/> skips it).</param>
        public static DelegateHandler Create(Delegate handler, bool isAction, IServiceProviderIsService? isService)
        {
            ArgumentNullException.ThrowIfNull(handler);
            var parameters = handler.Method.GetParameters();
            var simpleCount = parameters.Count(p => IsSimple(p.ParameterType) && !IsFromServices(p));
            var names = new List<string>();
            var binders = new Func<BindingSource, object?>[parameters.Length];
            var nullability = new NullabilityInfoContext();
            for (var i = 0; i < parameters.Length; i++)
            {
                var parameter = parameters[i];
                var type = parameter.ParameterType;
                var name = parameter.Name ?? $"arg{i}";
                binders[i] = Special(type, isAction) ?? CreateBinder(parameter, name, type, isAction, simpleCount == 1, isService, names, nullability);
            }

            return new DelegateHandler(handler, binders, names);
        }

        public async Task<object?> InvokeAsync(BindingSource source)
        {
            var args = new object?[_binders.Length];
            for (var i = 0; i < args.Length; i++)
            {
                args[i] = _binders[i](source);
            }

            object? result;
            try
            {
                result = _delegate.Method.Invoke(_delegate.Target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }

            return await _unwrap(result).ConfigureAwait(false);
        }

        private static Func<BindingSource, object?>? Special(Type type, bool isAction)
        {
            if (type == typeof(CancellationToken))
            {
                return s => s.CancellationToken;
            }

            if (type == typeof(ClaimsPrincipal))
            {
                return s => s.User;
            }

            if (type == typeof(HttpContext))
            {
                return s => s.HttpContext;
            }

            if (type == typeof(IServiceProvider))
            {
                return s => s.Services;
            }

            if (isAction)
            {
                if (type == typeof(UiEvent))
                {
                    return s => s.Event;
                }

                if (type == typeof(IUiResponder))
                {
                    return s => s.Ui;
                }

                if (type == typeof(ScreenContext))
                {
                    return s => s.Event?.Context;
                }

                if (type == typeof(IReadOnlyDictionary<string, JsonElement>))
                {
                    return s => s.Event?.Values;
                }
            }
            else if (type == typeof(DataSourceContext))
            {
                return s => s.DataContext;
            }

            return null;
        }

        private static Func<BindingSource, object?> CreateBinder(
            ParameterInfo parameter,
            string name,
            Type type,
            bool isAction,
            bool singleSimple,
            IServiceProviderIsService? isService,
            List<string> names,
            NullabilityInfoContext nullability)
        {
            var simple = IsSimple(type);
            if (IsFromServices(parameter) || (!simple && (isService?.IsService(type) ?? !isAction)))
            {
                return s => s.Services.GetRequiredService(type);
            }

            if (!simple && !isAction)
            {
                throw new InvalidOperationException(
                    $"XamlR data source parameter '{name}' of type {type} is neither a simple value nor a registered service " +
                    "(use string/number/bool/Guid/date/enum parameters, DataSourceContext, ClaimsPrincipal, CancellationToken or DI services).");
            }

            if (simple)
            {
                names.Add(name);
            }

            var optional = parameter.HasDefaultValue || AllowsNull(parameter, nullability);
            var fallback = parameter.HasDefaultValue ? parameter.DefaultValue : null;
            var raw = isAction && simple && (singleSimple || string.Equals(name, "parameter", StringComparison.OrdinalIgnoreCase));
            return s =>
            {
                var value = s.Lookup(name);
                if (value is null && raw && !string.IsNullOrEmpty(s.RawParameter))
                {
                    value = s.RawParameter;
                }

                if (value is null || (value is string { Length: 0 } && type != typeof(string)) || value is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
                {
                    return optional ? fallback : throw new DelegateBindingException($"Missing parameter '{name}'.");
                }

                try
                {
                    return Convert(value, type);
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or JsonException or InvalidCastException or NotSupportedException)
                {
                    throw new DelegateBindingException($"Parameter '{name}' has an invalid value.");
                }
            };
        }

        private static bool IsFromServices(ParameterInfo parameter) =>
            parameter.GetCustomAttributes(inherit: true).OfType<IFromServiceMetadata>().Any();

        private static bool AllowsNull(ParameterInfo parameter, NullabilityInfoContext nullability)
        {
            if (Nullable.GetUnderlyingType(parameter.ParameterType) is not null)
            {
                return true;
            }

            return !parameter.ParameterType.IsValueType && nullability.Create(parameter).WriteState == NullabilityState.Nullable;
        }

        internal static bool IsSimple(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid)
                || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(DateOnly)
                || type == typeof(TimeOnly) || type == typeof(Uri);
        }

        private static object? Convert(object value, Type target)
        {
            var type = Nullable.GetUnderlyingType(target) ?? target;
            if (value is JsonElement element)
            {
                if (type == typeof(string))
                {
                    return element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();
                }

                return element.ValueKind == JsonValueKind.String && IsSimple(type)
                    ? Convert(element.GetString() ?? string.Empty, target)
                    : element.Deserialize(target, Json);
            }

            var text = (string)value;
            if (type == typeof(string))
            {
                return text;
            }

            if (type.IsEnum)
            {
                return Enum.Parse(type, text, ignoreCase: true);
            }

            if (type == typeof(bool))
            {
                return text.Trim().ToLowerInvariant() switch
                {
                    "1" or "on" or "yes" => true,
                    "0" or "off" or "no" => false,
                    var other => bool.Parse(other),
                };
            }

            if (type == typeof(Guid))
            {
                return Guid.Parse(text);
            }

            if (type == typeof(DateTime))
            {
                return DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            }

            if (type == typeof(DateTimeOffset))
            {
                return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            }

            if (type == typeof(TimeSpan))
            {
                return TimeSpan.Parse(text, CultureInfo.InvariantCulture);
            }

            if (type == typeof(DateOnly))
            {
                return DateOnly.Parse(text, CultureInfo.InvariantCulture);
            }

            if (type == typeof(TimeOnly))
            {
                return TimeOnly.Parse(text, CultureInfo.InvariantCulture);
            }

            if (type == typeof(Uri))
            {
                return new Uri(text, UriKind.RelativeOrAbsolute);
            }

            if (IsSimple(type))
            {
                return System.Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
            }

            return JsonSerializer.Deserialize(text, target, Json);
        }

        private static Func<object?, Task<object?>> CreateUnwrap(Type returnType)
        {
            if (returnType == typeof(void))
            {
                return _ => Task.FromResult<object?>(null);
            }

            if (returnType == typeof(Task))
            {
                return async r =>
                {
                    await ((Task)r!).ConfigureAwait(false);
                    return null;
                };
            }

            if (returnType == typeof(ValueTask))
            {
                return async r =>
                {
                    await ((ValueTask)r!).ConfigureAwait(false);
                    return null;
                };
            }

            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var result = returnType.GetProperty(nameof(Task<int>.Result))!;
                return async r =>
                {
                    var task = (Task)r!;
                    await task.ConfigureAwait(false);
                    return result.GetValue(task);
                };
            }

            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            {
                var asTask = returnType.GetMethod(nameof(ValueTask<int>.AsTask))!;
                var result = typeof(Task<>).MakeGenericType(returnType.GetGenericArguments()[0]).GetProperty(nameof(Task<int>.Result))!;
                return async r =>
                {
                    var task = (Task)asTask.Invoke(r, null)!;
                    await task.ConfigureAwait(false);
                    return result.GetValue(task);
                };
            }

            return r => Task.FromResult(r);
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Minimal-API-style XamlR data sources and actions (ARCHITECTURE §20).</summary>
    public static class XamlRDelegateEndpointExtensions
    {
        /// <summary>
        /// Maps a data source handled by a delegate, like a minimal API endpoint:
        /// <code>app.MapXamlRData("videos.list", (int page, AppDbContext db) =&gt; db.Videos.Skip((page - 1) * 20).Take(20).ToListAsync());</code>
        /// Simple parameters (string, numbers, bool, Guid, dates, enums; nullable or with a default when optional) bind by name from the
        /// source parameters declared in the screen (<c>&lt;xr:Source Parameters="page=1"&gt;</c>, overridable by <c>data.load</c>);
        /// <see cref="DataSourceContext"/>, <see cref="System.Security.Claims.ClaimsPrincipal"/>, <see cref="CancellationToken"/> and
        /// <see cref="HttpContext"/> bind to the call; everything else comes from DI (one scope per load). The result (awaited when it is a
        /// task) goes into <c>Values[key]</c>. <c>[Authorize]</c> on the lambda and <c>.RequireAuthorization(...)</c> apply.
        /// For complex cases use <c>AddDataSource&lt;T&gt;</c> with an <see cref="IScreenDataSource"/> class.
        /// </summary>
        /// <param name="endpoints">The application.</param>
        /// <param name="name">Unique source name, e.g. <c>videos.list</c>.</param>
        /// <param name="handler">The handler.</param>
        public static XamlRDataSourceBuilder MapXamlRData(this IEndpointRouteBuilder endpoints, string name, Delegate handler)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var services = Require(endpoints);
            var delegateHandler = DelegateHandler.Create(handler, isAction: false, services.GetService<IServiceProviderIsService>());
            var registration = new DataSourceRegistration(name, delegateHandler);
            services.GetRequiredService<DataSourceRegistry>().Add(registration);
            return new XamlRDataSourceBuilder(registration);
        }

        /// <summary>
        /// Maps a server action handled by a delegate on every screen without its own handler for it (screen classes, <c>[OnAction]</c>
        /// methods and <c>AddTemplateActions</c> take precedence):
        /// <code>app.MapXamlRAction("cart.add", async (string id, ICart cart, IUiResponder ui) =&gt; await ui.Update("count", await cart.AddAsync(id)));</code>
        /// Simple parameters bind by name from a query-style action parameter (<c>id=5&amp;qty=2</c>), then from the screen's values;
        /// when the handler has exactly one simple parameter (or one named <c>parameter</c>) the raw <c>xr:Action.Parameter</c> fills it.
        /// <see cref="IUiResponder"/>, <see cref="UiEvent"/>, <see cref="ScreenContext"/>, the values dictionary, the user, the cancellation
        /// token and <see cref="HttpContext"/> bind to the event; other types come from DI (or, when not a service, are deserialized from the
        /// value of the same name). A missing or malformed parameter results in <c>bad_request</c>. The screen's policy, <c>[Authorize]</c> on the
        /// lambda and <c>.RequireAuthorization(...)</c> apply.
        /// </summary>
        /// <param name="endpoints">The application.</param>
        /// <param name="name">Action name, e.g. <c>cart.add</c> (not <c>local.</c>/<c>device.</c>/<c>nav.</c>/<c>data.</c>).</param>
        /// <param name="handler">The handler.</param>
        public static XamlRActionBuilder MapXamlRAction(this IEndpointRouteBuilder endpoints, string name, Delegate handler)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (name.StartsWith(XamlRConstants.Actions.LocalPrefix, StringComparison.Ordinal)
                || name.StartsWith(XamlRConstants.Actions.DevicePrefix, StringComparison.Ordinal)
                || name.StartsWith(XamlRConstants.Actions.NavPrefix, StringComparison.Ordinal)
                || name.StartsWith(XamlRConstants.Actions.DataPrefix, StringComparison.Ordinal)
                || name.Length > 128)
            {
                throw new ArgumentException($"XamlR action '{name}' must not use the local./device./nav./data. prefixes and must be at most 128 characters.", nameof(name));
            }

            var services = Require(endpoints);
            var registration = new ActionRegistration(name, DelegateHandler.Create(handler, isAction: true, services.GetService<IServiceProviderIsService>()));
            services.GetRequiredService<GlobalActionRegistry>().Add(registration);
            return new XamlRActionBuilder(registration);
        }

        private static IServiceProvider Require(IEndpointRouteBuilder endpoints)
        {
            var services = endpoints.ServiceProvider;
            if (services.GetService<XamlRMarker>() is null)
            {
                throw new InvalidOperationException("Call builder.Services.AddXamlR() before mapping XamlR data sources and actions.");
            }

            return services;
        }
    }
}
