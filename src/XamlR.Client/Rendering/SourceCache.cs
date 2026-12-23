using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Rendering;

/// <summary>
/// Values of shared data sources, stored once for every screen that shows them, like a browser's HTTP cache keyed by URL
/// (ARCHITECTURE §28). Entries are keyed by source name and resolved parameters and live in the origin's offline store: per user,
/// bounded, cleared on sign-out. A saved screen keeps only its own values; shared source values are filled in from here, so the
/// newest value appears on every screen, online or offline.
/// </summary>
/// <remarks>Thread-safe: screens are applied on the UI thread and prefetched off it.</remarks>
internal sealed class SourceCache(Func<IOfflineStore> store, Func<int> maxEntries, ILogger logger)
{
    private const int Version = 1;
    private const string IndexNote = "sources";
    private const long MaxMemory = 12L * 1024 * 1024;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _read;
    private long _uses;

    /// <summary>Raised when the displayed value of a source changes: source id, new value, and whether it is a local pending value not yet confirmed by the server.</summary>
    public event Action<string, JsonElement, bool>? Changed;

    /// <summary>The cache key of a source: a hash of its name and its parameters as resolved for the screen.</summary>
    public static string IdOf(DataSourceRef source, string? screenParameter)
    {
        var text = new StringBuilder(source.Name);
        foreach (var pair in source.Parameters.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            text.Append('\n').Append(pair.Key).Append('=').Append(pair.Value == "$parameter" ? screenParameter ?? string.Empty : pair.Value);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    /// <summary>The value to display for a source: the local pending value if any, otherwise the server's last value.</summary>
    public JsonElement? Find(string id)
    {
        lock (_gate)
        {
            return Load(id) is { } entry ? entry.Pending ?? entry.Value : null;
        }
    }

    /// <summary>Stores the server's current value for a source.</summary>
    /// <param name="id">The source's cache key.</param>
    /// <param name="source">The source as the screen declares it.</param>
    /// <param name="screenId">The declaring screen.</param>
    /// <param name="parameter">The screen's parameter.</param>
    /// <param name="value">The value.</param>
    /// <param name="tag">The value's tag, if the server sent one.</param>
    /// <param name="keepPending">Keep the local pending value displayed, for a response that cannot reflect it yet.</param>
    public void Put(string id, DataSourceRef source, string screenId, string? parameter, JsonElement value, string? tag, bool keepPending = false)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            return;
        }

        bool changed;
        JsonElement shown;
        bool pending;
        lock (_gate)
        {
            var entry = Load(id);
            var known = entry is not null;
            var before = entry?.Pending ?? entry?.Value;
            entry ??= new Entry(id);
            var meta = !known || entry.Stale || entry.ScreenId != screenId || entry.Key != source.Key || entry.Parameter != parameter;
            var same = entry.Value is { } old && old.ValueKind == value.ValueKind && old.GetRawText() == value.GetRawText();
            var write = !same || entry.Tag != tag || (entry.Pending is not null && !keepPending);
            entry.Name = source.Name;
            (entry.ScreenId, entry.Parameter, entry.Key) = (screenId, parameter, source.Key);
            entry.Stale = false;
            if (!same)
            {
                entry.Value = value.Clone();
            }

            entry.Tag = tag;
            if (!keepPending)
            {
                entry.Pending = null;
            }

            Touch(entry);
            _entries[id] = entry;
            shown = (entry.Pending ?? entry.Value)!.Value;
            pending = entry.Pending is not null;
            changed = before is not { } was || was.ValueKind != shown.ValueKind || was.GetRawText() != shown.GetRawText();
            if (write)
            {
                Save(entry);
            }

            if (meta)
            {
                SaveIndex();
            }
        }

        if (changed)
        {
            Changed?.Invoke(id, shown, pending);
        }
    }

    /// <summary>The server confirmed that the cached value with this tag is still current.</summary>
    public void Confirm(string id, DataSourceRef source, string screenId, string? parameter, string tag, bool keepPending = false)
    {
        JsonElement? value;
        lock (_gate)
        {
            value = Load(id) is { } entry && entry.Tag == tag ? entry.Value : null;
        }

        if (value is { } known)
        {
            Put(id, source, screenId, parameter, known, tag, keepPending);
        }
    }

