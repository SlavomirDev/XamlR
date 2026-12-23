using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XamlR.Client.Actions;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;

namespace XamlR.Client;

/// <summary>
/// Several servers in one app (ARCHITECTURE §21). The server registered with <c>UseXamlR</c> is the default origin
/// (<see cref="Default"/>); every named origin gets its own options (a copy of the default ones, then <c>configure</c>),
/// session, transports, navigation, <c>data.*</c> handling and cached resource pack. Controls, the XAML loader, the template
/// cache (content-addressed), the dispatcher and the app's own action handlers are shared.
/// <code>
/// var home = origins.GetOrAdd("home", o => o.BaseAddress = new Uri("https://home.example.com"));
/// await Navigation.PushAsync(new XamlRPage(home));          // the root screen of that server
/// </code>
/// Resource packs of all origins are merged into the application resources in the order they arrive, so keep implicit
/// styles in one origin (usually the default) and give the others' keys a prefix.
/// </summary>
public sealed partial class XamlROrigins : IAsyncDisposable
{
    private readonly IServiceProvider _services;
    private readonly object _gate = new();
    private readonly Dictionary<string, Origin> _origins = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>Creates the registry over the app's XamlR services (registered by <c>UseXamlR</c>).</summary>
    /// <param name="services">The application's service provider.</param>
    public XamlROrigins(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    /// <summary>The host of the server registered with <c>UseXamlR</c>.</summary>
    public UiHost Default => _services.GetRequiredService<UiHost>();

    /// <summary>Names of the origins added so far (the default origin is not listed).</summary>
    public IReadOnlyCollection<string> Names
    {
        get
        {
            lock (_gate)
            {
                return _origins.Keys.ToArray();
            }
        }
    }

    /// <summary>Returns <see langword="true"/> for a valid origin name: lower-case letters, digits and <c>-</c>, 1–63 characters, starting with a letter or digit.</summary>
    /// <param name="name">Candidate name.</param>
    /// <returns>Whether the name may be used.</returns>
    public static bool IsValidName(string? name) => name is not null && NamePattern().IsMatch(name);

    /// <summary>
    /// Returns the host of origin <paramref name="name"/>, creating it on first use. <paramref name="configure"/> runs only when
    /// the origin is created; to change an origin's options, remove it and add it again.
    /// </summary>
    /// <param name="name">Origin name (<see cref="IsValidName"/>).</param>
    /// <param name="configure">Adjusts the copy of the default options (at least <see cref="XamlRClientOptions.BaseAddress"/>).</param>
    /// <returns>The origin's host.</returns>
    public UiHost GetOrAdd(string name, Action<XamlRClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (!IsValidName(name))
        {
            throw new ArgumentException($"XamlR: '{name}' is not a valid origin name (lower-case letters, digits and '-').", nameof(name));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_origins.TryGetValue(name, out var existing))
            {
                return existing.Host;
            }

            var origin = Create(name, configure);
            _origins.Add(name, origin);
            return origin.Host;
        }
    }

    /// <summary>Finds an origin added before.</summary>
    /// <param name="name">Origin name.</param>
    /// <param name="host">The origin's host.</param>
    /// <returns>Whether the origin exists.</returns>
    public bool TryGet(string name, [NotNullWhen(true)] out UiHost? host)
    {
        lock (_gate)
        {
            if (_origins.TryGetValue(name, out var origin))
            {
                host = origin.Host;
                return true;
            }
        }

        host = null;
        return false;
    }

