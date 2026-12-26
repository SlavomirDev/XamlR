using System.Globalization;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using XamlR.Client.Actions;
using XamlR.Client.Rules;
using XamlR.Client.Transport;
using XamlR.Protocol;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;

namespace XamlR.Client.Rendering;

/// <summary>
/// The client engine. Reads the transports' <c>Incoming</c> channel, applies server messages on the UI thread in order
/// (ignoring messages whose <c>Rev</c> is lower than the last applied one and updates for other screens), loads screens into
/// the active <see cref="IScreenSurface"/>, sends events (HTTP, or the hub on InteractiveServer screens) and keeps the session
/// alive (hello; a new hello and reload on <c>session_expired</c>; hub <c>Resume</c> after reconnects). Messages are handled the
/// same way whichever transport delivered them.
/// </summary>
public sealed class UiHost : IAsyncDisposable, IDisposable
{
    /// <summary>Value key that receives a safe error message when an event fails (bind it to show inline errors).</summary>
    public const string ErrorValueKey = "$error";

    /// <summary>Value key: <see langword="true"/> while the displayed screen is the cached copy because the server is unreachable.</summary>
    public const string OfflineValueKey = "$offline";

    /// <summary>Value key: the number of queued offline actions not yet sent (ARCHITECTURE §23).</summary>
    public const string QueuedValueKey = "$queued";

    private const int MaxSessionRestartsPerMinute = 3;

    private readonly XamlRClientOptions _options;

    /// <summary>The options this host was created with (one host per origin, ARCHITECTURE §21).</summary>
    internal XamlRClientOptions Options => _options;
    private readonly XamlRClientFeatures _features;
    private readonly IUiTransport _http;
    private readonly IUiTransport? _interactive;
    private readonly ActionRouter _router;
    private readonly XamlLoader _loader;
    private readonly ControlRegistry _controls;
    private readonly INavigator _navigator;
    private readonly IUiDispatcher _dispatcher;
    private readonly IResourcePackCache _resourceCache;
    private readonly ITemplateCache _templateCache;
    private readonly ILogger<UiHost> _logger;
    private readonly XamlRTicketHolder _tickets;
    private readonly CancellationTokenSource _lifetime = new();
    private int _restarting;
    private readonly HashSet<string> _appendsInFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _templateMisses = new(StringComparer.Ordinal);
    private PendingLoad? _pendingLoad;
    private long _loadIds;
    private bool _batchNavigates;

    /// <summary>How long a requested screen may take to appear before the surface shows an error with a retry button.</summary>
    internal TimeSpan LoadWatchdog { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>A screen request whose response has not been shown yet.</summary>
    private sealed record PendingLoad(IScreenSurface Surface, string ScreenId, string? Parameter, long Id);
    private readonly object _gate = new();
    private readonly Queue<DateTime> _sessionRestarts = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);

