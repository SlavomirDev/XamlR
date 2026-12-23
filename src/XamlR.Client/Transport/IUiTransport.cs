using System.Threading.Channels;
using XamlR.Protocol.Messages;

namespace XamlR.Client.Transport;

/// <summary>
/// A connection to the XamlR server. Every server response (HTTP response bodies, hub invocation results) and
/// every server push is written as a raw <c>ServerMessage[]</c> JSON string into <see cref="Incoming"/>; the
/// <see cref="Rendering.UiHost"/> reads that channel and never knows which transport or render mode produced a message.
/// </summary>
public interface IUiTransport : IAsyncDisposable
{
    /// <summary>Short transport name for logs (<c>http</c>, <c>signalr</c>).</summary>
    string Name { get; }

    /// <summary>Raw <c>ServerMessage[]</c> JSON payloads, in arrival order.</summary>
    ChannelReader<string> Incoming { get; }

    /// <summary>Whether the transport can currently send (always <see langword="true"/> for HTTP).</summary>
    bool IsConnected { get; }

    /// <summary>Whether <see cref="RequestScreenAsync"/> is supported (HTTP only).</summary>
    bool CanRequestScreens { get; }

    /// <summary>
    /// Raised after the transport re-established a lost connection on its own (hub automatic reconnect). The host then
    /// re-binds the session with <c>Resume</c>.
    /// </summary>
    event EventHandler? Reconnected;

