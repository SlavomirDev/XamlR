using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Rendering;

/// <summary>
/// Device storage that lets a host work offline (ARCHITECTURE §23): the last version of every screen it showed (the template
/// is kept by hash in the template cache, the values here), the server's root screen id, and the queue of offline actions.
/// </summary>
public interface IOfflineStore
{
    /// <summary>The last <see cref="ShowScreen"/> of a screen, or <see langword="null"/>.</summary>
    ShowScreen? LoadSnapshot(string screenId, string? parameter);

    /// <summary>Stores a screen as it was shown; its template is kept in the template cache.</summary>
    void SaveSnapshot(ShowScreen show);

    /// <summary>The server's root screen id from the last hello.</summary>
    string? LoadRoot();

    /// <summary>Stores the server's root screen id.</summary>
    void SaveRoot(string screenId);

    /// <summary>Queued offline actions, oldest first.</summary>
    IReadOnlyList<QueuedEvent> LoadQueue();

    /// <summary>Replaces the queue.</summary>
    void SaveQueue(IReadOnlyList<QueuedEvent> events);

    /// <summary>Deletes every saved screen, the root and the queue. Used on sign-out so the next user of the device starts clean.</summary>
    void Clear();

    /// <summary>The values from the last response to a read-only action on a screen, or <see langword="null"/>. The default stores nothing.</summary>
    Dictionary<string, JsonElement>? LoadAnswer(string screenId, string? screenParameter, string action, string? parameter) => null;

    /// <summary>A named text entry stored next to the screens (used for shared source values and their owners), or <see langword="null"/>. The default stores nothing.</summary>
    /// <param name="name">Letters, digits and one <c>/</c>.</param>
    string? LoadNote(string name) => null;

    /// <summary>Stores a note; <see langword="null"/> deletes it. The default stores nothing.</summary>
    void SaveNote(string name, string? text)
    {
    }

    /// <summary>Stores the values from a response to a read-only action. The default stores nothing.</summary>
    void SaveAnswer(string screenId, string? screenParameter, string action, string? parameter, Dictionary<string, JsonElement> values)
    {
    }
}

/// <summary>An <see cref="IOfflineStore"/> in memory (tests, hosts without a file system).</summary>
public sealed class MemoryOfflineStore : IOfflineStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ShowScreen> _snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, JsonElement>> _answers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _notes = new(StringComparer.Ordinal);
    private List<QueuedEvent> _queue = [];
    private string? _root;

    /// <inheritdoc />
    public ShowScreen? LoadSnapshot(string screenId, string? parameter)
    {
        lock (_gate)
        {
            return _snapshots.GetValueOrDefault(OfflineKeys.Of(screenId, parameter));
        }
    }

    /// <inheritdoc />
    public void SaveSnapshot(ShowScreen show)
    {
        lock (_gate)
        {
            _snapshots[OfflineKeys.Of(show.ScreenId, show.Parameter)] = show;
        }
    }

    /// <inheritdoc />
    public string? LoadRoot() => _root;

    /// <inheritdoc />
    public void SaveRoot(string screenId) => _root = screenId;

    /// <inheritdoc />
    public IReadOnlyList<QueuedEvent> LoadQueue()
    {
        lock (_gate)
        {
            return _queue.ToArray();
        }
    }

    /// <inheritdoc />
    public void SaveQueue(IReadOnlyList<QueuedEvent> events)
    {
        lock (_gate)
        {
            _queue = [.. events];
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        lock (_gate)
        {
            _snapshots.Clear();
            _answers.Clear();
            _notes.Clear();
            _queue = [];
            _root = null;
        }
    }

    /// <inheritdoc />
    public string? LoadNote(string name)
    {
        lock (_gate)
        {
            return _notes.GetValueOrDefault(name);
        }
    }

    /// <inheritdoc />
    public void SaveNote(string name, string? text)
    {
        lock (_gate)
        {
            if (text is null)
            {
                _notes.Remove(name);
            }
            else
            {
                _notes[name] = text;
            }
        }
    }

    /// <inheritdoc />
    public Dictionary<string, JsonElement>? LoadAnswer(string screenId, string? screenParameter, string action, string? parameter)
    {
        lock (_gate)
        {
            return _answers.GetValueOrDefault(OfflineKeys.Of(screenId, screenParameter, action, parameter));
        }
    }

    /// <inheritdoc />
    public void SaveAnswer(string screenId, string? screenParameter, string action, string? parameter, Dictionary<string, JsonElement> values)
    {
        lock (_gate)
        {
            _answers[OfflineKeys.Of(screenId, screenParameter, action, parameter)] = values;
        }
    }
}

