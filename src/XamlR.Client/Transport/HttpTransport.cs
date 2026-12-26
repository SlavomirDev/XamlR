using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Transport;

/// <summary>
/// HTTP transport (Static and InteractiveClient screens, hello and screen loads in every mode):
/// <c>POST {prefix}/hello</c>, <c>GET {prefix}/screen/{id}?p=</c>, <c>POST {prefix}/event</c>. Response bodies
/// (<c>ServerMessage[]</c>) are written to <see cref="Incoming"/>.
/// </summary>
public sealed class HttpTransport : IUiTransport, IDisposable
{
    private readonly XamlRClientOptions _options;
    private readonly XamlRSession _session;
    private readonly IncomingChannel _incoming;
    private readonly IServiceProvider _services;
    private readonly ILogger<HttpTransport> _logger;
    private readonly HttpClient _http;
    private readonly XamlRTicketHolder _tickets;

    /// <summary>Creates the transport. Used by dependency injection.</summary>
    /// <param name="options">Client options.</param>
    /// <param name="session">Session state (adds the session header).</param>
    /// <param name="incoming">Shared incoming channel.</param>
    /// <param name="services">Service provider passed to <see cref="XamlRClientOptions.AccessTokenProvider"/>.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="tickets">The XamlR Ticket sent in <c>XamlR-Ticket</c>; <see langword="null"/> uses an in-memory holder.</param>
    public HttpTransport(XamlRClientOptions options, XamlRSession session, IncomingChannel incoming, IServiceProvider services, ILogger<HttpTransport> logger, XamlRTicketHolder? tickets = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _session = session;
        _incoming = incoming;
        _services = services;
        _logger = logger;
        _tickets = tickets ?? new XamlRTicketHolder(new InMemoryTicketStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<XamlRTicketHolder>.Instance);
        _http = new HttpClient(CreateHandler(options), disposeHandler: true)
        {
            // Every request has its own limit (SendRawAsync): the time its body needs comes on top.
            Timeout = Timeout.InfiniteTimeSpan,

            // Protocol bodies are XAML plus values; a hostile or broken server must not make the app buffer unbounded data.
            MaxResponseContentBufferSize = MaxResponseBytes,
        };
    }

    /// <summary>Largest response body accepted (16 MiB); larger responses fail with a <see cref="TransportException"/>.</summary>
    public const int MaxResponseBytes = 16 * 1024 * 1024;

    /// <inheritdoc />
    public string Name => "http";

    /// <inheritdoc />
    public ChannelReader<string> Incoming => _incoming.Reader;

    /// <inheritdoc />
    public bool IsConnected => true;

    /// <inheritdoc />
    public bool CanRequestScreens => true;

    /// <inheritdoc />
    public event EventHandler? Reconnected
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task SendAsync(ClientMessage message, CancellationToken cancellationToken) => SendForAnswerAsync(message, cancellationToken);

