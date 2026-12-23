using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XamlR.Protocol;
using XamlR.Protocol.Authoring;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;
using XamlR.Server.Internal;
using XamlR.Server.Storage;

namespace XamlR.Server
{
    /// <summary>
    /// The current resource pack (ARCHITECTURE §7, §11): preset styles, colors and templates the client merges into its
    /// application resources. Read from the XAML store (key <see cref="ScreenIds.ResourcePackKey"/>) and, when the store has
    /// none, from the file registered with <c>AddResourcePack</c>. Sent after <c>HelloAck</c> when the client's cached version
    /// differs and pushed over the hub when it is changed through this server.
    /// </summary>
    public interface IResourcePackProvider
    {
        /// <summary>The current pack, or <see langword="null"/> when none is configured.</summary>
        ResourcePack? Current { get; }

        /// <summary>The <c>x:Key</c>s defined by the current pack.</summary>
        IReadOnlyList<string> Keys { get; }

        /// <summary>Validates resource XAML (<see cref="XamlLinter.ValidateResourcePack"/> with the registered control manifests).</summary>
        /// <param name="xaml">ResourceDictionary XAML.</param>
        ValidationReport Validate(string xaml);

        /// <summary>
        /// Validates and stores the pack in the XAML store, then pushes it to every connected hub client. Returns the pack
        /// (<see langword="null"/> when invalid) and the report.
        /// </summary>
        /// <param name="xaml">ResourceDictionary XAML.</param>
        /// <param name="expectedETag">Store concurrency condition (see <see cref="IXamlStore.SaveAsync"/>).</param>
        /// <param name="updatedBy">Editor name.</param>
        /// <param name="cancellationToken">Cancellation.</param>
        /// <exception cref="XamlStoreConflictException">The <paramref name="expectedETag"/> condition failed.</exception>
        Task<(ResourcePack? Pack, ValidationReport Report)> UpdateAsync(string xaml, string? expectedETag, string? updatedBy, CancellationToken cancellationToken);
    }
}

namespace XamlR.Server.Internal
{
    /// <summary>A manifest registered with <c>AddControlManifest</c>: an instance or a JSON file path.</summary>
    internal sealed record ControlManifestSource(ControlManifest? Manifest, string? Path, bool Optional);

    /// <summary>A resource pack file registered with <c>AddResourcePack</c>.</summary>
    internal sealed record ResourcePackSource(string Path);

    /// <summary>Content-root-relative path resolution.</summary>
    internal static class ContentPaths
    {
        public static string Resolve(IServiceProvider services, string path)
        {
            if (Path.IsPathRooted(path))
            {
                return path;
            }

            var root = services.GetService<IHostEnvironment>()?.ContentRootPath ?? AppContext.BaseDirectory;
            return Path.GetFullPath(Path.Combine(root, path));
        }
    }

    /// <summary>Third-party control descriptors from all registered manifests (ARCHITECTURE §8).</summary>
    internal sealed class ControlManifestRegistry
    {
        private const int MaxRemembered = 64;
        private readonly Dictionary<string, XamlControlDescriptor> _byAlias = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<XamlControlDescriptor>> _byHash = new(StringComparer.Ordinal);

        /// <summary>
        /// Stores an app's descriptors under the hash this server computed for them (ARCHITECTURE §28). Holds a few app versions
        /// at a time: the map is cleared when a new hash arrives at <c>MaxRemembered</c> entries.
        /// </summary>
        public void Remember(string hash, List<XamlControlDescriptor> descriptors)
        {
            if (_byHash.Count >= MaxRemembered && !_byHash.ContainsKey(hash))
            {
                _byHash.Clear();
            }

            _byHash[hash] = descriptors;
        }

