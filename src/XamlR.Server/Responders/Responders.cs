using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Server.Internal;

namespace XamlR.Server;

/// <summary>
/// What a screen can do to the client. Screens only see this interface; the transport decides the
/// implementation (<see cref="BufferedResponder"/> for request/response, <see cref="HubResponder"/> for pushes).
/// </summary>
public interface IUiResponder
{
    /// <summary>Screen the responder targets.</summary>
    string ScreenId { get; }

    /// <summary>Merges values into the client's value bag (<c>UpdateValues</c>). A <see langword="null"/> value removes the key.</summary>
    /// <param name="values">Values; keys use letters, digits, <c>_</c>, <c>:</c>, <c>$</c>.</param>
    Task Update(IReadOnlyDictionary<string, object?> values);

    /// <summary>Sets one value on the client (<c>UpdateValues</c>).</summary>
    /// <param name="key">Value key.</param>
    /// <param name="value">CLR value; <see langword="null"/> removes the key.</param>
    Task Update(string key, object? value);

    /// <summary>Asks the client to navigate to another screen (<c>Navigate</c>); the client then loads it.</summary>
    /// <param name="screenId">Target screen.</param>
    /// <param name="parameter">Optional parameter.</param>
    /// <param name="mode">Push, replace or new root.</param>
    Task Navigate(string screenId, string? parameter = null, NavigateMode mode = NavigateMode.Push);

    /// <summary>Asks the client to go back (<c>Back</c>).</summary>
    /// <param name="count">Screens to pop (at least 1).</param>
    Task Back(int count = 1);

    /// <summary>Asks the client to run a client-side action such as <c>device.openUrl</c> (<c>DeviceCall</c>). The client applies its own allow-lists.</summary>
    /// <param name="action">Action name with a <c>device.</c>, <c>nav.</c> or <c>local.</c> prefix.</param>
    /// <param name="parameter">Action parameter.</param>
    Task Device(string action, string? parameter = null);

    /// <summary>Replaces the whole current screen with a new view (<c>ShowScreen</c>). The XAML is sanitized first.</summary>
    /// <param name="view">New view.</param>
    Task Show(ScreenView view);

    /// <summary>Replaces one named element (<c>x:Name</c>) of the current screen (<c>ReplaceNode</c>). The fragment is sanitized first.</summary>
    /// <param name="nodeName">Element name.</param>
    /// <param name="xaml">Fragment with a <c>ContentView</c> root.</param>
    Task ReplaceNode(string nodeName, string xaml);

    /// <summary>Reports an error to the client (<c>ErrorMessage</c>).</summary>
    /// <param name="code">Code from <see cref="ErrorCodes"/>.</param>
    /// <param name="message">Safe, non-sensitive description.</param>
    Task Error(string code, string? message = null);

    /// <summary>
    /// Signs <paramref name="principal"/> in with a XamlR Ticket (needs <c>AddAuthentication().AddXamlRTicket()</c>): after the handler
    /// returns, the session moves to a new id bound to the user and the response starts with <c>SetTicket</c>, which the client stores
    /// securely and sends with every request (the protocol's equivalent of <c>Set-Cookie</c>). The principal needs a <c>NameIdentifier</c>
    /// claim; the shorter <c>ui.SignIn(userId, name, roles)</c> builds one. Available only inside an event or render, not from pushes.
    /// </summary>
    /// <param name="principal">The authenticated user.</param>
    /// <param name="properties">Optional ticket properties (e.g. a custom <c>ExpiresUtc</c>).</param>
    Task SignIn(ClaimsPrincipal principal, AuthenticationProperties? properties = null) =>
        throw new NotSupportedException("This responder cannot sign users in; call ui.SignIn inside an event handler.");

    /// <summary>
    /// Marks data sources as changed by this action (ARCHITECTURE §28): the client re-requests the values it keeps for them on its other
    /// screens. Values sent in this action's own response (<see cref="Update(IReadOnlyDictionary{string, object?})"/>) are already fresh.
    /// </summary>
    /// <param name="sources">Source names; a trailing <c>*</c> matches any ending (<c>shop.*</c>).</param>
    Task Stale(params string[] sources) => Task.CompletedTask;

    /// <summary>
    /// Signs the user out: the client forgets its ticket and the session continues anonymously under a new id with empty
    /// <see cref="ISessionState"/>. Usually followed by a navigation to the login screen (<c>ui.SignOut("login")</c>).
    /// </summary>
    Task SignOut() =>
        throw new NotSupportedException("This responder cannot sign users out; call ui.SignOut inside an event handler.");