    /// <inheritdoc />
    public async Task<string?> SendForAnswerAsync(ClientMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var path = message switch
        {
            ClientHello => XamlRConstants.HelloPath,
            ClientEvent => XamlRConstants.EventPath,
            ClientReplay => XamlRConstants.ReplayPath,
            _ => throw new NotSupportedException($"{message.GetType().Name} cannot be sent over HTTP."),
        };

        // The body is serialized once: a retry after 401 resends the identical message (same EventId).
        var json = ProtocolSerializer.Serialize(message);
        var uri = _options.BuildEndpoint(path);
        return await SendCoreAsync(
            () => new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(json, Encoding.UTF8, XamlRConstants.JsonMediaType) },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<string> UploadAsync(string screenId, string key, string handler, Actions.PickedFile file, IProgress<double>? progress, CancellationToken cancellationToken) =>
        UploadAsync(screenId, key, handler, file, null, null, progress, cancellationToken);

    /// <inheritdoc />
    public async Task<string> UploadAsync(string screenId, string key, string handler, Actions.PickedFile file, string? values, string? queued, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(screenId);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(handler);
        ArgumentNullException.ThrowIfNull(file);
        var uri = _options.BuildEndpoint(
            XamlRConstants.UploadPath + "/" + EscapeScreenId(screenId) + "?" +
            XamlRConstants.UploadKeyQueryKey + "=" + Uri.EscapeDataString(key) + "&" +
            XamlRConstants.UploadHandlerQueryKey + "=" + Uri.EscapeDataString(handler));
        var (status, body) = await SendWithAuthRetryAsync(
            () =>
            {
                var part = new ProgressContent(file.Content, progress);
                part.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.ContentType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
                var form = new MultipartFormDataContent { { part, "file", file.Name } };
                if (values is not null)
                {
                    form.Add(new StringContent(values, Encoding.UTF8, XamlRConstants.JsonMediaType), XamlRConstants.UploadValuesField);
                }

                var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = form };
                if (queued is not null)
                {
                    request.Headers.TryAddWithoutValidation(XamlRConstants.QueuedHeader, queued);
                }

                return request;
            },
            cancellationToken).ConfigureAwait(false);
        if (status is 200 or 401 or 403 or 413 or 415 || (status == 429 && body.Length > 0))
        {
            return body.Length > 0 ? body : AuthErrors.SyntheticBatch(status);
        }

        _logger.LogWarning("XamlR HTTP POST {Path} returned {Status}.", uri.AbsolutePath, status);
        throw new TransportException($"Server returned HTTP {status}.", status);
    }

    /// <inheritdoc />
    public async Task<string> FetchDataAsync(string screenId, string key, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(screenId);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(parameters);
        var query = new StringBuilder();
        query.Append(XamlRConstants.DataKeyQueryKey).Append('=').Append(Uri.EscapeDataString(key));
        foreach (var pair in parameters)
        {
            if (pair.Key == XamlRConstants.DataKeyQueryKey)
            {
                continue;
            }

            query.Append('&').Append(Uri.EscapeDataString(pair.Key)).Append('=').Append(Uri.EscapeDataString(pair.Value ?? string.Empty));
        }

        var uri = _options.BuildEndpoint(XamlRConstants.DataPath + "/" + EscapeScreenId(screenId) + "?" + query);
        var (status, body) = await SendWithAuthRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken).ConfigureAwait(false);
        if (status is 200 or 401 or 403 || (status == 429 && body.Length > 0))
        {
            return body.Length > 0 ? body : AuthErrors.SyntheticBatch(status);
        }

