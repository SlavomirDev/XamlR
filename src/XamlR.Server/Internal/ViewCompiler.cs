using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XamlR.Protocol;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Expressions;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;

namespace XamlR.Server.Internal;

/// <summary>
/// Turns screen output into protocol messages: sanitizes XAML (allow-lists plus the client's controls),
/// validates value keys and rule expressions, and assigns revisions. Unsafe output becomes
/// <c>ErrorMessage{invalid_markup}</c> and is never sent.
/// </summary>
internal sealed partial class ViewCompiler(
    IOptions<XamlROptions> options,
    ControlManifestRegistry controls,
    TemplateContentCache templates,
    DataSourceRegistry sources,
    XamlRMetrics metrics,
    ILogger<ViewCompiler> logger)
{
    private const int MaxCachedSanitizers = 256;
    private readonly ConcurrentDictionary<string, XamlSanitizer> _sanitizers = new(StringComparer.Ordinal);

    // Sanitized XAML (cached by TemplateContentCache, so the same instance comes back) without the decorative attributes an older
    // client does not know, by client dialect.
    private readonly ConditionalWeakTable<string, ConcurrentDictionary<string, string>> _forClient = new();

    public static bool IsValidKey(string? key) => key is not null && KeyRegex().IsMatch(key);

    public static bool IsValidName(string? name) => name is not null && NameRegex().IsMatch(name);

    /// <summary>
    /// Sanitizer for a client: the configured allow-lists plus, for every control alias the client announced, the
    /// descriptor from a registered control manifest (or the common attributes only when there is none).
    /// </summary>
    public XamlSanitizer GetSanitizer(IEnumerable<string>? clientControls) => GetSanitizer(clientControls, null, out _);

    /// <summary>
    /// Sanitizer for a client's session: like <see cref="GetSanitizer(IEnumerable{string})"/>, and for announced aliases without a
    /// server manifest the client's own descriptor from <c>ClientHello.Controls</c> (ARCHITECTURE §8, §20).
    /// </summary>
    public XamlSanitizer GetSanitizer(Protocol.Messages.ClientHello client) => GetSanitizer(client.SupportedControls, client.Controls, out _);

    private XamlSanitizer GetSanitizer(IEnumerable<string>? clientControls, IReadOnlyList<XamlControlDescriptor>? clientDescriptors, out string key)
    {
        var list = (clientControls ?? []).Where(XamlSanitizerOptions.IsValidAlias).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(256).ToArray();
        var resolved = list.Select(alias => (Alias: alias, Descriptor: controls.ForClient(alias, clientDescriptors))).ToArray();
        key = string.Join('\n', resolved.Select(r => r.Descriptor is null || controls.Find(r.Alias) is not null
            ? r.Alias
            : r.Alias + "\u0001" + DescriptorKey(r.Descriptor)));
        if (_sanitizers.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var sanitizerOptions = options.Value.Sanitizer.Clone();
        foreach (var (alias, descriptor) in resolved)
        {
            if (descriptor is not null)
            {
                sanitizerOptions.AddControl(descriptor);
            }
            else
            {
                sanitizerOptions.AllowedControls.Add(alias);
            }
        }

        var sanitizer = new XamlSanitizer(sanitizerOptions);
        if (_sanitizers.Count < MaxCachedSanitizers)
        {
            _sanitizers.TryAdd(key, sanitizer);
        }

        return sanitizer;
    }

    private XamlSanitizationResult Sanitize(SessionData session, string xaml)
    {
        var sanitizer = GetSanitizer(session.Client.SupportedControls, session.Client.Controls, out var key);
        return templates.Sanitize(sanitizer, key, xaml);
    }

    private static string DescriptorKey(XamlControlDescriptor d) =>
        string.Join(
            "\u0002",
            d.Version ?? string.Empty,
            d.InheritCommonAttributes ? "1" : "0",
            string.Join(',', d.Attributes.Order(StringComparer.Ordinal)),
            string.Join(',', d.PropertyElements.Order(StringComparer.Ordinal)),
            string.Join(',', d.UrlAttributes.Order(StringComparer.Ordinal)));

    public ServerMessage CompileShow(SessionLease lease, string screenId, string? parameter, RenderMode mode, ScreenView view, string? defaultTitle)
    {
        var session = lease.Session;
        var sanitized = Sanitize(session, view.Xaml);
        if (!sanitized.IsSafe)
        {
            logger.LogError("Screen '{ScreenId}' produced unsafe XAML; it was not sent. Violations: {Violations}", screenId, sanitized.ToString());
            return MarkupError(screenId);
        }

        Dictionary<string, JsonElement> values;
        List<ScreenRule> rules;
        List<DataSourceRef> dataSources;
        try
        {
            values = ConvertValues(view.Values);
            rules = ValidateRules(view.Rules);
            dataSources = ValidateDataSources(view.DataSources);
        }
        catch (ArgumentException ex)
        {
            logger.LogError(ex, "Screen '{ScreenId}' produced invalid values or rules; it was not sent.", screenId);
            return MarkupError(screenId);
        }

        var rulesToSend = mode == RenderMode.InteractiveClient ? rules : [];
        var xaml = ForClient(session, sanitized.Xaml!);
        var (hash, known) = Register(lease, xaml, rulesToSend);
        var rev = lease.NextRev();
        lease.SetScreen(screenId, parameter, mode, rev);
        lease.Session.ScreenDataSources = dataSources;
        lease.Session.ScreenUploads = UploadDeclarations.Extract(sanitized.Xaml);
        metrics.Renders.Add(1, new KeyValuePair<string, object?>("xamlr.screen", screenId), new KeyValuePair<string, object?>("xamlr.render_mode", mode.ToString()));
        var show = new ShowScreen
        {
            ScreenId = screenId,
            Rev = rev,
            RenderMode = mode,
            Title = view.Title ?? defaultTitle,
            Parameter = parameter,
            Xaml = known ? string.Empty : xaml,
            XamlHash = hash,
            Values = values,
            Rules = known ? [] : rulesToSend,
            DataSources = dataSources,
            OfflineActions = view.OfflineActions.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.Ordinal).ToList(),
        };
        return mode == RenderMode.InteractiveServer ? show : Tagged(show, view.FailedSources, lease.Have);
    }

    /// <summary>
    /// Adds cache tags (ARCHITECTURE §28) for each shared source value and for the screen as a whole, and drops shared values whose
    /// tag matches what the client reported having. When the screen tag and the template also match, the message is reduced to
    /// <c>Same=true</c> plus the changed shared values.
    /// </summary>
    private static ShowScreen Tagged(ShowScreen show, IReadOnlySet<string> failed, SourceTags? have)
    {
        var shared = show.DataSources.Where(static d => d.Shared).Select(static d => d.Key).ToHashSet(StringComparer.Ordinal);
        show.Tag = SourceTags.OfScreen(show, shared);
        if (shared.Count > 0)
        {
            show.Tags = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        foreach (var key in shared)
        {
            // A failed source gets no tag, so the client keeps its previous value.
            if (failed.Contains(key) || !show.Values.TryGetValue(key, out var value))
            {
                continue;
            }

            var tag = show.Tags![key] = SourceTags.Of(value);
            if (have is not null && have.Values.TryGetValue(key, out var theirs) && theirs == tag)
            {
                show.Values.Remove(key);
            }
        }

        // The client must also have the template; otherwise it would have to fetch it.
        if (have?.Screen == show.Tag && show.Xaml.Length == 0)
        {
            show.Same = true;
            show.Title = null;
            show.DataSources = [];
            show.OfflineActions = [];
            foreach (var key in show.Values.Keys.Where(k => !shared.Contains(k)).ToList())
            {
                show.Values.Remove(key);
            }
        }

        return show;
    }

    private List<DataSourceRef> ValidateDataSources(IEnumerable<DataSourceRef> references)
    {
        var result = new List<DataSourceRef>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in references)
        {
            if (reference is null || !IsValidKey(reference.Key) || string.IsNullOrWhiteSpace(reference.Name) || !keys.Add(reference.Key))
            {
                throw new ArgumentException($"Data source '{reference?.Key}' is invalid or declared twice.", nameof(references));
            }

            result.Add(new DataSourceRef
            {
                Key = reference.Key,
                Name = reference.Name,
                Parameters = new Dictionary<string, string>(reference.Parameters ?? [], StringComparer.Ordinal),
                Shared = sources.Find(reference.Name)?.Shared == true,
                NotSent = !options.Value.EventsCarryData,
            });
        }

        return result;
    }

    /// <summary>
    /// The sanitized XAML as the session's client receives it: decorative attributes of newer dialects (<c>xr:Shared</c> for a 1.1
    /// client) are removed, so an older client gets the screen without them instead of a fallback. It is hashed and cached as its
    /// own template.
    /// </summary>
    private string ForClient(SessionData session, string sanitized)
    {
        var dialect = session.Client.DialectVersion ?? string.Empty;
        if (XamlDialect.Satisfies(XamlDialect.Version, dialect))
        {
            return sanitized;
        }

        var byDialect = _forClient.GetValue(sanitized, static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        return byDialect.GetOrAdd(dialect, d => XamlDialect.ForClient(sanitized, d));
    }

    /// <summary>Hashes the template, caches it for <c>GET template/{hash}</c> and reports whether the client already has it.</summary>
    private (string Hash, bool Known) Register(SessionLease lease, string xaml, List<ScreenRule> rules)
    {
        var hash = TemplateHash.Compute(xaml, rules);
        templates.Add(new TemplateContent { Hash = hash, Xaml = xaml, Rules = rules });
        return (hash, lease.MarkTemplateSent(hash, options.Value.KnownTemplateHashLimit));
    }

    /// <summary>Shows <paramref name="view"/> as the (current) screen <paramref name="screenId"/>.</summary>
    public ServerMessage CompileShowCurrent(SessionLease lease, string screenId, ScreenView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var session = lease.Session;
        var parameter = string.Equals(session.ScreenId, screenId, StringComparison.Ordinal) ? session.ScreenParameter : null;
        return CompileShow(lease, screenId, parameter, session.ScreenRenderMode, view, null);
    }

    public ServerMessage CompileUpdate(SessionLease lease, string screenId, IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var converted = ConvertValues(values);
        metrics.Updates.Add(1, new KeyValuePair<string, object?>("xamlr.screen", screenId));
        var session = lease.Session;
        Dictionary<string, string>? tags = null;
        if (session.ScreenId == screenId && session.ScreenRenderMode != RenderMode.InteractiveServer)
        {
            foreach (var source in session.ScreenDataSources)
            {
                if (source.Shared && converted.TryGetValue(source.Key, out var value))
                {
                    (tags ??= new Dictionary<string, string>(StringComparer.Ordinal))[source.Key] = SourceTags.Of(value);
                }
            }
        }

        return new UpdateValues { ScreenId = screenId, Rev = lease.NextRev(), Values = converted, Tags = tags };
    }

    public ServerMessage CompileReplace(SessionLease lease, string screenId, string nodeName, string xaml)
    {
        if (!IsValidName(nodeName))
        {
            throw new ArgumentException($"'{nodeName}' is not a valid x:Name.", nameof(nodeName));
        }

        var sanitized = Sanitize(lease.Session, xaml);
        if (!sanitized.IsSafe)
        {
            logger.LogError("ReplaceNode '{NodeName}' on screen '{ScreenId}' produced unsafe XAML; it was not sent. Violations: {Violations}", nodeName, screenId, sanitized.ToString());
            return MarkupError(screenId);
        }

        var sent = ForClient(lease.Session, sanitized.Xaml!);
        var (hash, known) = Register(lease, sent, []);
        return new ReplaceNode { ScreenId = screenId, Rev = lease.NextRev(), NodeName = nodeName, Xaml = known ? string.Empty : sent, XamlHash = hash };
    }

    public static ServerMessage CreateNavigate(string screenId, string? parameter, NavigateMode mode)
    {
        if (!ScreenRegistry.IsValidScreenId(screenId))
        {
            throw new ArgumentException($"'{screenId}' is not a valid screen id.", nameof(screenId));
        }

        return new Navigate { ScreenId = screenId, Parameter = parameter, Mode = mode };
    }

    public static ServerMessage CreateBack(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return new Back { Count = count };
    }

    public static ServerMessage CreateDeviceCall(string action, string? parameter)
    {
        // Built-in prefixes (device.*, nav.*, local.*, data.*) or app-specific client handlers (e.g. app.something).
        if (action is null || !ClientActionRegex().IsMatch(action))
        {
            throw new ArgumentException($"'{action}' is not a client action name (e.g. device.openUrl or app.something).", nameof(action));
        }

        return new DeviceCall { Action = action, Parameter = parameter };
    }

    public static ErrorMessage CreateError(string code, string? message, string? screenId = null, string? eventId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return new ErrorMessage { Code = code, Message = message, ScreenId = screenId, EventId = eventId };
    }

    private ErrorMessage MarkupError(string screenId)
    {
        metrics.Errors.Add(1, new KeyValuePair<string, object?>("xamlr.error", ErrorCodes.InvalidMarkup));
        return CreateError(ErrorCodes.InvalidMarkup, "The screen markup was rejected by the server.", screenId);
    }

    private static Dictionary<string, JsonElement> ConvertValues(IEnumerable<KeyValuePair<string, object?>> values)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in values)
        {
            if (!IsValidKey(pair.Key))
            {
                throw new ArgumentException($"Value key '{pair.Key}' is invalid: use letters, digits, '_', ':' or '$' (no dots).", nameof(values));
            }

            try
            {
                result[pair.Key] = JsonValues.FromObject(pair.Value);
            }
            catch (InvalidOperationException ex)
            {
                throw new ArgumentException($"Value '{pair.Key}' cannot be serialized: {ex.Message}", nameof(values), ex);
            }
        }

        return result;
    }

    private static List<ScreenRule> ValidateRules(IEnumerable<ScreenRule> rules)
    {
        var result = new List<ScreenRule>();
        foreach (var rule in rules)
        {
            if (rule is null || !Enum.IsDefined(rule.Kind))
            {
                throw new ArgumentException("Rule kind is invalid.", nameof(rules));
            }

            var targetOk = rule.Kind is RuleKind.Visible or RuleKind.Enabled ? IsValidName(rule.Target) : IsValidKey(rule.Target);
            if (!targetOk)
            {
                throw new ArgumentException($"Rule target '{rule.Target}' is invalid for a {rule.Kind} rule.", nameof(rules));
            }

            if (!RuleExpression.TryParse(rule.Expression ?? string.Empty, out _, out var error))
            {
                throw new ArgumentException($"Rule expression '{rule.Expression}' for '{rule.Target}' is invalid: {error}", nameof(rules));
            }

            if (rule.Kind == RuleKind.Validate && string.IsNullOrEmpty(rule.Message))
            {
                throw new ArgumentException($"Validate rule for '{rule.Target}' needs a message.", nameof(rules));
            }

            result.Add(new ScreenRule { Kind = rule.Kind, Target = rule.Target, Expression = rule.Expression!, Message = rule.Message });
        }

        return result;
    }

    [GeneratedRegex("^[A-Za-z0-9_:$]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();

    [GeneratedRegex("^(?=.{3,128}$)[A-Za-z][A-Za-z0-9_]*(\\.[A-Za-z][A-Za-z0-9_]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex ClientActionRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();
}
