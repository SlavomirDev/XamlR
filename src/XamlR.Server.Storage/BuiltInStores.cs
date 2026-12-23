using System.Text;
using System.Text.Json;

namespace XamlR.Server.Storage;

/// <summary>Process-local <see cref="IXamlStore"/> (the default). Data is lost on restart; use for tests and development.</summary>
/// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
public sealed class InMemoryXamlStore(TimeProvider? time = null) : IXamlStore
{
    private readonly Dictionary<string, XamlRecord> _records = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <inheritdoc />
    public Task<XamlRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return Task.FromResult(_records.TryGetValue(key, out var record) ? record : null);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<XamlRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<XamlRecord>>(_records.Values.OrderBy(r => r.Key, StringComparer.Ordinal).ToList());
        }
    }

    /// <inheritdoc />
    public Task<XamlRecord> SaveAsync(string key, string xaml, string? expectedETag, string? updatedBy, CancellationToken cancellationToken = default)
    {
        XamlStoreKeys.Validate(key, xaml);
        lock (_sync)
        {
            XamlStoreKeys.CheckCondition(key, expectedETag, _records.TryGetValue(key, out var current) ? current.ETag : null);
            var record = new XamlRecord(key, xaml, XamlStoreKeys.ComputeETag(xaml), _time.GetUtcNow(), updatedBy);
            _records[key] = record;
            return Task.FromResult(record);
        }
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string key, string? expectedETag, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (!_records.TryGetValue(key, out var current))
            {
                return Task.FromResult(false);
            }

            XamlStoreKeys.CheckCondition(key, expectedETag, current.ETag);
            _records.Remove(key);
            return Task.FromResult(true);
        }
    }
}

/// <summary>
/// <see cref="IXamlStore"/> over a directory: one JSON file per key (<c>{"key","xaml","updatedAt","updatedBy"}</c>), written
/// atomically (temp file + rename). Suitable for a single server instance.
/// </summary>
public sealed class FileSystemXamlStore : IXamlStore
{
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly TimeProvider _time;

    /// <summary>Creates the store; the directory is created when missing.</summary>
    /// <param name="directory">Directory path.</param>
    /// <param name="time">Clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public FileSystemXamlStore(string directory, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = Path.GetFullPath(directory);
        System.IO.Directory.CreateDirectory(Directory);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Directory holding the files.</summary>
    public string Directory { get; }

    /// <inheritdoc />
    public async Task<XamlRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!XamlStoreKeys.IsValid(key))
        {
            return null;
        }

        await _sync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadAsync(PathOf(key), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<XamlRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _sync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = new List<XamlRecord>();
            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
            {
                if (await ReadAsync(file, cancellationToken).ConfigureAwait(false) is { } record)
                {
                    records.Add(record);
                }
            }

            return records.OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <inheritdoc />
    public async Task<XamlRecord> SaveAsync(string key, string xaml, string? expectedETag, string? updatedBy, CancellationToken cancellationToken = default)
    {
        XamlStoreKeys.Validate(key, xaml);
        await _sync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = PathOf(key);
            var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            XamlStoreKeys.CheckCondition(key, expectedETag, current?.ETag);
            var record = new XamlRecord(key, xaml, XamlStoreKeys.ComputeETag(xaml), _time.GetUtcNow(), updatedBy);
            var temp = path + ".tmp";
            await using (var stream = File.Create(temp))
            {
                await using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
                writer.WriteStartObject();
                writer.WriteString("key", record.Key);
                writer.WriteString("xaml", record.Xaml);
                writer.WriteString("updatedAt", record.UpdatedAt);
                if (record.UpdatedBy is not null)
                {
                    writer.WriteString("updatedBy", record.UpdatedBy);
                }

                writer.WriteEndObject();
            }

            File.Move(temp, path, overwrite: true);
            return record;
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string key, string? expectedETag, CancellationToken cancellationToken = default)
    {
        if (!XamlStoreKeys.IsValid(key))
        {
            return false;
        }

        await _sync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = PathOf(key);
            var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return false;
            }

            XamlStoreKeys.CheckCondition(key, expectedETag, current.ETag);
            File.Delete(path);
            return true;
        }
        finally
        {
            _sync.Release();
        }
    }

    // Keys may contain '/', so the file name encodes the key (base64url) instead of mirroring directories.
    private string PathOf(string key) =>
        Path.Combine(Directory, Convert.ToBase64String(Encoding.UTF8.GetBytes(key)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".json");

    private static async Task<XamlRecord?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            var key = root.GetProperty("key").GetString()!;
            var xaml = root.GetProperty("xaml").GetString()!;
            var updatedAt = root.GetProperty("updatedAt").GetDateTimeOffset();
            var updatedBy = root.TryGetProperty("updatedBy", out var by) ? by.GetString() : null;
            return new XamlRecord(key, xaml, XamlStoreKeys.ComputeETag(xaml), updatedAt, updatedBy);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null; // Corrupted file: treated as absent; the next save overwrites it.
        }
    }
}