        /// <summary>
        /// Returns the descriptors stored for a hash, or an empty list when every alias is defined by a server manifest.
        /// Returns <see langword="null"/> when neither applies: the app must send its descriptors.
        /// </summary>
        public List<XamlControlDescriptor>? Recall(string hash, IReadOnlyCollection<string> aliases) =>
            _byHash.TryGetValue(hash, out var known) ? known
            : aliases.All(_byAlias.ContainsKey) ? []
            : null;

        private readonly IOptions<XamlROptions> _options;

        public ControlManifestRegistry(IEnumerable<ControlManifestSource> sources, IServiceProvider services, IOptions<XamlROptions> options, ILogger<ControlManifestRegistry> logger)
        {
            _options = options;
            var manifests = new List<ControlManifest>();
            foreach (var source in sources)
            {
                var manifest = source.Manifest;
                if (manifest is null && source.Path is not null)
                {
                    var path = ContentPaths.Resolve(services, source.Path);
                    if (!File.Exists(path))
                    {
                        if (source.Optional)
                        {
                            logger.LogInformation("Optional control manifest '{Path}' not found; skipped.", path);
                            continue;
                        }

                        throw new FileNotFoundException($"Control manifest '{path}' was not found.", path);
                    }

                    manifest = JsonSerializer.Deserialize(File.ReadAllText(path), XamlRJsonContext.Default.ControlManifest)
                        ?? throw new InvalidOperationException($"Control manifest '{path}' is empty.");
                }

                if (manifest is null)
                {
                    continue;
                }

                new XamlSanitizerOptions().AddManifest(manifest);
                manifests.Add(manifest);
                foreach (var control in manifest.Controls)
                {
                    _byAlias[control.Alias] = control.Clone();
                }
            }

            Manifests = manifests;
        }

        public IReadOnlyList<ControlManifest> Manifests { get; }

        public XamlControlDescriptor? Find(string alias) => _byAlias.TryGetValue(alias, out var d) ? d : null;

        /// <summary>Maximum number of distinct aliases learned from clients.</summary>
        public const int MaxLearned = 512;

        private readonly Lock _learnLock = new();
        private readonly Dictionary<string, XamlControlDescriptor> _learned = new(StringComparer.Ordinal);
        private long _learnedVersion;

        /// <summary>
        /// Changes whenever a newly learned control arrives or a learned control's content changes (a higher version with identical
        /// content does not count); part of compile cache keys.
        /// </summary>
        public long LearnedVersion => Interlocked.Read(ref _learnedVersion);

        /// <summary>Controls learned from <c>ClientHello.Controls</c> (newest version per alias), ordered by alias.</summary>
        public IReadOnlyList<XamlControlDescriptor> Learned
        {
            get
            {
                lock (_learnLock)
                {
                    return _learned.Values.OrderBy(d => d.Alias, StringComparer.Ordinal).Select(d => d.Clone()).ToList();
                }
            }
        }

        /// <summary>
        /// Remembers descriptors announced by a client (already normalized by <see cref="NormalizeClientControls"/>) while
        /// <see cref="XamlROptions.LearnControlsFromClients"/> is on; otherwise does nothing. Aliases a server manifest defines are
        /// ignored; for the rest the newest version wins. <see cref="LearnedVersion"/> changes only for a new alias or when the
        /// descriptor content (everything but the version) differs, so version bumps alone do not invalidate compiled screens.
        /// Bounded by <see cref="MaxLearned"/>.
        /// </summary>
        public void Learn(IEnumerable<XamlControlDescriptor> descriptors)
        {
            if (!_options.Value.LearnControlsFromClients)
            {
                return;
            }

            lock (_learnLock)
            {
                foreach (var descriptor in descriptors)
                {
                    if (_byAlias.ContainsKey(descriptor.Alias))
                    {
                        continue;
                    }

                    var changed = true;
                    if (_learned.TryGetValue(descriptor.Alias, out var existing))
                    {
                        if (ControlRequirement.VersionOf(descriptor) <= ControlRequirement.VersionOf(existing))
                        {
                            continue;
                        }

                        changed = !SameContent(descriptor, existing);
                    }
                    else if (_learned.Count >= MaxLearned)
                    {
                        continue;
                    }

                    _learned[descriptor.Alias] = descriptor.Clone();
                    if (changed)
                    {
                        Interlocked.Increment(ref _learnedVersion);
                    }
                }
            }
        }

