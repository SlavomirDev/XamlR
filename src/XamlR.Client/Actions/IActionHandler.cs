using XamlR.Protocol;

namespace XamlR.Client.Actions;

/// <summary>
/// Executes client-side actions (<c>local.*</c>, <c>device.*</c>, <c>nav.*</c>, <c>data.*</c>). Register custom handlers with
/// <c>AddAction&lt;T&gt;()</c>. Handlers run on the UI thread; parameters come from server XAML or a server
/// <c>DeviceCall</c> and are untrusted, so validate them.
/// </summary>
public interface IActionHandler
{
    /// <summary>Exact action names this handler executes (e.g. <c>device.camera</c>). Announced in <c>ClientHello.SupportedActions</c>.</summary>
    IReadOnlyCollection<string> ActionNames { get; }

    /// <summary>Executes the action.</summary>
    /// <param name="context">Action name, parameter, origin and the current screen.</param>
    /// <exception cref="ActionException">The action was refused or failed; the message is logged.</exception>
    Task HandleAsync(ActionContext context);
}

/// <summary>Where an action came from.</summary>
public enum ActionOrigin
{
    /// <summary>A user interaction (command, <c>xr:Action</c> trigger).</summary>
    User = 0,

    /// <summary>The optimistic part of a <c>xr:Action</c> trigger (<c>xr:Action.Optimistic</c>).</summary>
    Optimistic = 1,

    /// <summary>A server <c>DeviceCall</c> message.</summary>
    Server = 2,
}

/// <summary>The screen an action runs against.</summary>
public interface IActionScope
{
    /// <summary>Current screen id.</summary>
    string ScreenId { get; }

    /// <summary>Render mode of the current screen, as chosen by the server.</summary>
    RenderMode RenderMode { get; }

    /// <summary>Values of the current screen.</summary>
    ValueBag Values { get; }

    /// <summary>Sends the action to the server as a <c>ClientEvent</c> with the current values.</summary>
    /// <param name="action">Action name.</param>
    /// <param name="parameter">Action parameter.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    Task SendToServerAsync(string action, string? parameter, CancellationToken cancellationToken);
}

/// <summary>Everything a handler needs to execute one action.</summary>
public sealed class ActionContext
{
    /// <summary>Creates a context.</summary>
    /// <param name="name">Action name.</param>
    /// <param name="parameter">Action parameter.</param>
    /// <param name="origin">Where the action came from.</param>
    /// <param name="scope">Current screen, or <see langword="null"/> when no screen is shown.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public ActionContext(string name, string? parameter, ActionOrigin origin, IActionScope? scope, CancellationToken cancellationToken = default)
    {
        Name = name;
        Parameter = parameter;
        Origin = origin;
        Scope = scope;
        CancellationToken = cancellationToken;
    }

    /// <summary>Action name, e.g. <c>device.openUrl</c>.</summary>
    public string Name { get; }

    /// <summary>Action parameter (untrusted).</summary>
    public string? Parameter { get; }

    /// <summary>Where the action came from.</summary>
    public ActionOrigin Origin { get; }

    /// <summary>Current screen, or <see langword="null"/> when no screen is shown.</summary>
    public IActionScope? Scope { get; }

    /// <summary>Cancellation.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// The item the action belongs to when it was triggered inside a <c>DataTemplate</c> (ARCHITECTURE §18): the element of the
    /// bound list and its index. <see langword="null"/> outside item templates.
    /// </summary>
    public ItemContext? Item { get; init; }

    /// <summary>Returns <see cref="Scope"/> or throws <see cref="ActionException"/> when no screen is shown.</summary>
    public IActionScope RequireScope() => Scope ?? throw new ActionException($"Action '{Name}' needs a screen, but none is shown.");
}

/// <summary>The implicit <c>item</c>/<c>index</c> context of an action triggered inside a <c>DataTemplate</c>.</summary>
/// <param name="Item">The list element (usually a <see cref="ValueBag"/>).</param>
/// <param name="Index">Its index in the bound list, or -1 when it could not be determined.</param>
/// <param name="List">The bound list, when it is a XamlR <see cref="ValueList"/>.</param>
public sealed record ItemContext(object? Item, int Index, ValueList? List);

/// <summary>Thrown by handlers to refuse or fail an action. The router logs it; nothing is sent to the server.</summary>
public sealed class ActionException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Reason (logged).</param>
    /// <param name="innerException">Cause.</param>
    public ActionException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>How the router resolved an action.</summary>
public enum ActionOutcome
{
    /// <summary>A client handler executed the action.</summary>
    Handled = 0,

    /// <summary>The action was sent to the server as a <c>ClientEvent</c>.</summary>
    SentToServer = 1,

    /// <summary>
    /// Refused without contacting the server: an unknown <c>local.*</c>/<c>device.*</c>/<c>nav.*</c>/<c>data.*</c> name, a
    /// <c>local.*</c> action on a screen that is not InteractiveClient, a server <c>DeviceCall</c> that is not a client action or
    /// needs a user gesture, or an action for the server while no screen is shown.
    /// </summary>
    Rejected = 2,

    /// <summary>A handler (or the send) failed; logged.</summary>
    Failed = 3,
}
