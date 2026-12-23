using Microsoft.Extensions.Logging;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Rendering;

/// <summary>
/// Persists the last applied <see cref="ResourcePack"/> so the next cold start applies it immediately and works offline.
/// Replace in DI to store it elsewhere.
/// </summary>
public interface IResourcePackCache
{
    /// <summary>Returns the cached pack, or <see langword="null"/> when there is none or it cannot be read.</summary>
    ResourcePack? Load();

    /// <summary>Stores <paramref name="pack"/>, replacing the previous one. Failures are logged, never thrown.</summary>
    /// <param name="pack">The pack that was just applied.</param>
    void Save(ResourcePack pack);
}

/// <summary>
/// Default cache: one file per origin in <c>FileSystem.AppDataDirectory</c> (<c>xamlr/resources.json</c>, or
/// <c>xamlr/resources.{origin}.json</c> for a named origin) holding the pack as a protocol message. The XAML is sanitized again
/// when loaded, so a tampered cache cannot bypass the client sanitizer.
/// </summary>
internal sealed class FileResourcePackCache(ILogger<FileResourcePackCache> logger, XamlRClientOptions options) : IResourcePackCache
{
    public ResourcePack? Load()
    {
        try
        {
            var path = GetPath();
            if (path is null || !File.Exists(path))
            {
                return null;
            }

            return ProtocolSerializer.DeserializeBatch(File.ReadAllText(path)).OfType<ResourcePack>().FirstOrDefault();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "XamlR: cached resource pack could not be read; ignored.");
            return null;
        }
    }

    public void Save(ResourcePack pack)
    {
        try
        {
            var path = GetPath();
            if (path is null)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, ProtocolSerializer.Serialize(pack));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "XamlR: resource pack could not be cached.");
        }
    }

    private string? GetPath()
    {
        try
        {
            return Path.Combine(FileSystem.Current.AppDataDirectory, "xamlr", options.Origin is { } origin ? $"resources.{origin}.json" : "resources.json");
        }
        catch (Exception)
        {
            // No app data directory in this host (e.g. unit tests on plain net10.0): run without a cache.
            return null;
        }
    }
}
