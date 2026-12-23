using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using XamlR.Client.Actions;

namespace XamlR.Client.Rendering;

/// <summary>
/// Picked files queued on the device until the server is reachable (ARCHITECTURE §19, §23), kept in the origin's offline store.
/// Each entry records the screen it was picked on, the screen's values at that time and the timestamp. Cleared on sign-out with
/// the rest of the store.
/// </summary>
internal sealed class PendingUploads(Func<IOfflineStore> store, ILogger logger)
{
    private const string IndexNote = "uploads";
    private const int Version = 1;
    private readonly object _gate = new();

    /// <summary>Number of queued uploads.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return Read().Count;
            }
        }
    }

    /// <summary>Queues the files.</summary>
    public void Add(string screenId, string? parameter, string key, string handler, string values, IReadOnlyList<PickedFile> files)
    {
        lock (_gate)
        {
            var all = Read();
            foreach (var file in files)
            {
                var upload = new Upload(Guid.NewGuid().ToString("N"), screenId, parameter, key, handler, values, file.Name, file.ContentType, DateTimeOffset.UtcNow);
                store().SaveNote(NoteOf(upload.Id), Convert.ToBase64String(file.Content.Span));
                all.Add(upload);
            }

            Save(all);
        }
    }

    /// <summary>Queued uploads, oldest first.</summary>
    public IReadOnlyList<Upload> All()
    {
        lock (_gate)
        {
            return [.. Read()];
        }
    }

    /// <summary>The file content of an upload; <see langword="null"/> when it is missing or unreadable.</summary>
    public PickedFile? Load(Upload upload)
    {
        try
        {
            return store().LoadNote(NoteOf(upload.Id)) is { Length: > 0 } text && Convert.FromBase64String(text) is var bytes
                ? new PickedFile(upload.Name, upload.ContentType, bytes.Length, bytes)
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Removes an upload that completed or was permanently rejected.</summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            var all = Read();
            if (all.RemoveAll(u => u.Id == id) > 0)
            {
                Save(all);
            }

            store().SaveNote(NoteOf(id), null);
        }
    }

    private static string NoteOf(string id) => "uploads/" + id;

    private List<Upload> Read()
    {
        try
        {
            if (store().LoadNote(IndexNote) is not { } text)
            {
                return [];
            }

            using var document = JsonDocument.Parse(text);
            if (document.RootElement.GetProperty("v").GetInt32() != Version)
            {
                return [];
            }

            return [.. document.RootElement.GetProperty("u").EnumerateArray().Select(static u => new Upload(
                u.GetProperty("i").GetString()!, u.GetProperty("s").GetString()!, u.TryGetProperty("p", out var p) ? p.GetString() : null,
                u.GetProperty("k").GetString()!, u.GetProperty("h").GetString()!, u.GetProperty("x").GetString() ?? "{}", u.GetProperty("n").GetString() ?? "file",
                u.TryGetProperty("c", out var c) ? c.GetString() : null, DateTimeOffset.Parse(u.GetProperty("a").GetString()!, CultureInfo.InvariantCulture)))];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentNullException)
        {
            logger.LogWarning(ex, "XamlR: the list of waiting uploads could not be read; dropped.");
            return [];
        }
    }

    private void Save(List<Upload> all)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            writer.WriteStartArray("u");
            foreach (var u in all)
            {
                writer.WriteStartObject();
                writer.WriteString("i", u.Id);
                writer.WriteString("s", u.ScreenId);
                if (u.Parameter is not null)
                {
                    writer.WriteString("p", u.Parameter);
                }

                writer.WriteString("k", u.Key);
                writer.WriteString("h", u.Handler);
                writer.WriteString("x", u.Values);
                writer.WriteString("n", u.Name);
                if (u.ContentType is not null)
                {
                    writer.WriteString("c", u.ContentType);
                }

                writer.WriteString("a", u.At.ToString("O", CultureInfo.InvariantCulture));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        store().SaveNote(IndexNote, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    /// <summary>A queued upload.</summary>
    internal sealed record Upload(string Id, string ScreenId, string? Parameter, string Key, string Handler, string Values, string Name, string? ContentType, DateTimeOffset At)
    {
        /// <summary>The <c>XamlR-Queued</c> header value: id, timestamp and the escaped screen parameter.</summary>
        public string Header => Id + ";" + At.ToString("O", CultureInfo.InvariantCulture) + ";" + Uri.EscapeDataString(Parameter ?? string.Empty);
    }
}
