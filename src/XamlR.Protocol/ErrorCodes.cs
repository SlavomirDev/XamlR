namespace XamlR.Protocol;

/// <summary>Well-known values of <see cref="Messages.ErrorMessage.Code"/>.</summary>
public static class ErrorCodes
{
    /// <summary>The client lacks an action/control/render mode the screen requires and no fallback exists.</summary>
    public const string Unsupported = "unsupported";

    /// <summary>The event was produced against an outdated screen revision and was rejected.</summary>
    public const string StaleRevision = "stale_rev";

    /// <summary>The session is unknown or expired; the client must say hello again and reload the screen.</summary>
    public const string SessionExpired = "session_expired";

    /// <summary>The caller is not authenticated or not allowed to perform the action.</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>The caller is authenticated but an authorization policy denied the screen or action (HTTP 403).</summary>
    public const string Forbidden = "forbidden";

    /// <summary>An uploaded file (or the number of files) exceeds the handler's limit (HTTP 413).</summary>
    public const string PayloadTooLarge = "payload_too_large";

    /// <summary>An uploaded file's type is not allowed or its content does not match its declared type (HTTP 415).</summary>
    public const string UnsupportedMediaType = "unsupported_media_type";

    /// <summary>Too many events; retry later.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>The screen does not exist.</summary>
    public const string NotFound = "not_found";

    /// <summary>The request was malformed.</summary>
    public const string BadRequest = "bad_request";

    /// <summary>The peer speaks a protocol version this side does not support.</summary>
    public const string ProtocolMismatch = "protocol_mismatch";

    /// <summary>The app version is below the server's minimum; the user must update the app.</summary>
    public const string UpdateRequired = "update_required";

    /// <summary>Markup failed sanitization. The offending XAML is never shown.</summary>
    public const string InvalidMarkup = "invalid_markup";

    /// <summary>Unhandled server error. Details are never sent to the client.</summary>
    public const string Internal = "internal";
}
