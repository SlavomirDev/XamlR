using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Server.Internal;

namespace XamlR.Server;

/// <summary>
/// Marker for the type passed to <c>MapXamlR&lt;TRoot&gt;()</c>. Its assembly is scanned for
/// <see cref="Screen"/> subclasses carrying <see cref="ScreenAttribute"/>.
/// </summary>
public interface IScreenRoot
{
}

/// <summary>
/// Base class of a server screen. Screens are created through DI (see <see cref="ScreenLifetimeAttribute"/>),
/// render XAML plus values and handle client events. Screen code is the same for every render mode.
/// </summary>
public abstract class Screen
{
    /// <summary>Renders the screen: XAML, initial values, rules and title.</summary>
    /// <param name="ctx">Render context (session, client capabilities, parameter, services).</param>
    public abstract Task<ScreenView> RenderAsync(ScreenContext ctx);

    /// <summary>
    /// Handles a client action. The default implementation dispatches to methods marked with
    /// <see cref="OnActionAttribute"/> and responds with <c>ErrorMessage{code:"bad_request"}</c> for unknown actions.
    /// Client values in <paramref name="e"/> are untrusted.
    /// </summary>
    /// <param name="e">The event.</param>
    /// <param name="ui">Responder used to update the client.</param>
    public virtual Task OnEventAsync(UiEvent e, IUiResponder ui) => ActionMethodInvoker.InvokeAsync(this, e, ui);

    /// <summary>
    /// Renders a reduced variant when the client does not satisfy <see cref="MinAppVersionAttribute"/> /
    /// <see cref="RequiresActionsAttribute"/> and no other variant of the screen fits. Return
    /// <see langword="null"/> (default) to respond with <c>ErrorMessage{code:"unsupported"}</c>.
    /// </summary>
    /// <param name="ctx">Render context; <see cref="ScreenContext.IsFallback"/> is <see langword="true"/>.</param>
    public virtual Task<ScreenView?> RenderFallbackAsync(ScreenContext ctx) => Task.FromResult<ScreenView?>(null);
}

/// <summary>
/// Registration-time metadata of a screen (see <c>AddScreen&lt;T&gt;(meta =&gt; ...)</c>). Attributes on the
/// screen class take precedence over these values.
/// </summary>
public sealed class ScreenMeta
{
    /// <summary>Render mode, used when the screen has no <see cref="RenderModeAttribute"/>.</summary>
    public RenderMode? RenderMode { get; set; }

    /// <summary>Lifetime, used when the screen has no <see cref="ScreenLifetimeAttribute"/>.</summary>
    public ScreenLifetime? Lifetime { get; set; }

    /// <summary>Default title, used when the rendered <see cref="ScreenView.Title"/> is <see langword="null"/>.</summary>
    public string? Title { get; set; }

    /// <summary>Minimum client app version, used when the screen has no <see cref="MinAppVersionAttribute"/>.</summary>
    public string? MinAppVersion { get; set; }

    /// <summary>Required client actions, used when the screen has no <see cref="RequiresActionsAttribute"/>.</summary>
    public IList<string> RequiredActions { get; } = new List<string>();
}

/// <summary>Result of <see cref="Screen.RenderAsync"/>: XAML, initial values, client rules and title.</summary>
public sealed class ScreenView
{
    /// <summary>Creates a view.</summary>
    /// <param name="xaml">XAML with a <c>ContentView</c> root (see <see cref="IXamlTemplateEngine"/> and <see cref="XamlElement"/>).</param>
    public ScreenView(string xaml)
    {
        ArgumentNullException.ThrowIfNull(xaml);
        Xaml = xaml;
    }

    /// <summary>XAML of the screen. It is sanitized before sending; unsafe XAML is never sent.</summary>
    public string Xaml { get; }

    /// <summary>Keys of data sources that failed to load. Their value is null and the client keeps its previous value.</summary>
    internal IReadOnlySet<string> FailedSources { get; set; } = new HashSet<string>();

    /// <summary>Optional page title.</summary>
    public string? Title { get; set; }