    // Queued events currently in flight (persisted before sending): excluded from the queued count and not replayed meanwhile.
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);

    // The cached root screen shown before the hello completed: its surface and id.
    private (IScreenSurface Surface, string ScreenId)? _assumedRoot;

    // The most recently requested screen and a signal for its response. Events wait on it so they never race the server's
    // view of the current screen.
    private (string ScreenId, string? Parameter, TaskCompletionSource Done)? _asked;

    // When the in-flight screen was requested; used to log how long the user waited.
    private long _askedAt;
    private Task[]? _pumps;
    private TaskCompletionSource? _hello;
    private ScreenState? _current;
    private string? _hubBoundSession;
    private bool _binding;
    private bool _warnedNoHub;
    private bool _cacheChecked;
    private HelloAck? _updateInfo;

    internal UiHost(
        XamlRClientOptions options,
        XamlRClientFeatures features,
        XamlRSession session,
        IUiTransport http,
        IUiTransport? interactive,
        ActionRouter router,
        XamlLoader loader,
        ControlRegistry controls,
        INavigator navigator,
        IUiDispatcher dispatcher,
        IResourcePackCache resourceCache,
        ITemplateCache templateCache,
        ILogger<UiHost> logger,
        XamlRTicketHolder? tickets = null)
    {
        _tickets = tickets ?? new XamlRTicketHolder(new InMemoryTicketStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<XamlRTicketHolder>.Instance);
        _resourceCache = resourceCache;
        _templateCache = templateCache;
        ArgumentNullException.ThrowIfNull(options);
        options.Validate(features.InteractiveServer, features.InteractiveClient);
        if (!http.CanRequestScreens)
        {
            throw new ArgumentException("The primary transport must be able to request screens.", nameof(http));
        }

        _options = options;
        _features = features;
        Session = session;
        _http = http;
        _interactive = interactive;
        _router = router;
        _loader = loader;
        _controls = controls;
        _navigator = navigator;
        _dispatcher = dispatcher;
        _logger = logger;
        Xaml.Action.Logger = logger;
        Xaml.Animate.Logger = logger;
        Xaml.Animate.Follow(options);
        if (!options.RequireHttps)
        {
            logger.LogWarning("XamlR: RequireHttps is off; plain http to {BaseAddress} is allowed. Use this for local development only.", options.BaseAddress);
        }
        if (_interactive is not null)
        {
            _interactive.Reconnected += OnTransportReconnected;
        }
    }

    /// <summary>Raised (on the UI thread) for server errors and transport failures that the user may need to see.</summary>
    public event EventHandler<XamlRErrorEventArgs>? Error;

    /// <summary>Raised (on the UI thread) when the server reports <see cref="AppCompatibility.UpdateRecommended"/> in <c>HelloAck</c>.</summary>
    public event EventHandler<XamlRUpdateEventArgs>? UpdateAvailable;

    /// <summary>
    /// Raised (on the UI thread) when the server still responds with <c>unauthorized</c> after one token refresh and retry
    /// (ARCHITECTURE §12). Nothing else is shown unless the server's messages navigate somewhere (e.g. to a login screen).
    /// </summary>
    public event EventHandler<XamlRAuthEventArgs>? Unauthorized;

    /// <summary>Raised (on the UI thread) when the server responds with <c>forbidden</c> (HTTP 403); not retried.</summary>
    public event EventHandler<XamlRAuthEventArgs>? Forbidden;

    /// <summary>
    /// Raised (on the UI thread) when the user signed in or out through a XamlR Ticket (<c>ui.SignIn</c>/<c>ui.SignOut</c> on the server,
    /// or a ticket the server rejected). Not raised for silent renewals.
    /// </summary>
    public event EventHandler<XamlRSignInEventArgs>? SignInChanged;

    /// <summary>
    /// Whether the client holds a XamlR Ticket (the server signed the user in). The stored ticket is read from secure storage when the
    /// first surface attaches; until then this is <see langword="false"/>. At app start use <see cref="IsSignedInAsync"/>.
    /// </summary>
    public bool IsSignedIn => _tickets.HasTicket;

    /// <summary>Whether the client holds a XamlR Ticket, reading the stored one from secure storage first if needed (e.g. at app start).</summary>
    public async Task<bool> IsSignedInAsync() => await _tickets.GetAsync().ConfigureAwait(false) is not null;

    /// <summary>The server's root screen from <c>HelloAck.RootScreen</c> (ARCHITECTURE §14), if any.</summary>
    public string? RootScreen { get; private set; }

    /// <summary>
    /// Compatibility reported by the server (<c>HelloAck.Compatibility</c>, or <c>update_required</c> errors). While it is
    /// <see cref="AppCompatibility.UpdateRequired"/> no screens are loaded and surfaces show <see cref="UpdateRequiredView"/>.
    /// </summary>
    public AppCompatibility Compatibility { get; private set; } = AppCompatibility.Compatible;

    /// <summary>Device storage for offline use: saved screens and the offline queue (ARCHITECTURE §23).</summary>
    public IOfflineStore Offline { get; internal set; } = new MemoryOfflineStore();

    /// <summary>The number of queued offline actions changed (queued, or sent and confirmed).</summary>
    public event EventHandler<int>? OutboxChanged;

    /// <summary>Raised with the number of queued offline actions the server received and applied; the app can use it to confirm delivery.</summary>
    public event EventHandler<int>? OutboxSent;

    /// <summary>Version of the applied resource pack (announced in <c>ClientHello.ResourcePackVersion</c>), if any.</summary>
    public string? ResourcePackVersion { get; private set; }

    /// <summary>The applied resource pack dictionary (merged into <c>Application.Current.Resources</c> when there is an application).</summary>
    public ResourceDictionary? Resources { get; private set; }

    /// <summary>Session bookkeeping (session id, last applied revision).</summary>
    public XamlRSession Session { get; }

    /// <summary>The surface that receives screens (the visible <see cref="XamlRView"/>/<see cref="XamlRPage"/>).</summary>
    public IScreenSurface? ActiveSurface { get; private set; }

    /// <summary>Id of the screen currently shown, if any.</summary>
    public string? CurrentScreenId => _current?.ScreenId;

    /// <summary>View model of the screen currently shown, if any.</summary>
    public DynamicViewModel? CurrentViewModel => _current?.ViewModel;

    /// <summary>Render mode of the screen currently shown, if any.</summary>
    public RenderMode? CurrentRenderMode => _current?.RenderMode;

    internal ScreenState? Current => _current;

    /// <summary>Builds the <c>ClientHello</c> announcing this app's capabilities.</summary>
    public ClientHello CreateHello()
    {
        var modes = new List<RenderMode> { RenderMode.Static };
        if (_features.InteractiveClient)
        {
            modes.Add(RenderMode.InteractiveClient);
        }

        if (_features.InteractiveServer && _interactive is not null)
        {
            modes.Add(RenderMode.InteractiveServer);
        }

        // Send only the hash when the server has already confirmed it knows this control set.
        var descriptors = _controls.Registrations.Select(r => r.Descriptor.Clone()).ToList();
        var controlsHash = descriptors.Count > 0 ? ControlsHash.Of(descriptors) : null;
        if (controlsHash is not null && Offline.LoadNote(ControlsNote) == controlsHash)
        {
            descriptors = [];
        }

        return new ClientHello
        {
            AppVersion = string.IsNullOrWhiteSpace(_options.AppVersion) ? PlatformInfo.AppVersion : _options.AppVersion!,
            ProtocolVersion = ProtocolVersion.Current,
            SupportedActions = _router.SupportedActions.ToList(),
            SupportedControls = _controls.Aliases.ToList(),
            Controls = descriptors,
            ControlsHash = controlsHash,
            SupportedRenderModes = modes,
            Platform = PlatformInfo.Name,
            Locale = string.IsNullOrWhiteSpace(_options.Locale) ? CultureInfo.CurrentUICulture.Name : _options.Locale!,
            MauiVersion = PlatformInfo.MauiVersion,
            DialectVersion = XamlDialect.Version,
            ResourcePackVersion = ResourcePackVersion,
            CachedTemplateHashes = _templateCache.RecentHashes(TemplateHash.MaxAnnouncedHashes).ToList(),
        };
    }

    internal const string ControlsNote = "controls";

    /// <summary>Starts reading the transports and establishes a session (hello). Called automatically by surfaces.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        EnsurePumps();
        return EnsureSessionAsync(cancellationToken);
    }

    /// <summary>
    /// Makes <paramref name="surface"/> the active surface and shows its screen: the current screen when it already belongs to
    /// this surface, otherwise it is (re)loaded from the server (e.g. after going back).
    /// </summary>
    /// <param name="surface">The surface that became visible.</param>
    public Task AttachAsync(IScreenSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ActiveSurface = surface;
        EnsurePumps();
        if (Compatibility == AppCompatibility.UpdateRequired)
        {
            PresentUpdateRequired(surface);
            return Task.CompletedTask;
        }

        var screenId = surface.ScreenId;
        if (string.IsNullOrEmpty(screenId))
        {
            // No explicit screen id: load the server's root screen from HelloAck.
            return LoadRootAsync(surface);
        }

        var state = _current;
        if (state is not null && state.ScreenId == screenId && SameParameter(state.Parameter, surface.Parameter)
            && (state.Surface is null || ReferenceEquals(state.Surface, surface) || (state.RenderMode != RenderMode.InteractiveServer && state.TemplateHash is not null)))
        {
            // A new surface for a screen that is already built (e.g. the section reopened in a new page): reuse the view immediately.
            if (!ReferenceEquals(state.Surface, surface))
            {
                state.Surface = surface;
                surface.Present(state.ScreenId, state.Root, state.ViewModel.Title);
            }

            if (state.RenderMode == RenderMode.InteractiveServer)
            {
                RunBackground(BindHubAsync, "hub bind");
            }
            else if (_options.RefreshOnReturn)
            {
                var parameter = surface.Parameter;
                RunBackground(() => RefreshAsync(screenId, parameter), "refresh on return");
            }

            return Task.CompletedTask;
        }

        // A page navigated back to shows its old content until the fresh screen arrives; block taps meanwhile.
        surface.PresentLoading();
        return LoadAsync(surface, screenId, surface.Parameter);
    }

    /// <summary>Stops sending screens to <paramref name="surface"/> (it was hidden or removed).</summary>
    /// <param name="surface">The surface.</param>
    public void Detach(IScreenSurface surface)
    {
        if (ReferenceEquals(ActiveSurface, surface))
        {
            ActiveSurface = null;
        }
    }

    /// <summary>Reloads the active surface's screen from the server.</summary>
    public Task ReloadAsync()
    {
        var surface = ActiveSurface;
        return surface?.ScreenId is { Length: > 0 } screenId ? LoadAsync(surface, screenId, surface.Parameter) : Task.CompletedTask;
    }

    /// <summary>Runs an action on the current screen through the <see cref="ActionRouter"/>.</summary>
    /// <param name="name">Action name.</param>
    /// <param name="parameter">Action parameter.</param>
    /// <param name="origin">Where the action came from.</param>
    public Task<ActionOutcome> InvokeActionAsync(string name, string? parameter, ActionOrigin origin = ActionOrigin.User) =>
        DispatchAsync(_current, name, parameter, origin);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_pumps is { } pumps)
        {
            try
            {
                await Task.WhenAll(pumps).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>Stops processing (pumps end in the background) and releases the current screen.</summary>
    public void Dispose()
    {
        if (_interactive is not null)
        {
            _interactive.Reconnected -= OnTransportReconnected;
        }

        _lifetime.Cancel();
        var current = _current;
        _current = null;
        current?.Dispose();
        foreach (var kept in _kept)
        {
            kept.Dispose();
        }

        _kept.Clear();
    }

    /// <summary>Processes one raw <c>ServerMessage[]</c> payload (what the pump does for each <c>Incoming</c> item).</summary>
    internal async Task ProcessPayloadAsync(string payload)
    {
        IReadOnlyList<ServerMessage> messages;
        try
        {
            messages = ProtocolSerializer.DeserializeBatch(payload, (raw, ex) =>
                _logger.LogWarning("XamlR: skipped an unknown or invalid server message ({Reason}): {Raw}", ex.Message, Truncate(raw)));
        }
        catch (ProtocolException ex)
        {
            // E.g. a captive portal returning 200 with HTML. Fail the pending load so it does not spin forever.
            _logger.LogError(ex, "XamlR: unreadable server payload ignored.");
            await _dispatcher.InvokeAsync(() =>
            {
                FailPendingLoad(XamlRProblemKind.Failed, "The server sent an answer this app cannot read. Check your connection and try again.");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            return;
        }

        var navigates = messages.Any(m => m is Navigate);
        foreach (var message in Collapsed(messages))
        {
            try
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    _batchNavigates = navigates;
                    return ApplyAsync(message);
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "XamlR: applying {Message} failed.", message.GetType().Name);
                await _dispatcher.InvokeAsync(() =>
                {
                    FailPendingLoad(XamlRProblemKind.CannotDisplay, "This screen cannot be displayed.");
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }
        }
    }

    // Merges consecutive UpdateValues for the same screen within one batch into a single change.
    private static IEnumerable<ServerMessage> Collapsed(IReadOnlyList<ServerMessage> messages)
    {
        UpdateValues? held = null;
        foreach (var message in messages)
        {
            if (message is UpdateValues update && held is not null && held.ScreenId == update.ScreenId && update.Rev >= held.Rev)
            {
                foreach (var pair in update.Values)
                {
                    held.Values[pair.Key] = pair.Value;
                }

                held.Rev = update.Rev;
                continue;
            }

            if (held is not null)
            {
                yield return held;
                held = null;
            }

            if (message is UpdateValues first)
            {
                held = first;
                continue;
            }

            yield return message;
        }

        if (held is not null)
        {
            yield return held;
        }
    }

    internal async Task SendEventAsync(ScreenState state, string action, string? parameter, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(state, _current))
        {
            throw new InvalidOperationException($"Screen '{state.ScreenId}' is no longer current; action '{action}' dropped.");
        }

        var started = Environment.TickCount64;
        var eventId = Guid.NewGuid().ToString("N");
        var mayWait = state.OfflineActions.Contains(action, StringComparer.Ordinal);
        var remembers = _options.RememberedActions.Contains(action);
        if (KeepsOrder(state, action))
        {
            await SendInOrderAsync(state, action, parameter, eventId).ConfigureAwait(true);
            return;
        }

        var recalled = remembers && Recall(state, action, parameter);

        // The values of the moment of the touch: what the person changes while the session or the screen's answer is awaited
        // belongs to their next action, not to this one.
        var values = state.EventValues();
        if (mayWait)
        {
            // Persist before sending so the event survives the app being killed while the server is unreachable.
            WriteAhead(state, action, parameter, eventId, values);
        }

        try
        {
            var session = EnsureSessionAsync(cancellationToken);
            await (mayWait ? session.WaitAsync(QuickTry, cancellationToken) : session).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is TransportException or TimeoutException && mayWait)
        {
            Waits(state, eventId);
            return;
        }
        catch (TransportException) when (recalled)
        {
            return;
        }
        catch
        {
            Landed(eventId);
            throw;
        }

        await FreshAsync(state, cancellationToken).ConfigureAwait(true);
        state.Values.Remove(ErrorValueKey);
        values.Remove(ErrorValueKey);
        var message = new ClientEvent
        {
            SessionId = Session.SessionId ?? string.Empty,
            ScreenId = state.ScreenId,
            Rev = Session.LastRev,
            Action = action,
            Parameter = parameter,
            Values = values,
            EventId = eventId,
        };

        for (var attempt = 0; ; attempt++)
        {
            var transport = ChooseTransport(state);
            try
            {
                if (remembers)
                {
                    Remember(state, action, parameter, await transport.SendForAnswerAsync(message, cancellationToken).ConfigureAwait(true));
                }
                else
                {
                    await transport.SendAsync(message, cancellationToken).ConfigureAwait(true);
                }

                Landed(eventId);
                return;
            }
            catch (TransportException ex) when (ex.IsTransient && !recalled && attempt < _options.EventRetryCount && (!mayWait || Environment.TickCount64 - started < QuickTry.TotalMilliseconds))
            {
                _logger.LogWarning("XamlR: sending '{Action}' over {Transport} failed ({Reason}); retrying with the same EventId.", action, transport.Name, ex.Message);
                await Task.Delay(TimeSpan.FromMilliseconds(400 * (attempt + 1)), cancellationToken).ConfigureAwait(true);
            }
            catch (TransportException) when (mayWait)
            {
                Waits(state, eventId);
                return;
            }
            catch (TransportException) when (recalled)
            {
                // The recalled response stays on the screen; the next call retries.
                return;
            }
            catch (TransportException ex)
            {
                if (ReferenceEquals(state, _current))
                {
                    state.Values[ErrorValueKey] = "Cannot reach the server. Please try again.";
                }

                RaiseError(new XamlRErrorEventArgs("transport", ex.Message, state.ScreenId, message.EventId));
                throw;
            }
        }
    }

    // ---- Queueable actions in order (ARCHITECTURE §31) ----

    /// <summary>An accepted queueable action on its way to the server, with the values of the moment of the touch.</summary>
    private sealed record OrderedEvent(ScreenState State, string Action, string? Parameter, string EventId, Dictionary<string, System.Text.Json.JsonElement> Values)
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Accepted queueable actions not sent yet, oldest first; one of them is sent at a time.
    private readonly Queue<OrderedEvent> _ordered = new();
    private bool _orderedRuns;

    // Queueable actions the server has not answered yet, by event id, with the screen they came from.
    private readonly Dictionary<string, ScreenState> _unsettled = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the action goes to the server in order: the screen lists it as queueable. Interactive-server screens and
    /// remembered actions keep the direct path (the first has its own socket, the second needs the answer itself).
    /// </summary>
    internal bool KeepsOrder(ScreenState state, string action) =>
        state.RenderMode != RenderMode.InteractiveServer && !_options.RememberedActions.Contains(action)
        && state.OfflineActions.Contains(action, StringComparer.Ordinal);

    // Takes the action at once (stored, counted, with the values of this moment) and sends it after the ones taken before it.
    // The task completes when the action was answered or put to wait for the server; it never fails for a lost line.
    private Task SendInOrderAsync(ScreenState state, string action, string? parameter, string eventId)
    {
        state.Values.Remove(ErrorValueKey);
        var item = new OrderedEvent(state, action, parameter, eventId, state.EventValues());
        WriteAhead(state, action, parameter, eventId, item.Values);
        lock (_unsettled)
        {
            _unsettled[eventId] = state;
            state.Unsettled++;
        }

        bool start;
        lock (_ordered)
        {
            _ordered.Enqueue(item);
            start = !_orderedRuns;
            _orderedRuns = true;
        }

        if (start)
        {
            _ = RunOrderedAsync();
        }

        return item.Done.Task;
    }

    private async Task RunOrderedAsync()
    {
        while (true)
        {
            OrderedEvent? item;
            lock (_ordered)
            {
                if (!_ordered.TryDequeue(out item))
                {
                    _orderedRuns = false;
                    return;
                }
            }

            try
            {
                await SendOrderedAsync(item).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                // The host is closing: the event stays stored and goes with the replay of the next start.
                lock (_inFlight)
                {
                    _inFlight.Remove(item.EventId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "XamlR: sending '{Action}' failed unexpectedly; it waits in the queue.", item.Action);
                Waits(item.State, item.EventId);
            }
            finally
            {
                item.Done.TrySetResult();
            }
        }
    }

    private async Task SendOrderedAsync(OrderedEvent item)
    {
        var token = _lifetime.Token;
        var state = item.State;
        var started = Environment.TickCount64;
        try
        {
            await EnsureSessionAsync(token).WaitAsync(QuickTry, token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is TransportException or TimeoutException)
        {
            Waits(state, item.EventId);
            return;
        }

        await FreshAsync(state, token).ConfigureAwait(true);

        // Older actions still wait for the server: this one waits behind them and all of them go together, oldest first. The
        // same when the person has left the screen: the server takes a plain event only for the screen it is showing.
        var showing = _current is { } current && current.ScreenId == state.ScreenId && SameParameter(current.Parameter, state.Parameter);
        if (!showing || WaitingCount() > 0)
        {
            Waits(state, item.EventId);
            await FlushOutboxAsync(token).ConfigureAwait(true);
            await PumpCaughtUpAsync(token).ConfigureAwait(true);
            return;
        }

        var message = new ClientEvent
        {
            SessionId = Session.SessionId ?? string.Empty,
            ScreenId = state.ScreenId,
            Rev = Session.LastRev,
            Action = item.Action,
            Parameter = item.Parameter,
            Values = item.Values,
            EventId = item.EventId,
        };

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await _http.SendAsync(message, token).ConfigureAwait(true);
                break;
            }
            catch (TransportException ex) when (ex.IsTransient && attempt < _options.EventRetryCount && Environment.TickCount64 - started < QuickTry.TotalMilliseconds)
            {
                _logger.LogWarning("XamlR: sending '{Action}' failed ({Reason}); retrying with the same EventId.", item.Action, ex.Message);
                await Task.Delay(TimeSpan.FromMilliseconds(400 * (attempt + 1)), token).ConfigureAwait(true);
            }
            catch (TransportException)
            {
                Waits(state, item.EventId);
                return;
            }
        }

        Landed(item.EventId);
        item.Done.TrySetResult();

        // The answer is applied by the pump; the action is settled after it, so the server's word about this action is on the
        // screen before the values held back for it are let go.
        await PumpCaughtUpAsync(token).ConfigureAwait(true);
        await _dispatcher.InvokeAsync(() =>
        {
            Settle(item.EventId);
            return Task.CompletedTask;
        }).ConfigureAwait(true);
    }

    /// <summary>Something of this screen is still on its way to the server: an action being sent, or one that waits for the line.</summary>
    private bool Pending(ScreenState state) => state.Unsettled > 0 || (state.Optimistic && WaitingCount() > 0);

    /// <summary>
    /// Whether the server's value for <paramref name="key"/> must wait: something of the screen is on its way and the screen shows
    /// the person's own change of that key (it differs from what the server last said). Call before recording the new value as
    /// heard. A key the server never sent, or one the person did not touch, takes the server's value at once.
    /// </summary>
    private static bool Holds(ScreenState state, string key, bool pending)
    {
        if (!pending)
        {
            return false;
        }

        if (state.Held.Contains(key))
        {
            return true;
        }

        if (!state.ServerValues.TryGetValue(key, out var last) || !ChangedOnDevice(state, key, last))
        {
            return false;
        }

        state.Held.Add(key);
        return true;
    }

    // The server answered the action (dispatcher). With nothing else on its way, the held keys take the server's last word.
    private void Settle(string eventId)
    {
        ScreenState? state;
        lock (_unsettled)
        {
            if (!_unsettled.Remove(eventId, out state))
            {
                return;
            }

            state.Unsettled--;
        }

        if (!Pending(state))
        {
            Release(state);
        }
    }

    private void Release(ScreenState state)
    {
        if (state.Held.Count == 0)
        {
            return;
        }

        var keys = state.Held.ToList();
        state.Held.Clear();
        if (!ReferenceEquals(state, _current) && !_kept.Contains(state))
        {
            return;
        }

        using (Xaml.Action.Suppress())
        {
            foreach (var key in keys)
            {
                if (state.ServerValues.TryGetValue(key, out var heard) && heard.ValueKind is not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined))
                {
                    state.Values.Set(key, heard);
                }
                else
                {
                    state.Values.Remove(key);
                }
            }
        }

        state.Rules?.Run();
    }

    // What the pump of the request transport has taken and finished, for PumpCaughtUpAsync.
    private readonly object _pumpMark = new();
    private readonly List<(long At, TaskCompletionSource Done)> _pumpWaiters = [];
    private long _pumped;
    private bool _pumpBusy;

    /// <summary>
    /// Completes when the pump has applied everything that is in the request transport's incoming channel right now (the built-in
    /// transport writes an answer there before the send returns). Bounded by <see cref="QuickTry"/>.
    /// </summary>
    private async Task PumpCaughtUpAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource done;
        lock (_pumpMark)
        {
            var reader = _http.Incoming;
            var ahead = (reader.CanCount ? reader.Count : 0) + (_pumpBusy ? 1 : 0);
            if (ahead == 0)
            {
                return;
            }

            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pumpWaiters.Add((_pumped + ahead, done));
        }

        await Task.WhenAny(done.Task, Task.Delay(QuickTry, cancellationToken)).ConfigureAwait(true);
    }

    /// <summary>How long a queueable action waits for a session before it is queued on the device.</summary>
    internal TimeSpan QuickTry { get; set; } = TimeSpan.FromSeconds(3);

    private void WriteAhead(ScreenState state, string action, string? parameter, string eventId, Dictionary<string, System.Text.Json.JsonElement> values)
    {
        lock (_inFlight)
        {
            _inFlight.Add(eventId);
            Offline.SaveQueue([.. Offline.LoadQueue(), new QueuedEvent
            {
                EventId = eventId,
                ScreenId = state.ScreenId,
                Action = action,
                Parameter = parameter,
                Values = values,
                QueuedAt = DateTimeOffset.UtcNow,
            }]);
        }
    }

    // Acknowledged or rejected by the server: nothing left to retry.
    private void Landed(string eventId)
    {
        lock (_inFlight)
        {
            if (_inFlight.Remove(eventId))
            {
                Offline.SaveQueue(Offline.LoadQueue().Where(q => q.EventId != eventId).ToList());
            }
        }
    }

    // The change is already on screen (local or optimistic actions); the event stays queued until the server is reachable.
    private void Waits(ScreenState state, string eventId)
    {
        lock (_inFlight)
        {
            _inFlight.Remove(eventId);
        }

        var waiting = WaitingCount();
        _logger.LogInformation("XamlR: an action queued until the server is reachable ({Count} waiting).", waiting);
        SaveAsShown(state);
        SetQueued(waiting);
    }

    private IReadOnlyList<QueuedEvent> Waiting()
    {
        lock (_inFlight)
        {
            var queue = Offline.LoadQueue();
            return _inFlight.Count == 0 ? queue : queue.Where(q => !_inFlight.Contains(q.EventId)).ToList();
        }
    }

    private int WaitingCount() => Waiting().Count;

    /// <summary>
    /// Delays an event until the response to the screen's own request arrives (at most <see cref="QuickTry"/>), because a cached
    /// or kept screen accepts taps before that.
    /// </summary>
    private async Task FreshAsync(ScreenState state, CancellationToken cancellationToken)
    {
        if (_asked is { } asked && asked.ScreenId == state.ScreenId && SameParameter(asked.Parameter, state.Parameter) && !asked.Done.Task.IsCompleted)
        {
            await Task.WhenAny(asked.Done.Task, Task.Delay(QuickTry, cancellationToken)).ConfigureAwait(true);
        }
    }

    /// <summary>Applies the stored response to the same action immediately; returns false when there is none.</summary>
    private bool Recall(ScreenState state, string action, string? parameter)
    {
        if (Offline.LoadAnswer(state.ScreenId, state.Parameter, action, parameter) is not { Count: > 0 } values)
        {
            return false;
        }

        using (Xaml.Action.Suppress())
        {
            state.Values.Merge(values);
        }

        state.Heard(values);
        foreach (var pair in values)
        {
            state.Recalled[pair.Key] = pair.Value;
        }

        return true;
    }

    private void Remember(ScreenState state, string action, string? parameter, string? payload)
    {
        if (payload is null)
        {
            return;
        }

        try
        {
            var messages = ProtocolSerializer.DeserializeBatch(payload, static (_, _) => { });
            var values = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
            foreach (var update in messages.OfType<UpdateValues>().Where(u => u.ScreenId == state.ScreenId))
            {
                foreach (var pair in update.Values)
                {
                    values[pair.Key] = pair.Value;
                }
            }

            if (values.Count > 0 && !messages.Any(m => m is ErrorMessage))
            {
                Offline.SaveAnswer(state.ScreenId, state.Parameter, action, parameter, values);
            }
        }
        catch (ProtocolException)
        {
            // The pump reports unreadable responses; nothing to store.
        }
    }

    /// <summary>
    /// Saves the screen as currently displayed, including the user's queued changes (an optimistic snapshot), so it looks the same
    /// after an offline app restart. The server's next response for the screen replaces it as usual.
    /// </summary>
    private void SaveAsShown(ScreenState state)
    {
        if (state.TemplateHash is null || state.RenderMode == RenderMode.InteractiveServer)
        {
            return;
        }

        var values = state.Values.ToJson();
        values.Remove(OfflineValueKey);
        values.Remove(QueuedValueKey);
        values.Remove(ErrorValueKey);
        state.Optimistic = true;

        // Shared source values are stored as pending in the source cache so every screen showing the source sees the change.
        foreach (var source in state.DataSources.Where(static d => d.Shared).ToList())
        {
            if (state.SharedSource(source.Key) is null)
            {
                values.Remove(source.Key);
                continue;
            }

            var id = SourceCache.IdOf(source, state.Parameter);
            if (values.TryGetValue(source.Key, out var now) && Sources.Find(id) is { } known && JsonValues.FromObject(ValueBag.Normalize(known)).GetRawText() != now.GetRawText())
            {
                Sources.Wait(id, now);
            }
        }

        // No tag: the server has never seen this version of the screen, so it will send the full screen.
        Offline.SaveSnapshot(SourceCache.Own(new ShowScreen
        {
            ScreenId = state.ScreenId, Rev = Session.LastRev, RenderMode = state.RenderMode, Title = state.ViewModel.Title, Parameter = state.Parameter,
            XamlHash = state.TemplateHash, Xaml = string.Empty, Rules = [], Values = values, DataSources = [.. state.DataSources], OfflineActions = [.. state.OfflineActions],
        }));
    }

    // Shared data sources

    private SourceCache? _sources;

    /// <summary>The values of shared data sources (ARCHITECTURE §28).</summary>
    internal SourceCache Sources
    {
        get
        {
            if (_sources is null)
            {
                var cache = new SourceCache(() => Offline, () => Math.Max(16, _options.OfflineMaxEntries), _logger);
                if (Interlocked.CompareExchange(ref _sources, cache, null) is null)
                {
                    cache.Changed += OnSourceChanged;
                }
            }

            return _sources;
        }
    }

    // The saved screen with the latest values of its shared sources; null when one of them is missing.
    private ShowScreen? LoadSaved(string screenId, string? parameter) => Sources.Filled(Offline.LoadSnapshot(screenId, parameter));

    // Requests a screen, declaring what this device already has. The declaration is kept until the response arrives.
    private async Task AskAsync(string screenId, string? parameter)
    {
        var had = Sources.Have(Offline.LoadSnapshot(screenId, parameter));
        lock (_had)
        {
            if (_had.Count > 64)
            {
                _had.Clear();
            }

            _had[OfflineKeys.Of(screenId, parameter)] = had;
        }

        await _http.RequestScreenHavingAsync(screenId, parameter, had.Header, _lifetime.Token).ConfigureAwait(false);
    }

    private readonly Dictionary<string, SourceCache.Had> _had = new(StringComparer.Ordinal);

    // Completes a fresh screen with what the server omitted. Returns false when the device lacks it and re-requests the full screen.
    private bool Complete(ShowScreen show)
    {
        SourceCache.Had? had;
        lock (_had)
        {
            had = _had.GetValueOrDefault(OfflineKeys.Of(show.ScreenId, show.Parameter));
        }

        if (show.RenderMode == RenderMode.InteractiveServer || Sources.Complete(show, had))
        {
            return true;
        }

        _logger.LogInformation("XamlR: '{Screen}' came without something this device no longer has; asked for again.", show.ScreenId);
        RunBackground(() => _http.RequestScreenAsync(show.ScreenId, show.Parameter, templateCacheMiss: true, _lifetime.Token), "screen re-request");
        return false;
    }

    // A source value changed: update every built screen that shows the source with its declared parameters.
    private void OnSourceChanged(string id, System.Text.Json.JsonElement value, bool pending) => _ = _dispatcher.InvokeAsync(() =>
    {
        foreach (var state in _current is { } current ? _kept.Append(current).ToList() : [.. _kept])
        {
            if (state.RenderMode == RenderMode.InteractiveServer)
            {
                continue;
            }

            foreach (var source in state.DataSources.Where(d => d.Shared && !state.Elsewhere.Contains(d.Key) && SourceCache.IdOf(d, state.Parameter) == id).ToList())
            {
                if (state.ServerValues.TryGetValue(source.Key, out var last) && last.ValueKind == value.ValueKind && last.GetRawText() == value.GetRawText() && !state.Optimistic)
                {
                    continue;
                }

                // The source was heard elsewhere while an action of this screen is on its way: the person's change stays (§31).
                if (!pending && Holds(state, source.Key, Pending(state)))
                {
                    state.ServerValues[source.Key] = value;
                    state.ShownValues[source.Key] = value;
                    continue;
                }

                // The screen where the change was made already shows it.
                if (pending && state.Values.TryGetValue(source.Key, out var now) && JsonValues.FromObject(now).GetRawText() == value.GetRawText())
                {
                    continue;
                }

                using (Xaml.Action.Suppress())
                {
                    if (value.ValueKind == System.Text.Json.JsonValueKind.Null)
                    {
                        state.Values.Remove(source.Key);
                    }
                    else
                    {
                        state.Values.Set(source.Key, value);
                    }
                }

                if (pending)
                {
                    state.Optimistic = true;
                }
                else
                {
                    state.ServerValues[source.Key] = value;
                    state.ShownValues[source.Key] = value;
                }

                state.Rules?.Run();
            }
        }

        return Task.CompletedTask;
    });

    // Shared source values in a response become the current value for every screen.
    private void KeepAnswered(ScreenState state, UpdateValues update)
    {
        foreach (var pair in update.Values)
        {
            if (state.SharedSource(pair.Key) is { } source)
            {
                Sources.Put(SourceCache.IdOf(source, state.Parameter), source, state.ScreenId, state.Parameter, pair.Value, update.Tags?.GetValueOrDefault(pair.Key));
            }
        }
    }

    private void OnStale(StaleSources stale)
    {
        if (Sources.MarkStale(stale.Names))
        {
            RevalidateSoon();
        }
    }

    /// <summary>Delay between the first stale notification and re-requesting stale sources; notifications during the delay are coalesced.</summary>
    internal TimeSpan RevalidateAfter { get; set; } = TimeSpan.FromMilliseconds(1500);

    private int _revalidating;

    private void RevalidateSoon()
    {
        if (Interlocked.Exchange(ref _revalidating, 1) == 1)
        {
            return;
        }

        RunBackground(async () =>
        {
            try
            {
                await Task.Delay(RevalidateAfter, _lifetime.Token).ConfigureAwait(false);
                await RevalidateAsync(_lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _revalidating, 0);
            }
        }, "revalidation");
    }

    /// <summary>
    /// Requests current values for stale sources in batches; unchanged sources cost only their tags. Skipped while offline actions are
    /// queued (the server does not know about them yet) and deferred while a screen load is in flight. On failure the sources stay
    /// stale and are refreshed after the next hello or with their screen.
    /// </summary>
    internal async Task RevalidateAsync(CancellationToken cancellationToken)
    {
        for (var round = 0; round < 64; round++)
        {
            bool loading;
            lock (_gate)
            {
                loading = _pendingLoad is not null;
            }

            if (loading)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (Session.SessionId is null || WaitingCount() > 0 || Sources.Stale(ClientSources.MaxItems) is not { Count: > 0 } stale)
            {
                return;
            }

            IReadOnlyList<SourceValue> values;
            try
            {
                var payload = await _http.FetchSourcesAsync(
                    new ClientSources { SessionId = Session.SessionId, Items = [.. stale.Select(static s => s.Request)] }, cancellationToken).ConfigureAwait(false);
                values = ProtocolSerializer.DeserializeBatch(payload, static (_, _) => { }).OfType<SourceValues>().FirstOrDefault()?.Items ?? [];
            }
            catch (Exception ex) when (ex is TransportException or ProtocolException or NotSupportedException)
            {
                _logger.LogInformation("XamlR: asking for stale values again did not work ({Reason}).", ex.Message);
                return;
            }

            if (values.Count != stale.Count)
            {
                return;
            }

            for (var i = 0; i < stale.Count; i++)
            {
                var (id, request, source) = stale[i];
                switch (values[i])
                {
                    case { Gone: true }:
                        Sources.Forget(id);
                        break;
                    case { Same: true }:
                        Sources.Settle(id);
                        break;
                    case { Value: { } value } answer:
                        Sources.Put(id, source, request.ScreenId, request.Parameter, value, answer.Tag);
                        break;
                    default:
                        // The server cannot supply this value separately; it arrives with the screen.
                        Sources.Settle(id);
                        break;
                }
            }

            if (stale.Count < ClientSources.MaxItems)
            {
                return;
            }
        }
    }

    // When a different user signs in, clear everything stored for the previous one.
    private void KeepPerson(string? person)
    {
        if (string.IsNullOrEmpty(person) || Offline.LoadNote(PersonNote) is { } kept && kept == person)
        {
            return;
        }

        if (Offline.LoadNote(PersonNote) is { Length: > 0 })
        {
            _logger.LogInformation("XamlR: another person signed in; what was kept for the one before is forgotten.");
            Offline.Clear();
            Sources.Reset();
            Discard();
        }

        Offline.SaveNote(PersonNote, person);
    }

    private const string PersonNote = "person";

    private void SetQueued(int count)
    {
        if (_current is { } current)
        {
            using (Xaml.Action.Suppress())
            {
                current.Values.Remove(ErrorValueKey);
                current.Values[QueuedValueKey] = count;
            }
        }

        OutboxChanged?.Invoke(this, count);
    }

    /// <summary>Sends the queued offline actions (oldest first). Called after every hello; the app may call it when the network returns.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>How many events were sent for confirmation.</returns>
    public async Task<int> FlushOutboxAsync(CancellationToken cancellationToken = default)
    {
        if (WaitingCount() == 0)
        {
            return await SendUploadsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!await _flushGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        return await SendQueueAsync(Waiting(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends queued offline actions before a screen request so the response already reflects them (otherwise an item created offline
    /// would disappear from the screen until a later refresh). If a flush is already in flight, waits for it instead of sending twice.
    /// </summary>
    private async Task SendQueueFirstAsync(CancellationToken cancellationToken)
    {
        if (WaitingCount() == 0)
        {
            return;
        }

        if (await _flushGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            var queue = Waiting();
            if (queue.Count == 0)
            {
                _flushGate.Release();
                return;
            }

            // On a slow line the screen does not wait for the whole queue: it is asked for, and the queue goes on being sent.
            var sending = SendQueueAsync(queue, cancellationToken);
            if (await Task.WhenAny(sending, Task.Delay(QuickTry, cancellationToken)).ConfigureAwait(false) == sending)
            {
                await sending.ConfigureAwait(false);
            }
            else
            {
                RunBackground(() => sending, "offline replay");
            }

            return;
        }

        // Another flush is sending the same events; once it completes, its response is queued ahead of the screen's.
        if (await _flushGate.WaitAsync(QuickTry, cancellationToken).ConfigureAwait(false))
        {
            _flushGate.Release();
        }
    }

    /// <summary>Most of the values one replay carries. What was delivered leaves the queue, so a line that breaks costs one part, not the whole queue.</summary>
    internal const int ReplayPartBytes = 256 * 1024;

    /// <summary>The queue in parts, oldest first: at most 200 events (the server's limit) and <see cref="ReplayPartBytes"/> each, a larger event alone.</summary>
    internal static IEnumerable<List<QueuedEvent>> ReplayParts(IReadOnlyList<QueuedEvent> queue)
    {
        var part = new List<QueuedEvent>();
        var size = 0L;
        foreach (var waiting in queue)
        {
            var own = waiting.Values.Sum(static v => (long)v.Key.Length + v.Value.GetRawText().Length);
            if (part.Count > 0 && (part.Count == 200 || size + own > ReplayPartBytes))
            {
                yield return part;
                part = [];
                size = 0;
            }

            part.Add(waiting);
            size += own;
        }

        if (part.Count > 0)
        {
            yield return part;
        }
    }

    // Sends the queued events part by part; the caller holds the flush gate, released here.
    private async Task<int> SendQueueAsync(IReadOnlyList<QueuedEvent> queue, CancellationToken cancellationToken)
    {
        var sent = 0;
        try
        {
            await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var part in ReplayParts(queue))
            {
                await _http.SendAsync(new ClientReplay { SessionId = Session.SessionId ?? string.Empty, Events = part }, cancellationToken).ConfigureAwait(false);
                sent += part.Count;
            }

            return sent;
        }
        catch (TransportException ex)
        {
            _logger.LogInformation("XamlR: the offline queue waits for the server ({Reason}).", ex.Message);
            return sent;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private void OnReplayAck(ReplayAck ack)
    {
        // Applied, duplicate and permanently rejected events leave the queue; retryable failures (internal, unauthorized, rate limited) stay.
        var done = new HashSet<string>(
            ack.Results.Where(r => r.Ok || r.Code is not (ErrorCodes.Internal or ErrorCodes.Unauthorized or ErrorCodes.RateLimited)).Select(r => r.EventId),
            StringComparer.Ordinal);
        foreach (var refused in ack.Results.Where(r => !r.Ok && done.Contains(r.EventId)))
        {
            RaiseError(new XamlRErrorEventArgs(refused.Code ?? ErrorCodes.BadRequest, "A queued action was refused by the server.", null, refused.EventId));
        }

        IReadOnlyList<QueuedEvent> before;
        lock (_inFlight)
        {
            before = Offline.LoadQueue();
            Offline.SaveQueue(before.Where(q => !done.Contains(q.EventId)).ToList());
        }

        // The replayed actions are answered: their screens count them no longer (§31).
        var settled = new List<ScreenState>();
        lock (_unsettled)
        {
            foreach (var id in done)
            {
                if (_unsettled.Remove(id, out var from))
                {
                    from.Unsettled--;
                    settled.Add(from);
                }
            }
        }

        var still = WaitingCount();
        SetQueued(still);
        var refreshing = false;

        // Count only events this ack removed from the queue, so events sent twice by racing flushes are reported once.
        var waiting = new HashSet<string>(before.Select(static q => q.EventId), StringComparer.Ordinal);
        var applied = ack.Results.Count(r => r.Ok && waiting.Remove(r.EventId));
        if (applied > 0)
        {
            OutboxSent?.Invoke(this, applied);

            // The queued changes are now on the server: refresh the displayed screen so it shows server values (e.g. server-assigned
            // numbers for records created offline). Skipped while a screen is loading; that response comes later and already includes them.
            bool loading;
            lock (_gate)
            {
                loading = _pendingLoad is not null;
            }

            if (!loading && _current is { RenderMode: not RenderMode.InteractiveServer } current && current.Surface is not null)
            {
                refreshing = true;
                RunBackground(() => RefreshAsync(current.ScreenId, current.Parameter), "refresh after replay");
            }

            if (Sources.AnyStale)
            {
                RevalidateSoon();
            }
        }

        // Held values are let go where nothing is on its way any more. The screen about to be refreshed keeps what it shows
        // until the refresh: that response already has the replayed actions in it.
        foreach (var state in settled.Concat(_kept).Append(_current).OfType<ScreenState>().Distinct().ToList())
        {
            if (Pending(state))
            {
                continue;
            }

            if (refreshing && ReferenceEquals(state, _current))
            {
                state.Held.Clear();
            }
            else
            {
                Release(state);
            }
        }

        if (still > 0 && ack.Results.Count > 0 && ack.Results.All(r => done.Contains(r.EventId)))
        {
            RunBackground(() => FlushOutboxAsync(_lifetime.Token), "offline replay");
        }
        else if (still == 0 && Uploads.Count > 0)
        {
            RunBackground(() => SendUploadsAsync(_lifetime.Token), "queued uploads");
        }
    }

    // Shows the saved copy of a screen; false when there is none or it cannot be shown.
    private async Task<bool> ShowSavedAsync(string screenId, string? parameter)
    {
        var reading = ScreenProbe.Start();
        if (LoadSaved(screenId, parameter) is not { } saved)
        {
            return false;
        }

        ScreenProbe.Snapshot(reading);

        // Template, resource pack and screen come only from the device: a saved screen never waits for the network and never shows its
        // own error. If it cannot be shown (template missing or rejected by this app version), it is treated as not saved.
        var shown = false;
        await _dispatcher.InvokeAsync(async () =>
        {
            PrepareCaches();
            shown = await OnShowScreenAsync(saved, saved: true).ConfigureAwait(true);
        }).ConfigureAwait(false);
        return shown;
    }

    // Prepare the template cache namespace and the last run's resource pack before anything is built or announced.
    private void PrepareCaches()
    {
        _templateCache.EnsureNamespace(TemplateCacheNamespace);
        ApplyCachedResourcePack();
    }

    /// <summary>Whether the screen is kept built and can be shown immediately.</summary>
    internal bool IsKept(string screenId, string? parameter) =>
        _kept.Any(k => k.ScreenId == screenId && SameParameter(k.Parameter, parameter));

    /// <summary>Whether <paramref name="surface"/>'s screen is shown without building: it is the screen on display or a kept one.</summary>
    internal bool ShowsAtOnce(IScreenSurface surface) =>
        !string.IsNullOrEmpty(surface.ScreenId)
        && ((_current is { } shown && shown.ScreenId == surface.ScreenId && SameParameter(shown.Parameter, surface.Parameter)) || IsKept(surface.ScreenId!, surface.Parameter));

    /// <summary>A surface asked for its screen now and builds it a turn later: the wait is counted from here.</summary>
    internal void Asked() => _askedFrom = Environment.TickCount64;

    private long _askedFrom;

    /// <summary>
    /// Releases all built screens (the displayed one and the kept ones), e.g. after the app's theme changed and controls must be recreated.
    /// Offline storage is untouched, so the next surface to attach can still show the saved screen immediately. Call on the UI thread.
    /// </summary>
    public void Discard()
    {
        _current?.Dispose();
        _current = null;
        foreach (var kept in _kept)
        {
            kept.Dispose();
        }

        _kept.Clear();
    }

    /// <summary>Raised after a fresh screen is shown and saved on the device, with the message the server sent for it.</summary>
    public event EventHandler<ShowScreen>? ScreenSaved;

    private void SaveScreen(ShowScreen show)
    {
        Offline.SaveSnapshot(SourceCache.Own(show));
        try
        {
            ScreenSaved?.Invoke(this, show);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "XamlR: a ScreenSaved handler threw.");
        }
    }

    /// <summary>Prefetcher factory set by <see cref="XamlROrigins"/>; null where prefetching is unavailable (tests, the default host).</summary>
    internal Func<ScreenPrefetcher>? Prefetcher { get; set; }

    /// <summary>
    /// Prefetches screens and saves them on the device without showing them (ARCHITECTURE §27). Uses a separate session so the server's
    /// view of the displayed screen does not change. Screens are fetched sequentially; unusable screens are skipped and a transport
    /// failure ends the run. Returns the screens that were saved.
    /// </summary>
    /// <param name="screens">Screen ids with their parameters; an empty list fetches the server's root screen.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<IReadOnlyList<ShowScreen>> PrefetchAsync(IReadOnlyList<(string ScreenId, string? Parameter)> screens, CancellationToken cancellationToken = default)
    {
        if (Prefetcher is not { } make || Compatibility == AppCompatibility.UpdateRequired)
        {
            return [];
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _dispatcher.InvokeAsync(() =>
        {
            PrepareCaches();
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        using var prefetcher = make();
        // The pack answered to this hello is the one the saved screens need: without it a screen saved here opens without its styles.
        return await prefetcher.RunAsync(CreateHello(), screens, Offline, Sources, _templateCache, _loader, linked.Token,
            pack => _dispatcher.InvokeAsync(() =>
            {
                ApplyResourcePack(pack, persist: true);
                return Task.CompletedTask;
            })).ConfigureAwait(false);
    }

    // Screens kept built after leaving the view, most recent first, up to XamlRClientOptions.KeepScreens (ARCHITECTURE §26).
    private readonly List<ScreenState> _kept = [];

    private static bool SameParameter(string? a, string? b) => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// Handles the screen that left the view: kept for a quick return when allowed (KeepScreens &gt; 0, not InteractiveServer, built
    /// from a hashed template, not replaced by the same screen), otherwise disposed.
    /// </summary>
    private void Retire(ScreenState? previous, ScreenState? next)
    {
        if (previous is null || ReferenceEquals(previous, next))
        {
            return;
        }

        var same = next is not null && next.ScreenId == previous.ScreenId && SameParameter(next.Parameter, previous.Parameter);
        if (_options.KeepScreens <= 0 || same || previous.RenderMode == RenderMode.InteractiveServer || previous.TemplateHash is null)
        {
            previous.Dispose();
            return;
        }

        foreach (var twin in _kept.Where(k => k.ScreenId == previous.ScreenId && SameParameter(k.Parameter, previous.Parameter)).ToList())
        {
            _kept.Remove(twin);
            twin.Dispose();
        }

        previous.Surface = null;
        _kept.Insert(0, previous);
        while (_kept.Count > _options.KeepScreens)
        {
            var oldest = _kept[^1];
            _kept.RemoveAt(_kept.Count - 1);
            oldest.Dispose();
        }
    }

    // Shows a kept screen immediately, as it was left; the fresh response then only updates its values.
    private bool ShowKept(IScreenSurface surface, string screenId, string? parameter)
    {
        var kept = _kept.FirstOrDefault(k => k.ScreenId == screenId && SameParameter(k.Parameter, parameter));
        if (kept is null || Compatibility == AppCompatibility.UpdateRequired)
        {
            return false;
        }

        var probe = ScreenProbe.Show(screenId, "kept");
        _kept.Remove(kept);
        // Parts still queued from building it ahead are built before it is shown.
        kept.BuildQueued();
        var previous = _current;
        _current = kept;
        Retire(previous, kept);
        kept.Surface = surface;
        using (Xaml.Action.Suppress())
        {
            kept.Values[QueuedValueKey] = WaitingCount();
        }

        var presenting = ScreenProbe.Start();
        CompleteLoad(surface);
        surface.Present(kept.ScreenId, kept.Root, kept.ViewModel.Title);
        ScreenProbe.Took("present", presenting);
        Timed(screenId, "kept", 0, 0, probe, kept.Root);
        return true;
    }

    // Logs at Information level how long the user waited for a screen, where it came from, and parse/build times in ms. The
    // second measurement runs two dispatcher turns later, after layout, when the screen is actually on display; with ScreenProbe on,
    // the stages and counters of the show follow it.
    private void Timed(string screenId, string from, long parse, long build, ScreenProbe.Record? probe = null, View? root = null)
    {
        if (!_logger.IsEnabled(LogLevel.Information) || Application.Current?.Dispatcher is not { } dispatcher)
        {
            return;
        }

        var asked = _askedAt;
        var presented = Environment.TickCount64 - asked;
        dispatcher.Dispatch(() => dispatcher.Dispatch(() =>
        {
            _logger.LogInformation("XamlR: '{Screen}' {From} in {Presented} ms (parse {Parse}, build {Build}), laid out in {Laid} ms.", screenId, from, presented, parse, build, Environment.TickCount64 - asked);
            if (ScreenProbe.Shown(probe, root) is { } line)
            {
                _logger.LogInformation("{Probe}", line);
            }
        }));
    }

    /// <summary>
    /// Applies a fresh response built from the same template as the displayed screen (ARCHITECTURE §26). Each value the server changed is
    /// set, unless the screen no longer shows the server's last value for that key, meaning the user changed it (opened a sheet, typed
    /// into a field); then it is kept. Values the server stopped sending are removed by the same rule. Unchanged values are not touched,
    /// so no bindings are re-evaluated.
    /// </summary>
    private void UpdateInPlace(ScreenState state, ShowScreen show)
    {
        // Data source values are authoritative and always take the fresh value. Other values may have been changed by the user.
        var data = new HashSet<string>((show.DataSources ?? []).Select(static d => d.Key), StringComparer.Ordinal);

        // While an action of this screen is on its way, a data source the person changed keeps the change: this response may be
        // older than the action (§31). The answer to the action, or the refresh after the replay, brings the value that counts.
        var pending = Pending(state);
        var optimistic = state.Optimistic;
        using (Xaml.Action.Suppress())
        {
            foreach (var pair in show.Values)
            {
                if (string.IsNullOrEmpty(pair.Key))
                {
                    continue;
                }

                if (data.Contains(pair.Key) && Holds(state, pair.Key, pending))
                {
                    continue;
                }

                // A non-source value the server has not changed since the last ShowScreen: keep whatever an action response or the
                // user set since (e.g. the state of an open sheet).
                if (!data.Contains(pair.Key) && state.ShownValues.TryGetValue(pair.Key, out var before)
                    && before.ValueKind == pair.Value.ValueKind && before.GetRawText() == pair.Value.GetRawText())
                {
                    continue;
                }

                if (state.ServerValues.TryGetValue(pair.Key, out var last))
                {
                    // Unchanged on the server: skip, unless an optimistic local change to a data source differs from it (e.g. a rejected
                    // record), which must be reverted.
                    if (last.ValueKind == pair.Value.ValueKind && last.GetRawText() == pair.Value.GetRawText()
                        && !(state.Optimistic && data.Contains(pair.Key) && ChangedOnDevice(state, pair.Key, last)))
                    {
                        continue;
                    }

                    if (!data.Contains(pair.Key) && ChangedOnDevice(state, pair.Key, last))
                    {
                        continue;
                    }
                }

                state.Values.Set(pair.Key, pair.Value);
            }

            foreach (var gone in state.ShownValues.Keys.Where(k => !show.Values.ContainsKey(k)).ToList())
            {
                if (!state.Held.Contains(gone) && (data.Contains(gone) || !ChangedOnDevice(state, gone, state.ShownValues[gone])))
                {
                    state.Values.Remove(gone);
                }

                state.ServerValues.Remove(gone);
            }

            state.Shown(show.Values);
            if (pending)
            {
                state.Optimistic = optimistic;
            }
            else
            {
                state.Held.Clear();
            }

            state.Values[OfflineValueKey] = false;
            state.Values[QueuedValueKey] = WaitingCount();
        }

        state.ViewModel.Title = show.Title;
        state.DataSources = show.DataSources ?? [];
        state.OfflineActions = show.OfflineActions ?? [];
        state.Tag = show.Tag;
        if (!string.IsNullOrEmpty(show.Xaml) && show.XamlHash is { } hash && !_templateCache.TryGet(hash, out _) && _loader.Sanitizer.Sanitize(show.Xaml) is { IsSafe: true, Xaml: { } safe })
        {
            _templateCache.Set(new CachedTemplate(hash, safe, [.. show.Rules]));
        }

        SaveScreen(new ShowScreen
        {
            ScreenId = show.ScreenId, Rev = show.Rev, RenderMode = show.RenderMode, Title = show.Title, Parameter = show.Parameter,
            XamlHash = show.XamlHash, Xaml = string.Empty, Rules = [], Values = show.Values, DataSources = show.DataSources ?? [], OfflineActions = show.OfflineActions ?? [], Tag = show.Tag,
        });
        CompleteLoad(state.Surface);
        state.Rules?.Run();
    }

    private static bool ChangedOnDevice(ScreenState state, string key, System.Text.Json.JsonElement last)
    {
        var now = state.Values.TryGetValue(key, out var value) ? value : null;
        var heard = ValueBag.Normalize(last);
        return JsonValues.FromObject(now).GetRawText() != JsonValues.FromObject(heard).GetRawText();
    }

    private static string Truncate(string text) => text.Length <= 256 ? text : text.Substring(0, 256) + "…";

    private IUiTransport ChooseTransport(ScreenState state)
    {
        if (state.RenderMode == RenderMode.InteractiveServer && _interactive is { IsConnected: true } hub &&
            _hubBoundSession is not null && _hubBoundSession == Session.SessionId)
        {
            return hub;
        }

        return _http;
    }

    private Task<ActionOutcome> DispatchAsync(ScreenState? state, string name, string? parameter, ActionOrigin origin, ItemContext? item = null)
    {
        if (name.StartsWith(XamlRConstants.Actions.LocalPrefix, StringComparison.Ordinal))
        {
            // Local actions change values synchronously; bound value-change triggers must not fire from that.
            using (Xaml.Action.Suppress())
            {
                return _router.DispatchAsync(name, parameter, origin, state, item, _lifetime.Token);
            }
        }

        return _router.DispatchAsync(name, parameter, origin, state, item, _lifetime.Token);
    }

    private void EnsurePumps()
    {
        lock (_gate)
        {
            if (_pumps is not null)
            {
                return;
            }

            // Load the stored ticket early so IsSignedIn is correct before the first request.
            RunBackground(() => _tickets.GetAsync(), "ticket load");

            var readers = new List<ChannelReader<string>> { _http.Incoming };
            if (_interactive is not null && !ReferenceEquals(_interactive.Incoming, _http.Incoming))
            {
                readers.Add(_interactive.Incoming);
            }

            var token = _lifetime.Token;
            _pumps = readers.Select(reader => Task.Run(() => PumpAsync(reader, token), token)).ToArray();
        }
    }

    private async Task PumpAsync(ChannelReader<string> reader, CancellationToken cancellationToken)
    {
        try
        {
            // The request transport's pump says what it has taken and finished, so an answered action is settled after its answer.
            var marked = ReferenceEquals(reader, _http.Incoming);
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string? payload;
                lock (_pumpMark)
                {
                    if (!reader.TryRead(out payload))
                    {
                        continue;
                    }

                    _pumpBusy |= marked;
                }

                try
                {
                    await ProcessPayloadAsync(payload).ConfigureAwait(false);
                }
                finally
                {
                    if (marked)
                    {
                        Pumped();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void Pumped()
    {
        List<TaskCompletionSource> reached;
        lock (_pumpMark)
        {
            _pumpBusy = false;
            _pumped++;
            reached = _pumpWaiters.Where(w => w.At <= _pumped).Select(static w => w.Done).ToList();
            _pumpWaiters.RemoveAll(w => w.At <= _pumped);
        }

        foreach (var done in reached)
        {
            done.TrySetResult();
        }
    }

    private async Task EnsureSessionAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource hello;
        var send = false;
        lock (_gate)
        {
            if (Session.SessionId is not null)
            {
                return;
            }

            if (_hello is null || _hello.Task.IsCompleted)
            {
                _hello = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                send = true;
            }

            hello = _hello;
        }

        EnsurePumps();
        if (send)
        {
            try
            {
                // The cached pack is applied before the first hello so it is announced (and the server resends only changes).
                await _dispatcher.InvokeAsync(() =>
                {
                    PrepareCaches();
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                await _http.SendAsync(CreateHello(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                hello.TrySetException(ex);
            }
        }

        try
        {
            await hello.Task.WaitAsync(_options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            hello.TrySetException(ex);
            throw new TransportException("The server did not answer hello in time.", null, ex);
        }
    }

    // Re-requests a displayed screen (RefreshOnReturn, after a replay). The fresh ShowScreen replaces it; on failure it stays.
    private async Task RefreshAsync(string screenId, string? parameter)
    {
        try
        {
            await EnsureSessionAsync(_lifetime.Token).ConfigureAwait(false);
            await AskAsync(screenId, parameter).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TransportException or ProtocolException or ArgumentException)
        {
            _logger.LogInformation(ex, "XamlR: refreshing screen '{Screen}' failed; the screen on display stays.", screenId);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
    }

    private async Task LoadAsync(IScreenSurface surface, string screenId, string? parameter)
    {
        var load = new PendingLoad(surface, screenId, parameter, Interlocked.Increment(ref _loadIds));
        lock (_gate)
        {
            _pendingLoad = load;
        }

        // Events for this screen wait for its response (see FreshAsync).
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked?.Done.TrySetResult();
        _asked = (screenId, parameter, asked);
        _askedAt = _askedFrom > 0 && Environment.TickCount64 - _askedFrom < 2000 ? _askedFrom : Environment.TickCount64;
        _askedFrom = 0;

        // A kept screen is shown immediately.
        var shown = false;
        if (_options.KeepScreens > 0)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                shown = ReferenceEquals(ActiveSurface, surface) && ShowKept(surface, screenId, parameter);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        // Request the server immediately and build the saved copy while the response is in flight. Either order is safe: a saved
        // copy never replaces a screen already shown, and a fresh response for the same template only updates the values.
        var request = Task.Run(() => RequestFreshAsync(screenId, parameter));
        if (!shown && _options.OfflineFirst)
        {
            shown = await ShowSavedAsync(screenId, parameter).ConfigureAwait(false);
        }

        try
        {
            if (!await request.ConfigureAwait(false))
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    CompleteLoad(surface);
                    PresentUpdateRequired(surface);
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                return;
            }


            // The response is being applied; if nothing shows up (unusable response, missing template), the watchdog reports it
            // instead of spinning forever.
            RunBackground(() => WatchLoadAsync(load), "load watchdog");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            asked.TrySetResult();
            // Offline, but the screen is already shown (kept or saved) or a saved copy exists: keep showing it.
            if (ex is TransportException && (shown || await ShowSavedAsync(screenId, parameter).ConfigureAwait(false)))
            {
                _logger.LogInformation("XamlR: no line to the server; screen '{Screen}' shown as saved.", screenId);
                await _dispatcher.InvokeAsync(() =>
                {
                    CompleteLoad(surface);
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                return;
            }

            _logger.LogError(ex, "XamlR: loading screen '{Screen}' failed.", screenId);
            var message = ex is TransportException or ProtocolException
                ? "Cannot reach the server. Check your connection and try again."
                : "The screen could not be loaded.";
            await _dispatcher.InvokeAsync(() =>
            {
                FailPendingLoad(ex is TransportException or ProtocolException ? XamlRProblemKind.Offline : XamlRProblemKind.Failed, message, load);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
    }

    // Sends the hello if needed, then queued events and the screen request; false when the server requires a newer app.
    private async Task<bool> RequestFreshAsync(string screenId, string? parameter)
    {
        await EnsureSessionAsync(_lifetime.Token).ConfigureAwait(false);
        if (Compatibility == AppCompatibility.UpdateRequired)
        {
            return false;
        }

        await SendQueueFirstAsync(_lifetime.Token).ConfigureAwait(false);
        await AskAsync(screenId, parameter).ConfigureAwait(false);
        return true;
    }

    private async Task WatchLoadAsync(PendingLoad load)
    {
        await Task.Delay(LoadWatchdog, _lifetime.Token).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() =>
        {
            FailPendingLoad(XamlRProblemKind.Offline, "The screen did not load. Check your connection and try again.", load);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    /// <summary>Clears the pending load of <paramref name="surface"/> once it is resolved (a screen or an error was shown).</summary>
    private void CompleteLoad(IScreenSurface? surface)
    {
        lock (_gate)
        {
            if (_pendingLoad is { } load && ReferenceEquals(load.Surface, surface))
            {
                _pendingLoad = null;
            }
        }
    }

    /// <summary>Shows <paramref name="message"/> with a retry button on the surface whose screen is still loading (UI thread).</summary>
    private void FailPendingLoad(XamlRProblemKind kind, string message, PendingLoad? only = null)
    {
        PendingLoad? load;
        lock (_gate)
        {
            load = _pendingLoad;
            if (load is null || (only is not null && load.Id != only.Id))
            {
                return;
            }

            _pendingLoad = null;
        }

        if (ReferenceEquals(ActiveSurface, load.Surface))
        {
            load.Surface.PresentProblem(new XamlRProblem(kind, message, () => _ = LoadAsync(load.Surface, load.ScreenId, load.Parameter)));
        }
    }

    private async Task ApplyAsync(ServerMessage message)
    {
        switch (message)
        {
            case HelloAck ack:
                OnHelloAck(ack);
                break;
            case ShowScreen show:
                await OnShowScreenAsync(show).ConfigureAwait(true);
                break;
            case UpdateValues update:
                OnUpdateValues(update);
                break;
            case Navigate navigate:
                await OnNavigateAsync(navigate).ConfigureAwait(true);
                break;
            case Back back:
                await _navigator.BackAsync(Math.Max(1, back.Count)).ConfigureAwait(true);
                break;
            case DeviceCall call:
                await DispatchAsync(_current, call.Action, call.Parameter, ActionOrigin.Server).ConfigureAwait(true);
                break;
            case ReplaceNode replace:
                await OnReplaceNodeAsync(replace).ConfigureAwait(true);
                break;
            case ErrorMessage error:
                OnError(error);
                break;
            case ResumeAck resume:
                OnResumeAck(resume);
                break;
            case ResourcePack pack:
                ApplyResourcePack(pack, persist: true);
                break;
            case ReplayAck replayed:
                OnReplayAck(replayed);
                break;
            case StaleSources stale:
                OnStale(stale);
                break;
            case SetTicket ticket:
                await OnSetTicketAsync(ticket).ConfigureAwait(true);
                break;
            default:
                _logger.LogWarning("XamlR: message {Type} is not handled by this client; skipped.", message.GetType().Name);
                break;
        }
    }

    private void OnHelloAck(HelloAck ack)
    {
        TaskCompletionSource? hello;
        lock (_gate)
        {
            hello = _hello;
        }

        if (ack.ControlsWanted && Offline.LoadNote(ControlsNote) is not null)
        {
            // The server lost this app's control list (e.g. after a restart): resend the hello with the full list. Callers
            // waiting for the hello keep waiting for the new ack.
            Offline.SaveNote(ControlsNote, null);
            RunBackground(() => _http.SendAsync(CreateHello(), _lifetime.Token), "hello with the controls");
            return;
        }

        if (!ProtocolVersion.IsSupported(ack.ProtocolVersion) || string.IsNullOrEmpty(ack.SessionId))
        {
            _logger.LogError("XamlR: server protocol {Version} is not supported (client {Client}) or the session id is missing.", ack.ProtocolVersion, ProtocolVersion.Current);
            hello?.TrySetException(new TransportException($"Server protocol {ack.ProtocolVersion} is not supported."));
            return;
        }

        Session.Start(ack.SessionId);
        Session.ServerProtocolVersion = ack.ProtocolVersion;
        _hubBoundSession = null;
        _updateInfo = ack;
        KeepPerson(ack.Person);
        if (ack.ControlsHash is { } known && Offline.LoadNote(ControlsNote) != known)
        {
            Offline.SaveNote(ControlsNote, known);
        }

        RootScreen = NavigationActionHandler.IsValidScreenId(ack.RootScreen) ? ack.RootScreen : null;
        if (RootScreen is { } rootScreen)
        {
            Offline.SaveRoot(rootScreen);
            // The cached root was shown before the hello, but the server now names a different root: navigate to it.
            if (_assumedRoot is { } assumed && assumed.ScreenId != rootScreen && ReferenceEquals(ActiveSurface, assumed.Surface)
                && assumed.Surface.ScreenId == assumed.ScreenId)
            {
                assumed.Surface.Navigate(rootScreen, null);
            }

            _assumedRoot = null;
        }

        if (WaitingCount() > 0)
        {
            RunBackground(() => FlushOutboxAsync(_lifetime.Token), "offline replay");
        }
        else if (Sources.AnyStale)
        {
            RevalidateSoon();
        }

        if (WaitingCount() == 0 && Uploads.Count > 0)
        {
            RunBackground(() => SendUploadsAsync(_lifetime.Token), "queued uploads");
        }

        Compatibility = ack.Compatibility;
        switch (ack.Compatibility)
        {
            case AppCompatibility.UpdateRequired:
                _logger.LogWarning("XamlR: the server requires an app update (minimum {Min}).", ack.MinAppVersion);
                if (ActiveSurface is { } surface)
                {
                    PresentUpdateRequired(surface);
                }

                break;
            case AppCompatibility.UpdateRecommended:
                try
                {
                    UpdateAvailable?.Invoke(this, new XamlRUpdateEventArgs(ack));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "XamlR: an UpdateAvailable handler threw.");
                }

                break;
        }

        hello?.TrySetResult();
    }

    private async Task LoadRootAsync(IScreenSurface surface)
    {
        // Show the cached root immediately; its load sends the hello in the background. If the server names a different
        // root, OnHelloAck navigates there.
        if (_options.OfflineFirst && Session.SessionId is null && Offline.LoadRoot() is { } kept && LoadSaved(kept, null) is not null)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(ActiveSurface, surface) && string.IsNullOrEmpty(surface.ScreenId))
                {
                    _assumedRoot = (surface, kept);
                    surface.Navigate(kept, null);
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
            return;
        }

        try
        {
            await EnsureSessionAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "XamlR: hello for the root screen failed.");
            await _dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(ActiveSurface, surface) && Offline.LoadRoot() is { } savedRoot && LoadSaved(savedRoot, null) is not null)
                {
                    surface.Navigate(savedRoot, null);
                }
                else if (ReferenceEquals(ActiveSurface, surface))
                {
                    surface.PresentProblem(new XamlRProblem(XamlRProblemKind.Offline, "Cannot reach the server. Check your connection and try again.", () => _ = AttachAsync(surface)));
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(ActiveSurface, surface) || !string.IsNullOrEmpty(surface.ScreenId))
            {
                return Task.CompletedTask;
            }

            if (Compatibility == AppCompatibility.UpdateRequired)
            {
                PresentUpdateRequired(surface);
            }
            else if (RootScreen is { } root)
            {
                // Navigate switches the surface to the root screen and loads it (an explicit id always wins over the root).
                surface.Navigate(root, null);
            }
            else
            {
                _logger.LogError("XamlR: no screen id and the server defines no root screen.");
                surface.PresentProblem(new XamlRProblem(XamlRProblemKind.NoScreen, "There is no screen to show.", null));
            }

            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    /// <summary>Runs <c>data.load</c>/<c>data.append</c> for the current screen (ARCHITECTURE §13). Called by <see cref="DataActionHandler"/>.</summary>
    internal async Task LoadDataAsync(IActionScope scope, string key, IReadOnlyDictionary<string, string> parameters, bool append, CancellationToken cancellationToken)
    {
        if (scope is not ScreenState state || !ReferenceEquals(state, _current))
        {
            throw new ActionException("The screen is no longer current.");
        }

        if (!state.DataSources.Any(d => d.Key == key))
        {
            throw new ActionException($"Screen '{state.ScreenId}' declares no data source '{key}'; no request sent.");
        }

        // RemainingItemsThresholdReached fires repeatedly while scrolling: one append per list at a time, or pages arrive twice.
        var appendKey = state.ScreenId + "\u001f" + key;
        if (append)
        {
            lock (_appendsInFlight)
            {
                if (!_appendsInFlight.Add(appendKey))
                {
                    _logger.LogDebug("XamlR: data.append for '{Key}' is already running; ignored.", key);
                    return;
                }
            }
        }

        try
        {
            await LoadDataCoreAsync(state, key, parameters, append, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            if (append)
            {
                lock (_appendsInFlight)
                {
                    _appendsInFlight.Remove(appendKey);
                }
            }
        }
    }

    private async Task LoadDataCoreAsync(ScreenState state, string key, IReadOnlyDictionary<string, string> parameters, bool append, CancellationToken cancellationToken)
    {
        string payload;
        try
        {
            await EnsureSessionAsync(cancellationToken).ConfigureAwait(true);
            payload = await _http.FetchDataAsync(state.ScreenId, key, parameters, cancellationToken).ConfigureAwait(true);
        }
        catch (TransportException ex)
        {
            if (ReferenceEquals(state, _current))
            {
                state.Values[ErrorValueKey] = "Cannot reach the server. Please try again.";
            }

            throw new ActionException($"Loading data source '{key}' failed: {ex.Message}", ex);
        }

        IReadOnlyList<ServerMessage> messages;
        try
        {
            messages = ProtocolSerializer.DeserializeBatch(payload, (raw, ex) =>
                _logger.LogWarning("XamlR: skipped an unknown or invalid server message ({Reason}): {Raw}", ex.Message, Truncate(raw)));
        }
        catch (ProtocolException ex)
        {
            throw new ActionException($"Data source '{key}' returned an unreadable answer.", ex);
        }

        foreach (var message in messages)
        {
            if (message is UpdateValues update && (string.IsNullOrEmpty(update.ScreenId) || update.ScreenId == state.ScreenId))
            {
                // An appended page is never "outdated": dropping it for its revision would lose that page for good.
                var outdated = update.Rev > 0 && !Session.TryAdvance(update.Rev) && !append;
                if (!ReferenceEquals(state, _current) || outdated)
                {
                    _logger.LogDebug("XamlR: data for '{Key}' arrived for a screen that is no longer current or is outdated; dropped.", key);
                    continue;
                }

                // Loaded with the declared parameters, the value is shared with every screen; with other parameters or an appended
                // page it belongs to this screen only.
                var declared = state.DataSources.First(d => d.Key == key).Parameters;
                if (append || parameters.Any(p => p.Key != Protocol.XamlRConstants.DataKeyQueryKey && declared.TryGetValue(p.Key, out var value) && value != p.Value && !(value == "$parameter" && p.Value == (state.Parameter ?? string.Empty))))
                {
                    state.Elsewhere.Add(key);
                }
                else
                {
                    state.Elsewhere.Remove(key);
                }

                KeepAnswered(state, update);
                var pending = Pending(state);
                using (Xaml.Action.Suppress())
                {
                    foreach (var pair in update.Values)
                    {
                        if (append && pair.Key == key)
                        {
                            AppendList(state.Values, key, pair.Value);
                        }
                        else if (Holds(state, pair.Key, pending))
                        {
                            // What was loaded is older than the action on its way: the screen keeps the person's change (§31).
                            state.ServerValues[pair.Key] = pair.Value.Clone();
                        }
                        else if (pair.Value.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined)
                        {
                            state.Values.Remove(pair.Key);
                            state.ServerValues.Remove(pair.Key);
                        }
                        else
                        {
                            state.Values[pair.Key] = pair.Value;
                            state.ServerValues[pair.Key] = pair.Value.Clone();
                        }
                    }
                }
            }
            else
            {
                await ApplyAsync(message).ConfigureAwait(true);
            }
        }
    }

    private void AppendList(ValueBag values, string key, System.Text.Json.JsonElement incoming)
    {
        if (ValueBag.Normalize(incoming) is not ValueList more)
        {
            _logger.LogWarning("XamlR: data.append for '{Key}' returned no list; the value is replaced.", key);
            values[key] = incoming;
            return;
        }

        // Appended in place: the observable list updates CollectionView incrementally (and the bag notifies rules).
        if (values[key] is ValueList existing)
        {
            existing.AddRange(more);
        }
        else
        {
            values[key] = more;
        }
    }

    /// <summary>
    /// Uploads picked files to a server upload handler (ARCHITECTURE §19): progress in <c>Values[key:progress]</c> (0..1), each response
    /// batch applied like any server response (normally <c>UpdateValues{key: result}</c>). Called by <see cref="DeviceActionHandler"/>.
    /// </summary>
    internal async Task UploadFilesAsync(IActionScope scope, string key, string handler, IReadOnlyList<PickedFile> files, CancellationToken cancellationToken)
    {
        // The picker covers the app, and the screen may have been re-attached by the time it closes. The files still belong to the
        // screen they were picked on; progress goes to that state and to the displayed view of the same screen (see Tell).
        if (scope is not ScreenState state || state.RenderMode == RenderMode.InteractiveServer && !ReferenceEquals(state, _current))
        {
            throw new ActionException("The screen is no longer current.");
        }

        var progressKey = key + ":progress";
        Tell(state, progressKey, 0d);
        var values = System.Text.Json.JsonSerializer.Serialize(state.EventValues(), XamlRJsonContext.Default.DictionaryStringJsonElement);
        var mayWait = state.OfflineActions.Contains(handler, StringComparer.Ordinal);
        for (var i = 0; i < files.Count; i++)
        {
            var done = i;
            var progress = new UiProgress(this, state, progressKey, fraction => (done + fraction) / files.Count);
            string payload;
            try
            {
                await EnsureSessionAsync(cancellationToken).ConfigureAwait(true);
                payload = await _http.UploadAsync(state.ScreenId, key, handler, files[i], values, null, progress, cancellationToken).ConfigureAwait(true);
            }
            catch (TransportException ex) when (mayWait && ex.IsTransient)
            {
                // Queue the remaining files on the device with the screen's values; they are sent once the server is reachable.
                Uploads.Add(state.ScreenId, state.Parameter, key, handler, values, files.Skip(i).ToList());
                Tell(state, progressKey, null);
                Tell(state, key + UploadsWaitingSuffix, true);
                SetQueued(WaitingCount() + Uploads.Count);
                return;
            }
            catch (TransportException ex)
            {
                Tell(state, key + ":error", "The upload failed. Please try again.");
                Tell(state, progressKey, null);
                throw new ActionException($"Uploading '{files[i].Name}' failed: {ex.Message}", ex);
            }

            await ProcessDirectAnswerAsync(payload).ConfigureAwait(true);
        }

        Tell(state, progressKey, 1d);
    }

    // Sets a value on the originating screen state and on the displayed state when it shows the same screen.
    private void Tell(ScreenState state, string key, object? value)
    {
        foreach (var target in _current is { } current && !ReferenceEquals(current, state) && current.ScreenId == state.ScreenId && SameParameter(current.Parameter, state.Parameter)
            ? new[] { state, current }
            : [state])
        {
            if (value is null)
            {
                target.Values.Remove(key);
            }
            else
            {
                target.Values[key] = value;
            }
        }
    }

    private PendingUploads? _uploads;

    /// <summary>Picked files queued on the device until the server is reachable.</summary>
    internal PendingUploads Uploads => _uploads ??= new PendingUploads(() => Offline, _logger);

    private int _uploading;

    /// <summary>
    /// Sends queued uploads, oldest first, only after all queued actions have reached the server (a photo of a record created offline
    /// must follow the record). Files the server permanently rejects leave the queue; while the server is unreachable they stay.
    /// </summary>
    internal async Task<int> SendUploadsAsync(CancellationToken cancellationToken)
    {
        if (Uploads.Count == 0 || WaitingCount() > 0 || Interlocked.Exchange(ref _uploading, 1) == 1)
        {
            return 0;
        }

        var sent = 0;
        var keys = new List<(string ScreenId, string Key)>();
        try
        {
            await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var upload in Uploads.All())
            {
                if (Uploads.Load(upload) is not { } file)
                {
                    Uploads.Remove(upload.Id);
                    continue;
                }

                string payload;
                try
                {
                    payload = await _http.UploadAsync(upload.ScreenId, upload.Key, upload.Handler, file, upload.Values, upload.Header, null, cancellationToken).ConfigureAwait(false);
                }
                catch (TransportException ex) when (!ex.IsTransient)
                {
                    // Permanently rejected: drop it so it does not block the uploads behind it.
                    RaiseError(new XamlRErrorEventArgs(ErrorCodes.BadRequest, "A queued upload was refused by the server.", upload.ScreenId, upload.Id));
                    Uploads.Remove(upload.Id);
                    continue;
                }

                if (ProtocolSerializer.DeserializeBatch(payload, static (_, _) => { }).OfType<ErrorMessage>().FirstOrDefault() is { } error)
                {
                    if (error.Code is ErrorCodes.Internal or ErrorCodes.Unauthorized or ErrorCodes.SessionExpired or ErrorCodes.RateLimited)
                    {
                        break;
                    }

                    RaiseError(new XamlRErrorEventArgs(error.Code, "A queued upload was refused by the server.", upload.ScreenId, upload.Id));
                }
                else
                {
                    sent++;
                    keys.Add((upload.ScreenId, upload.Key));
                }

                Uploads.Remove(upload.Id);
            }
        }
        catch (Exception ex) when (ex is TransportException or ProtocolException)
        {
            _logger.LogInformation("XamlR: queued uploads wait for the server ({Reason}).", ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _uploading, 0);
        }

        if (sent > 0)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                SetQueued(WaitingCount() + Uploads.Count);
                OutboxSent?.Invoke(this, sent);
                if (_current is { RenderMode: not RenderMode.InteractiveServer } current && current.Surface is not null)
                {
                    foreach (var (_, key) in keys.Where(k => k.ScreenId == current.ScreenId))
                    {
                        current.Values.Remove(key + UploadsWaitingSuffix);
                    }

                    RunBackground(() => RefreshAsync(current.ScreenId, current.Parameter), "refresh after uploads");
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        return sent;
    }

    private const string UploadsWaitingSuffix = ":waiting";

    // Applies a batch returned directly (not through Incoming) in order, on the current (UI) thread.
    private async Task ProcessDirectAnswerAsync(string payload)
    {
        IReadOnlyList<ServerMessage> messages;
        try
        {
            messages = ProtocolSerializer.DeserializeBatch(payload, (raw, ex) =>
                _logger.LogWarning("XamlR: skipped an unknown or invalid server message ({Reason}): {Raw}", ex.Message, Truncate(raw)));
        }
        catch (ProtocolException ex)
        {
            _logger.LogError(ex, "XamlR: unreadable server payload ignored.");
            return;
        }

        foreach (var message in messages)
        {
            await ApplyAsync(message).ConfigureAwait(true);
        }
    }

    /// <summary>Writes upload progress into the screen's values on the UI thread.</summary>
    private sealed class UiProgress(UiHost host, ScreenState state, string key, Func<double, double> map) : IProgress<double>
    {
        public void Report(double value) => _ = host._dispatcher.InvokeAsync(() =>
        {
            host.Tell(state, key, Math.Round(Math.Clamp(map(value), 0, 1), 3));
            return Task.CompletedTask;
        });
    }

    private void RaiseAuth(EventHandler<XamlRAuthEventArgs>? handler, XamlRAuthEventArgs args)
    {
        try
        {
            handler?.Invoke(this, args);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "XamlR: an authorization event handler threw.");
        }
    }

    private void PresentUpdateRequired(IScreenSurface surface)
    {
        var info = _updateInfo;
        var url = info?.UpdateUrl;
        System.Action? openStore = null;
        if (!string.IsNullOrWhiteSpace(url) && _router.CanHandle(XamlRConstants.Actions.DeviceOpenUrl))
        {
            // Through the router, so the https and host allow-list rules of device.openUrl apply to the server's URL.
            openStore = () => _ = _router.DispatchAsync(XamlRConstants.Actions.DeviceOpenUrl, url, ActionOrigin.User, null, _lifetime.Token);
        }

        var previous = _current;
        _current = null;
        previous?.Dispose();
        surface.Present(surface.ScreenId ?? string.Empty, new UpdateRequiredView(info?.Message, openStore), "Update required");
    }

    private void ApplyCachedResourcePack()
    {
        if (_cacheChecked)
        {
            return;
        }

        _cacheChecked = true;
        if (_resourceCache.Load() is { } cached)
        {
            ApplyResourcePack(cached, persist: false);
        }
    }

    private void ApplyResourcePack(ResourcePack pack, bool persist)
    {
        if (string.IsNullOrEmpty(pack.Version))
        {
            _logger.LogError("XamlR: resource pack without a version ignored.");
            return;
        }

        if (pack.Version == ResourcePackVersion)
        {
            return;
        }

        if (!_loader.TryLoadResources(pack.Xaml, out var dictionary, out var error))
        {
            // The previous pack stays in effect.
            _logger.LogError("XamlR: resource pack {Version} rejected: {Error}", pack.Version, error);
            return;
        }

        if (Application.Current?.Resources is { } appResources)
        {
            if (Resources is not null)
            {
                appResources.MergedDictionaries.Remove(Resources);
            }

            appResources.MergedDictionaries.Add(dictionary);
        }

        Resources = dictionary;
        ResourcePackVersion = pack.Version;
        _logger.LogInformation("XamlR: resource pack {Version} applied.", pack.Version);
        if (persist)
        {
            _resourceCache.Save(pack);
        }
    }

    /// <summary>
    /// Resolves a screen template (ARCHITECTURE §10). With XAML: verify the hash (a mismatch is invalid markup and is never cached),
    /// sanitize and cache. Without XAML: use the cache (sanitized again because app data is not trusted), else the template endpoint
    /// (verified), else re-request the screen with the cache-miss header. Returns <see langword="null"/> when there is nothing to show
    /// now: the screen was re-requested, or a repeated miss failed the pending load.
    /// </summary>
    private async Task<(XamlLoadResult Result, IReadOnlyList<ScreenRule> Rules)?> ResolveTemplateAsync(
        string screenId, string? parameter, string? xaml, IReadOnlyList<ScreenRule> rules, string? hash, RenderMode mode = RenderMode.InteractiveServer)
    {
        if (!string.IsNullOrEmpty(xaml))
        {
            var hashing = ScreenProbe.Start();
            if (hash is not null && (!TemplateHash.IsValid(hash) || !string.Equals(SafeHash(xaml, rules), hash, StringComparison.Ordinal)))
            {
                _logger.LogError("XamlR: template for '{Screen}' does not match its hash {Hash}; rejected.", screenId, hash);
                return (XamlLoadResult.Fail("XAML does not match its hash."), rules);
            }

            ScreenProbe.Took("hash", hashing);
            var loaded = _loader.Load(xaml, ShownByRule(rules, mode));
            if (loaded.Success && hash is not null)
            {
                var caching = ScreenProbe.Start();
                _templateCache.Set(new CachedTemplate(hash, loaded.SanitizedXaml!, [.. rules]));
                ScreenProbe.Took("cache", caching);
            }

            return (loaded, rules);
        }

        if (!TemplateHash.IsValid(hash))
        {
            return (XamlLoadResult.Fail("Empty XAML without a valid template hash."), rules);
        }

        var looking = ScreenProbe.Start();
        var found = _templateCache.TryGet(hash!, out var cached);
        ScreenProbe.Took("cache", looking);
        if (found && cached is not null)
        {
            var fromCache = _loader.LoadCached(cached.SanitizedXaml, ShownByRule(cached.Rules, mode));
            if (fromCache.Success)
            {
                return (fromCache, cached.Rules);
            }

            _templateCache.Remove(hash!);
        }

        var fetched = await _http.FetchTemplateAsync(hash!, null, _lifetime.Token).ConfigureAwait(true);
        if (fetched is { Status: TemplateFetchStatus.Ok, Content: { } content } && content.Hash == hash && SafeVerify(content))
        {
            var loaded = _loader.Load(content.Xaml, ShownByRule(content.Rules, mode));
            if (loaded.Success)
            {
                _templateCache.Set(new CachedTemplate(hash!, loaded.SanitizedXaml!, [.. content.Rules]));
                return (loaded, content.Rules);
            }
        }

        _templateCache.Remove(hash!);
        var misses = _templateMisses.GetValueOrDefault(screenId);
        if (misses >= 1)
        {
            // The server responded to the cache-miss request without XAML again: do not loop.
            _logger.LogError("XamlR: template {Hash} for '{Screen}' is still unavailable after a full re-request; giving up.", hash, screenId);
            _templateMisses.Remove(screenId);
            FailPendingLoad(XamlRProblemKind.CannotDisplay, "This screen cannot be displayed.");
            return null;
        }

        _templateMisses[screenId] = misses + 1;
        _logger.LogWarning("XamlR: template {Hash} is not cached and could not be fetched ({Status}); re-requesting '{Screen}' with full XAML.",
            hash, fetched.Status, screenId);
        RunBackground(() => _http.RequestScreenAsync(screenId, parameter, templateCacheMiss: true, _lifetime.Token), "screen re-request after a template cache miss");
        return null;
    }

    private static string? SafeHash(string xaml, IReadOnlyList<ScreenRule> rules)
    {
        try
        {
            return TemplateHash.Compute(xaml, rules);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool SafeVerify(TemplateContent content)
    {
        try
        {
            return TemplateHash.Verify(content);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private string TemplateCacheNamespace =>
        $"{(string.IsNullOrWhiteSpace(_options.AppVersion) ? PlatformInfo.AppVersion : _options.AppVersion)}|{XamlDialect.Version}|{_loader.OptionsFingerprint}";

    // Resolves a saved screen's template from the snapshot or the cache, never the network; null when it is missing or now rejected.
    private (XamlLoadResult Result, IReadOnlyList<ScreenRule> Rules)? ResolveSaved(ShowScreen show)
    {
        if (!string.IsNullOrEmpty(show.Xaml))
        {
            var own = _loader.LoadCached(show.Xaml, ShownByRule(show.Rules, show.RenderMode));
            return own.Success ? (own, show.Rules) : null;
        }

        var looking = ScreenProbe.Start();
        if (!TemplateHash.IsValid(show.XamlHash) || !_templateCache.TryGet(show.XamlHash!, out var cached))
        {
            return null;
        }

        ScreenProbe.Took("cache", looking);
        var loaded = _loader.LoadCached(cached.SanitizedXaml, ShownByRule(cached.Rules, show.RenderMode));
        if (loaded.Success)
        {
            return (loaded, cached.Rules);
        }

        _templateCache.Remove(show.XamlHash!);
        return null;
    }

    // Returns true when the screen is displayed (now or already). On false nothing new was shown.
    private async Task<bool> OnShowScreenAsync(ShowScreen show, bool saved = false)
    {
        if (!saved && !Session.TryAdvance(show.Rev))
        {
            _logger.LogDebug("XamlR: ShowScreen '{Screen}' rev {Rev} is older than {Last}; ignored.", show.ScreenId, show.Rev, Session.LastRev);
            return false;
        }

        if (!saved && _asked is { } asked && asked.ScreenId == show.ScreenId && SameParameter(asked.Parameter, show.Parameter))
        {
            asked.Done.TrySetResult();
        }

        if (!saved && !Complete(show))
        {
            return false;
        }

        if (_current is { } shown && shown.ScreenId == show.ScreenId && SameParameter(shown.Parameter, show.Parameter) && shown.Surface is not null
            && ReferenceEquals(shown.Surface, ActiveSurface))
        {
            if (saved)
            {
                // Already shown (kept, or the fresh response arrived first): the saved copy would only revert it.
                return true;
            }

            if (show.XamlHash is { } hash && hash == shown.TemplateHash && show.RenderMode == shown.RenderMode)
            {
                // Same template: only the values changed. Nothing is re-parsed or re-bound, so nothing flickers.
                using (var inPlace = ScreenProbe.Begin(show.ScreenId, "values in place"))
                {
                    var updating = ScreenProbe.Start();
                    UpdateInPlace(shown, show);
                    ScreenProbe.Took("update", updating);
                    if (inPlace.Record is { } record)
                    {
                        record.Keys = show.Values.Count;
                        _logger.LogInformation("{Probe}", record.Line());
                    }
                }

                return true;
            }
        }

        var target = ActiveSurface;
        if (saved && target is not null && !string.IsNullOrEmpty(target.ScreenId)
            && (!string.Equals(target.ScreenId, show.ScreenId, StringComparison.Ordinal) || !SameParameter(target.Parameter, show.Parameter)))
        {
            // The user has navigated elsewhere: nothing to build.
            return false;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var probe = ScreenProbe.Show(show.ScreenId, saved ? "saved" : "fresh");
        var resolved = saved
            ? ResolveSaved(show)
            : await ResolveTemplateAsync(show.ScreenId, show.Parameter, show.Xaml, show.Rules, show.XamlHash, show.RenderMode).ConfigureAwait(true);
        if (resolved is null)
        {
            ScreenProbe.Shown(probe, null);
            return false;
        }

        var (result, rules) = resolved.Value;
        var surface = ActiveSurface;
        if (surface is not null && !string.IsNullOrEmpty(surface.ScreenId)
            && (!string.Equals(surface.ScreenId, show.ScreenId, StringComparison.Ordinal) || !SameParameter(surface.Parameter, show.Parameter)))
        {
            // A late response for another page (e.g. the one the user just left with Back) is dropped: it must neither take over the
            // visible page nor replace that page's state (values, rules, data). The other page requests a fresh screen when it
            // attaches again.
            _logger.LogDebug("XamlR: screen '{Screen}' arrived while '{Surface}' is shown; dropped.", show.ScreenId, surface.ScreenId);
            return false;
        }

        _templateMisses.Remove(show.ScreenId);
        if (!result.Success)
        {
            var old = _current;
            _current = null;
            old?.Dispose();
            CompleteLoad(surface);
            surface?.PresentProblem(new XamlRProblem(XamlRProblemKind.CannotDisplay, "This screen cannot be displayed.", () => _ = ReloadAsync()));
            RaiseError(new XamlRErrorEventArgs(ErrorCodes.InvalidMarkup, result.Error, show.ScreenId, null));
            return false;
        }

        var parsed = watch.ElapsedMilliseconds;
        var stage = ScreenProbe.Start();
        var state = BuildState(show, result.View, saved, result.Deferred);
        ScreenProbe.Took("bind", stage);
        var built = watch.ElapsedMilliseconds - parsed;
        state.Surface = surface;
        var root = state.Root;
        stage = ScreenProbe.Start();
        if (!saved)
        {
            SaveScreen(new ShowScreen
            {
                ScreenId = show.ScreenId, Rev = show.Rev, RenderMode = show.RenderMode, Title = show.Title, Parameter = show.Parameter,
                XamlHash = show.XamlHash, Xaml = show.XamlHash is null ? show.Xaml : string.Empty, Rules = show.XamlHash is null ? show.Rules : [], Values = show.Values, DataSources = show.DataSources ?? [], OfflineActions = show.OfflineActions ?? [], Tag = show.Tag,
            });
        }
        ScreenProbe.Took("save", stage);
        stage = ScreenProbe.Start();
        var previous = _current;
        _current = state;
        Retire(previous, state);
        ScreenProbe.Took("retire", stage);
        stage = ScreenProbe.Start();
        RunRules(state, rules);
        ScreenProbe.Took("rules", stage);
        if (surface is null)
        {
            _logger.LogDebug("XamlR: screen '{Screen}' arrived with no active surface; it is shown when a surface attaches.", show.ScreenId);
            ScreenProbe.Shown(probe, null);
        }
        else
        {
            stage = ScreenProbe.Start();
            CompleteLoad(surface);
            surface.Present(show.ScreenId, root, show.Title);
            ScreenProbe.Took("present", stage);
            Timed(show.ScreenId, saved ? "saved" : "fresh", parsed, built, probe, root);
        }

        if (show.RenderMode == RenderMode.InteractiveServer)
        {
            RunBackground(BindHubAsync, "hub bind");
        }

        return surface is not null;
    }

    // Builds the screen state and binds the view to its values.
    private ScreenState BuildState(ShowScreen show, ContentView root, bool saved, IReadOnlyList<Xaml.Deferred> deferred)
    {
        ScreenState? state = null;
        var viewModel = new DynamicViewModel(show.ScreenId, show.RenderMode, (name, parameter, origin, item) => DispatchAsync(state, name, parameter, origin, item));
        using (Xaml.Action.Suppress())
        {
            viewModel.Values.Merge(show.Values, nullRemoves: false);
            viewModel.Title = show.Title;
            root.BindingContext = viewModel;
        }

        state = new ScreenState(this, show.ScreenId, show.RenderMode, show.Parameter, viewModel, root)
        {
            DataSources = show.DataSources ?? [], OfflineActions = show.OfflineActions ?? [], TemplateHash = show.XamlHash, Tag = show.Tag,
        };
        viewModel.KeepsOrder = action => KeepsOrder(state, action);
        state.Adopt(deferred);
        state.Shown(show.Values);

        // A saved copy may include changes still queued on this device.
        state.Optimistic = saved && WaitingCount() > 0;
        using (Xaml.Action.Suppress())
        {
            viewModel.Values[OfflineValueKey] = saved;
            viewModel.Values[QueuedValueKey] = WaitingCount();
        }

        return state;
    }

    // The targets of the visible rules the client runs for a screen: hidden elements among them are built once a rule shows them (ARCHITECTURE §34).
    private IReadOnlySet<string>? ShownByRule(IReadOnlyList<ScreenRule> rules, RenderMode mode) =>
        _features.InteractiveClient && mode == RenderMode.InteractiveClient && rules.Any(static r => r.Kind == RuleKind.Visible)
            ? rules.Where(static r => r.Kind == RuleKind.Visible).Select(static r => r.Target).ToHashSet(StringComparer.Ordinal)
            : null;

    private void RunRules(ScreenState state, IReadOnlyList<ScreenRule> rules)
    {
        if (state.RenderMode != RenderMode.InteractiveClient || rules.Count == 0)
        {
            return;
        }

        if (_features.InteractiveClient)
        {
            state.Rules = new RulesEngine(rules, state.Values, state.FindBuilt, _logger, state.Waiting);
            state.Rules.Run();
            // An element hidden for a visible rule that did not compile is shown, as it was before the rule existed.
            state.ShowUngoverned(state.Rules.Governs);
        }
        else
        {
            _logger.LogWarning("XamlR: screen '{Screen}' has rules but AddInteractiveClient() was not called; rules ignored.", state.ScreenId);
        }
    }

    /// <summary>Builds the saved root screen ahead of time (see <see cref="Prepare"/>) so opening it is as fast as returning to it. Call on the UI thread.</summary>
    public bool PrepareRoot() =>
        _options.OfflineFirst && _current is null && Offline.LoadRoot() is { } root && Prepare(root, null);

    /// <summary>The saved root screen built ahead a step at a time (see <see cref="PrepareAsync"/>). Call on the UI thread.</summary>
    /// <param name="cancellationToken">Stops between steps.</param>
    public Task<bool> PrepareRootAsync(CancellationToken cancellationToken = default) =>
        _options.OfflineFirst && _current is null && Offline.LoadRoot() is { } root ? PrepareAsync(root, null, cancellationToken) : Task.FromResult(false);

    /// <summary>
    /// Builds a saved screen ahead of time and adds it to the kept screens, so navigating to it is as fast as returning to it; with
    /// <see cref="XamlRClientOptions.RealizeAhead"/> its platform views are made too (ARCHITECTURE §30). Blocks the UI thread while
    /// building — <see cref="PrepareAsync"/> does the same in steps. Call on the UI thread. Returns false when the screen is displayed,
    /// already kept, not saved or not buildable from the device, or <see cref="XamlRClientOptions.KeepScreens"/> is full.
    /// </summary>
    /// <param name="screenId">Screen id.</param>
    /// <param name="parameter">Its parameter.</param>
    public bool Prepare(string screenId, string? parameter)
    {
        if (Preparable(screenId, parameter) is not { } saved)
        {
            return false;
        }

        using var probe = ScreenProbe.Begin(screenId, "prepared");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PrepareCaches();
        if (ResolveSaved(saved) is not { } resolved)
        {
            return false;
        }

        var parsed = watch.ElapsedMilliseconds;
        var stage = ScreenProbe.Start();
        var state = BuildState(saved, resolved.Result.View!, saved: true, resolved.Result.Deferred);
        ScreenProbe.Took("bind", stage);
        stage = ScreenProbe.Start();
        RunRules(state, resolved.Rules);
        ScreenProbe.Took("rules", stage);
        _kept.Add(state);
        var built = watch.ElapsedMilliseconds;
        stage = ScreenProbe.Start();
        if (_options.RealizeAhead && ScreenRealizer.ContextFor(ActiveSurface) is { } context)
        {
            ScreenRealizer.Realize(state.Root, context);
        }

        ScreenProbe.Took("realize", stage);
        _logger.LogInformation("XamlR: '{Screen}' prepared: parse {Parse} ms, build {Build} ms, realize {Realize} ms.", screenId, parsed, built - parsed, watch.ElapsedMilliseconds - built);
        if (probe.Record is { } record)
        {
            _logger.LogInformation("{Probe}", record.Line());
        }

        return true;
    }

    /// <summary>
    /// <see cref="Prepare"/> in steps, each in a turn of the UI thread of its own (<see cref="XamlRClientOptions.PrepareTurn"/>), so the
    /// person can touch, scroll or go elsewhere in between: the template is read, then the screen is built and bound and kept, then its
    /// platform views are made <see cref="XamlRClientOptions.PrepareSlice"/> at a time (ARCHITECTURE §30). A screen shown or let go
    /// meanwhile is not worked on further. Call on the UI thread.
    /// </summary>
    /// <param name="screenId">Screen id.</param>
    /// <param name="parameter">Its parameter.</param>
    /// <param name="cancellationToken">Stops between steps (an <see cref="OperationCanceledException"/>); what was kept by then stays.</param>
    /// <returns>Whether the screen was built and kept.</returns>
    public async Task<bool> PrepareAsync(string screenId, string? parameter, CancellationToken cancellationToken = default)
    {
        if (Preparable(screenId, parameter) is null)
        {
            return false;
        }

        await PrepareTurnAsync(cancellationToken).ConfigureAwait(true);
        // Each step is one block of the UI thread: its stages, and the whole of it (step1, step2), go to one probe line at the end.
        var probe = ScreenProbe.Begin(screenId, "prepared in steps");
        var stage = ScreenProbe.Start();
        var block = stage;
        ShowScreen? saved;
        (XamlLoadResult Result, IReadOnlyList<ScreenRule> Rules)? resolved;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using (probe)
        {
            saved = Preparable(screenId, parameter);
            ScreenProbe.Took("snapshot", stage);
            if (saved is null)
            {
                return false;
            }

            watch.Restart();
            PrepareCaches();
            resolved = ResolveSaved(saved);
            ScreenProbe.Took("step1", block);
        }

        if (resolved is null)
        {
            return false;
        }

        var parsed = watch.ElapsedMilliseconds;
        await PrepareTurnAsync(cancellationToken).ConfigureAwait(true);
        ScreenState state;
        using (ScreenProbe.Resume(probe.Record))
        {
            block = stage = ScreenProbe.Start();
            if (Preparable(screenId, parameter) is null)
            {
                return false;
            }

            ScreenProbe.Took("snapshot", stage);
            watch.Restart();
            stage = ScreenProbe.Start();
            // The parts the rules show are queued, not built in this block: one a turn below, or all at once when the screen is shown.
            var queued = new List<Xaml.Deferred>();
            using (Xaml.Deferred.Hold(queued))
            {
                state = BuildState(saved, resolved.Value.Result.View!, saved: true, resolved.Value.Result.Deferred);
                ScreenProbe.Took("bind", stage);
                stage = ScreenProbe.Start();
                RunRules(state, resolved.Value.Rules);
                ScreenProbe.Took("rules", stage);
            }

            state.Queued.AddRange(queued);
            _kept.Add(state);
            ScreenProbe.Took("step2", block);
        }

        while (state.Queued.Count > 0 && _kept.Contains(state))
        {
            await PrepareTurnAsync(cancellationToken).ConfigureAwait(true);
            if (!_kept.Contains(state) || state.Queued.Count == 0)
            {
                break;
            }

            var part = state.Queued[0];
            state.Queued.RemoveAt(0);
            using (ScreenProbe.Resume(probe.Record))
            {
                var building = ScreenProbe.Start();
                if (part.Wanted)
                {
                    part.Realize();
                }

                ScreenProbe.Took("parts (a turn each)", building);
                ScreenProbe.Count("part.turn");
            }
        }

        var built = watch.ElapsedMilliseconds;
        var realize = 0L;
        if (_options.RealizeAhead)
        {
            await PrepareTurnAsync(cancellationToken).ConfigureAwait(true);
            // Shown meanwhile, the window has made its views; let go (Discard, a full list), nobody needs them.
            if (_kept.Contains(state) && ScreenRealizer.ContextFor(ActiveSurface) is { } context)
            {
                var slices = System.Diagnostics.Stopwatch.StartNew();
                await ScreenRealizer.RealizeAsync(state.Root, context, _options.PrepareSlice, () => PrepareTurnAsync(cancellationToken), () => _kept.Contains(state))
                    .ConfigureAwait(true);
                realize = slices.ElapsedMilliseconds;
            }
        }

        _logger.LogInformation("XamlR: '{Screen}' prepared in steps: parse {Parse} ms, build {Build} ms, realize {Realize} ms (in slices).", screenId, parsed, built, realize);
        if (probe.Record is { } record)
        {
            record.Time("realize (slices)", realize * System.Diagnostics.Stopwatch.Frequency / 1000);
            _logger.LogInformation("{Probe}", record.Line());
        }

        return true;
    }

    // The saved screen that may be built ahead now, or null: not displayed, not kept, saved with a template, and room among the kept.
    private ShowScreen? Preparable(string screenId, string? parameter) =>
        _kept.Count >= _options.KeepScreens || IsKept(screenId, parameter)
        || (_current is { } shown && shown.ScreenId == screenId && SameParameter(shown.Parameter, parameter))
        || LoadSaved(screenId, parameter) is not { RenderMode: not RenderMode.InteractiveServer, XamlHash: not null } saved
            ? null
            : saved;

    // One step of PrepareAsync waits for the next: the app's own wait (the person stopped touching), else a later turn of the UI thread,
    // so a frame can be drawn in between. Without an application (unit tests) the steps follow at once.
    private Task PrepareTurnAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_options.PrepareTurn is { } turn)
        {
            return turn(cancellationToken);
        }

        if (Application.Current?.Dispatcher is not { } dispatcher)
        {
            return Task.CompletedTask;
        }

        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(1), () => next.TrySetResult()))
        {
            next.TrySetResult();
        }

        return next.Task.WaitAsync(cancellationToken);
    }

    private void OnUpdateValues(UpdateValues update)
    {
        if (!Session.IsCurrent(update.Rev))
        {
            _logger.LogDebug("XamlR: UpdateValues rev {Rev} is older than {Last}; ignored.", update.Rev, Session.LastRev);
            return;
        }

        var state = _current;
        if (state is null || state.ScreenId != update.ScreenId)
        {
            _logger.LogDebug("XamlR: UpdateValues for screen '{Screen}' dropped (showing '{Current}').", update.ScreenId, state?.ScreenId);

            // The user left before the response arrived: still update the kept screen and its saved copy.
            if (_kept.Where(k => k.ScreenId == update.ScreenId).Take(2).ToList() is [var left])
            {
                KeepAnswered(left, update);
                left.Answered.UnionWith(left.DataSources.Where(static d => !d.Shared).Select(static d => d.Key).Where(update.Values.ContainsKey));
                SaveAnswered(left, update.Values);
            }

            return;
        }

        Session.TryAdvance(update.Rev);
        // Skip values the recalled response already applied, so a sheet the user closed meanwhile stays closed.
        var values = update.Values;
        if (state.Recalled.Count > 0)
        {
            values = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
            foreach (var pair in update.Values)
            {
                if (!state.Recalled.Remove(pair.Key, out var recalled) || recalled.ValueKind != pair.Value.ValueKind || recalled.GetRawText() != pair.Value.GetRawText())
                {
                    values[pair.Key] = pair.Value;
                }
            }
        }

        // A key the person changed while an action is on its way keeps the change until that action is answered (§31).
        if (Pending(state))
        {
            values = new Dictionary<string, System.Text.Json.JsonElement>(values.Where(pair => !Holds(state, pair.Key, pending: true)), StringComparer.Ordinal);
        }

        var probe = ScreenProbe.Begin(state.ScreenId, "values");
        var merging = ScreenProbe.Start();
        using (probe)
        using (Xaml.Action.Suppress())
        {
            state.Values.Merge(values);
        }

        if (probe.Record is { } record)
        {
            record.Keys = values.Count;
            record.Time("merge", System.Diagnostics.Stopwatch.GetTimestamp() - merging);
            _logger.LogInformation("{Probe}", record.Line());
        }

        state.Heard(update.Values);
        KeepAnswered(state, update);
        AnswerCame(state, update.Values);
    }

    /// <summary>Delay before saving a screen after a response; consecutive responses within it are coalesced into one write.</summary>
    internal TimeSpan AnswerSettle { get; set; } = TimeSpan.FromMilliseconds(300);

    private void AnswerCame(ScreenState state, IReadOnlyDictionary<string, System.Text.Json.JsonElement> answer)
    {
        // Shared sources are stored in the source cache instead (see KeepAnswered).
        state.Answered.UnionWith(state.DataSources.Where(static d => !d.Shared).Select(static d => d.Key).Where(answer.ContainsKey));
        if (state.Answered.Count == 0 || state.AnswerPending)
        {
            return;
        }

        state.AnswerPending = true;
        RunBackground(async () =>
        {
            await Task.Delay(AnswerSettle, _lifetime.Token).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
            {
                state.AnswerPending = false;
                SaveAnswered(state, null);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }, "saving an answer");
    }

    /// <summary>
    /// Updates the saved copy with the data source values changed by action responses, so after an offline restart the screen looks as the
    /// user left it (an entry deleted online does not reappear). Other screen values (an open sheet, a typed field) are saved as the last
    /// ShowScreen set them.
    /// </summary>
    private void SaveAnswered(ScreenState state, IReadOnlyDictionary<string, System.Text.Json.JsonElement>? answer)
    {
        if (state.TemplateHash is null || state.RenderMode == RenderMode.InteractiveServer || state.Answered.Count == 0)
        {
            return;
        }

        if (WaitingCount() > 0)
        {
            // Queued changes exist only on screen: save the whole screen as displayed, as when they were queued.
            SaveAsShown(state);
            return;
        }

        var values = new Dictionary<string, System.Text.Json.JsonElement>(state.ShownValues, StringComparer.Ordinal);
        foreach (var key in state.Answered)
        {
            if (answer is not null && answer.TryGetValue(key, out var said))
            {
                values[key] = said.Clone();
            }
            else if (state.Values.TryGetValue(key, out var shown))
            {
                values[key] = JsonValues.FromObject(shown);
            }
            else
            {
                values.Remove(key);
            }
        }

        // No tag: the tagged server version did not contain these values.
        Offline.SaveSnapshot(SourceCache.Own(new ShowScreen
        {
            ScreenId = state.ScreenId, Rev = Session.LastRev, RenderMode = state.RenderMode, Title = state.ViewModel.Title, Parameter = state.Parameter,
            XamlHash = state.TemplateHash, Xaml = string.Empty, Rules = [], Values = values, DataSources = [.. state.DataSources], OfflineActions = [.. state.OfflineActions],
        }));
    }

    private Task OnNavigateAsync(Navigate navigate)
    {
        if (!NavigationActionHandler.IsValidScreenId(navigate.ScreenId))
        {
            _logger.LogError("XamlR: Navigate to invalid screen id '{Screen}' ignored.", navigate.ScreenId);
            return Task.CompletedTask;
        }

        return navigate.Mode switch
        {
            NavigateMode.Replace => _navigator.ReplaceAsync(navigate.ScreenId, navigate.Parameter),
            NavigateMode.Root => _navigator.SetRootAsync(navigate.ScreenId, navigate.Parameter),
            _ => _navigator.PushAsync(navigate.ScreenId, navigate.Parameter),
        };
    }

    private async Task OnReplaceNodeAsync(ReplaceNode replace)
    {
        if (!Session.IsCurrent(replace.Rev))
        {
            _logger.LogDebug("XamlR: ReplaceNode rev {Rev} is older than {Last}; ignored.", replace.Rev, Session.LastRev);
            return;
        }

        var state = _current;
        if (state is null || state.ScreenId != replace.ScreenId)
        {
            _logger.LogDebug("XamlR: ReplaceNode for screen '{Screen}' dropped.", replace.ScreenId);
            return;
        }

        var resolved = await ResolveTemplateAsync(state.ScreenId, state.Parameter, replace.Xaml, [], replace.XamlHash).ConfigureAwait(true);
        if (resolved is null || !ReferenceEquals(state, _current))
        {
            return;
        }

        var result = resolved.Value.Result;
        if (!result.Success)
        {
            _logger.LogError("XamlR: ReplaceNode '{Node}' rejected: {Error}", replace.NodeName, result.Error);
            return;
        }

        using (Xaml.Action.Suppress())
        {
            if (!state.Replace(replace.NodeName, result.View))
            {
                _logger.LogError("XamlR: ReplaceNode target '{Node}' not found or not replaceable.", replace.NodeName);
                return;
            }
        }

        state.Adopt(result.Deferred);

        Session.TryAdvance(replace.Rev);
        state.Rules?.Run();
    }

    private void OnError(ErrorMessage error)
    {
        _logger.LogWarning("XamlR: server error {Code}: {Message}", error.Code, error.Message);
        lock (_gate)
        {
            if (_hello is { Task.IsCompleted: false } pending && (Session.SessionId is null || error.Code == ErrorCodes.ProtocolMismatch))
            {
                pending.TrySetException(new TransportException($"Hello failed: {error.Code} {error.Message}"));
            }
        }

        switch (error.Code)
        {
            case ErrorCodes.Unauthorized:
                // The transport already refreshed the token and retried once. Show nothing else; other messages
                // in the batch (e.g. a Navigate to login from the server's customizable response) are applied as usual.
                RaiseAuth(Unauthorized, new XamlRAuthEventArgs(error.Code, error.Message, error.ScreenId ?? _current?.ScreenId ?? ActiveSurface?.ScreenId));
                RaiseError(new XamlRErrorEventArgs(error.Code, error.Message, error.ScreenId, error.EventId));

                // Without a Navigate to a login screen in the same batch (o.LoginScreen on the server), show why the screen did not load.
                if (!_batchNavigates && error.EventId is null)
                {
                    FailPendingLoad(XamlRProblemKind.SignInRequired, error.Message is { Length: > 0 } reason ? "Sign in required. " + reason : "Sign in required.");
                }

                return;
            case ErrorCodes.Forbidden:
                // No retry; the event first, then the default presentation below (error view for a load, $error for an event).
                RaiseAuth(Forbidden, new XamlRAuthEventArgs(error.Code, error.Message, error.ScreenId ?? _current?.ScreenId ?? ActiveSurface?.ScreenId));
                break;
            case ErrorCodes.SessionExpired:
                // Several in-flight requests may all return session_expired, or return it for an id a sign-in just replaced. One
                // restart is enough, and a response about a session the client already left needs none.
                if (Volatile.Read(ref _restarting) == 1
                    || (error.SessionId is { Length: > 0 } expired && Session.SessionId is { } current && !string.Equals(expired, current, StringComparison.Ordinal)))
                {
                    _logger.LogDebug("XamlR: session_expired ignored (a restart is running or the session was just replaced).");
                    return;
                }

                RunBackground(RestartSessionAsync, "session restart");
                return;
            case ErrorCodes.StaleRevision:
                RunBackground(ReloadAsync, "reload after stale_rev");
                return;
            case ErrorCodes.UpdateRequired:
                Compatibility = AppCompatibility.UpdateRequired;
                if (error.Message is not null)
                {
                    _updateInfo ??= new HelloAck();
                    _updateInfo.Message = error.Message;
                }

                if (ActiveSurface is { } blocked)
                {
                    CompleteLoad(blocked);
                    PresentUpdateRequired(blocked);
                }

                RaiseError(new XamlRErrorEventArgs(error.Code, error.Message, error.ScreenId, error.EventId));
                return;
            case ErrorCodes.ProtocolMismatch:
                CompleteLoad(ActiveSurface);
                ActiveSurface?.PresentProblem(new XamlRProblem(XamlRProblemKind.UpdateRequired, "This app version is not compatible with the server. Please update the app.", null));
                RaiseError(new XamlRErrorEventArgs(error.Code, error.Message, error.ScreenId, error.EventId));
                return;
        }

        RaiseError(new XamlRErrorEventArgs(error.Code, error.Message, error.ScreenId, error.EventId));
        var state = _current;
        var surface = ActiveSurface;
        var isLoadFailure = error.EventId is null &&
            (state is null || (surface is not null && (surface.ScreenId != state.ScreenId || !ReferenceEquals(state.Surface, surface))));
        if (isLoadFailure)
        {
            CompleteLoad(surface);
            // The server refused markup this app cannot render (e.g. a control it does not have): report CannotDisplay, not a generic failure.
            var kind = error.Code == ErrorCodes.InvalidMarkup ? XamlRProblemKind.CannotDisplay : XamlRProblemKind.Failed;
            surface?.PresentProblem(new XamlRProblem(kind, error.Message ?? "The screen could not be loaded.", () => _ = ReloadAsync()));
        }
        else if (state is not null)
        {
            state.Values[ErrorValueKey] = error.Message ?? error.Code;
        }
    }

    /// <summary>
    /// Handles a XamlR Ticket (the protocol's equivalent of <c>Set-Cookie</c>): stores or clears the ticket. On sign-in or sign-out the
    /// session continues under the new id, and an open hub connection authenticated with the old ticket is stopped and, for an
    /// InteractiveServer screen, rebound with the new one.
    /// </summary>
    private async Task OnSetTicketAsync(SetTicket message)
    {
        var wasSignedIn = _tickets.HasTicket;
        var ticket = string.IsNullOrEmpty(message.Ticket) ? null : message.Ticket;
        if (message.SessionId is { Length: > 0 } sessionId)
        {
            Session.Rotate(sessionId);
            _hubBoundSession = null;
        }

        await _tickets.SetAsync(ticket).ConfigureAwait(true);
        if (message.SessionId is not null && _interactive is { IsConnected: true } hub)
        {
            // Events fall back to HTTP until the hub is bound again (ChooseTransport checks _hubBoundSession).
            await hub.StopAsync(_lifetime.Token).ConfigureAwait(true);
            if (_current?.RenderMode == RenderMode.InteractiveServer)
            {
                RunBackground(BindHubAsync, "hub rebind after sign-in");
            }
        }

        if (wasSignedIn != (ticket is not null))
        {
            _logger.LogInformation("XamlR: signed {State}.", ticket is null ? "out" : "in");
            try
            {
                SignInChanged?.Invoke(this, new XamlRSignInEventArgs(ticket is not null));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "XamlR: a SignInChanged handler threw.");
            }
        }
    }

    private void OnResumeAck(ResumeAck resume)
    {
        if (resume.Resumed)
        {
            _hubBoundSession = Session.SessionId;
            _logger.LogInformation("XamlR: session resumed on the hub at rev {Rev}.", resume.Rev);
            return;
        }

        _logger.LogInformation("XamlR: session could not be resumed; starting a new one.");
        RunBackground(RestartSessionAsync, "session restart");
    }

    private async Task RestartSessionAsync()
    {
        if (Interlocked.Exchange(ref _restarting, 1) == 1)
        {
            return;
        }

        try
        {
            await RestartSessionCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            Volatile.Write(ref _restarting, 0);
        }
    }

    // Keeps a displayed non-InteractiveServer screen and sets $offline instead of replacing it with the problem view; the next
    // action or navigation back retries the session.
    private void PresentUnlessShown(XamlRProblem problem)
    {
        if (_current is { RenderMode: not RenderMode.InteractiveServer } shown && shown.Surface is not null && ReferenceEquals(shown.Surface, ActiveSurface))
        {
            shown.Values[OfflineValueKey] = true;
            return;
        }

        ActiveSurface?.PresentProblem(problem);
    }

    private async Task RestartSessionCoreAsync()
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            while (_sessionRestarts.Count > 0 && now - _sessionRestarts.Peek() > TimeSpan.FromMinutes(1))
            {
                _sessionRestarts.Dequeue();
            }

            _sessionRestarts.Enqueue(now);
            if (_sessionRestarts.Count > MaxSessionRestartsPerMinute)
            {
                _logger.LogError("XamlR: the session expired repeatedly; giving up until the user retries.");
                _sessionRestarts.Clear();
                PresentUnlessShown(new XamlRProblem(XamlRProblemKind.SessionLost, "The session could not be restored.", () => RunBackground(RestartSessionAsync, "session restart")));
                return;
            }
        }

        Session.Reset();
        _hubBoundSession = null;
        try
        {
            await EnsureSessionAsync(_lifetime.Token).ConfigureAwait(true);
        }
        catch (TransportException ex)
        {
            _logger.LogError(ex, "XamlR: hello after session expiry failed.");
            PresentUnlessShown(new XamlRProblem(XamlRProblemKind.Offline, "Cannot reach the server. Check your connection and try again.", () => RunBackground(RestartSessionAsync, "session restart")));
            return;
        }

        await ReloadAsync().ConfigureAwait(true);
    }

    private async Task BindHubAsync()
    {
        if (_interactive is null)
        {
            if (!_warnedNoHub)
            {
                _warnedNoHub = true;
                _logger.LogWarning("XamlR: an InteractiveServer screen arrived but AddInteractiveServer() was not called; events use HTTP.");
            }

            return;
        }

        if (_binding)
        {
            return;
        }

        _binding = true;
        try
        {
            for (var attempt = 0; !_lifetime.IsCancellationRequested; attempt++)
            {
                var state = _current;
                var sessionId = Session.SessionId;
                if (state is not { RenderMode: RenderMode.InteractiveServer } || sessionId is null)
                {
                    return;
                }

                if (_hubBoundSession == sessionId && _interactive.IsConnected)
                {
                    return;
                }

                try
                {
                    await _interactive.StartAsync(_lifetime.Token).ConfigureAwait(true);
                    await _interactive.SendAsync(new Resume { SessionId = sessionId, LastRev = Session.LastRev, ScreenId = state.ScreenId }, _lifetime.Token).ConfigureAwait(true);
                    return;
                }
                catch (TransportException ex)
                {
                    var delay = _options.ReconnectDelays.Count == 0
                        ? TimeSpan.FromSeconds(5)
                        : _options.ReconnectDelays[Math.Min(attempt, _options.ReconnectDelays.Count - 1)];
                    if (delay < TimeSpan.FromMilliseconds(500))
                    {
                        delay = TimeSpan.FromMilliseconds(500);
                    }

                    _logger.LogWarning("XamlR: binding the hub failed ({Reason}); retrying in {Delay}.", ex.Message, delay);
                    await Task.Delay(delay, _lifetime.Token).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            _binding = false;
        }
    }

    private void OnTransportReconnected(object? sender, EventArgs e)
    {
        RunBackground(
            () => _dispatcher.InvokeAsync(() =>
            {
                _hubBoundSession = null;
                return _current?.RenderMode == RenderMode.InteractiveServer ? BindHubAsync() : Task.CompletedTask;
            }),
            "resume after reconnect");
    }

    private void RunBackground(Func<Task> work, string what)
    {
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                await work().ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "XamlR: background {Work} failed.", what);
            }
        }
    }

    private void RaiseError(XamlRErrorEventArgs args)
    {
        try
        {
            Error?.Invoke(this, args);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "XamlR: an Error event handler threw.");
        }
    }
}

/// <summary>Details of <see cref="UiHost.Unauthorized"/> and <see cref="UiHost.Forbidden"/>.</summary>
public sealed class XamlRAuthEventArgs : EventArgs
{
    /// <summary>Creates the arguments.</summary>
    /// <param name="code"><see cref="ErrorCodes.Unauthorized"/> or <see cref="ErrorCodes.Forbidden"/>.</param>
    /// <param name="message">Safe message from the server.</param>
    /// <param name="screenId">Screen the request was for, when known.</param>
    public XamlRAuthEventArgs(string code, string? message, string? screenId)
    {
        Code = code;
        Message = message;
        ScreenId = screenId;
    }

    /// <summary><see cref="ErrorCodes.Unauthorized"/> or <see cref="ErrorCodes.Forbidden"/>.</summary>
    public string Code { get; }

    /// <summary>Safe message from the server.</summary>
    public string? Message { get; }

    /// <summary>Screen the request was for, when known.</summary>
    public string? ScreenId { get; }
}

/// <summary>Details of <see cref="UiHost.SignInChanged"/>.</summary>
public sealed class XamlRSignInEventArgs : EventArgs
{
    /// <summary>Creates the arguments.</summary>
    /// <param name="isSignedIn">Whether the client now holds a ticket.</param>
    public XamlRSignInEventArgs(bool isSignedIn) => IsSignedIn = isSignedIn;

    /// <summary>Whether the client now holds a ticket (signed in).</summary>
    public bool IsSignedIn { get; }
}

/// <summary>Details of <see cref="UiHost.Error"/>.</summary>
public sealed class XamlRErrorEventArgs : EventArgs
{
    /// <summary>Creates the arguments.</summary>
    /// <param name="code">Error code (see <see cref="ErrorCodes"/>, or <c>transport</c>).</param>
    /// <param name="message">Safe message.</param>
    /// <param name="screenId">Related screen.</param>
    /// <param name="eventId">Related event.</param>
    public XamlRErrorEventArgs(string code, string? message, string? screenId, string? eventId)
    {
        Code = code;
        Message = message;
        ScreenId = screenId;
        EventId = eventId;
    }

    /// <summary>Error code (see <see cref="ErrorCodes"/>, or <c>transport</c> for network failures).</summary>
    public string Code { get; }

    /// <summary>Safe, human-readable message.</summary>
    public string? Message { get; }

    /// <summary>Related screen, when known.</summary>
    public string? ScreenId { get; }

    /// <summary>Related event, when known.</summary>
    public string? EventId { get; }
}

/// <summary>Platform facts for <c>ClientHello</c>.</summary>
internal static class PlatformInfo
{
    public static string Name =>
#if ANDROID
        "Android";
#elif IOS
        "iOS";
#elif MACCATALYST
        "MacCatalyst";
#elif WINDOWS
        "WinUI";
#else
        "Test";
#endif

    /// <summary>Version of the MAUI controls assembly (e.g. <c>10.0.101</c>), or <see langword="null"/> when unavailable.</summary>
    public static string? MauiVersion
    {
        get
        {
            var version = typeof(Element).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (string.IsNullOrEmpty(version))
            {
                return null;
            }

            var plus = version.IndexOf('+', StringComparison.Ordinal);
            return plus < 0 ? version : version.Substring(0, plus);
        }
    }

    public static string AppVersion
    {
        get
        {
#if ANDROID || IOS || MACCATALYST || WINDOWS
            try
            {
                var version = AppInfo.Current.VersionString;
                if (!string.IsNullOrWhiteSpace(version))
                {
                    return version;
                }
            }
            catch (Exception)
            {
                // Not available in this host; fall back below.
            }
#endif
            return "0.0.0";
        }
    }
}
