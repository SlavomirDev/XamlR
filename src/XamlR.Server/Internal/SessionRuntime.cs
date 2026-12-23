using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace XamlR.Server.Internal;

/// <summary>Exclusive access to one loaded session while a render, event, resume or push is processed.</summary>
internal sealed class SessionLease(SessionData session)
{
    private readonly Lock _sync = new();

    public SessionData Session { get; } = session;

    /// <summary>Cleared when the lease is released (after the session was saved).</summary>
    public bool Active { get; set; } = true;

    /// <summary>Response collector of the request currently holding the lease; pushes made re-entrantly join it.</summary>
    public BufferedResponder? Buffer { get; set; }

    /// <summary>When <see langword="false"/>, templates are always sent in full (test host).</summary>
    public bool OmitKnownTemplates { get; set; } = true;

    /// <summary>Set for a request with <c>XamlR-Template-Cache: miss</c>: send full XAML and forget the hash.</summary>
    public bool ForceFullTemplates { get; set; }

    /// <summary>Cache tags the client reported for the requested screen (<c>XamlR-Have</c> header, ARCHITECTURE §28).</summary>
    public Protocol.Caching.SourceTags? Have { get; set; }

    /// <summary>
    /// Sign-in or sign-out requested while the lease is held (<c>ui.SignIn</c>, <c>HttpContext.SignInAsync</c>). The engine applies
    /// it after the handler returns: the session gets a new id and a <c>SetTicket</c> goes first in the response.
    /// </summary>
    public PendingAuthChange? PendingAuth { get; set; }

    /// <summary>
    /// Set by the engine for the calls that apply <see cref="PendingAuth"/> (screen requests and events). In data loads, uploads,
    /// resume and server pushes the response cannot carry a <c>SetTicket</c>, so a sign-in/out there throws.
    /// </summary>
    public bool AuthChangeAllowed { get; set; }

    /// <summary>Records a sign-in/out, or throws when this call cannot apply one.</summary>
    /// <param name="change">The change.</param>
    /// <exception cref="InvalidOperationException">The call is not a screen request or an event.</exception>
    public void RequestAuthChange(PendingAuthChange change)
    {
        if (!AuthChangeAllowed)
        {
            throw new InvalidOperationException(
                "Sign-in/sign-out works in screen rendering and actions (MapXamlRAction, [OnAction], RenderAsync), not in data sources, uploads or server pushes: their answers cannot carry the new ticket.");
        }

        PendingAuth = change;
    }

    /// <summary>When set, the session is deleted instead of saved when the lease is released (it continues under a new id).</summary>
    public bool Discard { get; set; }

    /// <summary>
    /// Records that a template is being sent and returns <see langword="true"/> when the client already has it (so the
    /// XAML can be omitted). Keeps the known set as an LRU of at most <paramref name="limit"/> hashes.
    /// </summary>
    public bool MarkTemplateSent(string hash, int limit)
    {
        lock (_sync)
        {
            var known = Session.KnownTemplateHashes.Remove(hash);
            if (ForceFullTemplates)
            {
                return false;
            }

            Session.KnownTemplateHashes.Add(hash);
            Trim(limit);
            return known && OmitKnownTemplates;
        }
    }

    /// <summary>Adds hashes announced in <c>ClientHello.CachedTemplateHashes</c> (most recently used first).</summary>
    public void AnnounceTemplates(IEnumerable<string> hashes, int limit)
    {
        lock (_sync)
        {
            foreach (var hash in hashes.Reverse())
            {
                Session.KnownTemplateHashes.Remove(hash);
                Session.KnownTemplateHashes.Add(hash);
            }

            Trim(limit);
        }
    }

    private void Trim(int limit)
    {
        var excess = Session.KnownTemplateHashes.Count - Math.Max(1, limit);
        if (excess > 0)
        {
            Session.KnownTemplateHashes.RemoveRange(0, excess);
        }
    }

    public long NextRev()
    {
        lock (_sync)
        {
            return ++Session.Rev;
        }
    }

    public void SetScreen(string screenId, string? parameter, Protocol.RenderMode mode, long baseRev)
    {
        lock (_sync)
        {
            Session.ScreenId = screenId;
            Session.ScreenParameter = parameter;
            Session.ScreenRenderMode = mode;
            Session.ScreenBaseRev = baseRev;
        }
    }
}

/// <summary>A sign-in (<see cref="Principal"/> set) or sign-out (<see langword="null"/>) waiting to be applied by the engine.</summary>
internal sealed record PendingAuthChange(ClaimsPrincipal? Principal, Microsoft.AspNetCore.Authentication.AuthenticationProperties? Properties);

/// <summary>Result of <see cref="SessionManager.CheckUser"/>.</summary>
internal enum SessionUserCheck
{
    /// <summary>The caller owns the session.</summary>
    Ok,

    /// <summary>The caller does not own the session: respond with <c>session_expired</c>, so the client sends a new hello and gets its own session.</summary>
    Expired,

