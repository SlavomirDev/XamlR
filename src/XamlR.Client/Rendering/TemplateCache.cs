using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Rendering;

/// <summary>A cached screen template: sanitized XAML plus its rules, keyed by the server's content hash.</summary>
/// <param name="Hash">Template hash (<see cref="TemplateHash"/>).</param>
/// <param name="SanitizedXaml">XAML as produced by the client sanitizer (sanitized again on every hit, see <see cref="XamlLoader.LoadCached(string?)"/>).</param>
/// <param name="Rules">Rules sent with the template.</param>
public sealed record CachedTemplate(string Hash, string SanitizedXaml, IReadOnlyList<ScreenRule> Rules);

/// <summary>
/// Client template cache (ARCHITECTURE §10): templates by content hash, announced to the server in
/// <c>ClientHello.CachedTemplateHashes</c> so it can omit XAML it knows the client has.
/// </summary>
public interface ITemplateCache
{
    /// <summary>
    /// Selects the cache namespace (app version, dialect and allow-list fingerprint). Entries are kept when it changes so an updated app
    /// can still open saved screens offline; every hit is sanitized again with the running app's rules, and entries that no longer pass
    /// are dropped at that point.
    /// </summary>
    /// <param name="cacheNamespace">Namespace key.</param>
    void EnsureNamespace(string cacheNamespace);

    /// <summary>Gets a template; corrupted entries are deleted and reported as a miss.</summary>
    /// <param name="hash">Template hash.</param>
    /// <param name="template">The template on a hit.</param>
    bool TryGet(string hash, [NotNullWhen(true)] out CachedTemplate? template);

    /// <summary>Stores a template (verified by the caller), evicting least recently used entries over the bounds.</summary>
    /// <param name="template">Template.</param>
    void Set(CachedTemplate template);

    /// <summary>Removes a template.</summary>
    /// <param name="hash">Template hash.</param>
    void Remove(string hash);

    /// <summary>Cached hashes, most recently used first.</summary>
    /// <param name="max">Maximum number of hashes.</param>
    IReadOnlyList<string> RecentHashes(int max);
}

/// <summary>File system used by <see cref="TemplateCache"/> (one flat directory). Replaceable for tests.</summary>
public interface ITemplateFileStore
{
    /// <summary>Names of all files in the store.</summary>
    IEnumerable<string> ListFiles();

    /// <summary>Reads a file, or returns <see langword="null"/> when it does not exist.</summary>
    /// <param name="name">File name (no directories).</param>
    string? ReadText(string name);

    /// <summary>Writes a file atomically (temporary file + rename), replacing an existing one.</summary>
    /// <param name="name">File name (no directories).</param>
    /// <param name="content">Content.</param>
    void WriteTextAtomic(string name, string content);

    /// <summary>Deletes a file if it exists.</summary>
    /// <param name="name">File name (no directories).</param>
    void Delete(string name);
}

