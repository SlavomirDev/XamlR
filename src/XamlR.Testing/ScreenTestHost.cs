using System.Collections;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Server;
using XamlR.Server.Internal;

namespace XamlR.Testing;

/// <summary>
/// Runs one <see cref="Screen"/> without a network: renders it, sends events, and records every message.
/// Uses the real server pipeline pieces (DI, <see cref="ISessionState"/>, XAML sanitizer, value-key and rule
/// validation, revisions), so a screen that passes here produces markup the server will send. Messages are
/// applied to <see cref="Values"/> like a client would.
/// </summary>
public sealed class ScreenTestHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _sessionScope;
    private readonly ScreenDescriptor _descriptor;
    private readonly ViewCompiler _compiler;
    private readonly SessionLease _lease;
    private readonly Lock _sync = new();
    private readonly List<ServerMessage> _messages = [];
    private readonly List<ServerMessage> _pushed = [];
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);
    private Screen? _sessionScreen;
    private int _eventCounter;

    private ScreenTestHost(Type screenType, Action<IServiceCollection>? configureServices, Action<ClientHello>? configureClient)
    {
        var services = new ServiceCollection();
        services.AddXamlR().AddInteractiveClient();
        configureServices?.Invoke(services);
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false });

        Client = new ClientHello
        {
            AppVersion = "1.0.0",
            Platform = "Test",
            Locale = "en-US",
            SupportedRenderModes = [RenderMode.Static, RenderMode.InteractiveServer, RenderMode.InteractiveClient],
            SupportedActions =
            [
                XamlRConstants.Actions.NavPush, XamlRConstants.Actions.NavBack, XamlRConstants.Actions.NavReplace,
                XamlRConstants.Actions.DeviceCall, XamlRConstants.Actions.DeviceOpenUrl, XamlRConstants.Actions.DeviceShare,
                XamlRConstants.Actions.DeviceClipboard, XamlRConstants.Actions.LocalSet, XamlRConstants.Actions.LocalToggle,
                XamlRConstants.Actions.LocalInc,
            ],
        };
        configureClient?.Invoke(Client);

        var registry = _provider.GetRequiredService<ScreenRegistry>();
        _descriptor = registry.Add(screenType, null, null);
        _compiler = _provider.GetRequiredService<ViewCompiler>();
        Session = new SessionData
        {
            Id = SessionManager.NewSessionId(),
            CreatedAt = DateTimeOffset.UtcNow,
            Client = Client,
        };
        _lease = new SessionLease(Session) { OmitKnownTemplates = false };
        _sessionScope = _provider.CreateAsyncScope();
        RenderMode = _descriptor.DeclaredRenderMode ?? RenderMode.Static;
    }

    /// <summary>Id of the screen under test.</summary>
    public string ScreenId => _descriptor.Id;

    /// <summary>The simulated session (revision counter, <see cref="ISessionState"/> storage, current screen).</summary>
    public SessionData Session { get; }

    /// <summary>Client capabilities used for rendering (change before <see cref="RenderAsync"/>).</summary>
    public ClientHello Client { get; }

    /// <summary>The host's services.</summary>
    public IServiceProvider Services => _provider;

    /// <summary>Render mode passed to the screen. Defaults to the screen's declared mode (or Static).</summary>
    public RenderMode RenderMode { get; set; }

    /// <summary>User passed to the screen. Defaults to an anonymous principal.</summary>
    public ClaimsPrincipal User { get; set; } = new(new ClaimsIdentity());

    /// <summary>Every message produced by renders and events, in order.</summary>
    public IReadOnlyList<ServerMessage> Messages
    {
        get
        {
            lock (_sync)
            {
                return _messages.ToArray();
            }
        }
    }

    /// <summary>Messages sent through <see cref="ScreenContext.Push"/> (e.g. from timers).</summary>
    public IReadOnlyList<ServerMessage> PushedMessages
    {
        get
        {
            lock (_sync)
            {
                return _pushed.ToArray();
            }
        }
    }

    /// <summary>The last <see cref="ShowScreen"/>.</summary>
    public ShowScreen? LastShow => Messages.OfType<ShowScreen>().LastOrDefault();

    /// <summary>Navigations requested by the screen.</summary>
    public IReadOnlyList<Navigate> Navigations => Messages.OfType<Navigate>().ToArray();

    /// <summary>The user the screen signed in with <c>ui.SignIn(...)</c> (last call), or <see langword="null"/>.</summary>
    public ClaimsPrincipal? SignedInUser { get; internal set; }

    /// <summary>Whether the screen called <c>ui.SignOut()</c> (after the last sign-in).</summary>
    public bool SignedOut { get; internal set; }

    /// <summary>Errors produced by the screen.</summary>
    public IReadOnlyList<ErrorMessage> Errors => Messages.OfType<ErrorMessage>().ToArray();

    /// <summary>The client's value bag after applying every <see cref="ShowScreen"/> and <see cref="UpdateValues"/>.</summary>
    public IReadOnlyDictionary<string, JsonElement> Values
    {
        get
        {
            lock (_sync)
            {
                return new Dictionary<string, JsonElement>(_values, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>Creates a host for <typeparamref name="TScreen"/>.</summary>
    /// <typeparam name="TScreen">Screen under test.</typeparam>
    /// <param name="configureServices">Registers the screen's dependencies (fakes).</param>
    /// <param name="configureClient">Adjusts the simulated <see cref="ClientHello"/>.</param>
    public static ScreenTestHost Create<TScreen>(Action<IServiceCollection>? configureServices = null, Action<ClientHello>? configureClient = null)
        where TScreen : Screen
        => new(typeof(TScreen), configureServices, configureClient);

    /// <summary>Gets a value from <see cref="Values"/> as a CLR value (<c>decimal</c>, <c>string</c>, <c>bool</c>, ...).</summary>
    /// <param name="key">Value key.</param>
    public object? Value(string key) => Values.TryGetValue(key, out var value) ? JsonValues.ToObject(value) : null;

    /// <summary>Simulates user input: sets a value in the client's bag.</summary>
    /// <param name="key">Value key.</param>
    /// <param name="value">CLR value.</param>
    public void SetValue(string key, object? value)
    {
        lock (_sync)
        {
            _values[key] = JsonValues.FromObject(value);
        }
    }

    /// <summary>Renders the screen. Throws when the markup, values or rules are rejected by the server pipeline.</summary>
    /// <param name="parameter">Navigation parameter.</param>
    /// <exception cref="InvalidOperationException">The view was rejected (the message lists the sanitizer violations).</exception>
    public async Task<ShowScreen> RenderAsync(string? parameter = null)
    {
        var (screen, services, owned) = Activate();
        try
        {
            var ctx = CreateContext(parameter, services, isFallback: false);
            var view = await screen.RenderAsync(ctx).ConfigureAwait(false);
            if (view.DataSources.Count > 0)
            {
                var request = new DataLoadRequest(User, ScreenId, parameter, JsonValues.FromDictionary(view.Values), null, CancellationToken.None);
                var (loaded, _, outcome) = await _provider.GetRequiredService<DataSourceLoader>().LoadAllAsync(view.DataSources.ToList(), request).ConfigureAwait(false);
                if (outcome != AuthOutcome.Allowed)
                {
                    throw new InvalidOperationException($"Data sources of screen '{ScreenId}' were denied ({outcome}).");
                }

                foreach (var (key, value) in loaded)
                {
                    view.Values[key] = value;
                }
            }

            var message = _compiler.CompileShow(_lease, ScreenId, parameter, RenderMode, view, _descriptor.Meta.Title);
            Record(message, pushed: false);
            if (message is ShowScreen show)
            {
                return show;
            }

            var report = _compiler.GetSanitizer(Client.SupportedControls).Sanitize(view.Xaml);
            throw new InvalidOperationException($"Screen '{ScreenId}' was rejected ({((ErrorMessage)message).Code}): {report}");
        }
        finally
        {
            await DisposeAsync(screen, owned).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends an event like the client would: the current <see cref="Values"/> plus <paramref name="values"/>
    /// (an anonymous object or a dictionary) travel with it. Returns the messages produced by this event.
    /// </summary>
    /// <param name="action">Action name.</param>
    /// <param name="parameter">Action parameter.</param>
    /// <param name="values">Values to set before sending (simulated user input).</param>
    public async Task<IReadOnlyList<ServerMessage>> SendAsync(string action, string? parameter = null, object? values = null)
    {
        foreach (var pair in ToPairs(values))
        {
            SetValue(pair.Key, pair.Value);
        }

        int before;
        lock (_sync)
        {
            before = _messages.Count;
        }

        var (screen, services, owned) = Activate();
        try
        {
            var ctx = CreateContext(Session.ScreenParameter, services, isFallback: false);
            var eventId = "test-" + Interlocked.Increment(ref _eventCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var e = new UiEvent(action, parameter, eventId, Session.Rev, Values, ctx);
            await screen.OnEventAsync(e, new FakeResponder(this, ScreenId, pushed: false)).ConfigureAwait(false);
        }
        finally
        {
            await DisposeAsync(screen, owned).ConfigureAwait(false);
        }

        lock (_sync)
        {
            return _messages.Skip(before).ToArray();
        }
    }

    /// <summary>Disposes session-lifetime screens and the services.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_sessionScreen is not null)
        {
            await DisposeAsync(_sessionScreen, owned: true).ConfigureAwait(false);
        }

        await _sessionScope.DisposeAsync().ConfigureAwait(false);
        await _provider.DisposeAsync().ConfigureAwait(false);
    }

    internal ServerMessage Produce(Func<SessionLease, ViewCompiler, ServerMessage> build, bool pushed)
    {
        var message = build(_lease, _compiler);
        Record(message, pushed);
        return message;
    }

    internal bool IsCurrent(string screenId) => string.Equals(Session.ScreenId ?? ScreenId, screenId, StringComparison.Ordinal);

    private static async ValueTask DisposeAsync(Screen screen, bool owned)
    {
        if (!owned)
        {
            return;
        }

        switch (screen)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    private (Screen Screen, IServiceProvider Services, bool Owned) Activate()
    {
        TemplateRenderContext.Client = Client;
        if (_descriptor.Lifetime == ScreenLifetime.Session)
        {
            var sessionServices = _sessionScope.ServiceProvider;
            sessionServices.GetRequiredService<SessionScopeHolder>().Session = Session;
            _sessionScreen ??= (Screen)ActivatorUtilities.CreateInstance(sessionServices, _descriptor.Type);
            return (_sessionScreen, sessionServices, false);
        }

        var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<SessionScopeHolder>().Session = Session;
        return ((Screen)ActivatorUtilities.CreateInstance(scope.ServiceProvider, _descriptor.Type), scope.ServiceProvider, true);
    }

    private ScreenContext CreateContext(string? parameter, IServiceProvider services, bool isFallback) =>
        new(ScreenId, parameter, Session.Id, RenderMode, new ClientInfo(Client), User, services, services.GetRequiredService<ISessionState>(),
            new FakeResponder(this, ScreenId, pushed: true), isFallback, CancellationToken.None,
            (name, parameters) => _provider.GetRequiredService<DataSourceLoader>().LoadRawAsync(name, parameters, new DataLoadRequest(User, ScreenId, parameter, new Dictionary<string, JsonElement>(StringComparer.Ordinal), null, CancellationToken.None)));

    private void Record(ServerMessage message, bool pushed)
    {
        lock (_sync)
        {
            _messages.Add(message);
            if (pushed)
            {
                _pushed.Add(message);
            }

            switch (message)
            {
                case ShowScreen show:
                    _values.Clear();
                    foreach (var pair in show.Values)
                    {
                        _values[pair.Key] = pair.Value;
                    }

                    break;
                case UpdateValues update:
                    foreach (var pair in update.Values)
                    {
                        if (pair.Value.ValueKind == JsonValueKind.Null)
                        {
                            _values.Remove(pair.Key);
                        }
                        else
                        {
                            _values[pair.Key] = pair.Value;
                        }
                    }

                    break;
            }
        }
    }

    private static IEnumerable<KeyValuePair<string, object?>> ToPairs(object? values)
    {
        switch (values)
        {
            case null:
                yield break;
            case IEnumerable<KeyValuePair<string, object?>> pairs:
                foreach (var pair in pairs)
                {
                    yield return pair;
                }

                break;
            case IDictionary dictionary:
                foreach (DictionaryEntry entry in dictionary)
                {
                    yield return new KeyValuePair<string, object?>(Convert.ToString(entry.Key, System.Globalization.CultureInfo.InvariantCulture)!, entry.Value);
                }

                break;
            default:
                foreach (var property in values.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
                {
                    if (property.GetIndexParameters().Length == 0)
                    {
                        yield return new KeyValuePair<string, object?>(property.Name, property.GetValue(values));
                    }
                }

                break;
        }
    }
}

/// <summary>
/// <see cref="IUiResponder"/> used by <see cref="ScreenTestHost"/>: records every call as the protocol message the
/// server would send (validated by the real pipeline) and applies it to the host's value bag.
/// </summary>
public sealed class FakeResponder : IUiResponder
{
    private readonly ScreenTestHost _host;
    private readonly bool _pushed;

    internal FakeResponder(ScreenTestHost host, string screenId, bool pushed)
    {
        _host = host;
        ScreenId = screenId;
        _pushed = pushed;
    }

    /// <inheritdoc />
    public string ScreenId { get; }

    /// <inheritdoc />
    public Task Update(IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var copy = new Dictionary<string, object?>(values, StringComparer.Ordinal);
        return Produce((lease, compiler) => compiler.CompileUpdate(lease, ScreenId, copy));
    }

    /// <inheritdoc />
    public Task Update(string key, object? value) => Update(new Dictionary<string, object?>(StringComparer.Ordinal) { [key] = value });

    /// <inheritdoc />
    public Task Navigate(string screenId, string? parameter = null, NavigateMode mode = NavigateMode.Push) =>
        Produce((_, _) => ViewCompiler.CreateNavigate(screenId, parameter, mode));

    /// <inheritdoc />
    public Task Back(int count = 1) => Produce((_, _) => ViewCompiler.CreateBack(count));

    /// <inheritdoc />
    public Task Device(string action, string? parameter = null) => Produce((_, _) => ViewCompiler.CreateDeviceCall(action, parameter));

    /// <inheritdoc />
    public Task Show(ScreenView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return Produce((lease, compiler) => compiler.CompileShowCurrent(lease, ScreenId, view));
    }

    /// <inheritdoc />
    public Task ReplaceNode(string nodeName, string xaml) => Produce((lease, compiler) => compiler.CompileReplace(lease, ScreenId, nodeName, xaml));

    /// <inheritdoc />
    public Task Error(string code, string? message = null) => Produce((_, _) => ViewCompiler.CreateError(code, message, ScreenId));

    /// <inheritdoc />
    public Task SignIn(ClaimsPrincipal principal, Microsoft.AspNetCore.Authentication.AuthenticationProperties? properties = null)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (SessionManager.GetUserKey(principal) is null)
        {
            throw new ArgumentException("Sign-in needs an authenticated principal with a NameIdentifier claim.", nameof(principal));
        }

        _host.SignedInUser = principal;
        _host.SignedOut = false;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SignOut()
    {
        _host.SignedInUser = null;
        _host.SignedOut = true;
        return Task.CompletedTask;
    }

    private Task Produce(Func<SessionLease, ViewCompiler, ServerMessage> build)
    {
        if (_pushed && !_host.IsCurrent(ScreenId))
        {
            return Task.CompletedTask;
        }

        _host.Produce(build, _pushed);
        return Task.CompletedTask;
    }
}