    /// <summary>
    /// After a sign-in, navigates to the screen that sent the user to the login screen (the one that responded <c>unauthorized</c>,
    /// like a browser <c>ReturnUrl</c>), replacing the current screen. Navigates to <paramref name="fallbackScreenId"/> when there is none.
    /// </summary>
    /// <param name="fallbackScreenId">Screen to open when no screen was requested (e.g. <c>home</c>).</param>
    /// <param name="fallbackParameter">Parameter of the fallback screen.</param>
    Task ReturnToRequested(string fallbackScreenId, string? fallbackParameter = null) =>
        Navigate(fallbackScreenId, fallbackParameter, NavigateMode.Replace);
}

/// <summary>Short forms of the sign-in members of <see cref="IUiResponder"/>.</summary>
public static class UiResponderAuthenticationExtensions
{
    /// <summary>
    /// Signs a user in by id (see <see cref="IUiResponder.SignIn"/>): builds a principal with <c>NameIdentifier</c> =
    /// <paramref name="userId"/>, <c>Name</c> = <paramref name="name"/> (or the id), a <c>Role</c> claim per role and any extra claims.
    /// </summary>
    /// <param name="ui">The responder.</param>
    /// <param name="userId">Stable user id.</param>
    /// <param name="name">Display name (<c>User.Identity.Name</c>); default the id.</param>
    /// <param name="roles">Roles for <c>[Authorize(Roles = ...)]</c>.</param>
    /// <param name="claims">Further claims.</param>
    public static Task SignIn(this IUiResponder ui, string userId, string? name = null, IEnumerable<string>? roles = null, IEnumerable<Claim>? claims = null)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var list = new List<Claim> { new(ClaimTypes.NameIdentifier, userId), new(ClaimTypes.Name, string.IsNullOrWhiteSpace(name) ? userId : name) };
        list.AddRange((roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => new Claim(ClaimTypes.Role, r)));
        list.AddRange(claims ?? []);
        return ui.SignIn(new ClaimsPrincipal(new ClaimsIdentity(list, XamlRTicketDefaults.AuthenticationScheme, ClaimTypes.Name, ClaimTypes.Role)));
    }

    /// <summary>Signs the user out and makes <paramref name="screenId"/> (e.g. the login screen) the new root.</summary>
    /// <param name="ui">The responder.</param>
    /// <param name="screenId">Screen to show afterwards.</param>
    /// <param name="parameter">Its parameter.</param>
    public static async Task SignOut(this IUiResponder ui, string screenId, string? parameter = null)
    {
        ArgumentNullException.ThrowIfNull(ui);
        await ui.SignOut().ConfigureAwait(false);
        await ui.Navigate(screenId, parameter, NavigateMode.Root).ConfigureAwait(false);
    }
}

/// <summary>
/// Collects the messages produced while handling one request (HTTP render/event or a hub invocation); they are
/// returned as the response batch and cached for <c>EventId</c> idempotency.
/// </summary>
public sealed class BufferedResponder : IUiResponder
{
    private readonly SessionLease _lease;
    private readonly ViewCompiler _compiler;
    private readonly List<ServerMessage> _messages = [];

    internal BufferedResponder(SessionLease lease, string screenId, ViewCompiler compiler)
    {
        _lease = lease;
        ScreenId = screenId;
        _compiler = compiler;
    }

    /// <inheritdoc />
    public string ScreenId { get; }