/// <summary>Default store: <c>FileSystem.AppDataDirectory/xamlr/templates</c>. Without an app data directory (unit tests) it stores nothing.</summary>
internal sealed class AppDataTemplateFileStore : ITemplateFileStore
{
    private readonly Lazy<string?> _directory = new(() =>
    {
        try
        {
            var path = Path.Combine(FileSystem.Current.AppDataDirectory, "xamlr", "templates");
            Directory.CreateDirectory(path);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    });

    public IEnumerable<string> ListFiles() =>
        _directory.Value is { } dir ? Directory.EnumerateFiles(dir).Select(Path.GetFileName).OfType<string>() : [];

    public string? ReadText(string name) =>
        _directory.Value is { } dir && File.Exists(Path.Combine(dir, Safe(name))) ? File.ReadAllText(Path.Combine(dir, Safe(name))) : null;

    public void WriteTextAtomic(string name, string content)
    {
        if (_directory.Value is not { } dir)
        {
            return;
        }

        var target = Path.Combine(dir, Safe(name));
        var temp = target + ".tmp";
        File.WriteAllText(temp, content, Encoding.UTF8);
        File.Move(temp, target, overwrite: true);
    }

    public void Delete(string name)
    {
        if (_directory.Value is { } dir)
        {
            File.Delete(Path.Combine(dir, Safe(name)));
        }
    }

    private static string Safe(string name) =>
        name.Length == 0 || name != Path.GetFileName(name) || name.Contains("..", StringComparison.Ordinal)
            ? throw new ArgumentException($"Invalid cache file name '{name}'.", nameof(name))
            : name;
}

/// <summary>
/// Default <see cref="ITemplateCache"/>: an in-memory LRU over <see cref="ITemplateFileStore"/>. Entries are
/// <c>{hash}.json</c> (file name = validated hash only); <c>index.txt</c> keeps the LRU order and sizes; <c>namespace.txt</c>
/// the namespace. Bounded by <see cref="XamlRClientOptions.TemplateCacheMaxEntries"/> and
/// <see cref="XamlRClientOptions.TemplateCacheMaxBytes"/>. All I/O failures are logged and degrade to a miss.
/// </summary>
public sealed class TemplateCache : ITemplateCache
{
    private const string IndexFile = "index.txt";
    private const string NamespaceFile = "namespace.txt";
    private const string EntrySuffix = ".json";

    private readonly ITemplateFileStore _store;
    private readonly ILogger<TemplateCache> _logger;
    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private readonly Lock _gate = new();
    private readonly LinkedList<string> _lru = new();
    private readonly Dictionary<string, (LinkedListNode<string> Node, long Size, CachedTemplate? Value)> _entries = new(StringComparer.Ordinal);
    private bool _loaded;
    private long _bytes;

    /// <summary>Creates the cache. Used by dependency injection.</summary>
    /// <param name="store">File store.</param>
    /// <param name="options">Client options (bounds).</param>
    /// <param name="logger">Logger.</param>
    public TemplateCache(ITemplateFileStore store, XamlRClientOptions options, ILogger<TemplateCache> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger;
        _maxEntries = Math.Max(1, options.TemplateCacheMaxEntries);
        _maxBytes = Math.Max(1, options.TemplateCacheMaxBytes);
    }

