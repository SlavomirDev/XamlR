namespace XamlR.Server;

/// <summary>
/// Thrown by <see cref="ISessionStore.SaveAsync"/> when the session was changed elsewhere (typically on another server node)
/// after it was loaded, so saving would silently lose that change. XamlR responds with <c>ErrorMessage{code:"stale_rev"}</c>;
/// the client reloads its screen from the current server state and the user retries. Stores that cannot detect concurrent
/// writes never throw it.
/// </summary>
public sealed class SessionConcurrencyException : Exception
{
    /// <summary>Creates the exception.</summary>
    public SessionConcurrencyException()
        : base("The session was changed concurrently.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">Message.</param>
    public SessionConcurrencyException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and an inner exception.</summary>
    /// <param name="message">Message.</param>
    /// <param name="innerException">Cause.</param>
    public SessionConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception from the conflicting versions. The message omits the session id because it is a credential.</summary>
    /// <param name="expectedVersion">Version the session had when it was loaded.</param>
    /// <param name="actualVersion">Version found in the store.</param>
    public SessionConcurrencyException(long expectedVersion, long actualVersion)
        : base($"The session was changed concurrently (loaded version {expectedVersion}, stored version {actualVersion}).")
    {
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
    }

    /// <summary>Version the session had when it was loaded.</summary>
    public long ExpectedVersion { get; }

    /// <summary>Version found in the store.</summary>
    public long ActualVersion { get; }
}