    /// <summary>Starts the transport (connects the hub). Idempotent.</summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>Sends a client message. The server's response is written to <see cref="Incoming"/>.</summary>
    /// <param name="message"><see cref="ClientHello"/>, <see cref="ClientEvent"/> or <see cref="Resume"/>.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <exception cref="TransportException">The message could not be delivered.</exception>
    Task SendAsync(ClientMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// Same as <see cref="SendAsync"/>, but also returns the response (which is still written to <see cref="Incoming"/>), so the host
    /// can store responses of <c>XamlRClientOptions.RememberedActions</c>. Returns <see langword="null"/> when the transport cannot
    /// correlate a response with the message (the default implementation).
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    async Task<string?> SendForAnswerAsync(ClientMessage message, CancellationToken cancellationToken)
    {
        await SendAsync(message, cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>Requests a screen (<c>GET screen/{id}?p=</c>). The response is written to <see cref="Incoming"/>.</summary>
    /// <param name="screenId">Screen id.</param>
    /// <param name="parameter">Navigation parameter.</param>
    /// <param name="templateCacheMiss">
    /// Sends <c>XamlR-Template-Cache: miss</c>: the client lost a template it had announced, so the server must send
    /// full XAML (ARCHITECTURE §10).
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="NotSupportedException"><see cref="CanRequestScreens"/> is <see langword="false"/>.</exception>
    /// <exception cref="TransportException">The request failed.</exception>
    Task RequestScreenAsync(string screenId, string? parameter, bool templateCacheMiss, CancellationToken cancellationToken);

    /// <summary>
    /// Same as <see cref="RequestScreenAsync(string, string?, bool, CancellationToken)"/>, but sends the <c>XamlR-Have</c> header
    /// listing what the device already has of the screen, so the server can omit it (ARCHITECTURE §28). The default implementation
    /// requests the whole screen.
    /// </summary>
    /// <param name="screenId">Screen id.</param>
    /// <param name="parameter">Navigation parameter.</param>
    /// <param name="have">The header's value, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task RequestScreenHavingAsync(string screenId, string? parameter, string? have, CancellationToken cancellationToken) =>
        RequestScreenAsync(screenId, parameter, templateCacheMiss: false, cancellationToken);

    /// <summary>
    /// Fetches the latest values of shared data sources (<c>POST sources</c>, ARCHITECTURE §28). Returns the <c>ServerMessage[]</c> JSON directly (not
    /// through <see cref="Incoming"/>).
    /// </summary>
    /// <param name="sources">The sources to fetch.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="NotSupportedException">The transport does not support it (the default implementation).</exception>
    /// <exception cref="TransportException">The request failed.</exception>
    Task<string> FetchSourcesAsync(ClientSources sources, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>
    /// Fetches immutable template content: <c>GET {prefix}/template/{hash}</c>, with <c>If-None-Match</c> when
    /// <paramref name="ifNoneMatch"/> is given. The result is returned directly (not through <see cref="Incoming"/>); the caller
    /// must verify it with <c>TemplateHash.Verify</c>.
    /// </summary>
    /// <param name="hash">Template hash (validated by the caller).</param>
    /// <param name="ifNoneMatch">Hash of a copy the caller already has, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="NotSupportedException"><see cref="CanRequestScreens"/> is <see langword="false"/>.</exception>
    Task<TemplateFetchResult> FetchTemplateAsync(string hash, string? ifNoneMatch, CancellationToken cancellationToken);

    /// <summary>
    /// Reloads a data source of the current screen: <c>GET {prefix}/data/{screenId}?key={key}&amp;p=v</c> (ARCHITECTURE §13), with
    /// the same 401 refresh-and-retry as other requests. Returns the <c>ServerMessage[]</c> JSON directly (not through
    /// <see cref="Incoming"/>) so the caller can apply load/append semantics; 401/403 responses are returned as error batches.
    /// </summary>
    /// <param name="screenId">Current screen id.</param>
    /// <param name="key">Data source key declared by the screen.</param>
    /// <param name="parameters">Parameter overrides.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="NotSupportedException"><see cref="CanRequestScreens"/> is <see langword="false"/>.</exception>
    /// <exception cref="TransportException">The request failed.</exception>
    Task<string> FetchDataAsync(string screenId, string key, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken);

    /// <summary>
    /// Uploads one picked file: <c>POST {prefix}/upload/{screenId}?key={key}&amp;handler={handler}</c> as multipart form data
    /// (ARCHITECTURE §19), with the session/auth headers and the 401 refresh-and-retry. Returns the <c>ServerMessage[]</c> JSON
    /// (also for 401/403/413/415, as error batches).
    /// </summary>
    /// <param name="screenId">Current screen id.</param>
    /// <param name="key">Value key of the picker.</param>
    /// <param name="handler">Server upload handler name.</param>
    /// <param name="file">The file.</param>
    /// <param name="progress">Receives the sent fraction (0..1).</param>
    /// <param name="cancellationToken">Cancels the upload.</param>
    /// <exception cref="NotSupportedException"><see cref="CanRequestScreens"/> is <see langword="false"/>.</exception>
    /// <exception cref="TransportException">The request failed.</exception>
    Task<string> UploadAsync(string screenId, string key, string handler, Actions.PickedFile file, IProgress<double>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Same as <see cref="UploadAsync(string, string, string, Actions.PickedFile, IProgress{double}?, CancellationToken)"/>, but also sends
    /// the screen's values and, for an upload queued while offline, the <c>XamlR-Queued</c> header (ARCHITECTURE §19, §23). The default
    /// implementation sends neither.
    /// </summary>
    Task<string> UploadAsync(string screenId, string key, string handler, Actions.PickedFile file, string? values, string? queued, IProgress<double>? progress, CancellationToken cancellationToken) =>
        UploadAsync(screenId, key, handler, file, progress, cancellationToken);

    /// <summary>Stops the transport (disconnects the hub). Idempotent.</summary>
    /// <param name="cancellationToken">Cancels the stop.</param>
    Task StopAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The single <see cref="IUiTransport.Incoming"/> channel shared by the built-in transports, so HTTP responses and socket pushes are
/// read by one loop in arrival order.
/// </summary>
public sealed class IncomingChannel
{
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });

    /// <summary>Reader side, consumed by the host.</summary>
    public ChannelReader<string> Reader => _channel.Reader;

    /// <summary>Writer side, used by transports.</summary>
    public ChannelWriter<string> Writer => _channel.Writer;
}

/// <summary>Detection and synthesis of authorization errors in server batches (ARCHITECTURE §12).</summary>
internal static class AuthErrors
{
    /// <summary>Returns <see langword="true"/> when a <c>ServerMessage[]</c> payload contains <c>ErrorMessage{unauthorized}</c>.</summary>
    public static bool ContainsUnauthorized(string? payload)
    {
        if (string.IsNullOrEmpty(payload) || !payload.Contains(Protocol.ErrorCodes.Unauthorized, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return Protocol.Serialization.ProtocolSerializer.DeserializeBatch(payload)
                .Any(m => m is ErrorMessage { Code: Protocol.ErrorCodes.Unauthorized });
        }
        catch (Protocol.Serialization.ProtocolException)
        {
            return false;
        }
    }

    /// <summary>A batch with the error for an HTTP 401/403 (or an upload's 413/415) that came without a body.</summary>
    public static string SyntheticBatch(int status) => Protocol.Serialization.ProtocolSerializer.SerializeBatch(
    [
        status switch
        {
            403 => new ErrorMessage { Code = Protocol.ErrorCodes.Forbidden, Message = "Access denied." },
            413 => new ErrorMessage { Code = Protocol.ErrorCodes.BadRequest, Message = "The file is too large." },
            415 => new ErrorMessage { Code = Protocol.ErrorCodes.BadRequest, Message = "This file type is not accepted." },
            _ => new ErrorMessage { Code = Protocol.ErrorCodes.Unauthorized, Message = "Not authenticated." },
        },
    ]);
}

/// <summary>Outcome of <see cref="IUiTransport.FetchTemplateAsync"/>.</summary>
public enum TemplateFetchStatus
{
    /// <summary>200 with content (still unverified).</summary>
    Ok = 0,

    /// <summary>304: the copy named in <c>If-None-Match</c> is current.</summary>
    NotModified = 1,

    /// <summary>404: the server does not know the hash.</summary>
    NotFound = 2,

    /// <summary>Network error, other status or unreadable body.</summary>
    Failed = 3,
}

/// <summary>Result of <see cref="IUiTransport.FetchTemplateAsync"/>.</summary>
/// <param name="Status">Outcome.</param>
/// <param name="Content">Content when <paramref name="Status"/> is <see cref="TemplateFetchStatus.Ok"/>.</param>
public sealed record TemplateFetchResult(TemplateFetchStatus Status, Protocol.Caching.TemplateContent? Content = null);

/// <summary>A transport-level failure (network error, non-protocol HTTP status, hub disconnected).</summary>
public sealed class TransportException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Description.</param>
    /// <param name="statusCode">HTTP status code, when there is one.</param>
    /// <param name="innerException">Cause.</param>
    public TransportException(string message, int? statusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    /// <summary>HTTP status code, when the failure was an HTTP response.</summary>
    public int? StatusCode { get; }

    /// <summary>
    /// <see langword="true"/> when retrying the same request may succeed (network errors, timeouts, 5xx, 429);
    /// <see langword="false"/> for 400/401/403/413.
    /// </summary>
    public bool IsTransient => StatusCode is null or >= 500 or 408 or 429;
}
