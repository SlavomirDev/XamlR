using Microsoft.Extensions.Logging;
using XamlR.Protocol;
using XamlR.Client.Transport;

namespace XamlR.Client.Actions;

/// <summary>
/// Resolves actions in this order (ARCHITECTURE §4): registered handlers for <c>local.*</c>, <c>device.*</c>, <c>nav.*</c>,
/// <c>data.*</c> (custom <c>AddAction&lt;T&gt;()</c> handlers before built-ins); then an error for unknown names with those
/// prefixes (never sent to the server); otherwise a <c>ClientEvent</c> to the server. Server <c>DeviceCall</c>s go
/// through the same handlers and allow-lists but are never echoed back to the server; a server <c>DeviceCall</c> for
/// <c>device.*</c> or <c>nav.native</c> runs only when the action is in <see cref="XamlRClientOptions.AllowedServerInitiatedActions"/>.
/// </summary>
public sealed class ActionRouter
{
    private static readonly string[] ClientPrefixes =
    [
        XamlRConstants.Actions.LocalPrefix,
        XamlRConstants.Actions.DevicePrefix,
        XamlRConstants.Actions.NavPrefix,
        XamlRConstants.Actions.DataPrefix,
    ];

    private readonly Dictionary<string, IActionHandler> _handlers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _allowedServerInitiated;
    private readonly ILogger<ActionRouter> _logger;

    /// <summary>Creates a router. Used by dependency injection.</summary>
    /// <param name="handlers">All registered handlers.</param>
    /// <param name="customHandlers">Markers of handlers registered with <c>AddAction&lt;T&gt;()</c>.</param>
    /// <param name="options">Client options (<see cref="XamlRClientOptions.AllowedServerInitiatedActions"/>).</param>
    /// <param name="logger">Logger.</param>
    internal ActionRouter(IEnumerable<IActionHandler> handlers, IEnumerable<CustomActionHandlerMarker> customHandlers, XamlRClientOptions options, ILogger<ActionRouter> logger)
        : this(Order(handlers, customHandlers.Select(m => m.HandlerType)), options, logger)
    {
    }

    /// <summary>
    /// Creates a router over handlers in priority order (the first handler for a name wins). No action may be initiated by
    /// a server <c>DeviceCall</c> (as with an empty <see cref="XamlRClientOptions.AllowedServerInitiatedActions"/>).
    /// </summary>
    /// <param name="handlers">Handlers, highest priority first.</param>
    /// <param name="logger">Logger.</param>
    public ActionRouter(IEnumerable<IActionHandler> handlers, ILogger<ActionRouter> logger)
        : this(handlers, null, logger)
    {
    }