    /// <summary>An authenticated principal without an identifying claim: refused with <c>unauthorized</c>, because sessions cannot be keyed to it.</summary>
    Unidentified,
}

/// <summary>Async mutual exclusion per key; entries are removed when unused.</summary>
internal sealed class KeyedAsyncLock
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries[key] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Release(key, entry, releaseSemaphore: false);
            throw;
        }

        return new Releaser(this, key, entry);
    }

    private void Release(string key, Entry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        lock (_entries)
        {
            if (--entry.RefCount == 0)
            {
                _entries.Remove(key);
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int RefCount { get; set; }
    }

    private sealed class Releaser(KeyedAsyncLock owner, string key, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(key, entry, releaseSemaphore: true);
            }
        }
    }
}

/// <summary>Creates sessions and runs work under a per-session lock with load/save around it.</summary>
internal sealed class SessionManager(ISessionStore store, IOptions<XamlROptions> options, TimeProvider time)
{
    private readonly KeyedAsyncLock _locks = new();
    private readonly AsyncLocal<SessionLease?> _current = new();

    public TimeSpan Timeout => options.Value.SessionTimeout;

    public static string NewSessionId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>The lease held by the current async flow (inside an engine call), if any.</summary>
    public SessionLease? Current => _current.Value is { Active: true } lease ? lease : null;

    /// <summary>
    /// Stable key of an authenticated user: <c>issuer|value</c> of the name identifier claim, else <c>sub</c>, else the name claim.
    /// <see langword="null"/> for anonymous users and for authenticated principals without any identifying claim. <see cref="CheckUser"/>
    /// never accepts such a principal, because sessions must not be shared between unidentified users.
    /// </summary>
    public static string? GetUserKey(ClaimsPrincipal? user)
    {
        if (user?.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
        {
            return null;
        }

        var claim = user.FindFirst(ClaimTypes.NameIdentifier)
            ?? user.FindFirst("sub")
            ?? user.FindFirst(identity.NameClaimType);
        return string.IsNullOrEmpty(claim?.Value) ? null : claim.Issuer + "|" + claim.Value;
    }

    /// <summary>User identifier that may be shown to the client (ARCHITECTURE §28): a truncated hash of the user id, without the issuer, stable across sign-ins.</summary>
    public static string? GetPerson(ClaimsPrincipal? user) =>
        GetUserKey(user) is { } key
            ? Convert.ToBase64String(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("xamlr-person|" + key[(key.IndexOf('|', StringComparison.Ordinal) + 1)..])), 0, 12)
            : null;

    /// <summary>
    /// Whether <paramref name="user"/> may use <paramref name="session"/>. A session belongs to the user that created it (or signed in
    /// through it, which gives it a new id) and is never handed over. An anonymous session used by an authenticated caller, or a
    /// user's session used by someone else or after the ticket expired, is <see cref="SessionUserCheck.Expired"/>: the caller sends a
    /// new hello and gets its own session. This makes a session id planted before sign-in, or stolen without the ticket, useless.
    /// </summary>
    public static SessionUserCheck CheckUser(SessionData session, ClaimsPrincipal? user)
    {
        var key = GetUserKey(user);
        if (key is null && user?.Identity?.IsAuthenticated == true)
        {
            return SessionUserCheck.Unidentified;
        }

        if (string.Equals(session.UserKey, key, StringComparison.Ordinal))
        {
            return SessionUserCheck.Ok;
        }

        // Legacy keys hold the bare user id without the issuer. Accept the same user and upgrade the key (saved when the lease is
        // released), so stored signed-in sessions stay valid. A stored key containing '|' is never treated as legacy, so a user id
        // that itself looks like "issuer|id" cannot match another user's key.
        if (key is not null && session.UserKey is { Length: > 0 } stored && !stored.Contains('|', StringComparison.Ordinal)
            && string.Equals(stored, GetLegacyUserKey(user!), StringComparison.Ordinal))
        {
            session.UserKey = key;
            return SessionUserCheck.Ok;
        }

        return SessionUserCheck.Expired;
    }