    /// <summary>Number of cached templates.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                EnsureLoaded();
                return _entries.Count;
            }
        }
    }

    /// <summary>Total size of the cached entries in bytes (UTF-8 JSON).</summary>
    public long Bytes
    {
        get
        {
            lock (_gate)
            {
                EnsureLoaded();
                return _bytes;
            }
        }
    }

    /// <inheritdoc />
    public void EnsureNamespace(string cacheNamespace)
    {
        ArgumentNullException.ThrowIfNull(cacheNamespace);
        lock (_gate)
        {
            var stored = Try(() => _store.ReadText(NamespaceFile), null)?.Trim();
            if (stored == cacheNamespace)
            {
                EnsureLoaded();
                return;
            }

            _logger.LogInformation("XamlR: template cache namespace changed; the entries are sanitized again when used.");
            EnsureLoaded();
            Try(() => _store.WriteTextAtomic(NamespaceFile, cacheNamespace));
        }
    }

    /// <inheritdoc />
    public bool TryGet(string hash, [NotNullWhen(true)] out CachedTemplate? template)
    {
        template = null;
        if (!TemplateHash.IsValid(hash))
        {
            return false;
        }

        lock (_gate)
        {
            EnsureLoaded();
            if (!_entries.TryGetValue(hash, out var entry))
            {
                return false;
            }

            var value = entry.Value ?? ReadEntry(hash);
            if (value is null)
            {
                _logger.LogWarning("XamlR: cached template {Hash} is corrupted; deleted.", hash);
                RemoveCore(hash);
                SaveIndex();
                return false;
            }

            _entries[hash] = (entry.Node, entry.Size, value);
            if (!ReferenceEquals(_lru.First, entry.Node))
            {
                _lru.Remove(entry.Node);
                _lru.AddFirst(entry.Node);
                SaveIndex();
            }

            template = value;
            return true;
        }
    }

    /// <inheritdoc />
    public void Set(CachedTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!TemplateHash.IsValid(template.Hash) || string.IsNullOrEmpty(template.SanitizedXaml))
        {
            return;
        }

        var json = JsonSerializer.Serialize(
            new TemplateContent { Hash = template.Hash, Xaml = template.SanitizedXaml, Rules = [.. template.Rules] },
            XamlRJsonContext.Default.TemplateContent);
        long size = Encoding.UTF8.GetByteCount(json);
        if (size > _maxBytes)
        {
            _logger.LogDebug("XamlR: template {Hash} ({Size} bytes) exceeds the cache size and is not cached.", template.Hash, size);
            return;
        }

        lock (_gate)
        {
            EnsureLoaded();
            if (!Try(() => _store.WriteTextAtomic(template.Hash + EntrySuffix, json)))
            {
                return;
            }

            RemoveCore(template.Hash, deleteFile: false);
            var node = _lru.AddFirst(template.Hash);
            _entries[template.Hash] = (node, size, template);
            _bytes += size;
            while (_entries.Count > _maxEntries || _bytes > _maxBytes)
            {
                var oldest = _lru.Last!.Value;
                RemoveCore(oldest);
            }

            SaveIndex();
        }
    }

    /// <inheritdoc />
    public void Remove(string hash)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (RemoveCore(hash))
            {
                SaveIndex();
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> RecentHashes(int max)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _lru.Take(Math.Max(0, max)).ToArray();
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        var files = Try(() => _store.ListFiles().ToHashSet(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        var index = Try(() => _store.ReadText(IndexFile), null) ?? string.Empty;
        foreach (var line in index.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ');
            if (parts.Length != 2 || !TemplateHash.IsValid(parts[0]) || _entries.ContainsKey(parts[0]) ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) ||
                !files.Contains(parts[0] + EntrySuffix) || _entries.Count >= _maxEntries || _bytes + size > _maxBytes)
            {
                continue;
            }

            var node = _lru.AddLast(parts[0]);
            _entries[parts[0]] = (node, size, null);
            _bytes += size;
        }

        // Orphans (crash between writes, evicted over the bounds, foreign files) are deleted.
        foreach (var file in files)
        {
            if (file is IndexFile or NamespaceFile)
            {
                continue;
            }

            var hash = file.EndsWith(EntrySuffix, StringComparison.Ordinal) ? file[..^EntrySuffix.Length] : null;
            if (hash is null || !_entries.ContainsKey(hash))
            {
                Try(() => _store.Delete(file));
            }
        }
    }

    private CachedTemplate? ReadEntry(string hash)
    {
        var json = Try(() => _store.ReadText(hash + EntrySuffix), null);
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            var content = JsonSerializer.Deserialize(json, XamlRJsonContext.Default.TemplateContent);
            if (content is null || content.Hash != hash || string.IsNullOrEmpty(content.Xaml))
            {
                return null;
            }

            return new CachedTemplate(content.Hash, content.Xaml, content.Rules ?? []);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private bool RemoveCore(string hash, bool deleteFile = true)
    {
        if (!_entries.Remove(hash, out var entry))
        {
            if (deleteFile && TemplateHash.IsValid(hash))
            {
                Try(() => _store.Delete(hash + EntrySuffix));
            }

            return false;
        }

        _lru.Remove(entry.Node);
        _bytes -= entry.Size;
        if (deleteFile)
        {
            Try(() => _store.Delete(hash + EntrySuffix));
        }

        return true;
    }

    private void SaveIndex()
    {
        var text = new StringBuilder();
        foreach (var hash in _lru)
        {
            text.Append(hash).Append(' ').Append(_entries[hash].Size.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        Try(() => _store.WriteTextAtomic(IndexFile, text.ToString()));
    }

    private bool Try(System.Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "XamlR: template cache I/O failed.");
            return false;
        }
    }

    private T Try<T>(Func<T> func, T fallback)
    {
        try
        {
            return func();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "XamlR: template cache I/O failed.");
            return fallback;
        }
    }
}
