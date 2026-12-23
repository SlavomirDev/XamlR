using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XamlR.Protocol;
using XamlR.Protocol.Authoring;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;
using XamlR.Protocol.Serialization;
using XamlR.Server.Storage;

namespace XamlR.Server.Internal;

/// <summary>Result of an engine operation: the response batch and the session a hub connection should be bound to.</summary>
internal sealed record EngineResult(IReadOnlyList<ServerMessage> Messages, string? BoundSessionId = null);

/// <summary>
/// The transport-independent XamlR pipeline shared by the HTTP endpoints, the hub and push responders:
/// sessions, revisions, stale-rev rejection, idempotency, variant and render-mode selection, authorization.
/// </summary>
internal sealed class XamlREngine(
    ScreenRegistry registry,
    SessionManager sessions,
    ViewCompiler compiler,
    ScreenActivator activator,
    ConnectionTracker connections,
    HubPushSender hubSender,
    XamlRMetrics metrics,
    StoredScreenCache stored,
    DataSourceLoader dataLoader,
    IXamlTemplateEngine templates,
    IHttpContextAccessor httpContextAccessor,
    IResourcePackProvider resources,
    IOptions<XamlROptions> options,
    ILogger<XamlREngine> logger,
    ScreenFileCatalog files,
    ControlManifestRegistry controls,
    GlobalActionRegistry globalActions,
    XamlRTicketIssuer tickets)
{
    private const int MaxListEntries = 256;
    private const int MaxEntryLength = 128;

    public async Task<EngineResult> HelloAsync(ClientHello hello, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        using var activity = XamlRDiagnostics.ActivitySource.StartActivity("XamlR.Hello");
        await stored.RefreshIfStaleAsync(cancellationToken).ConfigureAwait(false);
        if (!ProtocolVersion.IsSupported(hello.ProtocolVersion))
        {
            logger.LogWarning("Rejected hello with unsupported protocol version '{Version}'.", hello.ProtocolVersion);
            return Fail(ErrorCodes.ProtocolMismatch, $"Protocol version '{hello.ProtocolVersion}' is not supported; the server speaks {ProtocolVersion.Current}.");
        }

        if (user.Identity?.IsAuthenticated == true && SessionManager.GetUserKey(user) is null)
        {
            logger.LogWarning("Rejected hello: the authenticated principal has no NameIdentifier, 'sub' or name claim, so no session can be bound to it.");
            return Fail(ErrorCodes.Unauthorized, "The signed-in identity has no user id.");
        }

        var client = Normalize(hello);

        // Control descriptors are sent once per app; afterwards the hash suffices while this process still has them.
        var controlsHash = hello.Controls is { Count: > 0 } ? ControlsHash.Of(hello.Controls) : Truncate(hello.ControlsHash);
        if (client.Controls.Count > 0)
        {
            controls.Remember(controlsHash!, client.Controls);
        }
        else if (controlsHash is not null)
        {
            if (controls.Recall(controlsHash, client.SupportedControls) is { } known)
            {
                client.Controls = known;
            }
            else
            {
                return new EngineResult([new HelloAck { ProtocolVersion = ProtocolVersion.Current, ControlsWanted = true }]);
            }
        }

        controls.Learn(client.Controls);
        var announced = (hello.CachedTemplateHashes ?? []).Where(TemplateHash.IsValid).Distinct(StringComparer.Ordinal).Take(TemplateHash.MaxAnnouncedHashes).ToList();
        var limit = options.Value.KnownTemplateHashLimit;
        if (!string.IsNullOrEmpty(hello.SessionId))
        {
            var (found, accepted) = await sessions.RunLockedAsync(hello.SessionId, slide: true, lease =>
            {
                if (SessionManager.CheckUser(lease.Session, user) != SessionUserCheck.Ok)
                {
                    return Task.FromResult(false);
                }

                lease.Session.Client = client;
                lease.AnnounceTemplates(announced, limit);
                activator.Touch(lease.Session.Id);
                return Task.FromResult(true);
            }, cancellationToken).ConfigureAwait(false);

            if (found && accepted)
            {
                return new EngineResult(HelloResponse(hello.SessionId, client, user, controlsHash), hello.SessionId);
            }
        }

        var data = new SessionData { UserKey = SessionManager.GetUserKey(user), Client = client };
        new SessionLease(data).AnnounceTemplates(announced, limit);
        var session = await sessions.CreateAsync(data, cancellationToken).ConfigureAwait(false);
        activator.Touch(session.Id);
        metrics.SessionsCreated.Add(1);
        logger.LogInformation("Session created (platform {Platform}, app {AppVersion}).", client.Platform, client.AppVersion);
        return new EngineResult(HelloResponse(session.Id, client, user, controlsHash), session.Id);
    }

    /// <summary>Evaluates the app-version rules (ARCHITECTURE §6) for a client.</summary>
    public (AppCompatibility Compatibility, XamlRAppVersionRule Rule) EvaluateCompatibility(ClientHello client)
    {
        var global = options.Value.Compatibility;
        global.Platforms.TryGetValue(client.Platform ?? string.Empty, out var platform);
        var rule = new XamlRAppVersionRule
        {
            MinAppVersion = platform?.MinAppVersion ?? global.MinAppVersion,
            LatestAppVersion = platform?.LatestAppVersion ?? global.LatestAppVersion,
            UpdateUrl = platform?.UpdateUrl ?? global.UpdateUrl,
            Message = platform?.Message ?? global.Message,
        };
        if (!ProtocolVersion.TryParse(client.AppVersion, out var app))
        {
            app = new Version(0, 0, 0);
        }

        if (rule.MinAppVersion is not null && ProtocolVersion.TryParse(rule.MinAppVersion, out var min) && app < min)
        {
            return (AppCompatibility.UpdateRequired, rule);
        }

        if (rule.LatestAppVersion is not null && ProtocolVersion.TryParse(rule.LatestAppVersion, out var latest) && app < latest)
        {
            return (AppCompatibility.UpdateRecommended, rule);
        }

        return (AppCompatibility.Compatible, rule);
    }

    private List<ServerMessage> HelloResponse(string sessionId, ClientHello client, ClaimsPrincipal user, string? controlsHash)
    {
        var (compatibility, rule) = EvaluateCompatibility(client);
        var ack = CreateAck(sessionId, user);
        ack.ControlsHash = controlsHash;
        ack.Compatibility = compatibility;
        ack.MinAppVersion = rule.MinAppVersion;
        ack.LatestAppVersion = rule.LatestAppVersion;
        ack.UpdateUrl = rule.UpdateUrl;
        ack.Message = compatibility == AppCompatibility.Compatible ? null : rule.Message;
        ack.DialectVersion = XamlDialect.Satisfies(XamlDialect.Version, client.DialectVersion) ? XamlDialect.Version : client.DialectVersion ?? XamlDialect.Version;
        ack.RootScreen = options.Value.RootScreen;
        var response = new List<ServerMessage> { ack };
        if (resources.Current is { } pack && !string.Equals(pack.Version, client.ResourcePackVersion, StringComparison.Ordinal))
        {
            response.Add(pack);
        }

        return response;
    }

    /// <summary>Returns the <c>update_required</c> error when the session's app is below the minimum version.</summary>
    private IReadOnlyList<ServerMessage>? UpdateRequired(SessionData session, string? screenId, string? eventId = null)
    {
        var (compatibility, rule) = EvaluateCompatibility(session.Client);
        return compatibility == AppCompatibility.UpdateRequired
            ? Errors(ErrorCodes.UpdateRequired, rule.Message ?? "Please update the app to continue.", screenId, eventId)
            : null;
    }

    private bool ScreenExists(string screenId) =>
        ScreenRegistry.IsValidScreenId(screenId)
        && (registry.Contains(screenId) || (screenId != ScreenIds.ResourcePackKey && (stored.Find(screenId) is not null || files.Find(screenId) is not null)));

    public async Task<EngineResult> GetScreenAsync(string? sessionId, string screenId, string? parameter, ClaimsPrincipal user, IServiceProvider services, CancellationToken cancellationToken, bool templateCacheMiss = false, string? have = null)
    {
        if (string.IsNullOrEmpty(screenId) && options.Value.RootScreen is { Length: > 0 } root)
        {
            screenId = root;
        }

        await stored.RefreshIfStaleAsync(cancellationToken).ConfigureAwait(false);
        using var activity = XamlRDiagnostics.ActivitySource.StartActivity("XamlR.Screen");
        activity?.SetTag("xamlr.screen", screenId);
        if (string.IsNullOrEmpty(sessionId))
        {
            return Fail(ErrorCodes.SessionExpired, "Unknown session; say hello again.", screenId);
        }

        string? rotatedTo = null;
        var (found, messages) = await sessions.RunLockedAsync(sessionId, slide: true, async lease =>
        {
            if (WrongUser(lease.Session, user, screenId) is { } wrongUser)
            {
                return wrongUser;
            }

            activator.Touch(lease.Session.Id);
            if (UpdateRequired(lease.Session, screenId) is { } updateRequired)
            {
                return updateRequired;
            }

            if (!ScreenExists(screenId))
            {
                return Errors(ErrorCodes.NotFound, $"Screen '{screenId}' does not exist.", screenId);
            }

            lease.ForceFullTemplates = templateCacheMiss;
            lease.Have = templateCacheMiss ? null : SourceTags.Parse(have);
            lease.AuthChangeAllowed = true;
            var rendered = await RenderAsync(lease, screenId, parameter, user, services, cancellationToken).ConfigureAwait(false);
            RememberReturnScreen(lease.Session, rendered, screenId, parameter);

            // A screen may sign the user in while rendering (e.g. a magic link opened with a one-time token).
            (rendered, rotatedTo) = await ApplyAuthChangeAsync(lease, rendered, cancellationToken).ConfigureAwait(false);
            return rendered;
        }, cancellationToken).ConfigureAwait(false);

        if (!found)
        {
            activator.EvictSession(sessionId);
            return Fail(ErrorCodes.SessionExpired, "The session has expired; say hello again.", screenId);
        }

        if (rotatedTo is not null)
        {
            activator.EvictSession(sessionId);
        }

        return new EngineResult(messages, rotatedTo ?? sessionId);
    }

    public async Task<EngineResult> EventAsync(ClientEvent e, ClaimsPrincipal user, IServiceProvider services, CancellationToken cancellationToken)
    {
        using var activity = XamlRDiagnostics.ActivitySource.StartActivity("XamlR.Event");
        activity?.SetTag("xamlr.screen", e.ScreenId);
        activity?.SetTag("xamlr.action", e.Action);
        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try
        {
            if (string.IsNullOrEmpty(e.SessionId))
            {
                outcome = ErrorCodes.SessionExpired;
                return Fail(ErrorCodes.SessionExpired, "Unknown session; say hello again.", e.ScreenId, e.EventId);
            }

            if (string.IsNullOrWhiteSpace(e.Action) || e.Action.Length > MaxEntryLength
                || string.IsNullOrWhiteSpace(e.EventId) || e.EventId.Length > MaxEntryLength)
            {
                outcome = ErrorCodes.BadRequest;
                return Fail(ErrorCodes.BadRequest, "Event needs an action and an event id.", e.ScreenId, e.EventId);
            }

            if (IsClientAction(e.Action))
            {
                outcome = ErrorCodes.BadRequest;
                return Fail(ErrorCodes.BadRequest, $"Client-side action '{e.Action}' must not be sent to the server.", e.ScreenId, e.EventId);
            }

            string? rotatedTo = null;
            var (found, messages) = await sessions.RunLockedAsync(e.SessionId, slide: true, async lease =>
            {
                var session = lease.Session;
                if (WrongUser(session, user, e.ScreenId, e.EventId) is { } wrongUser)
                {
                    outcome = ((ErrorMessage)wrongUser[0]).Code;
                    return wrongUser;
                }

                activator.Touch(session.Id);
                if (UpdateRequired(session, e.ScreenId, e.EventId) is { } updateRequired)
                {
                    outcome = ErrorCodes.UpdateRequired;
                    return updateRequired;
                }

                var cached = session.RecentEvents.Find(r => string.Equals(r.EventId, e.EventId, StringComparison.Ordinal));
                if (cached is not null)
                {
                    outcome = "replayed";
                    metrics.Replays.Add(1);
                    return ProtocolSerializer.DeserializeBatch(cached.Response);
                }

                if (session.ScreenId is null || !string.Equals(e.ScreenId, session.ScreenId, StringComparison.Ordinal) || e.Rev < session.ScreenBaseRev)
                {
                    outcome = ErrorCodes.StaleRevision;
                    return Errors(ErrorCodes.StaleRevision, "The screen has changed; the event was not applied.", e.ScreenId, e.EventId);
                }

                lease.AuthChangeAllowed = true;
                var result = await HandleEventAsync(lease, e, user, services, cancellationToken).ConfigureAwait(false);
                RememberReturnScreen(session, result, session.ScreenId, session.ScreenParameter);
                (result, rotatedTo) = await ApplyAuthChangeAsync(lease, result, cancellationToken).ConfigureAwait(false);
                outcome = result.OfType<ErrorMessage>().FirstOrDefault()?.Code ?? "ok";

                // Failures that may succeed on retry (authorization after a new sign-in, server errors) are not cached for replay.
                if (outcome is not (ErrorCodes.Unauthorized or ErrorCodes.Forbidden or ErrorCodes.Internal))
                {
                    CacheEventResult(session, e.EventId, result);
                }

                return result;
            }, cancellationToken).ConfigureAwait(false);

            if (!found)
            {
                activator.EvictSession(e.SessionId);
                outcome = ErrorCodes.SessionExpired;
                return Fail(ErrorCodes.SessionExpired, "The session has expired; say hello again.", e.ScreenId, e.EventId);
            }

            if (rotatedTo is not null)
            {
                activator.EvictSession(e.SessionId);
            }

            return new EngineResult(messages, rotatedTo ?? (outcome is ErrorCodes.Unauthorized or ErrorCodes.Forbidden or ErrorCodes.SessionExpired ? null : e.SessionId));
        }
        finally
        {
            var tags = new TagList { { "xamlr.screen", e.ScreenId }, { "xamlr.action", e.Action }, { "xamlr.outcome", outcome } };
            metrics.Events.Add(1, tags);
            metrics.EventDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
            activity?.SetTag("xamlr.outcome", outcome);
        }
    }

    public async Task<EngineResult> ResumeAsync(Resume resume, ClaimsPrincipal user, IServiceProvider services, CancellationToken cancellationToken)
    {
        using var activity = XamlRDiagnostics.ActivitySource.StartActivity("XamlR.Resume");
        await stored.RefreshIfStaleAsync(cancellationToken).ConfigureAwait(false);
        var notResumed = new EngineResult([new ResumeAck { SessionId = resume.SessionId ?? string.Empty, Resumed = false }]);
        if (string.IsNullOrEmpty(resume.SessionId))
        {
            return notResumed;
        }

        var (found, messages) = await sessions.RunLockedAsync(resume.SessionId, slide: true, async lease =>
        {
            var session = lease.Session;
            if (SessionManager.CheckUser(session, user) != SessionUserCheck.Ok)
            {
                return null;
            }

            activator.Touch(session.Id);
            var list = new List<ServerMessage> { new ResumeAck { SessionId = session.Id, Rev = session.Rev, Resumed = true } };
            if (UpdateRequired(session, session.ScreenId) is { } updateRequired)
            {
                list.AddRange(updateRequired);
            }
            else if (session.ScreenId is { } screenId && ScreenExists(screenId))
            {
                list.AddRange(await RenderAsync(lease, screenId, session.ScreenParameter, user, services, cancellationToken).ConfigureAwait(false));
            }

            return list;
        }, cancellationToken).ConfigureAwait(false);

        if (!found || messages is null)
        {
            if (!found)
            {
                activator.EvictSession(resume.SessionId);
            }

            return notResumed;
        }

        logger.LogDebug("Session resumed at rev {Rev}.", resume.LastRev);
        return new EngineResult(messages, resume.SessionId);
    }

    /// <summary>
    /// <c>GET data/{screenId}?key=</c> (ARCHITECTURE §13): reloads one data source declared by the session's current screen;
    /// only the parameters the screen declared can be overridden by <paramref name="query"/>.
    /// </summary>
    public async Task<EngineResult> LoadDataAsync(string? sessionId, string screenId, string? key, IReadOnlyDictionary<string, string> query, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        using var activity = XamlRDiagnostics.ActivitySource.StartActivity("XamlR.Data");
        activity?.SetTag("xamlr.screen", screenId);
        activity?.SetTag("xamlr.data_key", key);
        if (string.IsNullOrEmpty(sessionId))
        {
            return Fail(ErrorCodes.SessionExpired, "Unknown session; say hello again.", screenId);
        }

        if (string.IsNullOrEmpty(key))
        {
            return Fail(ErrorCodes.BadRequest, "A data source key is required.", screenId);
        }

        var (found, messages) = await sessions.RunLockedAsync(sessionId, slide: true, async lease =>
        {
            var session = lease.Session;
            if (WrongUser(session, user, screenId) is { } wrongUser)
            {
                return wrongUser;
            }

            activator.Touch(session.Id);
            if (UpdateRequired(session, screenId) is { } updateRequired)
            {
                return updateRequired;
            }

            if (!string.Equals(session.ScreenId, screenId, StringComparison.Ordinal))
            {
                return Errors(ErrorCodes.StaleRevision, "The screen has changed; the data was not loaded.", screenId);
            }

            var reference = session.ScreenDataSources.Find(d => string.Equals(d.Key, key, StringComparison.Ordinal));
            if (reference is null)
            {
                return Errors(ErrorCodes.BadRequest, $"The screen does not declare data source '{key}'.", screenId);
            }

            var request = new DataLoadRequest(user, screenId, session.ScreenParameter, EmptyValues, httpContextAccessor.HttpContext, cancellationToken);
            var (value, outcome) = await dataLoader.LoadAsync(reference, request, query).ConfigureAwait(false);
            if (outcome != AuthOutcome.Allowed)
            {
                return Denied(outcome, screenId);
            }

            return [compiler.CompileUpdate(lease, screenId, new Dictionary<string, object?>(StringComparer.Ordinal) { [key] = value })];
        }, cancellationToken).ConfigureAwait(false);

        if (!found)
        {
            activator.EvictSession(sessionId);
            return Fail(ErrorCodes.SessionExpired, "The session has expired; say hello again.", screenId);
        }

        return new EngineResult(messages, sessionId);
    }

    private const int SourcesAtOnce = 6;

    /// <summary>
    /// <c>POST sources</c> (ARCHITECTURE §28): the latest values of shared sources, each identified by a XAML screen that declares it. The
    /// session's current screen does not change and the session is not locked, so the user can keep interacting meanwhile.
    /// </summary>
    public async Task<EngineResult> LoadSourcesAsync(ClientSources message, ClaimsPrincipal user, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (!await IsValidSessionAsync(message.SessionId, user, cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCodes.SessionExpired, "The session has expired; say hello again.");
        }

        if (message.Items.Count > ClientSources.MaxItems)
        {
            return Fail(ErrorCodes.BadRequest, "Too many sources in one request.");
        }

        await stored.RefreshIfStaleAsync(cancellationToken).ConfigureAwait(false);
        using var activity = XamlRDiagnostics.ActivitySource.StartActivity("XamlR.Sources");
        activity?.SetTag("xamlr.sources", message.Items.Count);
        var allowed = new Dictionary<string, CompiledScreen?>(StringComparer.Ordinal);
        foreach (var screenId in message.Items.Select(static i => i.ScreenId).Distinct(StringComparer.Ordinal))
        {
            allowed[screenId] = await DeclaringScreenAsync(screenId, user, services).ConfigureAwait(false);
        }

        using var turns = new SemaphoreSlim(SourcesAtOnce);
        var values = await Task.WhenAll(message.Items.Select(async item =>
        {
            if (item.ScreenId.Length == 0 || registry.Contains(item.ScreenId))
            {
                // A screen class declares its sources when it renders, so the client receives them with the screen.
                return new SourceValue();
            }

            var screen = allowed[item.ScreenId];
            var reference = screen?.DataSources.Find(d => d.Key == item.Key);
            if (reference is null || dataLoader.Find(reference.Name) is not { Shared: true })
            {
                return new SourceValue { Gone = true };
            }

            await turns.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var request = new DataLoadRequest(user, item.ScreenId, item.Parameter, screen!.Values, httpContextAccessor.HttpContext, cancellationToken);
                var (value, failed, outcome) = await dataLoader.TryLoadAsync(reference, request, null).ConfigureAwait(false);
                if (outcome != AuthOutcome.Allowed)
                {
                    return new SourceValue { Gone = true };
                }

                if (failed)
                {
                    return new SourceValue();
                }

                var tag = SourceTags.Of(value);
                return tag == item.Tag ? new SourceValue { Tag = tag, Same = true } : new SourceValue { Tag = tag, Value = value };
            }
            finally
            {
                turns.Release();
            }
        })).ConfigureAwait(false);
        return new EngineResult([new SourceValues { Items = [.. values] }], message.SessionId);
    }

    /// <summary>
    /// The upload declarations of a XAML screen (ARCHITECTURE §23), if its <c>xr:Meta.OfflineActions</c> lists <paramref name="handler"/>
    /// and the user may open it; otherwise <see langword="null"/>.
    /// </summary>
    public async Task<IReadOnlyList<string>?> OfflineUploadsAsync(string screenId, string handler, ClaimsPrincipal user, IServiceProvider services)
    {
        await stored.RefreshIfStaleAsync(CancellationToken.None).ConfigureAwait(false);
        return await DeclaringScreenAsync(screenId, user, services).ConfigureAwait(false) is { } screen && screen.Meta.OfflineActions.Contains(handler, StringComparer.Ordinal)
            ? UploadDeclarations.Extract(screen.Xaml)
            : null;
    }

    // The compiled XAML screen if the user may open it, otherwise null.
    private async Task<CompiledScreen?> DeclaringScreenAsync(string screenId, ClaimsPrincipal user, IServiceProvider services)
    {
        var record = !ScreenIds.IsValid(screenId) || screenId == ScreenIds.ResourcePackKey ? null : stored.Find(screenId) ?? files.Find(screenId)?.Record;
        var compiled = record is null ? null : stored.Compile(record);
        if (compiled is not { Success: true })
        {
            return null;
        }

        var policy = ScreenPolicyMatcher.Find(options.Value.ScreenPolicies, screenId) ?? options.Value.StoredScreenPolicy;
        return await Authorizer.AuthorizeAsync(services, user, [], policy, screenId).ConfigureAwait(false) == AuthOutcome.Allowed ? compiled : null;
    }

    /// <summary>Builds and sends a message to the session outside a request (see <see cref="HubResponder"/>).</summary>
    public async Task PushAsync(string sessionId, string screenId, Func<SessionLease, ViewCompiler, ServerMessage> build)
    {
        ServerMessage? toSend = null;
        var (found, _) = await sessions.RunLockedAsync(sessionId, slide: connections.HasConnections(sessionId), lease =>
        {
            if (!string.Equals(lease.Session.ScreenId, screenId, StringComparison.Ordinal))
            {
                logger.LogDebug("Push for screen '{ScreenId}' dropped: it is not the current screen.", screenId);
                return Task.FromResult(0);
            }

            var message = build(lease, compiler);
            if (lease.Buffer is { } buffer)
            {
                buffer.Add(message);
            }
            else
            {
                toSend = message;
            }

            return Task.FromResult(0);
        }, CancellationToken.None).ConfigureAwait(false);

        if (!found)
        {
            logger.LogDebug("Push for screen '{ScreenId}' dropped: the session no longer exists.", screenId);
            return;
        }

        if (toSend is not null)
        {
            metrics.Pushes.Add(1, new KeyValuePair<string, object?>("xamlr.screen", screenId));
            await hubSender.SendAsync(sessionId, [toSend]).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<ServerMessage>> RenderAsync(SessionLease lease, string screenId, string? parameter, ClaimsPrincipal user, IServiceProvider services, CancellationToken cancellationToken)
    {
        var client = new ClientInfo(lease.Session.Client);
        TemplateRenderContext.Client = lease.Session.Client;
        var (descriptor, isFallback) = registry.Select(screenId, client, options.Value.ScreenDialectVersion);
        if (descriptor is null)
        {
            // Precedence: screen class, then store record (edited in the admin), then Screens/ file.
            var record = screenId == ScreenIds.ResourcePackKey ? null : stored.Find(screenId) ?? files.Find(screenId)?.Record;
            return record is not null
                ? await RenderStoredAsync(lease, record, parameter, client, user, services, cancellationToken).ConfigureAwait(false)
                : Errors(ErrorCodes.NotFound, $"Screen '{screenId}' does not exist.", screenId);
        }

        // [AllowAnonymous] drops the class's [Authorize] data, but a ScreenPolicies pattern is an operator override and still applies.
        var outcome = await Authorizer.AuthorizeAsync(
            services,
            user,
            descriptor.AllowAnonymous ? [] : descriptor.Authorize,
            ScreenPolicyMatcher.Find(options.Value.ScreenPolicies, screenId),
            screenId).ConfigureAwait(false);
        if (outcome != AuthOutcome.Allowed)
        {
            return Denied(outcome, screenId);
        }

        var mode = ResolveRenderMode(descriptor.DeclaredRenderMode, descriptor.Id, client);
        var buffer = new BufferedResponder(lease, screenId, compiler);
        lease.Buffer = buffer;
        try
        {
            var instance = activator.Get(descriptor, lease.Session, services);
            await using (instance.ConfigureAwait(false))
            {
                var ctx = CreateContext(lease, screenId, parameter, mode, client, user, instance.Services, isFallback, cancellationToken);
                var view = isFallback
                    ? await instance.Screen.RenderFallbackAsync(ctx).ConfigureAwait(false)
                    : await instance.Screen.RenderAsync(ctx).ConfigureAwait(false);
                if (view is null)
                {
                    logger.LogInformation("Screen '{ScreenId}' is not supported by the client and has no fallback.", screenId);
                    return Errors(ErrorCodes.Unsupported, $"Screen '{screenId}' needs a newer app or device capabilities.", screenId);
                }

                var dataOutcome = await LoadViewDataAsync(view, screenId, parameter, user, cancellationToken).ConfigureAwait(false);
                if (dataOutcome != AuthOutcome.Allowed)
                {
                    return Denied(dataOutcome, screenId);
                }

                var show = compiler.CompileShow(lease, screenId, parameter, mode, view, descriptor.Meta.Title);
                if (show is ShowScreen)
                {
                    lease.Session.ScreenVariant = descriptor.Key;
                }

                return [show, .. buffer.Messages];
            }
        }
        catch (ScreenAuthorizationException ex)
        {
            return Denied(ex.IsAuthenticated ? AuthOutcome.Forbidden : AuthOutcome.Unauthenticated, screenId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Rendering screen '{ScreenId}' failed.", screenId);
            return Errors(ErrorCodes.Internal, "The server could not render the screen.", screenId);
        }
        finally
        {
            lease.Buffer = null;
        }
    }

    /// <summary>
    /// Renders a stored screen (ARCHITECTURE §11): the compiled authoring XAML (values, rules, data sources) when the client
    /// satisfies its <c>xr:Meta</c> requirements, else the file/embedded template of the same name, else <c>unsupported</c>.
    /// </summary>
    private async Task<IReadOnlyList<ServerMessage>> RenderStoredAsync(SessionLease lease, XamlRecord record, string? parameter, ClientInfo client, ClaimsPrincipal user, IServiceProvider services, CancellationToken cancellationToken)
    {
        var screenId = record.Key;
        var policy = ScreenPolicyMatcher.Find(options.Value.ScreenPolicies, screenId) ?? options.Value.StoredScreenPolicy;
        var outcome = await Authorizer.AuthorizeAsync(services, user, [], policy, screenId).ConfigureAwait(false);
        if (outcome != AuthOutcome.Allowed)
        {
            return Denied(outcome, screenId);
        }

        try
        {
            var compiled = stored.Compile(record);
            var variant = StoredVariantPrefix + record.ETag;
            if (compiled.Success && !StoredScreenCache.Satisfies(compiled.Meta, lease.Session.Client))
            {
                // Fallback: the Screens/ file of the same id (when the record is a store override that the app does not satisfy),
                // then the Templates/ file.
                var screenFile = files.Find(screenId);
                CompiledScreen? fallbackScreen = null;
                if (screenFile is not null && screenFile.Record.ETag != record.ETag
                    && stored.Compile(screenFile.Record) is { Success: true } fileCompiled
                    && StoredScreenCache.Satisfies(fileCompiled.Meta, lease.Session.Client))
                {
                    fallbackScreen = fileCompiled;
                }
                else if ((templates as ScribanXamlTemplateEngine)?.TryRenderFile(screenId) is { } fallback)
                {
                    fallbackScreen = AuthoringXaml.Compile(fallback, stored.ServingOptions());
                }

                if (fallbackScreen is null)
                {
                    logger.LogInformation("Screen '{ScreenId}' is not supported by the client and has no file fallback.", screenId);
                    return Errors(ErrorCodes.Unsupported, $"Screen '{screenId}' needs a newer app or device capabilities.", screenId);
                }

                compiled = fallbackScreen;
                variant = StoredVariantPrefix + "file";
            }

            if (!compiled.Success)
            {
                logger.LogError(
                    "Stored screen '{ScreenId}' does not compile; it was not sent: {Diagnostics}",
                    screenId,
                    string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code} {d.Message} ({d.Line}:{d.Position})")));
                return Errors(ErrorCodes.InvalidMarkup, "The screen markup was rejected by the server.", screenId);
            }

            var mode = ResolveRenderMode(compiled.Meta.RenderMode, screenId, client);
            var view = new ScreenView(compiled.Xaml!) { Title = compiled.Meta.Title };
            foreach (var (key, value) in compiled.Values)
            {
                view.Values[key] = value;
            }

            foreach (var rule in compiled.Rules)
            {
                view.Rules.Add(rule);
            }

            foreach (var source in compiled.DataSources)
            {
                view.DataSources.Add(source);
            }

            foreach (var offline in compiled.Meta.OfflineActions)
            {
                view.OfflineActions.Add(offline);
            }

            var dataOutcome = await LoadViewDataAsync(view, screenId, parameter, user, cancellationToken).ConfigureAwait(false);
            if (dataOutcome != AuthOutcome.Allowed)
            {
                return Denied(dataOutcome, screenId);
            }

            var show = compiler.CompileShow(lease, screenId, parameter, mode, view, null);
            if (show is ShowScreen)
            {
                lease.Session.ScreenVariant = variant;
            }

            return [show];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Rendering stored screen '{ScreenId}' failed.", screenId);
            return Errors(ErrorCodes.Internal, "The server could not render the screen.", screenId);
        }
    }

    /// <summary>Loads the view's data sources into its values; returns the authorization outcome.</summary>
    private async Task<AuthOutcome> LoadViewDataAsync(ScreenView view, string screenId, string? parameter, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (view.DataSources.Count == 0)
        {
            return AuthOutcome.Allowed;
        }

        var request = new DataLoadRequest(user, screenId, parameter, JsonValues.FromDictionary(view.Values), httpContextAccessor.HttpContext, cancellationToken);
        var (loaded, failed, outcome) = await dataLoader.LoadAllAsync(view.DataSources.ToList(), request).ConfigureAwait(false);
        if (outcome != AuthOutcome.Allowed)
        {
            return outcome;
        }

        view.FailedSources = failed;

        foreach (var (key, value) in loaded)
        {
            view.Values[key] = value;
        }

        return AuthOutcome.Allowed;
    }

    private async Task<IReadOnlyList<ServerMessage>> HandleEventAsync(SessionLease lease, ClientEvent e, ClaimsPrincipal user, IServiceProvider services, CancellationToken cancellationToken)
    {
        var session = lease.Session;
        var screenId = session.ScreenId!;
        var client = new ClientInfo(session.Client);
        TemplateRenderContext.Client = session.Client;
        var isStored = session.ScreenVariant?.StartsWith(StoredVariantPrefix, StringComparison.Ordinal) == true;
        var descriptor = isStored
            ? registry.GetTemplateActions(screenId)
            : registry.GetByKey(session.ScreenVariant) ?? registry.Select(screenId, client, options.Value.ScreenDialectVersion).Descriptor;
        var method = descriptor is null ? null : ActionMethodInvoker.Find(descriptor.Type, e.Action);

        // MapXamlRAction handles actions the screen itself does not (no [OnAction] method and no OnEventAsync override).
        var global = method is null && (descriptor is null || !OverridesOnEvent(descriptor.Type)) ? globalActions.Find(e.Action) : null;
        if (descriptor is null && global is null)
        {
            return isStored
                ? Errors(ErrorCodes.NotFound, $"Screen '{screenId}' has no handler for action '{e.Action}'.", screenId, e.EventId)
                : Errors(ErrorCodes.NotFound, $"Screen '{screenId}' does not exist.", screenId, e.EventId);
        }

        var actionAnonymous = global?.AllowAnonymous ?? method?.AllowAnonymous ?? false;
        var actionAuthorize = global?.Authorize ?? method?.Authorize ?? (IReadOnlyList<IAuthorizeData>)[];
        var outcome = AuthOutcome.Allowed;
        if (!actionAnonymous)
        {
            var screenPolicy = ScreenPolicyMatcher.Find(options.Value.ScreenPolicies, screenId) ?? (isStored ? options.Value.StoredScreenPolicy : null);
            var screenAnonymous = descriptor?.AllowAnonymous ?? false;
            // An [AllowAnonymous] code screen skips its [Authorize] data but not a ScreenPolicies pattern (screenPolicy is only
            // the pattern for code screens; StoredScreenPolicy applies to XAML screens).
            outcome = await Authorizer.AuthorizeAsync(services, user, descriptor is null || screenAnonymous ? [] : descriptor.Authorize, screenPolicy, screenId).ConfigureAwait(false);
            if (outcome == AuthOutcome.Allowed && actionAuthorize.Count > 0)
            {
                outcome = await Authorizer.AuthorizeAsync(services, user, actionAuthorize, null, screenId).ConfigureAwait(false);
            }
        }

        if (outcome != AuthOutcome.Allowed)
        {
            return Denied(outcome, screenId, e.EventId);
        }

        var buffer = new BufferedResponder(lease, screenId, compiler);
        lease.Buffer = buffer;
        if (global is not null)
        {
            try
            {
                await InvokeGlobalActionAsync(global, lease, e, client, user, services, buffer, cancellationToken).ConfigureAwait(false);
                return Stamp(buffer.Messages, e.EventId);
            }
            catch (DelegateBindingException ex)
            {
                // The detail names handler parameters: log it, send a generic message.
                logger.LogInformation("Action '{Action}' on screen '{ScreenId}' could not bind its parameters: {Detail}", e.Action, screenId, ex.Message);
                return Stamp([.. buffer.Messages, ViewCompiler.CreateError(ErrorCodes.BadRequest, "The action parameters are missing or invalid.", screenId)], e.EventId);
            }
            catch (ScreenAuthorizationException ex)
            {
                return Denied(ex.IsAuthenticated ? AuthOutcome.Forbidden : AuthOutcome.Unauthenticated, screenId, e.EventId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Handling action '{Action}' on screen '{ScreenId}' failed.", e.Action, screenId);
                metrics.Errors.Add(1, new KeyValuePair<string, object?>("xamlr.error", ErrorCodes.Internal));
                return Stamp([.. buffer.Messages, ViewCompiler.CreateError(ErrorCodes.Internal, "The server could not handle the action.", screenId)], e.EventId);
            }
            finally
            {
                lease.Buffer = null;
            }
        }

        try
        {
            var instance = activator.Get(descriptor!, session, services);
            await using (instance.ConfigureAwait(false))
            {
                var ctx = CreateContext(lease, screenId, session.ScreenParameter, session.ScreenRenderMode, client, user, instance.Services, isFallback: false, cancellationToken);
                IReadOnlyDictionary<string, JsonElement> values = e.Values ?? [];
                var uiEvent = new UiEvent(e.Action, e.Parameter, e.EventId, e.Rev, values, ctx);
                await instance.Screen.OnEventAsync(uiEvent, buffer).ConfigureAwait(false);
            }

            return Stamp(buffer.Messages, e.EventId);
        }
        catch (ScreenAuthorizationException ex)
        {
            return Denied(ex.IsAuthenticated ? AuthOutcome.Forbidden : AuthOutcome.Unauthenticated, screenId, e.EventId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Handling action '{Action}' on screen '{ScreenId}' failed.", e.Action, screenId);
            metrics.Errors.Add(1, new KeyValuePair<string, object?>("xamlr.error", ErrorCodes.Internal));
            return Stamp([.. buffer.Messages, ViewCompiler.CreateError(ErrorCodes.Internal, "The server could not handle the action.", screenId)], e.EventId);
        }
        finally
        {
            lease.Buffer = null;
        }
    }

    /// <summary>Runs a <c>MapXamlRAction</c> delegate with the event, the responder and the request services.</summary>
    private async Task InvokeGlobalActionAsync(ActionRegistration action, SessionLease lease, ClientEvent e, ClientInfo client, ClaimsPrincipal user, IServiceProvider services, BufferedResponder buffer, CancellationToken cancellationToken, string? screenId = null, DateTimeOffset? queuedAt = null)
    {
        var session = lease.Session;
        services.GetRequiredService<SessionScopeHolder>().Session = session;
        var ctx = CreateContext(lease, screenId ?? session.ScreenId!, session.ScreenParameter, session.ScreenRenderMode, client, user, services, isFallback: false, cancellationToken);
        IReadOnlyDictionary<string, JsonElement> values = e.Values ?? [];
        var uiEvent = new UiEvent(e.Action, e.Parameter, e.EventId, e.Rev, values, ctx) { QueuedAt = queuedAt };
        var query = ParseQuery(e.Parameter);
        await action.Handler.InvokeAsync(new BindingSource
        {
            Services = services,
            User = user,
            CancellationToken = cancellationToken,
            HttpContext = httpContextAccessor.HttpContext,
            RawParameter = e.Parameter,
            Event = uiEvent,
            Ui = buffer,
            Lookup = name =>
            {
                if (query is not null && query.TryGetValue(name, out var fromQuery))
                {
                    return fromQuery;
                }

                if (values.TryGetValue(name, out var fromValues))
                {
                    return fromValues;
                }

                return values.FirstOrDefault(v => string.Equals(v.Key, name, StringComparison.OrdinalIgnoreCase)) is { Key: not null } match ? match.Value : null;
            },
        }).ConfigureAwait(false);
        await buffer.Stale([.. action.Stales]).ConfigureAwait(false);
    }

    /// <summary>Parses an action parameter of the form <c>a=1&amp;b=2</c> (case-insensitive names); <see langword="null"/> when it is not one.</summary>
    private static Dictionary<string, string>? ParseQuery(string? parameter)
    {
        if (string.IsNullOrEmpty(parameter) || !parameter.Contains('=', StringComparison.Ordinal))
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parameter.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                return null;
            }

            result[Uri.UnescapeDataString(part[..eq].Trim())] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }

        return result;
    }

    private static bool OverridesOnEvent(Type screenType) =>
        screenType.GetMethod(nameof(Screen.OnEventAsync), [typeof(UiEvent), typeof(IUiResponder)])?.DeclaringType != typeof(Screen);

    private ScreenContext CreateContext(SessionLease lease, string screenId, string? parameter, RenderMode mode, ClientInfo client, ClaimsPrincipal user, IServiceProvider services, bool isFallback, CancellationToken cancellationToken) =>
        new(screenId, parameter, lease.Session.Id, mode, client, user, services, services.GetRequiredService<ISessionState>(),
            new HubResponder(this, lease.Session.Id, screenId), isFallback, cancellationToken,
            (name, parameters) => dataLoader.LoadRawAsync(name, parameters, new DataLoadRequest(user, screenId, parameter, EmptyValues, httpContextAccessor.HttpContext, cancellationToken)));

    private const string StoredVariantPrefix = "stored:";

    private static readonly IReadOnlyDictionary<string, JsonElement> EmptyValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    private IReadOnlyList<ServerMessage> Denied(AuthOutcome outcome, string? screenId, string? eventId = null) =>
        outcome == AuthOutcome.Forbidden
            ? Errors(ErrorCodes.Forbidden, "You are not allowed to do this.", screenId, eventId)
            : Errors(ErrorCodes.Unauthorized, "Authentication is required.", screenId, eventId);

    private RenderMode ResolveRenderMode(RenderMode? declared, string screenId, ClientInfo client)
    {
        var mode = declared ?? options.Value.DefaultRenderMode;
        if (mode == RenderMode.Static)
        {
            return mode;
        }

        if (!registry.IsModeEnabled(mode) || !client.SupportsRenderMode(mode))
        {
            logger.LogInformation(
                "Screen '{ScreenId}' wants {Mode} but the {Side} does not support it; falling back to Static.",
                screenId,
                mode,
                registry.IsModeEnabled(mode) ? "client" : "server endpoint");
            return RenderMode.Static;
        }

        return mode;
    }

    private static bool IsClientAction(string action) =>
        action.StartsWith(XamlRConstants.Actions.LocalPrefix, StringComparison.Ordinal)
        || action.StartsWith(XamlRConstants.Actions.DevicePrefix, StringComparison.Ordinal)
        || action.StartsWith(XamlRConstants.Actions.NavPrefix, StringComparison.Ordinal)
        || action.StartsWith(XamlRConstants.Actions.DataPrefix, StringComparison.Ordinal);

    private static IReadOnlyList<ServerMessage> Stamp(IReadOnlyList<ServerMessage> messages, string eventId)
    {
        foreach (var error in messages.OfType<ErrorMessage>())
        {
            error.EventId ??= eventId;
        }

        return messages;
    }

    private static ClientHello Normalize(ClientHello hello) => new()
    {
        AppVersion = Truncate(hello.AppVersion) ?? "0.0.0",
        ProtocolVersion = Truncate(hello.ProtocolVersion) ?? ProtocolVersion.Current,
        Platform = Truncate(hello.Platform) ?? string.Empty,
        Locale = Truncate(hello.Locale) ?? string.Empty,
        SupportedActions = Clean(hello.SupportedActions),
        SupportedControls = Clean(hello.SupportedControls),
        Controls = ControlManifestRegistry.NormalizeClientControls(hello.Controls),
        SupportedRenderModes = (hello.SupportedRenderModes ?? []).Where(m => Enum.IsDefined(m)).Distinct().ToList(),
        MauiVersion = Truncate(hello.MauiVersion),
        DialectVersion = Truncate(hello.DialectVersion) ?? Protocol.Xaml.XamlDialect.Version,
        ResourcePackVersion = Truncate(hello.ResourcePackVersion),
    };

    /// <summary>
    /// Checks that <paramref name="sessionId"/> is a live session of <paramref name="user"/> (used by
    /// <c>GET template/{hash}</c>). Does not extend the session.
    /// </summary>
    public async Task<bool> IsValidSessionAsync(string? sessionId, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        // Read-only: no lock and no write (a template GET must not cost a session save).
        var session = await sessions.PeekAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return session is not null && SessionManager.CheckUser(session, user) == SessionUserCheck.Ok;
    }

    /// <summary><c>session_expired</c> (or <c>unauthorized</c> for an unidentifiable principal) when <paramref name="user"/> does not own the session.</summary>
    private IReadOnlyList<ServerMessage>? WrongUser(SessionData session, ClaimsPrincipal user, string? screenId, string? eventId = null) =>
        SessionManager.CheckUser(session, user) switch
        {
            SessionUserCheck.Ok => null,
            SessionUserCheck.Unidentified => Errors(ErrorCodes.Unauthorized, "The signed-in identity has no user id.", screenId, eventId),
            _ => Errors(ErrorCodes.SessionExpired, "The session belongs to another sign-in; say hello again.", screenId, eventId),
        };

    /// <summary>Remembers the screen that failed with <c>unauthorized</c>, so <c>ui.ReturnToRequested</c> can go back to it after a sign-in.</summary>
    private static void RememberReturnScreen(SessionData session, IReadOnlyList<ServerMessage> messages, string? screenId, string? parameter)
    {
        if (screenId is not null && messages.OfType<ErrorMessage>().Any(m => m.Code == ErrorCodes.Unauthorized))
        {
            session.ReturnScreenId = screenId;
            session.ReturnParameter = parameter;
        }
    }

    /// <summary>
    /// Keeps the response for <c>EventId</c> idempotency, bounded by <see cref="XamlROptions.EventCacheSize"/> entries and
    /// <see cref="MaxEventCacheChars"/> characters per response (larger responses, typically <c>ShowScreen</c>, are not cached).
    /// </summary>
    private void CacheEventResult(SessionData session, string eventId, IReadOnlyList<ServerMessage> result)
    {
        var response = ProtocolSerializer.SerializeBatch(result);
        if (response.Length > MaxEventCacheChars)
        {
            return;
        }

        session.RecentEvents.Add(new CachedEventResult { EventId = eventId, Response = response });
        var overflow = session.RecentEvents.Count - Math.Max(1, options.Value.EventCacheSize);
        if (overflow > 0)
        {
            session.RecentEvents.RemoveRange(0, overflow);
        }

        var total = session.RecentEvents.Sum(r => (long)r.Response.Length);
        while (total > MaxEventCacheChars && session.RecentEvents.Count > 1)
        {
            total -= session.RecentEvents[0].Response.Length;
            session.RecentEvents.RemoveAt(0);
        }
    }

    private const int MaxEventCacheChars = 256 * 1024;

    /// <summary>
    /// Applies a sign-in or sign-out a handler requested (<c>ui.SignIn</c>/<c>ui.SignOut</c>, <c>HttpContext.SignInAsync</c>): the session
    /// moves to a new id (bound to the new user; a sign-out also clears <see cref="ISessionState"/>) and the batch starts with the
    /// <see cref="SetTicket"/> carrying the ticket and the new id, so the client switches before it applies the rest (e.g. a Navigate).
    /// </summary>
    private async Task<(IReadOnlyList<ServerMessage> Messages, string? RotatedTo)> ApplyAuthChangeAsync(SessionLease lease, IReadOnlyList<ServerMessage> messages, CancellationToken cancellationToken)
    {
        if (lease.PendingAuth is not { } change)
        {
            return (messages, null);
        }

        lease.PendingAuth = null;
        try
        {
            SetTicket ticket;
            if (change.Principal is { } principal)
            {
                var key = SessionManager.GetUserKey(principal)
                    ?? throw new InvalidOperationException("Sign-in needs an authenticated principal with a NameIdentifier (or 'sub') claim.");
                var (token, expires) = await tickets.IssueAsync(principal, change.Properties).ConfigureAwait(false);
                var moved = await sessions.RotateAsync(lease, key, clearState: false, cancellationToken).ConfigureAwait(false);
                ticket = new SetTicket { Ticket = token, ExpiresAt = expires, SessionId = moved.Id };
                logger.LogInformation("User signed in; the session continues under a new id.");
            }
            else
            {
                var moved = await sessions.RotateAsync(lease, userKey: null, clearState: true, cancellationToken).ConfigureAwait(false);
                ticket = new SetTicket { SessionId = moved.Id };
                logger.LogInformation("User signed out; the session continues anonymously under a new id.");
            }

            return ([ticket, .. messages], ticket.SessionId);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogError(ex, "Applying a sign-in/sign-out failed.");
            return ([.. messages.Where(m => m is not Navigate), ViewCompiler.CreateError(ErrorCodes.Internal, "Signing in failed on the server.", lease.Session.ScreenId)], null);
        }
    }

    private static List<string> Clean(List<string>? values) =>
        (values ?? []).Where(v => !string.IsNullOrWhiteSpace(v) && v.Length <= MaxEntryLength).Distinct(StringComparer.Ordinal).Take(MaxListEntries).ToList();

    private static string? Truncate(string? value) => value is null ? null : value.Length <= MaxEntryLength ? value : value[..MaxEntryLength];

    private HelloAck CreateAck(string sessionId, ClaimsPrincipal? user) => new()
    {
        SessionId = sessionId,
        Person = SessionManager.GetPerson(user),
        ProtocolVersion = ProtocolVersion.Current,
        SessionTimeoutSeconds = (int)Math.Min(int.MaxValue, sessions.Timeout.TotalSeconds),
    };

    private IReadOnlyList<ServerMessage> Errors(string code, string message, string? screenId, string? eventId = null)
    {
        metrics.Errors.Add(1, new KeyValuePair<string, object?>("xamlr.error", code));
        return [ViewCompiler.CreateError(code, message, screenId, eventId)];
    }

    private const int MaxReplayBatch = 200;

    /// <summary>Replays events queued while the app had no line to the server (ARCHITECTURE §23), in order, each once.</summary>
    public async Task<EngineResult> ReplayAsync(ClientReplay replay, ClaimsPrincipal user, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(replay.SessionId))
        {
            return Fail(ErrorCodes.SessionExpired, "Unknown session; say hello again.");
        }

        if (replay.Events.Count > MaxReplayBatch)
        {
            return Fail(ErrorCodes.BadRequest, "Too many queued events in one replay.");
        }

        var receipts = services.GetRequiredService<OfflineReceipts>();
        var (found, messages) = await sessions.RunLockedAsync(replay.SessionId, slide: true, async lease =>
        {
            var session = lease.Session;
            // The queue belongs to the user who queued it: another user (or an anonymous caller) on this session id starts its own.
            if (WrongUser(session, user, null) is { } wrongUser)
            {
                return wrongUser;
            }

            activator.Touch(session.Id);
            var ack = new ReplayAck();
            var stale = new StaleSources();
            foreach (var queued in replay.Events)
            {
                ack.Results.Add(await ReplayOneAsync(lease, queued, stale, user, services, receipts, cancellationToken).ConfigureAwait(false));
            }

            return (IReadOnlyList<ServerMessage>)(stale.Names.Count > 0 ? [stale, ack] : [ack]);
        }, cancellationToken).ConfigureAwait(false);

        if (!found)
        {
            activator.EvictSession(replay.SessionId);
            return Fail(ErrorCodes.SessionExpired, "The session has expired; say hello again.");
        }

        return new EngineResult(messages, replay.SessionId);
    }

    private async Task<ReplayResult> ReplayOneAsync(SessionLease lease, QueuedEvent queued, StaleSources stale, ClaimsPrincipal user, IServiceProvider services, OfflineReceipts receipts, CancellationToken cancellationToken)
    {
        var result = new ReplayResult { EventId = queued.EventId };
        if (string.IsNullOrWhiteSpace(queued.EventId) || queued.EventId.Length > MaxEntryLength
            || string.IsNullOrWhiteSpace(queued.Action) || queued.Action.Length > MaxEntryLength || IsClientAction(queued.Action)
            || !ScreenIds.IsValid(queued.ScreenId))
        {
            result.Code = ErrorCodes.BadRequest;
            return result;
        }

        if (receipts.Seen(queued.EventId))
        {
            result.Ok = true;
            return result;
        }

        // Only an action the screen itself declared in xr:Meta.OfflineActions may arrive late.
        var record = stored.Find(queued.ScreenId) ?? files.Find(queued.ScreenId)?.Record;
        var compiled = record is null ? null : stored.Compile(record);
        if (compiled is null || !compiled.Success || !compiled.Meta.OfflineActions.Contains(queued.Action, StringComparer.Ordinal))
        {
            result.Code = ErrorCodes.Forbidden;
            return result;
        }

        var global = globalActions.Find(queued.Action);
        if (global is null)
        {
            result.Code = ErrorCodes.NotFound;
            return result;
        }

        if (!global.AllowAnonymous)
        {
            var policy = ScreenPolicyMatcher.Find(options.Value.ScreenPolicies, queued.ScreenId) ?? options.Value.StoredScreenPolicy;
            var outcome = await Authorizer.AuthorizeAsync(services, user, [], policy, queued.ScreenId).ConfigureAwait(false);
            if (outcome == AuthOutcome.Allowed && global.Authorize.Count > 0)
            {
                outcome = await Authorizer.AuthorizeAsync(services, user, global.Authorize, null, queued.ScreenId).ConfigureAwait(false);
            }

            if (outcome != AuthOutcome.Allowed)
            {
                result.Code = outcome == AuthOutcome.Forbidden ? ErrorCodes.Forbidden : ErrorCodes.Unauthorized;
                return result;
            }
        }

        var buffer = new BufferedResponder(lease, queued.ScreenId, compiler);
        lease.Buffer = buffer;
        try
        {
            var e = new ClientEvent
            {
                SessionId = lease.Session.Id,
                ScreenId = queued.ScreenId,
                Action = queued.Action,
                Parameter = queued.Parameter,
                Values = queued.Values ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal),
                EventId = queued.EventId,
            };
            await InvokeGlobalActionAsync(global, lease, e, new ClientInfo(lease.Session.Client), user, services, buffer, cancellationToken, queued.ScreenId, queued.QueuedAt).ConfigureAwait(false);
            receipts.Add(queued.EventId);
            result.Ok = true;

            // Only the stale-source names of the response are kept; the screen requests fresh state after the replay.
            stale.Names.AddRange(buffer.Messages.OfType<StaleSources>().SelectMany(static s => s.Names).Except(stale.Names, StringComparer.Ordinal).ToList());
        }
        catch (DelegateBindingException)
        {
            receipts.Add(queued.EventId);
            result.Code = ErrorCodes.BadRequest;
        }
        catch (ScreenAuthorizationException ex)
        {
            result.Code = ex.IsAuthenticated ? ErrorCodes.Forbidden : ErrorCodes.Unauthorized;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Replaying '{Action}' of screen '{ScreenId}' failed.", queued.Action, queued.ScreenId);
            result.Code = ErrorCodes.Internal;
        }
        finally
        {
            lease.Buffer = null;
        }

        return result;
    }

    private EngineResult Fail(string code, string message, string? screenId = null, string? eventId = null) =>
        new(Errors(code, message, screenId, string.IsNullOrEmpty(eventId) ? null : eventId));
}