    /// <summary>Legacy user key: the bare value of the name identifier, <c>sub</c> or name claim.</summary>
    private static string? GetLegacyUserKey(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value ?? user.Identity?.Name;

    /// <summary>Loads a session without locking, extending or saving it (read-only checks).</summary>
    public Task<SessionData?> PeekAsync(string sessionId, CancellationToken cancellationToken) => store.LoadAsync(sessionId, cancellationToken);

    /// <summary>
    /// Moves the leased session to a new id (sign-in/sign-out): the copy keeps the screen and the client capabilities, drops the
    /// idempotency cache and, when <paramref name="clearState"/>, the <see cref="ISessionState"/> values; the old id is deleted when the
    /// lease is released.
    /// </summary>
    public async Task<SessionData> RotateAsync(SessionLease lease, string? userKey, bool clearState, CancellationToken cancellationToken)
    {
        var copy = SessionDataSerializer.Deserialize(SessionDataSerializer.Serialize(lease.Session));
        copy.Id = NewSessionId();
        copy.CreatedAt = time.GetUtcNow();
        copy.UserKey = userKey;
        copy.RecentEvents.Clear();
        if (clearState)
        {
            copy.State.Clear();
            copy.ReturnScreenId = null;
            copy.ReturnParameter = null;
        }

        await store.SaveAsync(copy, Timeout, cancellationToken).ConfigureAwait(false);
        lease.Discard = true;
        return copy;
    }

    public async Task<SessionData> CreateAsync(SessionData session, CancellationToken cancellationToken)
    {
        session.Id = NewSessionId();
        session.CreatedAt = time.GetUtcNow();
        await store.SaveAsync(session, Timeout, cancellationToken).ConfigureAwait(false);
        return session;
    }

    /// <summary>
    /// Runs <paramref name="action"/> with the session loaded and locked, then saves it. Re-entrant calls for the
    /// same session from inside the action reuse the outer lease (the outer call saves).
    /// </summary>
    /// <param name="sessionId">Session id.</param>
    /// <param name="slide">Extend the expiry (client activity) or keep it (server push).</param>
    /// <param name="action">Work to do.</param>
    /// <param name="cancellationToken">Cancellation for waiting and loading.</param>
    /// <returns><c>Found=false</c> when the session does not exist.</returns>
    public async Task<(bool Found, T Result)> RunLockedAsync<T>(string sessionId, bool slide, Func<SessionLease, Task<T>> action, CancellationToken cancellationToken)
    {
        var current = _current.Value;
        if (current is { Active: true } && string.Equals(current.Session.Id, sessionId, StringComparison.Ordinal))
        {
            return (true, await action(current).ConfigureAwait(false));
        }

        using var handle = await _locks.AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var session = await store.LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return (false, default!);
        }

        var lease = new SessionLease(session);
        _current.Value = lease;
        try
        {
            var result = await action(lease).ConfigureAwait(false);
            if (lease.Discard)
            {
                await store.RemoveAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await store.SaveAsync(session, slide ? Timeout : null, CancellationToken.None).ConfigureAwait(false);
            }

            return (true, result);
        }
        finally
        {
            lease.Active = false;
            _current.Value = current;
        }
    }
}

/// <summary>Scoped holder that binds a DI scope to the session being processed.</summary>
internal sealed class SessionScopeHolder
{
    public SessionData? Session { get; set; }
}

/// <summary><see cref="ISessionState"/> over the session bound to a <see cref="SessionScopeHolder"/>.</summary>
internal sealed class SessionStateBag(SessionScopeHolder holder) : ISessionState
{
    private SessionData Session => holder.Session
        ?? throw new InvalidOperationException("ISessionState is only available while XamlR renders a screen or handles an event.");

    public string SessionId => Session.Id;

    public IReadOnlyCollection<string> Keys => Session.State.Keys.ToArray();

    public bool TryGet<T>(string key, out T? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Session.State.TryGetValue(key, out var element))
        {
            value = element.Deserialize<T>(SessionDataSerializer.ValueOptions);
            return true;
        }

        value = default;
        return false;
    }

    public T? Get<T>(string key) => TryGet<T>(key, out var value) ? value : default;

    public void Set<T>(string key, T value)
    {
        ArgumentNullException.ThrowIfNull(key);
        Session.State[key] = JsonSerializer.SerializeToElement(value, SessionDataSerializer.ValueOptions);
    }

    public bool Remove(string key) => Session.State.Remove(key);
}

/// <summary>Tracks which hub connections are bound to which session (this node only).</summary>
internal sealed class ConnectionTracker
{
    private readonly ConcurrentDictionary<string, string> _sessionByConnection = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _countBySession = new(StringComparer.Ordinal);

    /// <summary>Binds a connection; returns the session it was bound to before, if any.</summary>
    public string? Bind(string connectionId, string sessionId)
    {
        string? previous = null;
        _sessionByConnection.AddOrUpdate(
            connectionId,
            _ => sessionId,
            (_, old) =>
            {
                previous = old;
                return sessionId;
            });

        if (!string.Equals(previous, sessionId, StringComparison.Ordinal))
        {
            _countBySession.AddOrUpdate(sessionId, 1, (_, c) => c + 1);
            if (previous is not null)
            {
                Decrement(previous);
            }
        }

        return previous;
    }

    public void Unbind(string connectionId)
    {
        if (_sessionByConnection.TryRemove(connectionId, out var sessionId))
        {
            Decrement(sessionId);
        }
    }

    public bool HasConnections(string sessionId) => _countBySession.TryGetValue(sessionId, out var count) && count > 0;

    private void Decrement(string sessionId)
    {
        var remaining = _countBySession.AddOrUpdate(sessionId, 0, (_, c) => c - 1);
        if (remaining <= 0)
        {
            _countBySession.TryRemove(new KeyValuePair<string, int>(sessionId, remaining));
        }
    }
}