        /// <summary>Compares two descriptors ignoring <see cref="XamlControlDescriptor.Version"/>.</summary>
        private static bool SameContent(XamlControlDescriptor a, XamlControlDescriptor b)
        {
            var left = a.Clone();
            var right = b.Clone();
            left.Version = null;
            right.Version = null;
            return string.Equals(
                JsonSerializer.Serialize(left, XamlRJsonContext.Default.XamlControlDescriptor),
                JsonSerializer.Serialize(right, XamlRJsonContext.Default.XamlControlDescriptor),
                StringComparison.Ordinal);
        }

        /// <summary>
        /// Validates and caps client-announced descriptors: at most 256 controls, valid aliases (first wins), at most 64 attributes,
        /// 32 property elements and 64 URL attributes each, names of 1–128 characters without whitespace or <c>:</c>, description
        /// and category up to 256 characters, a parseable version. Invalid entries are dropped, not repaired.
        /// </summary>
        public static List<XamlControlDescriptor> NormalizeClientControls(IEnumerable<XamlControlDescriptor>? descriptors)
        {
            var result = new List<XamlControlDescriptor>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in descriptors ?? [])
            {
                if (result.Count >= 256)
                {
                    break;
                }

                if (d is null || !XamlSanitizerOptions.IsValidAlias(d.Alias) || !seen.Add(d.Alias)
                    || (d.Version is not null && (d.Version.Length > 32 || !Protocol.ProtocolVersion.TryParse(d.Version, out _)))
                    || !ValidNames(d.Attributes, 64) || !ValidNames(d.PropertyElements, 32) || !ValidNames(d.UrlAttributes, 64))
                {
                    continue;
                }

                var copy = d.Clone();
                copy.Description = Cut(copy.Description);
                copy.Category = Cut(copy.Category);
                copy.Attributes = copy.Attributes.Distinct(StringComparer.Ordinal).ToList();
                copy.PropertyElements = copy.PropertyElements.Distinct(StringComparer.Ordinal).ToList();
                copy.UrlAttributes = copy.UrlAttributes.Distinct(StringComparer.Ordinal).ToList();
                result.Add(copy);
            }

            return result;

            static bool ValidNames(List<string>? names, int max) =>
                names is not null && names.Count <= max && names.All(n => n is { Length: > 0 and <= 128 } && !n.Any(char.IsWhiteSpace) && !n.Contains(':', StringComparison.Ordinal));

            static string? Cut(string? text) => text is null ? null : text.Length <= 256 ? text : text[..256];
        }

        /// <summary>
        /// The descriptor used for an alias in a client's session: a server manifest first, then the client's own descriptor,
        /// else <see langword="null"/> (common attributes only).
        /// </summary>
        public XamlControlDescriptor? ForClient(string alias, IEnumerable<XamlControlDescriptor>? clientControls) =>
            Find(alias) ?? clientControls?.FirstOrDefault(d => string.Equals(d.Alias, alias, StringComparison.Ordinal));