    /// <summary>Records a local change made offline; it is displayed on every screen until the server sends a new value.</summary>
    public void Wait(string id, JsonElement value)
    {
        lock (_gate)
        {
            if (Load(id) is not { } entry)
            {
                return;
            }

            entry.Pending = value.Clone();
            Touch(entry);
            Save(entry);
        }

        Changed?.Invoke(id, value, true);
    }

    /// <summary>The cached tag and value of a source, or nulls when no tagged value is cached.</summary>
    public (string? Tag, JsonElement? Value) Known(string id)
    {
        lock (_gate)
        {
            return Load(id) is { Tag: not null } entry ? (entry.Tag, entry.Value) : (null, null);
        }
    }

    /// <summary>Marks the matching sources as stale; returns <c>true</c> when any of them is cached.</summary>
    /// <param name="names">Names; a trailing <c>*</c> matches any ending.</param>
    public bool MarkStale(IReadOnlyCollection<string> names)
    {
        lock (_gate)
        {
            Read();
            var any = false;
            var moved = false;
            foreach (var entry in _entries.Values.Where(e => names.Any(n => Matches(n, e.Name))))
            {
                moved |= !entry.Stale;
                entry.Stale = any = true;
            }

            if (moved)
            {
                SaveIndex();
            }

            return any;
        }
    }

    /// <summary>Stale sources to re-request, most recently used first.</summary>
    public IReadOnlyList<(string Id, SourceRequest Request, DataSourceRef Source)> Stale(int max)
    {
        lock (_gate)
        {
            Read();
            return _entries.Values.Where(static e => e.Stale).OrderByDescending(static e => e.Used).Take(max)
                .Select(e => (e.Id, new SourceRequest { ScreenId = e.ScreenId, Parameter = e.Parameter, Key = e.Key, Tag = Load(e.Id)?.Tag }, new DataSourceRef { Key = e.Key, Name = e.Name }))
                .ToList();
        }
    }

    /// <summary>Whether any source is stale.</summary>
    public bool AnyStale
    {
        get
        {
            lock (_gate)
            {
                Read();
                return _entries.Values.Any(static e => e.Stale);
            }
        }
    }