    /// <summary>Stops an origin and releases its session and connections (for example when the user loses access to it).</summary>
    /// <param name="name">Origin name.</param>
    /// <returns>Whether the origin existed.</returns>
    public async ValueTask<bool> RemoveAsync(string name)
    {
        Origin? origin;
        lock (_gate)
        {
            if (!_origins.Remove(name, out origin))
            {
                return false;
            }
        }

        await origin.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Removes an origin and deletes what it kept on the device: its saved screens and offline queue (ARCHITECTURE §23) and, when
    /// the origin is open, its sign-in ticket (ARCHITECTURE §12.1). Use it on sign-out or account change so the next user of the device
    /// sees none of the previous user's data, even offline. Also works for an origin not opened since the app started (its saved
    /// screens are located by name).
    /// </summary>
    /// <param name="name">Origin name.</param>
    /// <returns>A task that completes when everything is deleted.</returns>
    public async ValueTask ForgetAsync(string name)
    {
        if (!IsValidName(name))
        {
            throw new ArgumentException($"XamlR: '{name}' is not a valid origin name (lower-case letters, digits and '-').", nameof(name));
        }

        Origin? origin;
        lock (_gate)
        {
            _origins.Remove(name, out origin);
        }

        if (origin is not null)
        {
            await origin.DisposeAsync().ConfigureAwait(false);
            origin.Offline.Clear();
            await origin.Tickets.SetAsync(null).ConfigureAwait(false);
            return;
        }

        if (_services.GetRequiredService<IOfflineStore>() is FileOfflineStore)
        {
            var options = _services.GetRequiredService<XamlRClientOptions>().Clone();
            options.Origin = name;
            new FileOfflineStore(_services.GetRequiredService<ILoggerFactory>().CreateLogger<FileOfflineStore>(), options).Clear();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Origin[] origins;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            origins = _origins.Values.ToArray();
            _origins.Clear();
        }

        foreach (var origin in origins)
        {
            await origin.DisposeAsync().ConfigureAwait(false);
        }
    }

    private Origin Create(string name, Action<XamlRClientOptions> configure)
    {
        var options = _services.GetRequiredService<XamlRClientOptions>().Clone();
        configure(options);
        options.Origin = name;

        var features = _services.GetRequiredService<XamlRClientFeatures>();
        var loggers = _services.GetRequiredService<ILoggerFactory>();
        var session = new XamlRSession();
        var incoming = new IncomingChannel();
        // Each origin has its own sign-in ticket, stored under its own authority and sent only to its server.
        var sharedTickets = _services.GetRequiredService<ITicketStore>();
        ITicketStore ticketStore = sharedTickets is SecureTicketStore ? new SecureTicketStore(options) : new InMemoryTicketStore();
        var tickets = new XamlRTicketHolder(ticketStore, loggers.CreateLogger<XamlRTicketHolder>());
        IOfflineStore offline = _services.GetRequiredService<IOfflineStore>() is FileOfflineStore
            ? new FileOfflineStore(loggers.CreateLogger<FileOfflineStore>(), options)
            : new MemoryOfflineStore();
        var http = new HttpTransport(options, session, incoming, _services, loggers.CreateLogger<HttpTransport>(), tickets);
        var hub = features.InteractiveServer
            ? new SignalRTransport(options, incoming, _services, loggers.CreateLogger<SignalRTransport>(), tickets)
            : null;

        UiHost? host = null;
        var sharedNavigator = _services.GetRequiredService<INavigator>();
        INavigator navigator = sharedNavigator is MauiNavigator
            ? new MauiNavigator(() => host!, loggers.CreateLogger<MauiNavigator>())
            : sharedNavigator;

        // The app's handlers in registration order; the navigation, data and device handlers are rebound to this origin.
        var navigation = new NavigationActionHandler(navigator, options);
        var data = new DataActionHandler(() => host);
        var handlers = _services.GetServices<IActionHandler>()
            .Select(h => h switch
            {
                NavigationActionHandler => navigation,
                DataActionHandler => data,
                // Files picked on this origin's screens are uploaded to this origin.
                DeviceActionHandler => new DeviceActionHandler(_services.GetRequiredService<IDeviceServices>(), options, () => host),
                _ => h,
            })
            .ToList();
        // Uses the origin's options, so AllowedServerInitiatedActions and the URL host allow-list apply per server.
        var router = new ActionRouter(handlers, _services.GetServices<CustomActionHandlerMarker>(), options, loggers.CreateLogger<ActionRouter>());

        var sharedResources = _services.GetRequiredService<IResourcePackCache>();
        IResourcePackCache resources = sharedResources is FileResourcePackCache
            ? new FileResourcePackCache(loggers.CreateLogger<FileResourcePackCache>(), options)
            : sharedResources;

        try
        {
            host = new UiHost(
                options,
                features,
                session,
                http,
                hub,
                router,
                _services.GetRequiredService<XamlLoader>(),
                _services.GetRequiredService<ControlRegistry>(),
                navigator,
                _services.GetRequiredService<IUiDispatcher>(),
                resources,
                _services.GetRequiredService<ITemplateCache>(),
                loggers.CreateLogger<UiHost>(),
                tickets)
            {
                Offline = offline,
                // Prefetched screens use a separate session with the same options and ticket.
                Prefetcher = () =>
                {
                    var own = new XamlRSession();
                    var answers = new IncomingChannel();
                    return new ScreenPrefetcher(new HttpTransport(options, own, answers, _services, loggers.CreateLogger<HttpTransport>(), tickets), own, answers.Reader,
                        loggers.CreateLogger<ScreenPrefetcher>());
                },
            };
        }
        catch
        {
            http.Dispose();
            _ = hub?.DisposeAsync();
            throw;
        }

        return new Origin(host, http, hub, offline, tickets);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    private sealed record Origin(UiHost Host, HttpTransport Http, SignalRTransport? Hub, IOfflineStore Offline, XamlRTicketHolder Tickets) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync().ConfigureAwait(false);
            if (Hub is not null)
            {
                await Hub.DisposeAsync().ConfigureAwait(false);
            }

            Http.Dispose();
        }
    }
}