    /// <summary>Initial values bound as <c>{Binding Values[key]}</c>. Keys use letters, digits, <c>_</c>, <c>:</c>, <c>$</c> (no dots).</summary>
    public IDictionary<string, object?> Values { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>Declarative client rules (sent only in <see cref="RenderMode.InteractiveClient"/>; always validated).</summary>
    public IList<ScreenRule> Rules { get; } = new List<ScreenRule>();

    /// <summary>
    /// Data sources (ARCHITECTURE §13) loaded before sending: each result is written to <c>Values[Key]</c>; clients may reload
    /// them with <c>data.load</c>/<c>data.append</c>.
    /// </summary>
    public IList<DataSourceRef> DataSources { get; } = new List<DataSourceRef>();

    /// <summary>Server actions of this screen that the app may queue while offline and replay later (ARCHITECTURE §23).</summary>
    public IList<string> OfflineActions { get; } = new List<string>();

    /// <summary>Declares a data source whose result goes into <c>Values[key]</c>.</summary>
    /// <param name="key">Value key (no dots).</param>
    /// <param name="name">Registered source name (<c>AddDataSource</c>).</param>
    /// <param name="parameters">Default parameters; <c>$parameter</c> is replaced by the navigation parameter. Clients may override only these.</param>
    public ScreenView WithData(string key, string name, IReadOnlyDictionary<string, string>? parameters = null)
    {
        DataSources.Add(new DataSourceRef
        {
            Key = key,
            Name = name,
            Parameters = parameters is null ? new(StringComparer.Ordinal) : new Dictionary<string, string>(parameters, StringComparer.Ordinal),
        });
        return this;
    }

    /// <summary>Sets <see cref="Title"/>.</summary>
    /// <param name="title">Title.</param>
    public ScreenView WithTitle(string? title)
    {
        Title = title;
        return this;
    }

    /// <summary>Sets one value.</summary>
    /// <param name="key">Value key.</param>
    /// <param name="value">CLR value (string, bool, number, date, list, dictionary, ...).</param>
    public ScreenView WithValue(string key, object? value)
    {
        Values[key] = value;
        return this;
    }

    /// <summary>Sets several values.</summary>
    /// <param name="values">Values to set.</param>
    public ScreenView WithValues(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var pair in values)
        {
            Values[pair.Key] = pair.Value;
        }

        return this;
    }

    /// <summary>Adds a client rule.</summary>
    /// <param name="kind">Rule kind.</param>
    /// <param name="target">Element <c>x:Name</c> (visible/enabled) or value key (calc/validate).</param>
    /// <param name="expression">Rule expression.</param>
    /// <param name="message">Validation message (validate rules).</param>
    public ScreenView WithRule(RuleKind kind, string target, string expression, string? message = null)
    {
        Rules.Add(new ScreenRule { Kind = kind, Target = target, Expression = expression, Message = message });
        return this;
    }

    /// <summary>Adds a <c>calc</c> rule: value <paramref name="key"/> = <paramref name="expression"/>.</summary>
    /// <param name="key">Target value key.</param>
    /// <param name="expression">Rule expression.</param>
    public ScreenView Calc(string key, string expression) => WithRule(RuleKind.Calc, key, expression);

    /// <summary>Adds a <c>validate</c> rule for value <paramref name="key"/>.</summary>
    /// <param name="key">Validated value key; the message goes to <c>{key}:error</c>.</param>
    /// <param name="expression">Expression that must be true.</param>
    /// <param name="message">Message shown when it is false.</param>
    public ScreenView Validate(string key, string expression, string message) => WithRule(RuleKind.Validate, key, expression, message);

    /// <summary>Adds a <c>visible</c> rule for the element named <paramref name="elementName"/>.</summary>
    /// <param name="elementName">Element <c>x:Name</c>.</param>
    /// <param name="expression">Visibility expression.</param>
    public ScreenView Visible(string elementName, string expression) => WithRule(RuleKind.Visible, elementName, expression);

    /// <summary>Adds an <c>enabled</c> rule for the element named <paramref name="elementName"/>.</summary>
    /// <param name="elementName">Element <c>x:Name</c>.</param>
    /// <param name="expression">Enabled expression.</param>
    public ScreenView Enabled(string elementName, string expression) => WithRule(RuleKind.Enabled, elementName, expression);
}

/// <summary>Capabilities announced by the client in <see cref="ClientHello"/>. Read-only view.</summary>
public sealed class ClientInfo
{
    private readonly HashSet<string> _actions;
    private readonly HashSet<string> _controls;
    private readonly HashSet<RenderMode> _modes;

    internal ClientInfo(ClientHello hello)
    {
        AppVersionText = string.IsNullOrWhiteSpace(hello.AppVersion) ? "0.0.0" : hello.AppVersion;
        global::XamlR.Protocol.ProtocolVersion.TryParse(AppVersionText, out var version);
        AppVersion = version;
        ProtocolVersion = hello.ProtocolVersion ?? string.Empty;
        Platform = hello.Platform ?? string.Empty;
        Locale = hello.Locale ?? string.Empty;
        DialectVersion = hello.DialectVersion ?? string.Empty;
        MauiVersion = hello.MauiVersion;
        _actions = new HashSet<string>(hello.SupportedActions ?? [], StringComparer.Ordinal);
        _controls = new HashSet<string>(hello.SupportedControls ?? [], StringComparer.Ordinal);
        _modes = new HashSet<RenderMode>(hello.SupportedRenderModes ?? []);
    }

