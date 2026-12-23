using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Transport;

/// <summary>
/// SignalR transport for <see cref="RenderMode.InteractiveServer"/> screens. Every hub argument and result is a JSON
/// string produced by <see cref="ProtocolSerializer"/>; invocation results and <c>Receive</c> pushes are written to
/// <see cref="Incoming"/>. Reconnects automatically (delays from <see cref="XamlRClientOptions.ReconnectDelays"/>,
/// retrying forever) and raises <see cref="Reconnected"/> so the host can <c>Resume</c> the session.
/// </summary>
public sealed class SignalRTransport : IUiTransport, IDisposable
{
    private readonly XamlRClientOptions _options;
    private readonly IncomingChannel _incoming;
    private readonly IServiceProvider _services;
    private readonly ILogger<SignalRTransport> _logger;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private HubConnection? _connection;
    private CancellationTokenSource? _restartCts;
    private volatile bool _stopping;
    private readonly XamlRTicketHolder _tickets;
    private IDictionary<string, string>? _headers;

    /// <summary>Creates the transport. Used by dependency injection.</summary>
    /// <param name="options">Client options.</param>
    /// <param name="incoming">Shared incoming channel.</param>
    /// <param name="services">Service provider passed to <see cref="XamlRClientOptions.AccessTokenProvider"/>.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="tickets">The XamlR Ticket sent in <c>XamlR-Ticket</c> when connecting; <see langword="null"/> uses an in-memory holder.</param>
    public SignalRTransport(XamlRClientOptions options, IncomingChannel incoming, IServiceProvider services, ILogger<SignalRTransport> logger, XamlRTicketHolder? tickets = null)
    {
        _options = options;
        _incoming = incoming;
        _services = services;
        _logger = logger;
        _tickets = tickets ?? new XamlRTicketHolder(new InMemoryTicketStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<XamlRTicketHolder>.Instance);
        _tickets.Changed += (_, _) => ApplyTicketHeader(_tickets.Current);
    }

    /// <inheritdoc />
    public string Name => "signalr";

    /// <inheritdoc />
    public ChannelReader<string> Incoming => _incoming.Reader;

    /// <inheritdoc />
    public bool IsConnected => _connection?.State == HubConnectionState.Connected;

    /// <inheritdoc />
    public bool CanRequestScreens => false;

    /// <inheritdoc />
    public event EventHandler? Reconnected;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _stopping = false;
            _connection ??= CreateConnection();
            if (_connection.State != HubConnectionState.Disconnected)
            {
                return;
            }

            ApplyTicketHeader(await _tickets.GetAsync().ConfigureAwait(false));

