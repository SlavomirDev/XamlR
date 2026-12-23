namespace XamlR.Client.Transport;

/// <summary>
/// Client-side session bookkeeping shared by the transports and the host: the session id from <c>HelloAck</c> and the
/// last applied revision. Reset when the server reports <c>session_expired</c>.
/// </summary>
public sealed class XamlRSession
{
    private readonly object _gate = new();
    private string? _sessionId;
    private long _lastRev;
    private DateTime _startedAt;

    /// <summary>Session id, or <see langword="null"/> before the first <c>HelloAck</c>.</summary>
    public string? SessionId
    {
        get
        {
            lock (_gate)
            {
                return _sessionId;
            }
        }
    }

    /// <summary>Last applied revision (0 for a new session).</summary>
    public long LastRev
    {
        get
        {
            lock (_gate)
            {
                return _lastRev;
            }
        }
    }

    /// <summary>Protocol version announced by the server in <c>HelloAck</c>.</summary>
    public string? ServerProtocolVersion { get; internal set; }

    /// <summary>Starts a new session (after <c>HelloAck</c>); the revision restarts at 0.</summary>
    /// <param name="sessionId">Session id.</param>
    internal void Start(string sessionId)
    {
        lock (_gate)
        {
            _sessionId = sessionId;
            _lastRev = 0;
            _startedAt = DateTime.UtcNow;
        }
    }

    /// <summary>When the current session id was set (hello or a sign-in/out), UTC.</summary>
    public DateTime StartedAtUtc
    {
        get
        {
            lock (_gate)
            {
                return _startedAt;
            }
        }
    }

    /// <summary>
    /// The server moved the session to a new id (sign-in or sign-out, <c>SetTicket.SessionId</c>). Revisions continue, so the last
    /// applied revision is kept.
    /// </summary>
    /// <param name="sessionId">The new session id.</param>
    internal void Rotate(string sessionId)
    {
        lock (_gate)
        {
            _sessionId = sessionId;
            _startedAt = DateTime.UtcNow;
        }
    }

    /// <summary>Forgets the session (expired or not resumable).</summary>
    internal void Reset()
    {
        lock (_gate)
        {
            _sessionId = null;
            _lastRev = 0;
        }
    }

    /// <summary>
    /// Accepts <paramref name="rev"/> when it is not lower than the last applied revision and records it.
    /// </summary>
    /// <param name="rev">Revision of an incoming message.</param>
    /// <returns><see langword="false"/> when the message is outdated and must be ignored.</returns>
    internal bool TryAdvance(long rev)
    {
        lock (_gate)
        {
            if (rev < _lastRev)
            {
                return false;
            }

            _lastRev = rev;
            return true;
        }
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="rev"/> would be accepted, without recording it.</summary>
    /// <param name="rev">Revision of an incoming message.</param>
    internal bool IsCurrent(long rev)
    {
        lock (_gate)
        {
            return rev >= _lastRev;
        }
    }
}