    /// <summary>Application version as sent by the client.</summary>
    public string AppVersionText { get; }

    /// <summary>Parsed application version (<c>0.0.0</c> when unparsable).</summary>
    public Version AppVersion { get; }

    /// <summary>Protocol version spoken by the client.</summary>
    public string ProtocolVersion { get; }

    /// <summary>Platform name (<c>Android</c>, <c>iOS</c>, ...).</summary>
    public string Platform { get; }

    /// <summary>IETF language tag.</summary>
    public string Locale { get; }

    /// <summary>XAML dialect implemented by the client's sanitizer (<c>XamlDialect.Version</c>).</summary>
    public string DialectVersion { get; }

    /// <summary>.NET MAUI runtime version of the app, when announced.</summary>
    public string? MauiVersion { get; }

    /// <summary>Client-side actions the app supports.</summary>
    public IReadOnlyCollection<string> SupportedActions => _actions;

    /// <summary>Registered custom control aliases.</summary>
    public IReadOnlyCollection<string> SupportedControls => _controls;

    /// <summary>Render modes the client enabled (Static is always supported).</summary>
    public IReadOnlyCollection<RenderMode> SupportedRenderModes => _modes;

    /// <summary>Returns <see langword="true"/> when the client announced <paramref name="action"/>.</summary>
    /// <param name="action">Action name, e.g. <c>device.camera</c>.</param>
    public bool SupportsAction(string action) => _actions.Contains(action);

    /// <summary>Returns <see langword="true"/> when the client registered the control alias.</summary>
    /// <param name="alias">Control alias.</param>
    public bool SupportsControl(string alias) => _controls.Contains(alias);

    /// <summary>Returns <see langword="true"/> when the client can show screens in <paramref name="mode"/>.</summary>
    /// <param name="mode">Render mode.</param>
    public bool SupportsRenderMode(RenderMode mode) => mode == RenderMode.Static || _modes.Contains(mode);
}

/// <summary>Everything a screen needs while rendering or handling an event.</summary>
public sealed class ScreenContext
{
    internal ScreenContext(
        string screenId,
        string? parameter,
        string sessionId,
        RenderMode renderMode,
        ClientInfo client,
        ClaimsPrincipal user,
        IServiceProvider services,
        ISessionState state,
        IUiResponder push,
        bool isFallback,
        CancellationToken cancellationToken,
        Func<string, IReadOnlyDictionary<string, string>?, Task<object?>>? dataLoader = null)
    {
        _dataLoader = dataLoader;
        ScreenId = screenId;
        Parameter = parameter;
        SessionId = sessionId;
        RenderMode = renderMode;
        Client = client;
        User = user;
        Services = services;
        State = state;
        Push = push;
        IsFallback = isFallback;
        CancellationToken = cancellationToken;
    }

    /// <summary>Screen identifier.</summary>
    public string ScreenId { get; }

    /// <summary>Navigation parameter (untrusted client input).</summary>
    public string? Parameter { get; }

    /// <summary>Session identifier.</summary>
    public string SessionId { get; }

    /// <summary>Effective render mode after attribute/meta/default resolution and capability fallback.</summary>
    public RenderMode RenderMode { get; }

    /// <summary>Client capabilities from <see cref="ClientHello"/>.</summary>
    public ClientInfo Client { get; }

    /// <summary>The authenticated user of the current request (standard <see cref="ClaimsPrincipal"/>).</summary>
    public ClaimsPrincipal User { get; }

    /// <summary>Services of the screen's DI scope.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Durable per-session state (persisted in <see cref="ISessionStore"/>).</summary>
    public ISessionState State { get; }

    /// <summary>
    /// Responder bound to this session and screen that can be used at any time, also outside events (e.g. from
    /// timers). Over SignalR it pushes via <c>Receive</c> to whichever connection is currently bound to the session,
    /// so it survives reconnects. Messages for a screen that is no longer current are dropped.
    /// </summary>
    public IUiResponder Push { get; }

    /// <summary><see langword="true"/> while <see cref="Screen.RenderFallbackAsync"/> is running.</summary>
    public bool IsFallback { get; }

    /// <summary>Cancelled when the request is aborted.</summary>
    public CancellationToken CancellationToken { get; }

