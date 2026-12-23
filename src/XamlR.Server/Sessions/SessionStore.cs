using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using XamlR.Protocol;
using XamlR.Protocol.Messages;

namespace XamlR.Server;

/// <summary>
/// Persists <see cref="SessionData"/> with a sliding expiry. The default is <see cref="InMemorySessionStore"/>;
/// <c>XamlR.Server.Redis</c> provides a distributed implementation. Register with <c>.AddSessionStore&lt;T&gt;()</c>.
/// </summary>
public interface ISessionStore
{
    /// <summary>Loads a session. Returns <see langword="null"/> when it does not exist or has expired. Loading does not extend the expiry.</summary>
    /// <param name="sessionId">Session id.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<SessionData?> LoadAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>Stores a session.</summary>
    /// <param name="session">Session to store.</param>
    /// <param name="expiry">
    /// New expiry measured from now (sliding). <see langword="null"/> keeps the current expiry and must not
    /// resurrect a session that no longer exists (used by server pushes, which must not keep a session alive).
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task SaveAsync(SessionData session, TimeSpan? expiry, CancellationToken cancellationToken);

    /// <summary>Deletes a session.</summary>
    /// <param name="sessionId">Session id.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task RemoveAsync(string sessionId, CancellationToken cancellationToken);
}

/// <summary>Everything the server keeps about one client session. Serialized with <see cref="SessionDataSerializer"/>.</summary>
public sealed class SessionData
{
    /// <summary>Opaque random 128-bit base64url id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Identity the session is bound to (name identifier claim), or <see langword="null"/> for anonymous sessions.</summary>
    public string? UserKey { get; set; }

    /// <summary>Creation time (UTC).</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Capabilities from the latest <see cref="ClientHello"/>.</summary>
    public ClientHello Client { get; set; } = new();

    /// <summary>Last issued revision. Every <c>ShowScreen</c>, <c>UpdateValues</c> and <c>ReplaceNode</c> takes the next value.</summary>
    public long Rev { get; set; }

    /// <summary>Screen the client currently shows (last <c>ShowScreen</c>), or <see langword="null"/>.</summary>
    public string? ScreenId { get; set; }

    /// <summary>Parameter the current screen was opened with.</summary>
    public string? ScreenParameter { get; set; }

    /// <summary>Key of the screen variant (screen type) that rendered the current screen.</summary>
    public string? ScreenVariant { get; set; }

    /// <summary>Effective render mode of the current screen.</summary>
    public RenderMode ScreenRenderMode { get; set; }

    /// <summary>Revision of the last <c>ShowScreen</c>. Events with a lower <c>Rev</c> are stale.</summary>
    public long ScreenBaseRev { get; set; }

    /// <summary>Data sources declared by the current screen; <c>GET data/{screenId}?key=</c> may reload only these.</summary>
    public List<DataSourceRef> ScreenDataSources { get; set; } = [];

    /// <summary>Literal <c>device.pickFile</c>/<c>device.camera</c> parameters with <c>upload=</c> in the current screen's XAML (allowed upload targets).</summary>
    public List<string> ScreenUploads { get; set; } = [];

    /// <summary>
    /// Screen the user requested when the server responded with <c>unauthorized</c> (like a login <c>ReturnUrl</c>), consumed by
    /// <see cref="IUiResponder.ReturnToRequested"/> after signing in.
    /// </summary>
    public string? ReturnScreenId { get; set; }

    /// <summary>Parameter of <see cref="ReturnScreenId"/>.</summary>
    public string? ReturnParameter { get; set; }

    /// <summary>Backing storage of <see cref="ISessionState"/>.</summary>
    public Dictionary<string, JsonElement> State { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Responses of the most recent events, oldest first (idempotency cache).</summary>
    public List<CachedEventResult> RecentEvents { get; set; } = [];

    /// <summary>
    /// Template hashes the client is assumed to have cached (announced in hello or sent in full), least recently used
    /// first. Templates with a known hash are sent without XAML.
    /// </summary>
    public List<string> KnownTemplateHashes { get; set; } = [];
}

/// <summary>A cached event response.</summary>
public sealed class CachedEventResult
{
    /// <summary>The event id.</summary>
    public string EventId { get; set; } = string.Empty;