    /// <summary>Creates a router over handlers in priority order (the first handler for a name wins).</summary>
    /// <param name="handlers">Handlers, highest priority first.</param>
    /// <param name="options">
    /// Client options; <see cref="XamlRClientOptions.AllowedServerInitiatedActions"/> is read once here. <see langword="null"/>
    /// allows no server-initiated device/native-navigation action.
    /// </param>
    /// <param name="logger">Logger.</param>
    public ActionRouter(IEnumerable<IActionHandler> handlers, XamlRClientOptions? options, ILogger<ActionRouter> logger)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        _logger = logger;
        _allowedServerInitiated = new HashSet<string>(options?.AllowedServerInitiatedActions ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            foreach (var name in handler.ActionNames)
            {
                if (!IsClientAction(name))
                {
                    throw new InvalidOperationException(
                        $"XamlR: handler {handler.GetType().Name} declares '{name}', but client handlers may only handle local.*, device.*, nav.* or data.* actions.");
                }

                _handlers.TryAdd(name, handler);
            }
        }
    }

    /// <summary>Names of every client action with a handler, for <c>ClientHello.SupportedActions</c>.</summary>
    public IReadOnlyCollection<string> SupportedActions => _handlers.Keys.Order(StringComparer.Ordinal).ToArray();

    /// <summary>Returns <see langword="true"/> when the name has a client-only prefix (<c>local.</c>, <c>device.</c>, <c>nav.</c>, <c>data.</c>).</summary>
    /// <param name="name">Action name.</param>
    public static bool IsClientAction(string name)
    {
        foreach (var prefix in ClientPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns <see langword="true"/> when a handler exists for <paramref name="name"/>.</summary>
    /// <param name="name">Action name.</param>
    public bool CanHandle(string name) => _handlers.ContainsKey(name);

    /// <summary>Resolves and runs an action.</summary>
    /// <param name="name">Action name.</param>
    /// <param name="parameter">Action parameter.</param>
    /// <param name="origin">Where the action came from.</param>
    /// <param name="scope">Current screen (required to send to the server and for <c>local.*</c>).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>How the action was resolved. Never throws for handler or transport failures.</returns>
    public Task<ActionOutcome> DispatchAsync(string name, string? parameter, ActionOrigin origin, IActionScope? scope, CancellationToken cancellationToken = default) =>
        DispatchAsync(name, parameter, origin, scope, null, cancellationToken);

    /// <summary>Resolves and runs an action triggered inside an item template (with the implicit <c>item</c>/<c>index</c> context).</summary>
    /// <param name="name">Action name.</param>
    /// <param name="parameter">Action parameter.</param>
    /// <param name="origin">Where the action came from.</param>
    /// <param name="scope">Current screen.</param>
    /// <param name="item">Item context, or <see langword="null"/> outside item templates.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>How the action was resolved. Never throws for handler or transport failures.</returns>
    public async Task<ActionOutcome> DispatchAsync(string name, string? parameter, ActionOrigin origin, IActionScope? scope, ItemContext? item, CancellationToken cancellationToken = default)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            _logger.LogError("XamlR: empty action name ignored.");
            return ActionOutcome.Rejected;
        }

        if (IsClientAction(name))
        {
            if (name.StartsWith(XamlRConstants.Actions.LocalPrefix, StringComparison.Ordinal) &&
                scope?.RenderMode != RenderMode.InteractiveClient)
            {
                _logger.LogError("XamlR: local action '{Action}' is only available on InteractiveClient screens (screen '{Screen}' is {Mode}); not sent.",
                    name, scope?.ScreenId, scope?.RenderMode);
                return ActionOutcome.Rejected;
            }

            if (!_handlers.TryGetValue(name, out var handler))
            {
                _logger.LogError("XamlR: unknown client action '{Action}'; it is never sent to the server.", name);
                return ActionOutcome.Rejected;
            }

            if (origin == ActionOrigin.Server && RequiresUserGesture(name) && !_allowedServerInitiated.Contains(name))
            {
                _logger.LogError("XamlR: server DeviceCall '{Action}' refused: device and native navigation actions run only on a user gesture unless listed in AllowedServerInitiatedActions.", name);
                return ActionOutcome.Rejected;
            }

            try
            {
                await handler.HandleAsync(new ActionContext(name, parameter, origin, scope, cancellationToken) { Item = item }).ConfigureAwait(true);
                return ActionOutcome.Handled;
            }
            catch (ActionException ex)
            {
                _logger.LogError(ex, "XamlR: action '{Action}' refused: {Reason}", name, ex.Message);
                return ActionOutcome.Failed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "XamlR: action '{Action}' failed.", name);
                return ActionOutcome.Failed;
            }
        }

        if (origin == ActionOrigin.Server)
        {
            _logger.LogError("XamlR: server DeviceCall '{Action}' is not a client action; ignored.", name);
            return ActionOutcome.Rejected;
        }

        if (scope is null)
        {
            _logger.LogError("XamlR: action '{Action}' cannot be sent because no screen is shown.", name);
            return ActionOutcome.Rejected;
        }

        try
        {
            await scope.SendToServerAsync(name, parameter, cancellationToken).ConfigureAwait(true);
            return ActionOutcome.SentToServer;
        }
        catch (Exception ex) when (ex is TransportException or InvalidOperationException)
        {
            _logger.LogError(ex, "XamlR: sending action '{Action}' failed.", name);
            return ActionOutcome.Failed;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> for actions that use device capabilities or leave the app (<c>device.*</c>, <c>nav.native</c>).
    /// A server <c>DeviceCall</c> may run them only when they are listed in <see cref="XamlRClientOptions.AllowedServerInitiatedActions"/>.
    /// </summary>
    /// <param name="name">Action name.</param>
    public static bool RequiresUserGesture(string name) =>
        name.StartsWith(XamlRConstants.Actions.DevicePrefix, StringComparison.Ordinal) ||
        string.Equals(name, XamlRConstants.Actions.NavNative, StringComparison.Ordinal);

    private static List<IActionHandler> Order(IEnumerable<IActionHandler> handlers, IEnumerable<Type> customTypes)
    {
        var custom = new HashSet<Type>(customTypes);
        var all = handlers.ToList();

        // Custom handlers first (later registrations first among them), then built-ins in registration order.
        var ordered = all.Where(h => custom.Contains(h.GetType())).Reverse().ToList();
        ordered.AddRange(all.Where(h => !custom.Contains(h.GetType())));
        return ordered;
    }
}