        _logger.LogWarning("XamlR HTTP GET {Path} returned {Status}.", uri.AbsolutePath, status);
        throw new TransportException($"Server returned HTTP {status}.", status);
    }

    /// <inheritdoc />
    public Task RequestScreenAsync(string screenId, string? parameter, bool templateCacheMiss, CancellationToken cancellationToken) =>
        RequestScreenAsync(screenId, parameter, templateCacheMiss, null, cancellationToken);

    /// <inheritdoc />
    public Task RequestScreenHavingAsync(string screenId, string? parameter, string? have, CancellationToken cancellationToken) =>
        RequestScreenAsync(screenId, parameter, templateCacheMiss: false, have, cancellationToken);

    /// <inheritdoc />
    public async Task<string> FetchSourcesAsync(ClientSources sources, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var json = ProtocolSerializer.Serialize(sources);
        var uri = _options.BuildEndpoint(XamlRConstants.SourcesPath);
        var (status, body) = await SendWithAuthRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(json, Encoding.UTF8, XamlRConstants.JsonMediaType) },
            cancellationToken).ConfigureAwait(false);
        return status == 200 ? body : throw new TransportException($"Server returned HTTP {status}.", status);
    }

    private async Task RequestScreenAsync(string screenId, string? parameter, bool templateCacheMiss, string? have, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(screenId);
        var relative = XamlRConstants.ScreenPath + "/" + EscapeScreenId(screenId);
        if (!string.IsNullOrEmpty(parameter))
        {
            relative += "?" + XamlRConstants.ScreenParameterQueryKey + "=" + Uri.EscapeDataString(parameter);
        }

        var uri = _options.BuildEndpoint(relative);
        await SendCoreAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (templateCacheMiss)
                {
                    request.Headers.TryAddWithoutValidation(XamlRConstants.TemplateCacheHeader, "miss");
                }
                else if (!string.IsNullOrEmpty(have))
                {
                    request.Headers.TryAddWithoutValidation(XamlRConstants.HaveHeader, have);
                }

                return request;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TemplateFetchResult> FetchTemplateAsync(string hash, string? ifNoneMatch, CancellationToken cancellationToken)
    {
        if (!Protocol.Caching.TemplateHash.IsValid(hash))
        {
            return new TemplateFetchResult(TemplateFetchStatus.Failed);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, _options.BuildEndpoint(XamlRConstants.TemplatePath + "/" + Uri.EscapeDataString(hash)));
        if (Protocol.Caching.TemplateHash.IsValid(ifNoneMatch))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", "\"" + ifNoneMatch + "\"");
        }

        try
        {
            using var response = await SendRawAsync(request, cancellationToken).ConfigureAwait(false);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotModified:
                    return new TemplateFetchResult(TemplateFetchStatus.NotModified);
                case HttpStatusCode.NotFound:
                    return new TemplateFetchResult(TemplateFetchStatus.NotFound);
                case HttpStatusCode.OK:
                    var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var content = System.Text.Json.JsonSerializer.Deserialize(body, XamlRJsonContext.Default.TemplateContent);
                    return content is null ? new TemplateFetchResult(TemplateFetchStatus.Failed) : new TemplateFetchResult(TemplateFetchStatus.Ok, content);
                default:
                    _logger.LogWarning("XamlR: template {Hash} fetch returned {Status}.", hash, (int)response.StatusCode);
                    return new TemplateFetchResult(TemplateFetchStatus.Failed);
            }
        }
        catch (Exception ex) when (ex is TransportException or System.Text.Json.JsonException or NotSupportedException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "XamlR: template {Hash} fetch failed.", hash);
            return new TemplateFetchResult(TemplateFetchStatus.Failed);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Disposes the HTTP client (synchronous containers, e.g. <c>MauiApp.Dispose()</c>).</summary>
    public void Dispose() => _http.Dispose();

    /// <summary>Escapes each <c>/</c>-separated segment of a screen id (the server route is <c>{**id}</c>).</summary>
    /// <param name="screenId">Screen id, e.g. <c>orders/details</c>.</param>
    public static string EscapeScreenId(string screenId)
    {
        ArgumentNullException.ThrowIfNull(screenId);
        var segments = screenId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                throw new ArgumentException("Screen id must not contain '.' or '..' segments.", nameof(screenId));
            }
        }

        return string.Join('/', segments.Select(Uri.EscapeDataString));
    }

    private static HttpMessageHandler CreateHandler(XamlRClientOptions options)
    {
        if (options.HttpMessageHandlerFactory is not null)
        {
            return options.HttpMessageHandlerFactory();
        }

        var handler = new HttpClientHandler();
        var validator = options.ServerCertificateValidator;
        if (validator is not null)
        {
            handler.ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) => validator(certificate, chain, errors);
        }

        return handler;
    }

    private async Task<string?> SendCoreAsync(Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        var (status, body) = await SendWithAuthRetryAsync(createRequest, cancellationToken).ConfigureAwait(false);

        // 200 covers every protocol-level outcome; 401/403 carry [ErrorMessage{unauthorized|forbidden}] (plus whatever the server's
        // customizable responses add, e.g. a Navigate to login); 429 carries [ErrorMessage{rate_limited}] (ARCHITECTURE §2.1, §12).
        // These bodies are delivered like any other response and the host raises the events; they are not retried here.
        if (status is 200 or 401 or 403 || (status == 429 && body.Length > 0))
        {
            var payload = body.Length > 0 ? body : (status is 401 or 403 ? AuthErrors.SyntheticBatch(status) : string.Empty);
            if (payload.Length > 0)
            {
                await _incoming.Writer.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            return status == 200 ? payload : null;
        }

        _logger.LogWarning("XamlR HTTP request returned {Status}.", status);
        throw new TransportException($"Server returned HTTP {status}.", status);
    }

    /// <summary>
    /// Sends a request; on 401 (or a 200 batch containing <c>ErrorMessage{unauthorized}</c>) sends it once more with a token freshly
    /// obtained from <see cref="XamlRClientOptions.AccessTokenProvider"/> (ARCHITECTURE §12). Returns the final status and body.
    /// </summary>
    private async Task<(int Status, string Body)> SendWithAuthRetryAsync(Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = createRequest();
            using var response = await SendRawAsync(request, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            // A retry only helps when the app can supply a fresh token; a XamlR Ticket is replaced by the server (SetTicket) instead.
            if (attempt == 0 && _options.AccessTokenProvider is not null && (status == 401 || (status == 200 && AuthErrors.ContainsUnauthorized(body))))
            {
                _logger.LogInformation("XamlR: {Path} answered unauthorized; retrying once with a refreshed token.", request.RequestUri?.AbsolutePath);
                continue;
            }

            return (status, body);
        }
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.TryAddWithoutValidation(XamlRConstants.ProtocolHeader, ProtocolVersion.Current);
        var sessionId = _session.SessionId;
        if (!string.IsNullOrEmpty(sessionId))
        {
            request.Headers.TryAddWithoutValidation(XamlRConstants.SessionHeader, sessionId);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(XamlRConstants.JsonMediaType));

        // Every request goes to BaseAddress (BuildEndpoint), so the ticket never reaches another host.
        if (await _tickets.GetAsync().ConfigureAwait(false) is { Length: > 0 } ticket)
        {
            request.Headers.TryAddWithoutValidation(XamlRConstants.TicketHeader, ticket);
        }

        var token = await GetTokenAsync().ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeFor(_options.RequestTimeout, request.Content?.Headers.ContentLength));
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new TransportException($"HTTP request to {request.RequestUri?.AbsolutePath} failed: {ex.Message}", null, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TransportException($"HTTP request to {request.RequestUri?.AbsolutePath} timed out.", null, ex);
        }
    }

    /// <summary>
    /// How long a request may take: <see cref="XamlRClientOptions.RequestTimeout"/>, and for its body the time a slow line needs
    /// (32 KB/s). A large body cut off at the same moment on every attempt would never be delivered.
    /// </summary>
    internal static TimeSpan TimeFor(TimeSpan requestTimeout, long? bodyBytes) =>
        requestTimeout + TimeSpan.FromSeconds((bodyBytes ?? 0) / (32d * 1024));

    private async Task<string?> GetTokenAsync()
    {
        var provider = _options.AccessTokenProvider;
        if (provider is null)
        {
            return null;
        }

        try
        {
            return await provider(_services).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            // A network failure while obtaining the token is a transport failure. Sent without a token, the request would come back
            // unauthorized and look like the user had been signed out.
            throw new TransportException("The access token could not be obtained: " + ex.Message, null, ex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "XamlR access token provider failed; sending the request without a token.");
            return null;
        }
    }
}

/// <summary>In-memory request content that reports the written fraction while the body is sent.</summary>
internal sealed class ProgressContent(ReadOnlyMemory<byte> content, IProgress<double>? progress) : HttpContent
{
    private const int ChunkSize = 64 * 1024;

    protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
    {
        var total = content.Length;
        progress?.Report(0);
        for (var offset = 0; offset < total; offset += ChunkSize)
        {
            var count = Math.Min(ChunkSize, total - offset);
            await stream.WriteAsync(content.Slice(offset, count)).ConfigureAwait(false);
            progress?.Report(total == 0 ? 1 : (double)(offset + count) / total);
        }

        if (total == 0)
        {
            progress?.Report(1);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = content.Length;
        return true;
    }
}
