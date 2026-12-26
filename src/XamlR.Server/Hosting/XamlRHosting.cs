using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using XamlR.Protocol;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Server.Internal;

/// <summary>Registered by <c>AddXamlR()</c>.</summary>
internal sealed class XamlRMarker;

/// <summary>Registered by <c>AddInteractiveServer()</c>.</summary>
internal sealed class InteractiveServerMarker;

/// <summary>Registered by <c>AddInteractiveClient()</c>.</summary>
internal sealed class InteractiveClientMarker;

/// <summary>
/// SignalR hub at <c>{prefix}/hub</c>. Every argument and return value is a JSON string produced by
/// <see cref="ProtocolSerializer"/>. A connection joins the group of its session on hello, event or resume, so
/// pushes reach the session's current connection.
/// </summary>
internal sealed class XamlRHub(XamlREngine engine, ConnectionTracker tracker, XamlRRateLimiter limiter, XamlRTicketIssuer tickets, IServiceProvider services, ILogger<XamlRHub> logger) : Hub
{
    public static string GroupName(string sessionId) => "tn:" + sessionId;

    public async Task<string> Hello(string payload)
    {
        if (!TryRead(payload, out ClientHello? hello, out var error))
        {
            return error;
        }

        if (!limiter.TryAcquireHelloRequest(RemoteKey()))
        {
            return RateLimited(null);
        }

        var result = await GuardAsync(() => engine.HelloAsync(hello, User, Context.ConnectionAborted), null).ConfigureAwait(false);
        await BindAsync(result.BoundSessionId).ConfigureAwait(false);
        return await SerializeAsync(result.Messages, null, null).ConfigureAwait(false);
    }

    public async Task<string> Event(string payload)
    {
        if (!TryRead(payload, out ClientEvent? e, out var error))
        {
            return error;
        }

        // The session id in the payload is chosen by the client, so the per-address limit is checked first.
        if (!limiter.TryAcquireSessionRequest(RemoteKey(), string.IsNullOrEmpty(e.SessionId) ? Context.ConnectionId : e.SessionId))
        {
            return RateLimited(e.EventId);
        }

        var result = await GuardAsync(() => engine.EventAsync(e, User, services, Context.ConnectionAborted), e).ConfigureAwait(false);
        await BindAsync(result.BoundSessionId).ConfigureAwait(false);
        HttpEndpoints.StampExpiredSession(result.Messages, e.SessionId);
        return await SerializeAsync(result.Messages, e.ScreenId, e).ConfigureAwait(false);
    }

    public async Task<string> Resume(string payload)
    {
        if (!TryRead(payload, out Resume? resume, out var error))
        {
            return error;
        }

        // Resume re-renders the current screen, so it is limited like hello, per remote address.
        if (!limiter.TryAcquireHelloRequest(RemoteKey()))
        {
            return RateLimited(null);
        }

        var result = await GuardAsync(() => engine.ResumeAsync(resume, User, services, Context.ConnectionAborted), null).ConfigureAwait(false);
        await BindAsync(result.BoundSessionId).ConfigureAwait(false);
        return await SerializeAsync(result.Messages, resume.ScreenId, null).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs an engine call. A <see cref="SessionConcurrencyException"/> from the session store (another node changed the session)
    /// becomes <c>stale_rev</c>, so the client reloads its screen from the current state instead of silently losing the change.
    /// </summary>
    private async Task<EngineResult> GuardAsync(Func<Task<EngineResult>> call, ClientEvent? clientEvent)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (SessionConcurrencyException ex)
        {
            logger.LogWarning(ex, "A session save conflicted with a concurrent change; the client is told to reload.");
            return new EngineResult([SessionConflict.Error(clientEvent)]);
        }
    }