/// <summary>A screen instance for one operation; scoped instances are disposed afterwards.</summary>
internal readonly struct ScreenInstance(Screen screen, IServiceProvider services, bool owned) : IAsyncDisposable
{
    public Screen Screen { get; } = screen;

    public IServiceProvider Services { get; } = services;

    public async ValueTask DisposeAsync()
    {
        if (!owned)
        {
            return;
        }

        switch (Screen)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }
}

/// <summary>
/// Creates screens through DI: scoped screens from the request scope, session screens once per session in their
/// own scope, evicted (and disposed) after the session has been idle for <see cref="XamlROptions.SessionTimeout"/>
/// with no hub connection bound.
/// </summary>
internal sealed class ScreenActivator : IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<XamlROptions> _options;
    private readonly TimeProvider _time;
    private readonly ConnectionTracker _connections;
    private readonly ILogger<ScreenActivator> _logger;
    private readonly ConcurrentDictionary<(string SessionId, Type Type), SessionEntry> _instances = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _activity = new(StringComparer.Ordinal);
    private readonly Lock _createLock = new();
    private readonly ITimer _sweep;

    public ScreenActivator(IServiceScopeFactory scopes, IOptions<XamlROptions> options, TimeProvider time, ConnectionTracker connections, ILogger<ScreenActivator> logger)
    {
        _scopes = scopes;
        _options = options;
        _time = time;
        _connections = connections;
        _logger = logger;
        var period = TimeSpan.FromTicks(Math.Clamp(options.Value.SessionTimeout.Ticks / 4, TimeSpan.TicksPerSecond, TimeSpan.TicksPerMinute));
        _sweep = time.CreateTimer(_ => Sweep(), null, period, period);
    }

    public int InstanceCount => _instances.Count;

    public void Touch(string sessionId) => _activity[sessionId] = _time.GetUtcNow();

    public ScreenInstance Get(ScreenDescriptor descriptor, SessionData session, IServiceProvider requestServices)
    {
        if (descriptor.Lifetime == ScreenLifetime.Session)
        {
            var key = (session.Id, descriptor.Type);
            SessionEntry? entry;
            lock (_createLock)
            {
                if (!_instances.TryGetValue(key, out entry))
                {
                    var scope = _scopes.CreateAsyncScope();
                    try
                    {
                        Bind(scope.ServiceProvider, session);
                        var created = (Screen)ActivatorUtilities.CreateInstance(scope.ServiceProvider, descriptor.Type);
                        entry = new SessionEntry(scope, created);
                        _instances[key] = entry;
                    }
                    catch
                    {
                        _ = scope.DisposeAsync().AsTask();
                        throw;
                    }
                }
            }

            Bind(entry.Scope.ServiceProvider, session);
            return new ScreenInstance(entry.Screen, entry.Scope.ServiceProvider, owned: false);
        }

        Bind(requestServices, session);
        return new ScreenInstance((Screen)ActivatorUtilities.CreateInstance(requestServices, descriptor.Type), requestServices, owned: true);
    }

    public void EvictSession(string sessionId)
    {
        _activity.TryRemove(sessionId, out _);
        foreach (var key in _instances.Keys)
        {
            if (string.Equals(key.SessionId, sessionId, StringComparison.Ordinal) && _instances.TryRemove(key, out var entry))
            {
                _ = DisposeEntryAsync(entry);
            }
        }
    }

    public void Dispose()
    {
        _sweep.Dispose();
        foreach (var key in _instances.Keys)
        {
            if (_instances.TryRemove(key, out var entry))
            {
                DisposeEntryAsync(entry).AsTask().GetAwaiter().GetResult();
            }
        }
    }

    private static void Bind(IServiceProvider services, SessionData session) =>
        services.GetRequiredService<SessionScopeHolder>().Session = session;

    private void Sweep()
    {
        var now = _time.GetUtcNow();
        var timeout = _options.Value.SessionTimeout;
        foreach (var pair in _activity)
        {
            if (_connections.HasConnections(pair.Key))
            {
                _activity[pair.Key] = now;
            }
            else if (pair.Value + timeout <= now)
            {
                EvictSession(pair.Key);
            }
        }
    }

    private async ValueTask DisposeEntryAsync(SessionEntry entry)
    {
        try
        {
            switch (entry.Screen)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }

            await entry.Scope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Disposing a session screen failed.");
        }
    }

    private sealed record SessionEntry(AsyncServiceScope Scope, Screen Screen);
}