        /// <summary>
        /// Adds every registered control to <paramref name="options"/>: server manifests and (so that stored and file screens using
        /// them compile) the controls learned from clients.
        /// </summary>
        public XamlSanitizerOptions ApplyAll(XamlSanitizerOptions options)
        {
            foreach (var learned in Learned)
            {
                options.AddControl(learned);
            }

            foreach (var manifest in Manifests)
            {
                options.AddManifest(manifest);
            }

            return options;
        }
    }

    /// <summary>
    /// Cached view over <see cref="IXamlStore"/> (ARCHITECTURE §11): a snapshot of all records refreshed after
    /// <see cref="XamlROptions.StoreCacheTtl"/> and invalidated locally on save/delete; compiled screens are cached per ETag.
    /// </summary>
    internal sealed class StoredScreenCache(
        IXamlStore store,
        ControlManifestRegistry controls,
        IOptions<XamlROptions> options,
        TimeProvider time,
        ILogger<StoredScreenCache> logger)
    {
        private const int MaxCompiled = 1024;
        private readonly SemaphoreSlim _reload = new(1, 1);
        private readonly ConcurrentDictionary<string, CompiledScreen> _compiled = new(StringComparer.Ordinal);
        private volatile Snapshot? _snapshot;

        public IXamlStore Store => store;

        /// <summary>Stored screen ids (without the reserved resource pack key).</summary>
        public IEnumerable<string> ScreenIds => Current.Records.Keys.Where(k => k != Protocol.Authoring.ScreenIds.ResourcePackKey);

        private Snapshot Current
        {
            get
            {
                var snapshot = _snapshot;
                if (snapshot is null)
                {
                    ReloadAsync(CancellationToken.None).GetAwaiter().GetResult();
                    snapshot = _snapshot!;
                }

                return snapshot;
            }
        }

        public async ValueTask RefreshIfStaleAsync(CancellationToken cancellationToken)
        {
            var snapshot = _snapshot;
            if (snapshot is null || time.GetUtcNow() - snapshot.LoadedAt >= options.Value.StoreCacheTtl)
            {
                await ReloadAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task ReloadAsync(CancellationToken cancellationToken)
        {
            await _reload.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var records = await store.ListAsync(cancellationToken).ConfigureAwait(false);
                _snapshot = new Snapshot(records.ToDictionary(r => r.Key, StringComparer.Ordinal), time.GetUtcNow());
            }
            catch (Exception ex) when (ex is not OperationCanceledException && _snapshot is not null)
            {
                // Keep serving the previous snapshot when the store is temporarily unavailable.
                logger.LogWarning(ex, "Reloading the XAML store failed; serving cached screens.");
            }
            finally
            {
                _reload.Release();
            }
        }

        /// <summary>Forces the next access to reload from the store (after a local save or delete).</summary>
        public void Invalidate() => _snapshot = null;

        public XamlRecord? Find(string key) => Current.Records.TryGetValue(key, out var record) ? record : null;

        /// <summary>Sanitizer options screens are compiled and validated with: the configured allow-lists plus every control manifest.</summary>
        public XamlSanitizerOptions ServingOptions() => controls.ApplyAll(options.Value.Sanitizer.Clone());

        public CompiledScreen Compile(XamlRecord record)
        {
            // Learned controls change what compiles, so they are part of the key.
            var key = record.ETag + "|" + controls.LearnedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_compiled.TryGetValue(key, out var compiled))
            {
                return compiled;
            }

            compiled = AuthoringXaml.Compile(record.Xaml, ServingOptions());
            if (_compiled.Count >= MaxCompiled)
            {
                _compiled.Clear();
            }

            _compiled.TryAdd(key, compiled);
            return compiled;
        }

        /// <summary>Returns <see langword="true"/> when the client satisfies the screen's <c>xr:Meta</c> requirements.</summary>
        public static bool Satisfies(XamlScreenMeta meta, ClientHello client)
        {
            if (!ProtocolVersion.TryParse(client.AppVersion, out var app))
            {
                app = new Version(0, 0, 0);
            }

            if (meta.MinAppVersion is not null && (!ProtocolVersion.TryParse(meta.MinAppVersion, out var min) || app < min))
            {
                return false;
            }

            if (meta.MaxAppVersion is not null && (!ProtocolVersion.TryParse(meta.MaxAppVersion, out var max) || app > max))
            {
                return false;
            }

            if (!XamlDialect.Satisfies(meta.DialectVersion, client.DialectVersion))
            {
                return false;
            }

            if (meta.RequiresActions.Any(a => !client.SupportedActions.Contains(a, StringComparer.Ordinal))
                || meta.RequiresControls.Any(c => !ControlRequirement.IsSatisfied(c, client.SupportedControls, client.Controls)))
            {
                return false;
            }

            return meta.Platforms.Count == 0 || meta.Platforms.Contains(client.Platform, StringComparer.OrdinalIgnoreCase);
        }

        private sealed record Snapshot(IReadOnlyDictionary<string, XamlRecord> Records, DateTimeOffset LoadedAt);
    }

    /// <summary>Default <see cref="IResourcePackProvider"/>: the store record <c>_resources</c>, else the configured file, else <c>Screens/_theme.xaml</c>.</summary>
    internal sealed class ResourcePackProvider : IResourcePackProvider
    {
        private readonly StoredScreenCache _stored;
        private readonly ControlManifestRegistry _controls;
        private readonly HubPushSender _hub;
        private readonly ILogger<ResourcePackProvider> _logger;
        private readonly State? _file;
        private readonly ScreenFileCatalog _files;
        private volatile State? _fromStore;
        private volatile Tuple<string, State?>? _theme;

        public ResourcePackProvider(IEnumerable<ResourcePackSource> sources, StoredScreenCache stored, ControlManifestRegistry controls, HubPushSender hub, ScreenFileCatalog files, IServiceProvider services, ILogger<ResourcePackProvider> logger)
        {
            _stored = stored;
            _controls = controls;
            _hub = hub;
            _files = files;
            _logger = logger;
            var source = sources.LastOrDefault();
            if (source is null)
            {
                return;
            }

            var path = ContentPaths.Resolve(services, source.Path);
            var xaml = File.Exists(path) ? File.ReadAllText(path) : throw new FileNotFoundException($"Resource pack '{path}' was not found.", path);
            var (state, report) = Build(xaml, etag: null);
            _file = state ?? throw new InvalidOperationException(
                $"Resource pack '{path}' is invalid: {string.Join("; ", report.Diagnostics.Select(d => $"{d.Code} {d.Message} ({d.Line}:{d.Position})"))}");
        }

        public ResourcePack? Current => CurrentState()?.Pack is { } pack ? Copy(pack) : null;

        public IReadOnlyList<string> Keys => CurrentState()?.Keys ?? [];

        /// <summary>Store ETag of the current pack (<see langword="null"/> when it comes from the file).</summary>
        public string? StoreETag => CurrentState()?.ETag;

        public ValidationReport Validate(string xaml) => XamlLinter.ValidateResourcePack(xaml ?? string.Empty, _controls.ApplyAll(XamlSanitizerOptions.CreateDefault()));

        public async Task<(ResourcePack? Pack, ValidationReport Report)> UpdateAsync(string xaml, string? expectedETag, string? updatedBy, CancellationToken cancellationToken)
        {
            var (state, report) = Build(xaml ?? string.Empty, etag: null);
            if (state is null)
            {
                return (null, report);
            }

            var previous = Current?.Version;
            var record = await _stored.Store.SaveAsync(ScreenIds.ResourcePackKey, xaml!, expectedETag, updatedBy, cancellationToken).ConfigureAwait(false);
            _stored.Invalidate();
            _fromStore = state with { ETag = record.ETag };
            if (previous != state.Pack.Version)
            {
                _logger.LogInformation("Resource pack updated to version {Version}.", state.Pack.Version);
                await _hub.SendAllAsync([Copy(state.Pack)]).ConfigureAwait(false);
            }

            return (Copy(state.Pack), report);
        }

        private State? CurrentState()
        {
            if (_stored.Find(ScreenIds.ResourcePackKey) is not { } record)
            {
                return _file ?? ThemeState();
            }

            var cached = _fromStore;
            if (cached?.ETag == record.ETag)
            {
                return cached;
            }

            var (state, report) = Build(record.Xaml, record.ETag);
            if (state is null)
            {
                _logger.LogError("The stored resource pack is invalid and was ignored: {Diagnostics}", string.Join("; ", report.Diagnostics.Select(d => d.Message)));
                return _file ?? ThemeState();
            }

            _fromStore = state;
            return state;
        }

        /// <summary>The <c>Screens/_theme.xaml</c> pack (ARCHITECTURE §20), used when neither the store nor <c>AddResourcePack</c> has one.</summary>
        private State? ThemeState()
        {
            if (_files.Theme is not { } theme)
            {
                return null;
            }

            var key = TemplateHash.ComputeContent(theme.Xaml);
            var cached = _theme;
            if (cached is not null && cached.Item1 == key)
            {
                return cached.Item2;
            }

            var (state, report) = Build(theme.Xaml, etag: null);
            if (state is null)
            {
                _logger.LogError(
                    "Theme '{Source}' is invalid and was ignored: {Diagnostics}",
                    theme.Source,
                    string.Join("; ", report.Diagnostics.Select(d => $"{d.Code} {d.Message} ({d.Line}:{d.Position})")));
            }

            _theme = Tuple.Create(key, state);
            return state;
        }

        private static ResourcePack Copy(ResourcePack pack) => new() { Version = pack.Version, Xaml = pack.Xaml };

        private (State? State, ValidationReport Report) Build(string xaml, string? etag)
        {
            var report = Validate(xaml);
            if (!report.IsValid || report.NormalizedXaml is null)
            {
                return (null, report);
            }

            var normalized = report.NormalizedXaml;
            var keys = XDocument.Parse(normalized).Descendants()
                .Select(e => e.Attribute(XName.Get("Key", XamlNamespaces.Xaml2009))?.Value)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            var pack = new ResourcePack { Version = TemplateHash.ComputeContent(normalized), Xaml = normalized };
            return (new State(pack, keys, etag), report);
        }

        private sealed record State(ResourcePack Pack, IReadOnlyList<string> Keys, string? ETag);
    }

    /// <summary>The client whose screen is being rendered (lets the template engine apply <c>xr:Meta</c> gating to stored screens).</summary>
    internal static class TemplateRenderContext
    {
        private static readonly AsyncLocal<ClientHello?> Current = new();

        public static ClientHello? Client
        {
            get => Current.Value;
            set => Current.Value = value;
        }
    }

    /// <summary>
    /// Sanitized template content by hash (for <c>GET template/{hash}</c>) and sanitizer results by input, each a least-recently-used
    /// cache bounded by <see cref="XamlROptions.TemplateCacheSize"/> (at least 16), so a burst of new templates evicts only the
    /// coldest entries.
    /// </summary>
    internal sealed class TemplateContentCache(IOptions<XamlROptions> options)
    {
        private readonly LruCache<TemplateContent> _byHash = new();
        private readonly LruCache<XamlSanitizationResult> _sanitized = new();

        private int Capacity => Math.Max(16, options.Value.TemplateCacheSize);

        /// <summary>Number of cached template contents.</summary>
        public int Count => _byHash.Count;

        /// <summary>Adds (or refreshes the recency of) a template's content.</summary>
        public void Add(TemplateContent content) => _byHash.GetOrAdd(content.Hash, content, Capacity);

        public TemplateContent? Get(string hash) => _byHash.TryGet(hash, out var content) ? content : null;

        public XamlSanitizationResult Sanitize(XamlSanitizer sanitizer, string sanitizerKey, string xaml)
        {
            var key = sanitizerKey + "\u0000" + TemplateHash.ComputeContent(xaml);
            if (_sanitized.TryGet(key, out var cached))
            {
                return cached;
            }

            return _sanitized.GetOrAdd(key, sanitizer.Sanitize(xaml), Capacity);
        }
    }

    /// <summary>A small thread-safe least-recently-used cache with string keys.</summary>
    internal sealed class LruCache<TValue>
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, TValue>>> _map = new(StringComparer.Ordinal);
        private readonly LinkedList<KeyValuePair<string, TValue>> _order = new();

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _map.Count;
                }
            }
        }

        /// <summary>Returns the value and marks it most recently used.</summary>
        public bool TryGet(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TValue value)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        /// <summary>
        /// Returns the cached value for <paramref name="key"/> (marking it most recently used) or adds <paramref name="value"/>,
        /// evicting least recently used entries beyond <paramref name="capacity"/>.
        /// </summary>
        public TValue GetOrAdd(string key, TValue value, int capacity)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    _order.Remove(existing);
                    _order.AddFirst(existing);
                    return existing.Value.Value;
                }

                _map[key] = _order.AddFirst(new KeyValuePair<string, TValue>(key, value));
                while (_map.Count > Math.Max(1, capacity) && _order.Last is { } oldest)
                {
                    _order.RemoveLast();
                    _map.Remove(oldest.Value.Key);
                }

                return value;
            }
        }
    }

    /// <summary>
    /// Finds the policy for a screen id in <see cref="XamlROptions.ScreenPolicies"/>. Patterns are exact ids or contain <c>*</c>
    /// (any characters, <c>/</c> included); a pattern ending in <c>/*</c> also matches the bare prefix (<c>admin/*</c> matches
    /// <c>admin</c>), while <c>admin*</c> is a plain prefix that also matches <c>administrator</c>. Among matches the winner is,
    /// in order: an exact id, the most literal (non-<c>*</c>) characters, the longer pattern, the ordinally smaller pattern.
    /// The result therefore never depends on dictionary order.
    /// </summary>
    internal static class ScreenPolicyMatcher
    {
        public static string? Find(IReadOnlyDictionary<string, string> policies, string screenId)
        {
            string? best = null;
            string? bestPattern = null;
            foreach (var (pattern, policy) in policies)
            {
                if (Matches(pattern, screenId) && (bestPattern is null || Compare(pattern, bestPattern) > 0))
                {
                    best = policy;
                    bestPattern = pattern;
                }
            }

            return best;
        }

        /// <summary>Positive when <paramref name="a"/> is more specific than <paramref name="b"/>.</summary>
        internal static int Compare(string a, string b)
        {
            var exact = (!a.Contains('*', StringComparison.Ordinal)).CompareTo(!b.Contains('*', StringComparison.Ordinal));
            if (exact != 0)
            {
                return exact;
            }

            var literal = Literal(a).CompareTo(Literal(b));
            if (literal != 0)
            {
                return literal;
            }

            var length = a.Length.CompareTo(b.Length);
            return length != 0 ? length : -string.CompareOrdinal(a, b);

            static int Literal(string pattern) => pattern.Count(c => c != '*');
        }

        internal static bool Matches(string pattern, string value)
        {
            if (pattern.EndsWith("/*", StringComparison.Ordinal) && string.Equals(pattern[..^2], value, StringComparison.Ordinal))
            {
                return true;
            }

            var parts = pattern.Split('*');
            if (parts.Length == 1)
            {
                return string.Equals(pattern, value, StringComparison.Ordinal);
            }

            if (!value.StartsWith(parts[0], StringComparison.Ordinal) || !value.EndsWith(parts[^1], StringComparison.Ordinal))
            {
                return false;
            }

            var position = parts[0].Length;
            for (var i = 1; i < parts.Length - 1; i++)
            {
                var index = value.IndexOf(parts[i], position, StringComparison.Ordinal);
                if (index < 0)
                {
                    return false;
                }

                position = index + parts[i].Length;
            }

            return position <= value.Length - parts[^1].Length;
        }
    }
}