/// <summary>
/// An <see cref="IOfflineStore"/> in the app data folder under <c>xamlr/offline/{origin}/</c>; falls back to memory when there is
/// no app data folder. Snapshots, responses and notes are written in the background: only the newest value per file is written,
/// and reads are served from memory until it reaches disk. Each folder is bounded by entry count and size, evicting the least
/// recently used first. The queue is written synchronously because it holds the user's actions.
/// </summary>
internal sealed class FileOfflineStore(ILogger<FileOfflineStore> logger, XamlRClientOptions options, string? folder = null) : IOfflineStore
{
    private readonly MemoryOfflineStore _memory = new();
    private readonly object _gate = new();
    private readonly object _writes = new();
    private readonly Dictionary<string, string> _pending = new(StringComparer.Ordinal);
    private Task _writer = Task.CompletedTask;
    private List<QueuedEvent>? _queue;
    private int _saved;
    private int _cleared;

    /// <summary>Completes when all pending background writes are on disk (tests).</summary>
    internal Task WrittenAsync()
    {
        lock (_writes)
        {
            return _writer;
        }
    }

    public ShowScreen? LoadSnapshot(string screenId, string? parameter)
    {
        var path = PathOf("snapshots", OfflineKeys.Of(screenId, parameter) + ".json");
        if (path is null)
        {
            return _memory.LoadSnapshot(screenId, parameter);
        }

        try
        {
            return Read(path) is { } text ? ProtocolSerializer.DeserializeBatch(text).OfType<ShowScreen>().FirstOrDefault() : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "XamlR: the saved screen '{Screen}' could not be read; ignored.", screenId);
            return null;
        }
    }

    public Dictionary<string, JsonElement>? LoadAnswer(string screenId, string? screenParameter, string action, string? parameter)
    {
        var path = PathOf("answers", OfflineKeys.Of(screenId, screenParameter, action, parameter) + ".json");
        if (path is null)
        {
            return _memory.LoadAnswer(screenId, screenParameter, action, parameter);
        }

        try
        {
            return Read(path) is { } text ? ProtocolSerializer.DeserializeBatch(text).OfType<UpdateValues>().FirstOrDefault()?.Values : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "XamlR: the remembered answer of '{Action}' could not be read; ignored.", action);
            return null;
        }
    }

    public void SaveAnswer(string screenId, string? screenParameter, string action, string? parameter, Dictionary<string, JsonElement> values)
    {
        var path = PathOf("answers", OfflineKeys.Of(screenId, screenParameter, action, parameter) + ".json");
        if (path is null)
        {
            _memory.SaveAnswer(screenId, screenParameter, action, parameter, values);
            return;
        }

        WriteBehind(path, ProtocolSerializer.SerializeBatch([new UpdateValues { ScreenId = screenId, Values = values }]));
    }

    public void SaveSnapshot(ShowScreen show)
    {
        var path = PathOf("snapshots", OfflineKeys.Of(show.ScreenId, show.Parameter) + ".json");
        if (path is null)
        {
            _memory.SaveSnapshot(show);
            return;
        }

        WriteBehind(path, ProtocolSerializer.SerializeBatch([show]));
    }

    public string? LoadNote(string name)
    {
        var path = NotePath(name);
        if (path is null)
        {
            return _memory.LoadNote(name);
        }

        try
        {
            return Read(path) is { Length: > 0 } text ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "XamlR: the note '{Name}' could not be read; ignored.", name);
            return null;
        }
    }

    // A null note is queued like any other write, so ordering is preserved; writing empty text deletes the file.
    public void SaveNote(string name, string? text)
    {
        var path = NotePath(name);
        if (path is null)
        {
            _memory.SaveNote(name, text);
            return;
        }

        WriteBehind(path, text ?? string.Empty);
    }

    private string? NotePath(string name)
    {
        var cut = name.IndexOf('/', StringComparison.Ordinal);
        return cut < 0 ? PathOf(null, "note-" + name + ".txt") : PathOf(name[..cut], name[(cut + 1)..] + ".json");
    }

    public string? LoadRoot()
    {
        var path = PathOf(null, "root.txt");
        try
        {
            return path is null ? _memory.LoadRoot() : File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void SaveRoot(string screenId)
    {
        var path = PathOf(null, "root.txt");
        if (path is null)
        {
            _memory.SaveRoot(screenId);
            return;
        }

        Write(path, screenId);
    }

    public IReadOnlyList<QueuedEvent> LoadQueue()
    {
        var path = PathOf(null, "queue.json");
        if (path is null)
        {
            return _memory.LoadQueue();
        }

        lock (_gate)
        {
            if (_queue is { } known)
            {
                return known;
            }

            try
            {
                return _queue = File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), XamlRJsonContext.Default.ListQueuedEvent) ?? [] : [];
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "XamlR: the offline queue could not be read; it is kept for a later try.");
                return [];
            }
        }
    }

    public void SaveQueue(IReadOnlyList<QueuedEvent> events)
    {
        var path = PathOf(null, "queue.json");
        if (path is null)
        {
            _memory.SaveQueue(events);
            return;
        }

        lock (_gate)
        {
            _queue = events.ToList();
            Write(path, JsonSerializer.Serialize(_queue, XamlRJsonContext.Default.ListQueuedEvent));
        }
    }

    public void Clear()
    {
        _memory.Clear();
        var root = PathOf(null, "root.txt") is { } file ? Path.GetDirectoryName(file) : null;
        if (root is null)
        {
            return;
        }

        // Discard pending writes and bump the generation so nothing from the previous user is written after this point.
        Task writing;
        lock (_writes)
        {
            _cleared++;
            _pending.Clear();
            writing = _writer;
        }

        try
        {
            writing.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Failed writes are already logged.
        }

        lock (_gate)
        {
            _queue = null;
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "XamlR: the saved screens of '{Origin}' could not be deleted.", options.Origin ?? "default");
            }
        }
    }

    private string? Read(string path)
    {
        lock (_writes)
        {
            if (_pending.TryGetValue(path, out var text))
            {
                return text;
            }
        }

        if (!File.Exists(path))
        {
            return null;
        }

        var read = File.ReadAllText(path);
        try
        {
            // Touch the file so LRU eviction drops it last.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only the eviction order is affected.
        }

        return read;
    }

    private void WriteBehind(string path, string text)
    {
        lock (_writes)
        {
            _pending[path] = text;
            var generation = _cleared;
            _writer = _writer.ContinueWith(
                _ =>
                {
                    string? latest;
                    lock (_writes)
                    {
                        if (generation != _cleared || !_pending.TryGetValue(path, out latest))
                        {
                            return;
                        }
                    }

                    Write(path, latest);
                    lock (_writes)
                    {
                        if (_pending.TryGetValue(path, out var now) && ReferenceEquals(now, latest))
                        {
                            _pending.Remove(path);
                        }
                    }

                    if (++_saved % 16 == 1 && path.EndsWith(".json", StringComparison.Ordinal))
                    {
                        Prune(Path.GetDirectoryName(path)!);
                    }
                },
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    // Deletes the least recently used files beyond the entry and byte limits.
    private void Prune(string directory)
    {
        try
        {
            var count = 0;
            var bytes = 0L;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.json").OrderByDescending(static f => f.LastWriteTimeUtc).ToList())
            {
                count++;
                bytes += file.Length;
                if (count > options.OfflineMaxEntries || bytes > options.OfflineMaxBytes)
                {
                    file.Delete();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "XamlR: the saved screens could not be pruned.");
        }
    }

    private void Write(string path, string text)
    {
        try
        {
            if (text.Length == 0)
            {
                // Empty text means a deleted note.
                File.Delete(path);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "XamlR: {Path} could not be written.", Path.GetFileName(path));
        }
    }

    private string? PathOf(string? part, string file)
    {
        try
        {
            var root = Path.Combine(folder ?? Path.Combine(FileSystem.Current.AppDataDirectory, "xamlr", "offline"), options.Origin ?? "default");
            return part is null ? Path.Combine(root, file) : Path.Combine(root, part, file);
        }
        catch (Exception)
        {
            // No app data folder in this host (unit tests on plain net10.0).
            return null;
        }
    }
}

internal static class OfflineKeys
{
    public static string Of(string screenId, string? parameter) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(screenId + "\n" + (parameter ?? string.Empty))))[..32];

    public static string Of(string screenId, string? screenParameter, string action, string? parameter) =>
        Of(screenId + "\n" + action, (screenParameter ?? string.Empty) + "\n" + (parameter ?? string.Empty));
}