    /// <summary>The response batch as <c>ServerMessage[]</c> JSON.</summary>
    public string Response { get; set; } = "[]";
}

/// <summary>JSON (de)serialization of <see cref="SessionData"/> for session stores.</summary>
public static class SessionDataSerializer
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    /// <summary>Serializes a session to JSON.</summary>
    /// <param name="session">The session.</param>
    public static string Serialize(SessionData session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return JsonSerializer.Serialize(session, Options);
    }

    /// <summary>Deserializes a session from JSON.</summary>
    /// <param name="json">JSON produced by <see cref="Serialize"/>.</param>
    /// <exception cref="JsonException">The JSON is invalid.</exception>
    public static SessionData Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonSerializer.Deserialize<SessionData>(json, Options) ?? throw new JsonException("Session JSON is null.");
    }

    /// <summary>Options used for session state values (<see cref="ISessionState"/>).</summary>
    internal static JsonSerializerOptions ValueOptions => Options;

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

/// <summary>
/// Process-local <see cref="ISessionStore"/> (the default). Sessions are stored serialized, as a distributed store
/// would store them, and expired entries are swept every minute.
/// </summary>
public sealed class InMemorySessionStore : ISessionStore, IDisposable
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly ITimer _sweep;

    /// <summary>Creates the store.</summary>
    /// <param name="time">Clock used for expiry.</param>
    public InMemorySessionStore(TimeProvider time)
    {
        _time = time;
        _sweep = time.CreateTimer(_ => Sweep(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>Number of stored (possibly expired but not yet swept) sessions.</summary>
    public int Count => _entries.Count;

    /// <inheritdoc />
    public Task<SessionData?> LoadAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (_entries.TryGetValue(sessionId, out var entry))
        {
            if (entry.ExpiresAt > _time.GetUtcNow())
            {
                return Task.FromResult<SessionData?>(SessionDataSerializer.Deserialize(entry.Json));
            }

            _entries.TryRemove(new KeyValuePair<string, Entry>(sessionId, entry));
        }

        return Task.FromResult<SessionData?>(null);
    }

    /// <inheritdoc />
    public Task SaveAsync(SessionData session, TimeSpan? expiry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var json = SessionDataSerializer.Serialize(session);
        var now = _time.GetUtcNow();
        if (expiry is { } sliding)
        {
            _entries[session.Id] = new Entry(json, now + sliding);
            return Task.CompletedTask;
        }

        while (_entries.TryGetValue(session.Id, out var existing) && existing.ExpiresAt > now)
        {
            if (_entries.TryUpdate(session.Id, existing with { Json = json }, existing))
            {
                break;
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RemoveAsync(string sessionId, CancellationToken cancellationToken)
    {
        _entries.TryRemove(sessionId, out _);
        return Task.CompletedTask;
    }

    /// <summary>Stops the sweep timer.</summary>
    public void Dispose() => _sweep.Dispose();

    private void Sweep()
    {
        var now = _time.GetUtcNow();
        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _entries.TryRemove(pair);
            }
        }
    }

    private sealed record Entry(string Json, DateTimeOffset ExpiresAt);
}

/// <summary>
/// Durable key/value state of the current session for stateful screens (inject it or use
/// <see cref="ScreenContext.State"/>). Values are JSON-serialized and saved in <see cref="ISessionStore"/> when the
/// render or event completes. Valid only while XamlR is handling a render or an event of the session.
/// </summary>
public interface ISessionState
{
    /// <summary>Session id.</summary>
    string SessionId { get; }

    /// <summary>Stored keys.</summary>
    IReadOnlyCollection<string> Keys { get; }

    /// <summary>Reads a value.</summary>
    /// <typeparam name="T">Value type (JSON-serializable).</typeparam>
    /// <param name="key">Key.</param>
    /// <param name="value">The value when present.</param>
    bool TryGet<T>(string key, out T? value);

    /// <summary>Reads a value or returns <see langword="default"/>.</summary>
    /// <typeparam name="T">Value type (JSON-serializable).</typeparam>
    /// <param name="key">Key.</param>
    T? Get<T>(string key);

    /// <summary>Stores a value.</summary>
    /// <typeparam name="T">Value type (JSON-serializable).</typeparam>
    /// <param name="key">Key.</param>
    /// <param name="value">Value.</param>
    void Set<T>(string key, T value);

    /// <summary>Removes a value.</summary>
    /// <param name="key">Key.</param>
    bool Remove(string key);
}