            try
            {
                await _connection.StartAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("XamlR hub connected.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw new TransportException("Could not connect to the XamlR hub: " + ex.Message, null, ex);
            }
        }
        finally
        {
            _startLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task SendAsync(ClientMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var method = message switch
        {
            ClientHello => XamlRConstants.HubMethods.Hello,
            ClientEvent => XamlRConstants.HubMethods.Event,
            Resume => XamlRConstants.HubMethods.Resume,
            _ => throw new NotSupportedException($"{message.GetType().Name} cannot be sent over the hub."),
        };

        // Serialized once: the retry after an unauthorized response resends the identical message (same EventId).
        var json = ProtocolSerializer.Serialize(message);
        var result = await InvokeAsync(method, json, cancellationToken).ConfigureAwait(false);

        // On unauthorized, reconnect so AccessTokenProvider supplies a fresh token, then retry once (ARCHITECTURE §12). Only with a
        // token provider (a XamlR ticket is replaced by the server instead), and never for Resume: the host re-binds after
        // Reconnected, so retrying Resume would loop.
        if (_options.AccessTokenProvider is not null && message is not Resume && AuthErrors.ContainsUnauthorized(result))
        {
            _logger.LogInformation("XamlR hub answered unauthorized; reconnecting with a refreshed token and retrying once.");
            try
            {
                if (_connection is { } stale)
                {
                    // Not a lost connection: keep OnClosedAsync from starting its own restart loop.
                    _stopping = true;
                    await stale.StopAsync(cancellationToken).ConfigureAwait(false);
                }

                await StartAsync(cancellationToken).ConfigureAwait(false);
                var retried = await InvokeAsync(method, json, cancellationToken).ConfigureAwait(false);
                if (!AuthErrors.ContainsUnauthorized(retried))
                {
                    result = retried;
                    Reconnected?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (TransportException ex)
            {
                _logger.LogWarning(ex, "XamlR hub retry after unauthorized failed; delivering the original answer.");
            }
        }

        if (!string.IsNullOrEmpty(result))
        {
            await _incoming.Writer.WriteAsync(result, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> InvokeAsync(string method, string json, CancellationToken cancellationToken)
    {
        var connection = _connection;
        if (connection is null || connection.State != HubConnectionState.Connected)
        {
            throw new TransportException("The XamlR hub is not connected.");
        }

        try
        {
            return await connection.InvokeAsync<string>(method, json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new TransportException($"Hub call {method} failed: {ex.Message}", null, ex);
        }
    }

    /// <inheritdoc />
    public Task<string> FetchDataAsync(string screenId, string key, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Data sources are loaded over HTTP.");

    /// <inheritdoc />
    public Task<string> UploadAsync(string screenId, string key, string handler, Actions.PickedFile file, IProgress<double>? progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Files are uploaded over HTTP.");

    /// <inheritdoc />
    public Task RequestScreenAsync(string screenId, string? parameter, bool templateCacheMiss, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Screens are loaded over HTTP.");

    /// <inheritdoc />
    public Task<TemplateFetchResult> FetchTemplateAsync(string hash, string? ifNoneMatch, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Templates are fetched over HTTP.");

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        _restartCts?.Cancel();
        var connection = _connection;
        if (connection is not null && connection.State != HubConnectionState.Disconnected)
        {
            await connection.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        _restartCts?.Cancel();
        var connection = _connection;
        _connection = null;
        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops reconnecting and disposes the connection in the background (synchronous containers, e.g. <c>MauiApp.Dispose()</c>;
    /// blocking on the hub's asynchronous shutdown from the UI thread could deadlock).
    /// </summary>
    public void Dispose() => _ = DisposeAsync().AsTask();

    private HubConnection CreateConnection()
    {
        var url = _options.BuildEndpoint(XamlRConstants.HubPath);
        var connection = new HubConnectionBuilder()
            .WithUrl(url, http =>
            {
                http.AccessTokenProvider = GetTokenAsync;

                // These headers are read on every (re)connect, so a renewed ticket is used without rebuilding the connection.
                _headers = http.Headers;
                ApplyTicketHeader(_tickets.Current);
                if (_options.HttpMessageHandlerFactory is { } factory)
                {
                    http.HttpMessageHandlerFactory = _ => factory();
                }
                else if (_options.ServerCertificateValidator is { } validator)
                {
                    http.HttpMessageHandlerFactory = inner =>
                    {
                        if (inner is HttpClientHandler handler)
                        {
                            handler.ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) => validator(certificate, chain, errors);
                        }

                        return inner;
                    };
                    http.WebSocketConfiguration = socket =>
                    {
                        try
                        {
                            socket.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                                validator(ToCertificate2(certificate), chain, errors);
                        }
                        catch (PlatformNotSupportedException)
                        {
                            // The platform's WebSocket cannot validate certificates itself; the HTTP negotiation is still pinned.
                        }
                    };
                }
            })
            .WithAutomaticReconnect(new ForeverRetryPolicy(_options.ReconnectDelays))
            .AddJsonProtocol(json => json.PayloadSerializerOptions.TypeInfoResolverChain.Insert(0, SignalRJsonContext.Default))
            .Build();

        connection.On<string>(XamlRConstants.HubMethods.Receive, OnReceive);
        connection.Reconnecting += error =>
        {
            _logger.LogWarning(error, "XamlR hub connection lost; reconnecting.");
            return Task.CompletedTask;
        };
        connection.Reconnected += _ =>
        {
            _logger.LogInformation("XamlR hub reconnected.");
            Reconnected?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        };
        connection.Closed += OnClosedAsync;
        return connection;
    }

    private void ApplyTicketHeader(string? ticket)
    {
        if (_headers is not { } headers)
        {
            return;
        }

        lock (headers)
        {
            if (string.IsNullOrEmpty(ticket))
            {
                headers.Remove(XamlRConstants.TicketHeader);
            }
            else
            {
                headers[XamlRConstants.TicketHeader] = ticket;
            }
        }
    }

    private void OnReceive(string payload)
    {
        if (!string.IsNullOrEmpty(payload) && !_incoming.Writer.TryWrite(payload))
        {
            _logger.LogWarning("XamlR incoming channel rejected a hub push.");
        }
    }

    private Task OnClosedAsync(Exception? error)
    {
        if (_stopping)
        {
            return Task.CompletedTask;
        }

        // Automatic reconnect gave up or the server closed the connection: keep trying in the background.
        _logger.LogWarning(error, "XamlR hub connection closed; restarting.");
        _restartCts?.Cancel();
        var cts = new CancellationTokenSource();
        _restartCts = cts;
        _ = RestartLoopAsync(cts.Token);
        return Task.CompletedTask;
    }

    private async Task RestartLoopAsync(CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested && !_stopping)
        {
            var delay = ForeverRetryPolicy.DelayFor(_options.ReconnectDelays, attempt++);
            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                await StartAsync(cancellationToken).ConfigureAwait(false);
                Reconnected?.Invoke(this, EventArgs.Empty);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (TransportException ex)
            {
                _logger.LogDebug(ex, "XamlR hub restart attempt {Attempt} failed.", attempt);
            }
        }
    }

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
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "XamlR access token provider failed; connecting without a token.");
            return null;
        }
    }

    private static X509Certificate2? ToCertificate2(X509Certificate? certificate) => certificate switch
    {
        null => null,
        X509Certificate2 c2 => c2,
        _ => X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()),
    };

    private sealed class ForeverRetryPolicy(IList<TimeSpan> delays) : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext) => DelayFor(delays, (int)Math.Min(retryContext.PreviousRetryCount, int.MaxValue));

        public static TimeSpan DelayFor(IList<TimeSpan> delays, int attempt)
        {
            if (delays.Count == 0)
            {
                return TimeSpan.FromSeconds(5);
            }

            return delays[Math.Min(attempt, delays.Count - 1)];
        }
    }
}

/// <summary>Source-generated JSON metadata for hub payloads (all payloads are strings), so SignalR stays AOT-safe.</summary>
[JsonSerializable(typeof(string))]
internal sealed partial class SignalRJsonContext : JsonSerializerContext
{
}