    private readonly Func<string, IReadOnlyDictionary<string, string>?, Task<object?>>? _dataLoader;

    /// <summary>
    /// Loads a registered data source directly (ARCHITECTURE §13), with the source's authorization. Prefer
    /// <see cref="ScreenView.DataSources"/> when the client should be able to reload the data.
    /// </summary>
    /// <param name="name">Registered source name.</param>
    /// <param name="parameters">Parameters passed to the source.</param>
    /// <returns>The source's raw result.</returns>
    /// <exception cref="ScreenAuthorizationException">The user is not allowed to use the source (the request fails with 401/403).</exception>
    public Task<object?> LoadDataAsync(string name, IReadOnlyDictionary<string, string>? parameters = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _dataLoader is { } loader
            ? loader(name, parameters)
            : throw new InvalidOperationException("Data sources are not available in this context.");
    }
}

/// <summary>A client action delivered to <see cref="Screen.OnEventAsync"/>. Every value is untrusted client input.</summary>
public sealed class UiEvent
{
    internal UiEvent(string action, string? parameter, string eventId, long rev, IReadOnlyDictionary<string, JsonElement> values, ScreenContext context)
    {
        Action = action;
        Parameter = parameter;
        EventId = eventId;
        Rev = rev;
        Values = values;
        Context = context;
    }

    /// <summary>When the user performed the action, for an event queued offline and replayed later (ARCHITECTURE §23); otherwise <see langword="null"/>.</summary>
    public DateTimeOffset? QueuedAt { get; init; }

    /// <summary>Action name, e.g. <c>cart.setQty</c>.</summary>
    public string Action { get; }

    /// <summary>Action parameter.</summary>
    public string? Parameter { get; }

    /// <summary>Unique event id (idempotency key).</summary>
    public string EventId { get; }

    /// <summary>Revision the client had applied when it sent the event.</summary>
    public long Rev { get; }

    /// <summary>Client values sent with the event. Untrusted: validate and never trust totals or prices.</summary>
    public IReadOnlyDictionary<string, JsonElement> Values { get; }

    /// <summary>Context of the screen handling the event.</summary>
    public ScreenContext Context { get; }

    /// <summary>Screen identifier.</summary>
    public string ScreenId => Context.ScreenId;

    /// <summary>Session identifier.</summary>
    public string SessionId => Context.SessionId;

    /// <summary>The authenticated user.</summary>
    public ClaimsPrincipal User => Context.User;

    /// <summary>Cancelled when the request is aborted.</summary>
    public CancellationToken CancellationToken => Context.CancellationToken;

    /// <summary>Gets a raw client value.</summary>
    /// <param name="key">Value key.</param>
    /// <param name="value">The value when present.</param>
    public bool TryGetValue(string key, out JsonElement value) => Values.TryGetValue(key, out value);

    /// <summary>
    /// Gets a value as text: strings as-is, numbers and booleans in invariant form, <see langword="null"/> for
    /// missing, null, arrays and objects.
    /// </summary>
    /// <param name="key">Value key.</param>
    public string? GetString(string key)
    {
        if (!Values.TryGetValue(key, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    /// <summary>Reads an integer from a JSON number or numeric string (invariant culture).</summary>
    /// <param name="key">Value key.</param>
    /// <param name="value">The integer on success.</param>
    public bool TryGetInt32(string key, out int value)
    {
        value = 0;
        if (!TryGetDecimal(key, out var d) || d != decimal.Truncate(d) || d < int.MinValue || d > int.MaxValue)
        {
            return false;
        }

        value = (int)d;
        return true;
    }

    /// <summary>Reads a decimal from a JSON number or numeric string (invariant culture).</summary>
    /// <param name="key">Value key.</param>
    /// <param name="value">The number on success.</param>
    public bool TryGetDecimal(string key, out decimal value)
    {
        value = 0;
        if (!Values.TryGetValue(key, out var element))
        {
            return false;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetDecimal(out value),
            JsonValueKind.String => decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    /// <summary>Reads a boolean from a JSON boolean or the strings <c>true</c>/<c>false</c>.</summary>
    /// <param name="key">Value key.</param>
    /// <param name="value">The boolean on success.</param>
    public bool TryGetBoolean(string key, out bool value)
    {
        value = false;
        if (!Values.TryGetValue(key, out var element))
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                value = true;
                return true;
            case JsonValueKind.False:
                return true;
            case JsonValueKind.String:
                return bool.TryParse(element.GetString(), out value);
            default:
                return false;
        }
    }
}