    /// <summary>Messages collected so far, in order.</summary>
    public IReadOnlyList<ServerMessage> Messages
    {
        get
        {
            lock (_messages)
            {
                return _messages.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public Task Update(IReadOnlyDictionary<string, object?> values)
    {
        Add(_compiler.CompileUpdate(_lease, ScreenId, values));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task Update(string key, object? value) => Update(new Dictionary<string, object?>(StringComparer.Ordinal) { [key] = value });

    /// <inheritdoc />
    public Task Navigate(string screenId, string? parameter = null, NavigateMode mode = NavigateMode.Push)
    {
        Add(ViewCompiler.CreateNavigate(screenId, parameter, mode));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task Back(int count = 1)
    {
        Add(ViewCompiler.CreateBack(count));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task Device(string action, string? parameter = null)
    {
        Add(ViewCompiler.CreateDeviceCall(action, parameter));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task Show(ScreenView view)
    {
        Add(_compiler.CompileShowCurrent(_lease, ScreenId, view));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ReplaceNode(string nodeName, string xaml)
    {
        Add(_compiler.CompileReplace(_lease, ScreenId, nodeName, xaml));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task Error(string code, string? message = null)
    {
        Add(ViewCompiler.CreateError(code, message, ScreenId));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task Stale(params string[] sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Length == 0)
        {
            return Task.CompletedTask;
        }

        lock (_messages)
        {
            // A single StaleSources message, kept first: values in this response follow it and are newer.
            if (_messages is not [StaleSources stale, ..])
            {
                _messages.Insert(0, stale = new StaleSources());
            }

            stale.Names.AddRange(sources.Except(stale.Names, StringComparer.Ordinal).ToList());
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SignIn(ClaimsPrincipal principal, AuthenticationProperties? properties = null)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.Identity?.IsAuthenticated != true)
        {
            throw new ArgumentException("Sign-in needs an authenticated identity (a ClaimsIdentity with an authentication type).", nameof(principal));
        }

        _lease.RequestAuthChange(new PendingAuthChange(principal, properties));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SignOut()
    {
        _lease.RequestAuthChange(new PendingAuthChange(null, null));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ReturnToRequested(string fallbackScreenId, string? fallbackParameter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackScreenId);
        var session = _lease.Session;
        var (screenId, parameter) = session.ReturnScreenId is { Length: > 0 } requested
            ? (requested, session.ReturnParameter)
            : (fallbackScreenId, fallbackParameter);
        session.ReturnScreenId = null;
        session.ReturnParameter = null;
        return Navigate(screenId, parameter, NavigateMode.Replace);
    }

    internal void Add(ServerMessage message)
    {
        lock (_messages)
        {
            _messages.Add(message);
        }
    }
}

/// <summary>
/// Pushes messages to a session over SignalR (<c>Receive</c>) at any time, e.g. from timers. It addresses the
/// session, not a connection, so it keeps working after the client reconnects and calls <c>Resume</c>. Messages
/// for a screen that is no longer the session's current screen are dropped. Used inside a render or event of the
/// same session, messages join that response instead.
/// </summary>
public sealed class HubResponder : IUiResponder
{
    private readonly XamlREngine _engine;

    internal HubResponder(XamlREngine engine, string sessionId, string screenId)
    {
        _engine = engine;
        SessionId = sessionId;
        ScreenId = screenId;
    }

    /// <summary>Target session.</summary>
    public string SessionId { get; }

    /// <inheritdoc />
    public string ScreenId { get; }

    /// <inheritdoc />
    public Task Update(IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var copy = new Dictionary<string, object?>(values, StringComparer.Ordinal);
        return _engine.PushAsync(SessionId, ScreenId, (lease, compiler) => compiler.CompileUpdate(lease, ScreenId, copy));
    }

    /// <inheritdoc />
    public Task Update(string key, object? value) => Update(new Dictionary<string, object?>(StringComparer.Ordinal) { [key] = value });

    /// <inheritdoc />
    public Task Navigate(string screenId, string? parameter = null, NavigateMode mode = NavigateMode.Push)
    {
        var message = ViewCompiler.CreateNavigate(screenId, parameter, mode);
        return _engine.PushAsync(SessionId, ScreenId, (_, _) => message);
    }

    /// <inheritdoc />
    public Task Back(int count = 1)
    {
        var message = ViewCompiler.CreateBack(count);
        return _engine.PushAsync(SessionId, ScreenId, (_, _) => message);
    }

    /// <inheritdoc />
    public Task Device(string action, string? parameter = null)
    {
        var message = ViewCompiler.CreateDeviceCall(action, parameter);
        return _engine.PushAsync(SessionId, ScreenId, (_, _) => message);
    }

    /// <inheritdoc />
    public Task Show(ScreenView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return _engine.PushAsync(SessionId, ScreenId, (lease, compiler) => compiler.CompileShowCurrent(lease, ScreenId, view));
    }

    /// <inheritdoc />
    public Task ReplaceNode(string nodeName, string xaml) =>
        _engine.PushAsync(SessionId, ScreenId, (lease, compiler) => compiler.CompileReplace(lease, ScreenId, nodeName, xaml));

    /// <inheritdoc />
    public Task Stale(params string[] sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var message = new StaleSources { Names = [.. sources] };
        return _engine.PushAsync(SessionId, ScreenId, (_, _) => message);
    }

    /// <inheritdoc />
    public Task Error(string code, string? message = null)
    {
        var error = ViewCompiler.CreateError(code, message, ScreenId);
        return _engine.PushAsync(SessionId, ScreenId, (_, _) => error);
    }
}
