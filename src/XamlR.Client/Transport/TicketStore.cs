using Microsoft.Extensions.Logging;

namespace XamlR.Client.Transport;

/// <summary>
/// Persists the XamlR ticket (the sign-in token the server issues with <c>SetTicket</c>, the protocol's equivalent of a cookie)
/// between app starts.
/// The default <see cref="SecureTicketStore"/> uses the platform's secure storage (Keychain / Android Keystore); replace it through DI
/// (<c>services.AddSingleton&lt;ITicketStore, MyStore&gt;()</c> before <c>UseXamlR</c>) to keep the ticket elsewhere.
/// </summary>
public interface ITicketStore
{
    /// <summary>Loads the stored ticket, or <see langword="null"/> when there is none.</summary>
    Task<string?> LoadAsync();

    /// <summary>Stores <paramref name="ticket"/>, or deletes the stored one when it is <see langword="null"/>.</summary>
    /// <param name="ticket">The ticket.</param>
    Task SaveAsync(string? ticket);
}

/// <summary>Keeps the ticket in memory only (tests, kiosk apps that must forget the user on restart).</summary>
public sealed class InMemoryTicketStore : ITicketStore
{
    private string? _ticket;

    /// <inheritdoc />
    public Task<string?> LoadAsync() => Task.FromResult(Volatile.Read(ref _ticket));

    /// <inheritdoc />
    public Task SaveAsync(string? ticket)
    {
        Volatile.Write(ref _ticket, ticket);
        return Task.CompletedTask;
    }
}

/// <summary>
/// The default <see cref="ITicketStore"/>: MAUI <c>SecureStorage</c> (Keychain on iOS/Mac Catalyst, Keystore-backed preferences on
/// Android, DPAPI on Windows), one entry per server origin, never in plain app data (which ends up in backups). Off-device (unit
/// tests) it keeps the ticket in memory.
/// </summary>
public sealed class SecureTicketStore(XamlRClientOptions options) : ITicketStore
{
    private readonly string _key = "xamlr.ticket." + (options.BaseAddress?.Authority ?? "default");
#if !(ANDROID || IOS || MACCATALYST || WINDOWS)
    private readonly InMemoryTicketStore _fallback = new();
#endif

    /// <inheritdoc />
    public Task<string?> LoadAsync()
    {
#if ANDROID || IOS || MACCATALYST || WINDOWS
        return SecureStorage.Default.GetAsync(_key);
#else
        return _fallback.LoadAsync();
#endif
    }

    /// <inheritdoc />
    public Task SaveAsync(string? ticket)
    {
#if ANDROID || IOS || MACCATALYST || WINDOWS
        if (ticket is null)
        {
            SecureStorage.Default.Remove(_key);
            return Task.CompletedTask;
        }

        return SecureStorage.Default.SetAsync(_key, ticket);
#else
        return _fallback.SaveAsync(ticket);
#endif
    }
}

/// <summary>
/// The ticket currently in use: loaded once from the <see cref="ITicketStore"/>, sent by the transports in the <c>XamlR-Ticket</c>
/// header, replaced when the server sends <c>SetTicket</c>.
/// </summary>
public sealed class XamlRTicketHolder
{
    private readonly ITicketStore _store;
    private readonly ILogger<XamlRTicketHolder> _logger;
    private readonly object _gate = new();
    private Task? _load;
    private string? _ticket;
    private bool _set;

    /// <summary>Creates the holder. Used by dependency injection.</summary>
    /// <param name="store">Persistent store.</param>
    /// <param name="logger">Logger.</param>
    public XamlRTicketHolder(ITicketStore store, ILogger<XamlRTicketHolder> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <summary>Raised after the ticket changed (signed in, renewed, signed out or rejected).</summary>
    public event EventHandler? Changed;

    /// <summary>The ticket as known right now (without waiting for the store); <see langword="null"/> before loading or when signed out.</summary>
    public string? Current
    {
        get
        {
            lock (_gate)
            {
                return _ticket;
            }
        }
    }

    /// <summary>Whether a ticket is present (the user is signed in as far as the client knows).</summary>
    public bool HasTicket => Current is not null;

    /// <summary>The current ticket, loading it from the store on first use.</summary>
    public async Task<string?> GetAsync()
    {
        Task load;
        lock (_gate)
        {
            if (_set)
            {
                return _ticket;
            }

            load = _load ??= LoadAsync();
        }

        await load.ConfigureAwait(false);
        return Current;
    }

    /// <summary>Replaces the ticket (from <c>SetTicket</c>) and persists it.</summary>
    /// <param name="ticket">The new ticket, or <see langword="null"/> to forget it.</param>
    public async Task SetAsync(string? ticket)
    {
        lock (_gate)
        {
            _ticket = ticket;
            _set = true;
        }

        try
        {
            await _store.SaveAsync(ticket).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Keep working with the in-memory ticket; the user signs in again after a restart.
            _logger.LogWarning(ex, "XamlR: the ticket could not be persisted.");
        }

        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "XamlR: a ticket Changed handler threw.");
        }
    }

    private async Task LoadAsync()
    {
        string? loaded = null;
        try
        {
            loaded = await _store.LoadAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "XamlR: the stored ticket could not be read; continuing signed out.");
        }

        lock (_gate)
        {
            // A SetTicket that arrived while loading wins over the stored value.
            if (!_set)
            {
                _ticket = string.IsNullOrEmpty(loaded) ? null : loaded;
                _set = true;
            }
        }
    }
}