/// <summary>Sends pushed batches to the SignalR group of a session (no-op when InteractiveServer is not registered).</summary>
internal sealed class HubPushSender(IServiceProvider services, ILogger<HubPushSender> logger)
{
    private IHubContext<XamlRHub>? _hub;
    private bool _resolved;

    public async Task SendAsync(string sessionId, IReadOnlyList<ServerMessage> messages)
    {
        if (Hub is not { } hub)
        {
            logger.LogWarning("A push was dropped: InteractiveServer (AddInteractiveServer) is not registered.");
            return;
        }

        await hub.Clients.Group(XamlRHub.GroupName(sessionId))
            .SendAsync(XamlRConstants.HubMethods.Receive, ProtocolSerializer.SerializeBatch(messages))
            .ConfigureAwait(false);
    }

    /// <summary>Sends a batch to every connected hub client (e.g. a new resource pack); no-op without the hub.</summary>
    public async Task SendAllAsync(IReadOnlyList<ServerMessage> messages)
    {
        if (Hub is { } hub)
        {
            await hub.Clients.All.SendAsync(XamlRConstants.HubMethods.Receive, ProtocolSerializer.SerializeBatch(messages)).ConfigureAwait(false);
        }
    }

    private IHubContext<XamlRHub>? Hub
    {
        get
        {
            if (!_resolved)
            {
                _hub = services.GetService<IHubContext<XamlRHub>>();
                _resolved = true;
            }

            return _hub;
        }
    }
}