    /// <summary>Clears the stale flag until the source is invalidated again; used when the server had no value for it.</summary>
    public void Settle(string id)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var entry) && entry.Stale)
            {
                entry.Stale = false;
                SaveIndex();
            }
        }
    }

    /// <summary>Removes a source the user may no longer see.</summary>
    public void Forget(string id)
    {
        lock (_gate)
        {
            if (_entries.Remove(id))
            {
                store().SaveNote(NoteOf(id), null);
                SaveIndex();
            }
        }
    }

    /// <summary>Clears the in-memory state. The store itself is cleared by the sign-out path.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _entries.Clear();
            _read = false;
        }
    }

    // Screens

    /// <summary>The screen as it is saved: without the values of its shared sources.</summary>
    public static ShowScreen Own(ShowScreen show)
    {
        var shared = SharedKeys(show.DataSources);
        return shared.Count == 0 ? show : Copy(show, show.Values.Where(v => !shared.Contains(v.Key)));
    }

    /// <summary>A saved screen with its shared source values filled in; <see langword="null"/> when one of them is missing, treated as not saved.</summary>
    public ShowScreen? Filled(ShowScreen? saved)
    {
        if (saved is null || SharedKeys(saved.DataSources).Count == 0)
        {
            return saved;
        }

        var full = Copy(saved, saved.Values);
        foreach (var source in saved.DataSources.Where(static d => d.Shared))
        {
            if (Find(IdOf(source, saved.Parameter)) is { } value)
            {
                if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    full.Values.Remove(source.Key);
                }
                else
                {
                    full.Values[source.Key] = value;
                }
            }
            else if (!full.Values.ContainsKey(source.Key))
            {
                return null;
            }
        }

        return full;
    }

    /// <summary>What this device already has of a screen, so the server can omit it.</summary>
    public Had Have(ShowScreen? saved)
    {
        var values = new Dictionary<string, (string Tag, JsonElement Value)>(StringComparer.Ordinal);
        foreach (var source in saved?.DataSources.Where(static d => d.Shared) ?? [])
        {
            if (Known(IdOf(source, saved!.Parameter)) is ({ } tag, { } value))
            {
                values[source.Key] = (tag, value);
            }
        }

        return new Had(saved, values);
    }

    /// <summary>
    /// Fills in what the server omitted because the device has it, and caches the shared source values the screen carries. Returns
    /// <c>false</c> when something the server assumed is missing; the caller then requests the full screen.
    /// </summary>
    public bool Complete(ShowScreen show, Had? had, bool keepPending = false)
    {
        if (show.Same)
        {
            if (had?.Saved is not { } saved || saved.Tag != show.Tag)
            {
                return false;
            }

            show.Same = false;
            show.Title = saved.Title;
            show.RenderMode = saved.RenderMode;
            show.XamlHash ??= saved.XamlHash;
            show.DataSources = saved.DataSources;
            show.OfflineActions = saved.OfflineActions;
            foreach (var pair in saved.Values)
            {
                show.Values.TryAdd(pair.Key, pair.Value);
            }
        }

        var shared = (show.DataSources ?? []).Where(static d => d.Shared).ToList();
        foreach (var source in shared)
        {
            if (show.Values.ContainsKey(source.Key) || show.Tags?.GetValueOrDefault(source.Key) is not { } tag)
            {
                continue;
            }

            if (had is not null && had.Values.TryGetValue(source.Key, out var theirs) && theirs.Tag == tag)
            {
                show.Values[source.Key] = theirs.Value;
            }
            else if (Known(IdOf(source, show.Parameter)) is ({ } known, { } value) && known == tag)
            {
                show.Values[source.Key] = value;
            }
            else
            {
                return false;
            }
        }

        foreach (var source in shared)
        {
            var id = IdOf(source, show.Parameter);
            var tag = show.Tags?.GetValueOrDefault(source.Key);
            if (tag is null && Find(id) is { } last && (!show.Values.TryGetValue(source.Key, out var none) || none.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined))
            {
                // The server could not load it: keep the cached value and mark it stale for a later retry.
                show.Values[source.Key] = last;
                MarkStale([source.Name]);
                continue;
            }

            if (show.Values.TryGetValue(source.Key, out var value))
            {
                Put(id, source, show.ScreenId, show.Parameter, value, tag, keepPending);
            }
        }

        return true;
    }

    private static HashSet<string> SharedKeys(IEnumerable<DataSourceRef>? sources) =>
        (sources ?? []).Where(static d => d.Shared).Select(static d => d.Key).ToHashSet(StringComparer.Ordinal);

    private static ShowScreen Copy(ShowScreen show, IEnumerable<KeyValuePair<string, JsonElement>> values) => new()
    {
        ScreenId = show.ScreenId, Rev = show.Rev, RenderMode = show.RenderMode, Title = show.Title, Parameter = show.Parameter, XamlHash = show.XamlHash,
        Xaml = show.Xaml, Rules = show.Rules, DataSources = show.DataSources, OfflineActions = show.OfflineActions, Tag = show.Tag,
        Values = new Dictionary<string, JsonElement>(values, StringComparer.Ordinal),
    };

    private static bool Matches(string pattern, string name) =>
        pattern.EndsWith('*') ? name.StartsWith(pattern.AsSpan(0, pattern.Length - 1), StringComparison.Ordinal) : string.Equals(pattern, name, StringComparison.Ordinal);

    // Store

    private static string NoteOf(string id) => "sources/" + id;

    // Returns the entry with its value loaded from memory or the store; null when missing or unreadable.
    private Entry? Load(string id)
    {
        Read();
        if (!_entries.TryGetValue(id, out var entry))
        {
            return null;
        }

        if (entry.Value is not null)
        {
            entry.Used = ++_uses;
            return entry;
        }

        try
        {
            if (store().LoadNote(NoteOf(id)) is { } text)
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (root.GetProperty("v").GetInt32() == Version && root.GetProperty("n").GetString() == entry.Name)
                {
                    entry.Value = root.GetProperty("value").Clone();
                    entry.Pending = root.TryGetProperty("pending", out var pending) ? pending.Clone() : null;
                    entry.Tag = root.TryGetProperty("t", out var tag) ? tag.GetString() : null;
                    Touch(entry, text.Length);
                    return entry;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            logger.LogWarning(ex, "XamlR: the kept value of '{Source}' could not be read; dropped.", entry.Name);
        }

        _entries.Remove(id);
        return null;
    }

    private void Read()
    {
        if (_read)
        {
            return;
        }

        _read = true;
        try
        {
            if (store().LoadNote(IndexNote) is not { } text)
            {
                return;
            }

            using var document = JsonDocument.Parse(text);
            if (document.RootElement.GetProperty("v").GetInt32() != Version)
            {
                return;
            }

            foreach (var item in document.RootElement.GetProperty("e").EnumerateArray())
            {
                var entry = new Entry(item.GetProperty("i").GetString() ?? string.Empty)
                {
                    Name = item.GetProperty("n").GetString() ?? string.Empty,
                    ScreenId = item.GetProperty("s").GetString() ?? string.Empty,
                    Parameter = item.TryGetProperty("p", out var parameter) ? parameter.GetString() : null,
                    Key = item.GetProperty("k").GetString() ?? string.Empty,
                    Stale = item.TryGetProperty("x", out var stale) && stale.ValueKind == JsonValueKind.True,
                    Used = ++_uses,
                };
                if (entry.Id.Length == 32 && entry.Id.All(char.IsAsciiHexDigitLower))
                {
                    _entries.TryAdd(entry.Id, entry);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            logger.LogWarning(ex, "XamlR: the list of kept values could not be read; dropped.");
            _entries.Clear();
        }
    }

    private void Touch(Entry entry, int size = 0)
    {
        entry.Used = ++_uses;
        if (size > 0)
        {
            entry.Size = size;
        }

        // Beyond the entry limit, evict the least recently used entries from memory and the store. Beyond the memory limit, drop
        // only their in-memory values; they reload from the store on demand.
        if (_entries.Count > maxEntries())
        {
            foreach (var old in _entries.Values.Where(e => e != entry).OrderBy(static e => e.Used).Take(_entries.Count - maxEntries()).ToList())
            {
                _entries.Remove(old.Id);
                store().SaveNote(NoteOf(old.Id), null);
            }
        }

        var held = _entries.Values.Where(static e => e.Value is not null).Sum(static e => (long)e.Size);
        if (held > MaxMemory)
        {
            foreach (var old in _entries.Values.Where(e => e.Value is not null && e != entry).OrderBy(static e => e.Used))
            {
                held -= old.Size;
                old.Value = old.Pending = null;
                if (held <= MaxMemory)
                {
                    break;
                }
            }
        }
    }

    private void Save(Entry entry)
    {
        var text = Text(writer =>
        {
            writer.WriteNumber("v", Version);
            writer.WriteString("n", entry.Name);
            if (entry.Tag is not null)
            {
                writer.WriteString("t", entry.Tag);
            }

            writer.WritePropertyName("value");
            entry.Value!.Value.WriteTo(writer);
            if (entry.Pending is { } pending)
            {
                writer.WritePropertyName("pending");
                pending.WriteTo(writer);
            }
        });
        entry.Size = text.Length;
        store().SaveNote(NoteOf(entry.Id), text);
    }

    private void SaveIndex() => store().SaveNote(IndexNote, Text(writer =>
    {
        writer.WriteNumber("v", Version);
        writer.WriteStartArray("e");
        foreach (var entry in _entries.Values.OrderBy(static e => e.Used))
        {
            writer.WriteStartObject();
            writer.WriteString("i", entry.Id);
            writer.WriteString("n", entry.Name);
            writer.WriteString("s", entry.ScreenId);
            if (entry.Parameter is not null)
            {
                writer.WriteString("p", entry.Parameter);
            }

            writer.WriteString("k", entry.Key);
            if (entry.Stale)
            {
                writer.WriteBoolean("x", true);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }));

    private static string Text(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>What the device had of a screen when it requested it.</summary>
    internal sealed record Had(ShowScreen? Saved, IReadOnlyDictionary<string, (string Tag, JsonElement Value)> Values)
    {
        /// <summary>The <c>XamlR-Have</c> header value.</summary>
        public string? Header =>
            new SourceTags(Saved?.Tag, Values.ToDictionary(static v => v.Key, static v => v.Value.Tag, StringComparer.Ordinal)).ToHeader();
    }

    private sealed class Entry(string id)
    {
        public string Id { get; } = id;

        public string Name { get; set; } = string.Empty;

        public string ScreenId { get; set; } = string.Empty;

        public string? Parameter { get; set; }

        public string Key { get; set; } = string.Empty;

        public bool Stale { get; set; }

        public string? Tag { get; set; }

        public JsonElement? Value { get; set; }

        public JsonElement? Pending { get; set; }

        public long Used { get; set; }

        public int Size { get; set; }
    }
}