    /// <summary>Applies the response hooks (no status codes over the hub) and serializes the batch.</summary>
    private async Task<string> SerializeAsync(IReadOnlyList<ServerMessage> messages, string? screenId, ClientEvent? clientEvent)
    {
        var (_, mapped) = await ResponseMapper.MapAsync(messages, Context.GetHttpContext(), User, services, screenId, clientEvent).ConfigureAwait(false);

        // Hub equivalent of HTTP ticket renewal/rejection: a connection keeps the ticket it was opened with, so the response
        // carries a SetTicket when that ticket is unusable or past half its lifetime (once per connection).
        if (!mapped.OfType<SetTicket>().Any()
            && await tickets.FindSchemeAsync().ConfigureAwait(false) is { } scheme
            && tickets.ForConnection(Context.Items, Context.GetHttpContext()?.Request.Headers[XamlRConstants.TicketHeader].ToString(), User, scheme) is { } update)
        {
            mapped = [update, .. mapped];
        }

        return ProtocolSerializer.SerializeBatch(mapped);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        tracker.Unbind(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    private ClaimsPrincipal User => Context.User ?? new ClaimsPrincipal(new ClaimsIdentity());

    private string RemoteKey() => Context.GetHttpContext()?.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private async Task BindAsync(string? sessionId)
    {
        if (sessionId is null)
        {
            return;
        }

        var previous = tracker.Bind(Context.ConnectionId, sessionId);
        if (string.Equals(previous, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        if (previous is not null)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(previous)).ConfigureAwait(false);
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(sessionId)).ConfigureAwait(false);
    }

    private bool TryRead<T>(string? payload, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? message, out string error)
        where T : ClientMessage
    {
        message = null;
        error = string.Empty;
        if (payload is not null && ProtocolSerializer.TryDeserializeClientMessage(payload, out var parsed, out _) && parsed is T typed)
        {
            message = typed;
            return true;
        }

        logger.LogWarning("Hub received an unreadable {Type} payload.", typeof(T).Name);
        error = ProtocolSerializer.SerializeBatch([ViewCompiler.CreateError(ErrorCodes.BadRequest, $"Expected a '{typeof(T).Name}' message.")]);
        return false;
    }

    private static string RateLimited(string? eventId) =>
        ProtocolSerializer.SerializeBatch([ViewCompiler.CreateError(ErrorCodes.RateLimited, "Too many requests; retry later.", eventId: eventId)]);
}

/// <summary>The protocol HTTP endpoints: <c>hello</c>, <c>screen/{**id}</c>, <c>event</c>, <c>replay</c>, <c>sources</c>, <c>template/{hash}</c>, <c>data/{**id}</c> and <c>upload/{**id}</c>.</summary>
internal static class HttpEndpoints
{
    public static void Map(IEndpointRouteBuilder group)
    {
        group.MapPost("/" + XamlRConstants.HelloPath, (RequestDelegate)HelloAsync);
        group.MapGet("/" + XamlRConstants.ScreenPath + "/{**id}", (RequestDelegate)ScreenAsync);
        group.MapPost("/" + XamlRConstants.EventPath, (RequestDelegate)EventAsync);
        group.MapPost("/" + XamlRConstants.ReplayPath, (RequestDelegate)ReplayAsync);
        group.MapPost("/" + XamlRConstants.SourcesPath, (RequestDelegate)SourcesAsync);
        group.MapGet("/" + XamlRConstants.TemplatePath + "/{hash}", (RequestDelegate)TemplateAsync);
        group.MapGet("/" + XamlRConstants.DataPath + "/{**id}", (RequestDelegate)DataAsync);
        group.MapPost("/" + XamlRConstants.UploadPath + "/{**id}", (RequestDelegate)UploadAsync);
    }

    /// <summary><c>POST upload/{**screenId}?key=&amp;handler=</c>: multipart upload to a handler declared by the current screen (ARCHITECTURE §19).</summary>
    private static async Task UploadAsync(HttpContext http)
    {
        var screenId = http.Request.RouteValues["id"] as string ?? string.Empty;
        var (status, messages) = await http.RequestServices.GetRequiredService<UploadProcessor>().UploadAsync(http, screenId).ConfigureAwait(false);
        var (mappedStatus, mapped) = await ResponseMapper.MapAsync(messages, http, http.User, http.RequestServices, screenId, null).ConfigureAwait(false);
        await WriteAsync(http, status != StatusCodes.Status200OK ? status : mappedStatus, mapped).ConfigureAwait(false);
    }

    public static async Task WriteAsync(HttpContext http, int status, IReadOnlyList<ServerMessage> messages)
    {
        http.Response.StatusCode = status;
        http.Response.Headers.CacheControl = "no-store";

        // A renewed (sliding expiration) or rejected XamlR Ticket is prepended to the response, unless a sign-in/out already added one.
        if (http.Items[XamlRTicketHandler.OutgoingItemKey] is SetTicket outgoing && !messages.OfType<SetTicket>().Any())
        {
            messages = [outgoing, .. messages];
        }

        StampExpiredSession(messages, http.Request.Headers[XamlRConstants.SessionHeader].ToString());

        await WriteBytesAsync(http, ProtocolSerializer.SerializeBatchToUtf8Bytes(messages)).ConfigureAwait(false);
    }

    /// <summary>Stamps <c>session_expired</c> errors with the session id, so a client that already switched sessions can ignore them.</summary>
    public static void StampExpiredSession(IReadOnlyList<ServerMessage> messages, string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        foreach (var error in messages.OfType<ErrorMessage>())
        {
            if (error.Code == ErrorCodes.SessionExpired)
            {
                error.SessionId ??= sessionId;
            }
        }
    }

    /// <summary>Writes JSON, compressed with brotli/gzip only when <see cref="XamlROptions.EnableResponseCompression"/> is on.</summary>
    private static async Task WriteBytesAsync(HttpContext http, byte[] bytes)
    {
        http.Response.ContentType = XamlRConstants.JsonMediaType;
        var options = http.RequestServices.GetService<IOptions<XamlROptions>>()?.Value;
        var accept = http.Request.Headers.AcceptEncoding.ToString();
        if (options?.EnableResponseCompression == true && bytes.Length > 512)
        {
            Stream? compressor = null;
            if (accept.Contains("br", StringComparison.OrdinalIgnoreCase))
            {
                http.Response.Headers.ContentEncoding = "br";
                compressor = new System.IO.Compression.BrotliStream(http.Response.Body, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true);
            }
            else if (accept.Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                http.Response.Headers.ContentEncoding = "gzip";
                compressor = new System.IO.Compression.GZipStream(http.Response.Body, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true);
            }

            http.Response.Headers.Vary = "Accept-Encoding";
            if (compressor is not null)
            {
                await using (compressor.ConfigureAwait(false))
                {
                    await compressor.WriteAsync(bytes, http.RequestAborted).ConfigureAwait(false);
                }

                return;
            }
        }

        await http.Response.Body.WriteAsync(bytes, http.RequestAborted).ConfigureAwait(false);
    }

    /// <summary><c>GET template/{hash}</c>: immutable sanitized template content (ARCHITECTURE §10).</summary>
    private static async Task TemplateAsync(HttpContext http)
    {
        var hash = http.Request.RouteValues["hash"] as string;
        var sessionId = http.Request.Headers[XamlRConstants.SessionHeader].ToString();
        if (!await Engine(http).IsValidSessionAsync(sessionId, http.User, http.RequestAborted).ConfigureAwait(false))
        {
            await WriteAsync(http, StatusCodes.Status401Unauthorized, [ViewCompiler.CreateError(ErrorCodes.SessionExpired, "A valid session is required.")]).ConfigureAwait(false);
            return;
        }

        var content = TemplateHash.IsValid(hash) ? http.RequestServices.GetRequiredService<TemplateContentCache>().Get(hash!) : null;
        if (content is null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var etag = "\"" + content.Hash + "\"";
        http.Response.Headers.ETag = etag;
        // Gated per session (above), so shared caches must not store it; the content itself never changes for a hash.
        http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        if (http.Request.Headers.IfNoneMatch.Any(v => v is not null && v.Split(',').Any(t => t.Trim() == etag || t.Trim() == "*")))
        {
            http.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        http.Response.StatusCode = StatusCodes.Status200OK;
        await WriteBytesAsync(http, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(content, XamlRJsonContext.Default.TemplateContent)).ConfigureAwait(false);
    }

    private static async Task HelloAsync(HttpContext http)
    {
        var (hello, status, error) = await ReadAsync<ClientHello>(http).ConfigureAwait(false);
        if (hello is null)
        {
            await WriteAsync(http, status, [ViewCompiler.CreateError(status == StatusCodes.Status413PayloadTooLarge ? ErrorCodes.PayloadTooLarge : ErrorCodes.BadRequest, error)]).ConfigureAwait(false);
            return;
        }

        var result = await Engine(http).HelloAsync(hello, http.User, http.RequestAborted).ConfigureAwait(false);
        await WriteMappedAsync(http, result.Messages, null, null).ConfigureAwait(false);
    }

    /// <summary>Writes an engine result with its HTTP status (401/403 for authorization) after applying the response hooks.</summary>
    private static async Task WriteMappedAsync(HttpContext http, IReadOnlyList<ServerMessage> messages, string? screenId, ClientEvent? clientEvent)
    {
        var (status, mapped) = await ResponseMapper.MapAsync(messages, http, http.User, http.RequestServices, screenId, clientEvent).ConfigureAwait(false);
        await WriteAsync(http, status, mapped).ConfigureAwait(false);
    }

    /// <summary><c>GET data/{**screenId}?key=…&amp;param=…</c>: reloads a data source declared by the current screen.</summary>
    private static async Task DataAsync(HttpContext http)
    {
        var screenId = http.Request.RouteValues["id"] as string ?? string.Empty;
        var key = http.Request.Query[XamlRConstants.DataKeyQueryKey].ToString();
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in http.Request.Query)
        {
            if (!string.Equals(name, XamlRConstants.DataKeyQueryKey, StringComparison.Ordinal) && !StringValues.IsNullOrEmpty(value))
            {
                query[name] = value.ToString();
            }
        }

        var sessionId = http.Request.Headers[XamlRConstants.SessionHeader].ToString();
        var result = await Engine(http).LoadDataAsync(sessionId, screenId, key, query, http.User, http.RequestAborted).ConfigureAwait(false);
        await WriteMappedAsync(http, result.Messages, screenId, null).ConfigureAwait(false);
    }

    private static async Task ScreenAsync(HttpContext http)
    {
        var id = http.Request.RouteValues["id"] as string ?? string.Empty;
        var parameter = http.Request.Query[XamlRConstants.ScreenParameterQueryKey];
        var sessionId = http.Request.Headers[XamlRConstants.SessionHeader].ToString();
        var result = await Engine(http).GetScreenAsync(
            sessionId,
            id,
            StringValues.IsNullOrEmpty(parameter) ? null : parameter.ToString(),
            http.User,
            http.RequestServices,
            http.RequestAborted,
            string.Equals(http.Request.Headers[XamlRConstants.TemplateCacheHeader].ToString(), "miss", StringComparison.OrdinalIgnoreCase),
            http.Request.Headers[XamlRConstants.HaveHeader].ToString()).ConfigureAwait(false);
        await WriteMappedAsync(http, result.Messages, id, null).ConfigureAwait(false);
    }

    private static async Task EventAsync(HttpContext http)
    {
        var (e, status, error) = await ReadAsync<ClientEvent>(http).ConfigureAwait(false);
        if (e is null)
        {
            await WriteAsync(http, status, [ViewCompiler.CreateError(status == StatusCodes.Status413PayloadTooLarge ? ErrorCodes.PayloadTooLarge : ErrorCodes.BadRequest, error)]).ConfigureAwait(false);
            return;
        }

        var header = http.Request.Headers[XamlRConstants.SessionHeader].ToString();
        if (header.Length > 0 && !string.Equals(header, e.SessionId, StringComparison.Ordinal))
        {
            await WriteAsync(http, StatusCodes.Status200OK, [ViewCompiler.CreateError(ErrorCodes.BadRequest, "Session header and body disagree.", e.ScreenId, e.EventId)]).ConfigureAwait(false);
            return;
        }

        var result = await Engine(http).EventAsync(e, http.User, http.RequestServices, http.RequestAborted).ConfigureAwait(false);
        await WriteMappedAsync(http, result.Messages, e.ScreenId, e).ConfigureAwait(false);
    }

    private static async Task ReplayAsync(HttpContext http)
    {
        var (replay, status, error) = await ReadAsync<ClientReplay>(http).ConfigureAwait(false);
        if (replay is null)
        {
            await WriteAsync(http, status, [ViewCompiler.CreateError(status == StatusCodes.Status413PayloadTooLarge ? ErrorCodes.PayloadTooLarge : ErrorCodes.BadRequest, error)]).ConfigureAwait(false);
            return;
        }

        var header = http.Request.Headers[XamlRConstants.SessionHeader].ToString();
        if (header.Length > 0 && !string.Equals(header, replay.SessionId, StringComparison.Ordinal))
        {
            await WriteAsync(http, StatusCodes.Status200OK, [ViewCompiler.CreateError(ErrorCodes.BadRequest, "Session header and body disagree.")]).ConfigureAwait(false);
            return;
        }

        var result = await Engine(http).ReplayAsync(replay, http.User, http.RequestServices, http.RequestAborted).ConfigureAwait(false);
        await WriteMappedAsync(http, result.Messages, null, null).ConfigureAwait(false);
    }

    /// <summary><c>POST sources</c>: the newest values of shared data sources, many at once (ARCHITECTURE §28).</summary>
    private static async Task SourcesAsync(HttpContext http)
    {
        var (sources, status, error) = await ReadAsync<ClientSources>(http).ConfigureAwait(false);
        if (sources is null)
        {
            await WriteAsync(http, status, [ViewCompiler.CreateError(status == StatusCodes.Status413PayloadTooLarge ? ErrorCodes.PayloadTooLarge : ErrorCodes.BadRequest, error)]).ConfigureAwait(false);
            return;
        }

        var result = await Engine(http).LoadSourcesAsync(sources, http.User, http.RequestServices, http.RequestAborted).ConfigureAwait(false);
        await WriteMappedAsync(http, result.Messages, null, null).ConfigureAwait(false);
    }

    private static XamlREngine Engine(HttpContext http) => http.RequestServices.GetRequiredService<XamlREngine>();

    private static async Task<(T? Message, int Status, string Error)> ReadAsync<T>(HttpContext http)
        where T : ClientMessage
    {
        var limit = http.RequestServices.GetRequiredService<IOptions<XamlROptions>>().Value.MaxRequestBodyBytes;
        if (http.Request.ContentLength > limit)
        {
            return (null, StatusCodes.Status413PayloadTooLarge, "The request body is too large.");
        }

        byte[] body;
        try
        {
            using var stream = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (stream.Length + read > limit)
                {
                    return (null, StatusCodes.Status413PayloadTooLarge, "The request body is too large.");
                }

                stream.Write(buffer, 0, read);
            }

            body = stream.ToArray();
        }
        catch (BadHttpRequestException ex)
        {
            return (null, ex.StatusCode == StatusCodes.Status413PayloadTooLarge ? ex.StatusCode : StatusCodes.Status400BadRequest, "The request body could not be read.");
        }

        if (!ProtocolSerializer.TryDeserializeClientMessage(body, limit, out var message, out _) || message is not T typed)
        {
            return (null, StatusCodes.Status400BadRequest, $"Expected a '{typeof(T).Name}' message.");
        }

        return (typed, StatusCodes.Status200OK, string.Empty);
    }
}

/// <summary>
/// <c>UseXamlR()</c> middleware for requests under the XamlR prefix: HTTPS requirement, XamlR Ticket authentication,
/// authentication requirement, protocol version header, rate limiting, request size limit and <c>stale_rev</c> on session conflicts.
/// </summary>
internal sealed class XamlRMiddleware(RequestDelegate next, IOptions<XamlROptions> options, XamlRRateLimiter limiter, ILogger<XamlRMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext http)
    {
        var o = options.Value;
        if (!http.Request.Path.StartsWithSegments(XamlRPaths.Normalize(o.PathPrefix), out var rest))
        {
            await next(http).ConfigureAwait(false);
            return;
        }

        if (o.RequireHttps && !http.Request.IsHttps)
        {
            await HttpEndpoints.WriteAsync(http, StatusCodes.Status400BadRequest, [ViewCompiler.CreateError(ErrorCodes.BadRequest, "HTTPS required")]).ConfigureAwait(false);
            return;
        }

        await AuthenticateTicketAsync(http).ConfigureAwait(false);

        // The management API (admin/…) always has its own endpoint policy, possibly with a non-default scheme that has not
        // authenticated the request yet at this point; endpoint authorization decides there.
        if (o.RequireAuthenticatedUser && http.User.Identity?.IsAuthenticated != true && !rest.StartsWithSegments("/admin"))
        {
            var (status, messages) = await ResponseMapper.MapAsync(
                [ViewCompiler.CreateError(ErrorCodes.Unauthorized, "Authentication is required.")], http, http.User, http.RequestServices, null, null).ConfigureAwait(false);
            await HttpEndpoints.WriteAsync(http, status, messages).ConfigureAwait(false);
            return;
        }

        if (rest.StartsWithSegments("/" + XamlRConstants.HubPath))
        {
            await next(http).ConfigureAwait(false);
            return;
        }

        var version = http.Request.Headers[XamlRConstants.ProtocolHeader];
        if (!StringValues.IsNullOrEmpty(version) && !ProtocolVersion.IsSupported(version.ToString()))
        {
            logger.LogWarning("Rejected request with unsupported protocol version '{Version}'.", version.ToString());
            await HttpEndpoints.WriteAsync(http, StatusCodes.Status200OK, [ViewCompiler.CreateError(ErrorCodes.ProtocolMismatch, $"Protocol version '{version}' is not supported; the server speaks {ProtocolVersion.Current}.")]).ConfigureAwait(false);
            return;
        }

        if (!rest.StartsWithSegments("/admin"))
        {
            // Every protocol request counts against the per-address limit: the session header is chosen by the client, so a
            // per-session limit alone is bypassed by rotating it. Events, replays, data loads, source loads and uploads also count
            // against a per-session limit; hello against its own per-address limit. The management API is not limited here.
            var remote = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            bool allowed;
            if (rest.Equals("/" + XamlRConstants.EventPath, StringComparison.Ordinal) || rest.Equals("/" + XamlRConstants.ReplayPath, StringComparison.Ordinal) || rest.StartsWithSegments("/" + XamlRConstants.DataPath) || rest.Equals("/" + XamlRConstants.SourcesPath, StringComparison.Ordinal) || rest.StartsWithSegments("/" + XamlRConstants.UploadPath))
            {
                allowed = limiter.TryAcquireSessionRequest(remote, http.Request.Headers[XamlRConstants.SessionHeader].ToString());
            }
            else if (rest.Equals("/" + XamlRConstants.HelloPath, StringComparison.Ordinal))
            {
                allowed = limiter.TryAcquireHelloRequest(remote);
            }
            else
            {
                // screen/{id}, template/{hash} and anything else under the prefix.
                allowed = limiter.TryAcquireAddress(remote);
            }

            if (!allowed)
            {
                http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(o.RateLimit.Window.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await HttpEndpoints.WriteAsync(http, StatusCodes.Status429TooManyRequests, [ViewCompiler.CreateError(ErrorCodes.RateLimited, "Too many requests; retry later.")]).ConfigureAwait(false);
                return;
            }
        }

        var sizeFeature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            // Management bodies carry whole templates (XAML up to 512 KiB by default); their handlers check the size themselves.
            sizeFeature.MaxRequestBodySize = rest.StartsWithSegments("/admin")
                ? 4 * 1024 * 1024
                : rest.StartsWithSegments("/" + XamlRConstants.UploadPath)
                    ? Math.Max(o.MaxRequestBodyBytes, http.RequestServices.GetRequiredService<UploadProcessor>().MaxRequestBytes)
                    : o.MaxRequestBodyBytes;
        }

        try
        {
            await next(http).ConfigureAwait(false);
        }
        catch (SessionConcurrencyException ex) when (!http.Response.HasStarted)
        {
            // Another node changed the session between load and save (distributed session store). Reported as stale_rev, not a 500.
            logger.LogWarning(ex, "A session save conflicted with a concurrent change; the client is told to reload.");
            await HttpEndpoints.WriteAsync(http, StatusCodes.Status200OK, [SessionConflict.Error(null)]).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Authenticates XamlR requests that carry a <c>XamlR-Ticket</c> header with the XamlR Ticket scheme even when it is not the
    /// default scheme (e.g. JWT for the app's own API, tickets for screens), as a policy listing several schemes would.
    /// </summary>
    private static async Task AuthenticateTicketAsync(HttpContext http)
    {
        if (http.User.Identity?.IsAuthenticated == true || !http.Request.Headers.ContainsKey(XamlRConstants.TicketHeader))
        {
            return;
        }

        if (http.RequestServices.GetService<XamlRTicketIssuer>() is not { } issuer || await issuer.FindSchemeAsync().ConfigureAwait(false) is not { } scheme)
        {
            return;
        }

        var result = await http.AuthenticateAsync(scheme).ConfigureAwait(false);
        if (result.Succeeded && result.Principal is { } principal)
        {
            http.User = principal;
            http.Features.Set<IAuthenticateResultFeature>(new XamlRAuthenticateResultFeature(result));
        }
    }
}

/// <summary>The error returned for a <see cref="SessionConcurrencyException"/>: <c>stale_rev</c>, so the client reloads its screen.</summary>
internal static class SessionConflict
{
    public static ErrorMessage Error(ClientEvent? clientEvent) => ViewCompiler.CreateError(
        ErrorCodes.StaleRevision,
        "The session was changed by another request; the screen is reloaded.",
        clientEvent?.ScreenId,
        clientEvent?.EventId);
}

/// <summary>Path helpers.</summary>
internal static class XamlRPaths
{
    public static PathString Normalize(string? prefix)
    {
        var value = string.IsNullOrWhiteSpace(prefix) ? XamlRConstants.DefaultPathPrefix : prefix.Trim();
        if (!value.StartsWith('/'))
        {
            value = "/" + value;
        }

        return new PathString(value.TrimEnd('/'));
    }
}
