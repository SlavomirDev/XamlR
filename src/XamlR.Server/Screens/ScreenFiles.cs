using System.Reflection;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XamlR.Protocol.Authoring;
using XamlR.Server.Storage;

namespace XamlR.Server.Internal;

/// <summary>A screen defined by a project file: <c>Screens/MachineInfo.xaml</c> maps to id <c>machine-info</c>.</summary>
/// <param name="Id">Screen id derived from the file name (<see cref="ScreenIds.FromName"/>).</param>
/// <param name="Record">The authoring XAML as a store-style record (ETag = content hash, <c>UpdatedBy</c> = the source).</param>
/// <param name="Source">Origin of the file, e.g. <c>Screens/MachineInfo.xaml</c> or <c>MyApp.dll:XamlR/Screens/MachineInfo.xaml</c>.</param>
internal sealed record ScreenFile(string Id, XamlRecord Record, string Source);

/// <summary>
/// Screens and the default theme discovered by convention (ARCHITECTURE §20): <c>*.xaml</c> files under
/// <see cref="XamlROptions.ScreensPath"/> in the content root, and embedded resources of the screen assemblies named
/// <c>XamlR/Screens/…</c> (produced by the package's build targets) or containing <c>.Screens.</c> (a plain
/// <c>&lt;EmbeddedResource Include="Screens\**\*.xaml" /&gt;</c>). A content-root file overrides an embedded one, so a screen
/// can be edited without a rebuild during development. Files with a path segment starting with <c>_</c> are not screens:
/// a top-level <c>_theme.xaml</c> is the default resource pack, the rest are parts (<see cref="ScreenParts"/>). The content
/// root is checked for changes at most once per <see cref="XamlROptions.StoreCacheTtl"/>.
/// </summary>
internal sealed class ScreenFileCatalog(IOptions<XamlROptions> options, ScreenRegistry registry, IServiceProvider services, TimeProvider time, ILogger<ScreenFileCatalog> logger)
{
    /// <summary>Logical-name prefix produced by <c>buildTransitive/XamlR.Server.targets</c>.</summary>
    public const string ResourcePrefix = "XamlR/Screens/";

    /// <summary>File name of the default resource pack inside the screens folder.</summary>
    public const string ThemeFileName = "_theme.xaml";

    private readonly Lock _lock = new();
    private Snapshot? _snapshot;

    /// <summary>Ids of all file screens.</summary>
    public IEnumerable<string> Ids => Current.Screens.Keys;

    /// <summary>All file screens, ordered by id.</summary>
    public IEnumerable<ScreenFile> All => Current.Screens.Values.OrderBy(s => s.Id, StringComparer.Ordinal);

    /// <summary>The <c>_theme.xaml</c> resource pack, if any.</summary>
    public (string Xaml, string Source)? Theme => Current.Theme;

    /// <summary>Finds a file screen by id.</summary>
    public ScreenFile? Find(string id) => Current.Screens.TryGetValue(id, out var file) ? file : null;

    /// <summary>Forces the next access to re-scan.</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _snapshot = null;
        }
    }

    private Snapshot Current
    {
        get
        {
            lock (_lock)
            {
                var now = time.GetUtcNow();
                if (_snapshot is null)
                {
                    _snapshot = Load(now);
                }
                else if (_snapshot.HasContentRootFiles && now - _snapshot.LoadedAt >= options.Value.StoreCacheTtl)
                {
                    _snapshot = _snapshot.Stamp != ContentRootStamp() ? Load(now) : _snapshot with { LoadedAt = now };
                }

                return _snapshot;
            }
        }
    }

    private Snapshot Load(DateTimeOffset now)
    {
        var screens = new Dictionary<string, ScreenFile>(StringComparer.Ordinal);
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        (string Xaml, string Source)? theme = null;

        // Embedded resources first; content-root files then replace them.
        foreach (var assembly in Assemblies())
        {
            foreach (var resource in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
            {
                if (ResourceRelativePath(resource) is not { } relative)
                {
                    continue;
                }

                using var stream = assembly.GetManifestResourceStream(resource);
                if (stream is null)
                {
                    continue;
                }

                using var reader = new StreamReader(stream, Encoding.UTF8);
                Add(screens, parts, ref theme, relative, reader.ReadToEnd(), $"{assembly.GetName().Name}.dll:{resource}", now);
            }
        }

        var stamp = 0L;
        var hasFiles = false;
        foreach (var (relative, file) in ContentRootFiles())
        {
            hasFiles = true;
            stamp = Mix(stamp, file);
            using var stream = file.CreateReadStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            Add(screens, parts, ref theme, relative, reader.ReadToEnd(), (options.Value.ScreensPath.TrimEnd('/', '\\') + "/" + relative).Replace('\\', '/'), file.LastModified);
        }

        foreach (var screen in screens.Values.ToList())
        {
            screens[screen.Id] = WithParts(screen, parts);
        }

        if (screens.Count > 0 || theme is not null)
        {
            logger.LogInformation("XamlR found {Count} screen file(s){Theme}.", screens.Count, theme is null ? string.Empty : " and " + ThemeFileName);
        }

        return new Snapshot(screens, theme, now, hasFiles, stamp);
    }

    // After expansion the ETag covers the whole screen, so changing a part changes the ETag of every screen that uses it.
    private ScreenFile WithParts(ScreenFile screen, Dictionary<string, string> parts)
    {
        try
        {
            var xaml = ScreenParts.Expand(screen.Record.Xaml, parts);
            return ReferenceEquals(xaml, screen.Record.Xaml) ? screen : screen with { Record = screen.Record with { Xaml = xaml, ETag = XamlStoreKeys.ComputeETag(xaml) } };
        }
        catch (FormatException ex)
        {
            logger.LogError("Screen file '{Source}': {Problem} It is served as it is written.", screen.Source, ex.Message);
            return screen;
        }
    }

    private void Add(Dictionary<string, ScreenFile> screens, Dictionary<string, string> parts, ref (string Xaml, string Source)? theme, string relative, string xaml, string source, DateTimeOffset modified)
    {
        relative = relative.Replace('\\', '/');
        var fileName = relative[(relative.LastIndexOf('/') + 1)..];
        if (string.Equals(fileName, ThemeFileName, StringComparison.OrdinalIgnoreCase) && !relative.Contains('/', StringComparison.Ordinal))
        {
            theme = (xaml, source);
            return;
        }

        if (relative.Split('/').Any(s => s.StartsWith('_')))
        {
            parts[relative[..^".xaml".Length]] = xaml.Trim();
            return;
        }

        var id = ScreenIds.FromName(relative[..^".xaml".Length]);
        if (!ScreenIds.IsValid(id))
        {
            logger.LogWarning("Screen file '{Source}' does not give a valid screen id; it was skipped.", source);
            return;
        }

        if (screens.TryGetValue(id, out var existing) && IsFile(existing.Source) == IsFile(source))
        {
            logger.LogWarning("Screen files '{First}' and '{Second}' both map to id '{Id}'; the second wins.", existing.Source, source, id);
        }

        screens[id] = new ScreenFile(id, new XamlRecord(id, xaml, XamlStoreKeys.ComputeETag(xaml), modified, source), source);
    }

    private static bool IsFile(string source) => !source.Contains(".dll:", StringComparison.Ordinal);

    private static string? ResourceRelativePath(string resource)
    {
        if (!resource.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (resource.StartsWith(ResourcePrefix, StringComparison.Ordinal))
        {
            return resource[ResourcePrefix.Length..];
        }

        // Default embedded-resource naming: {RootNamespace}.Screens.{Folder}.{Name}.xaml (folders become dots; keep the file name only).
        var marker = resource.LastIndexOf(".Screens.", StringComparison.Ordinal);
        if (marker < 0)
        {
            return null;
        }

        var rest = resource[(marker + ".Screens.".Length)..^".xaml".Length];
        return rest[(rest.LastIndexOf('.') + 1)..] + ".xaml";
    }

    private IEnumerable<(string Relative, IFileInfo File)> ContentRootFiles()
    {
        var provider = services.GetService<IHostEnvironment>()?.ContentRootFileProvider;
        var root = options.Value.ScreensPath;
        if (provider is null || string.IsNullOrWhiteSpace(root))
        {
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(string.Empty);
        var visited = 0;
        while (pending.Count > 0 && visited++ < 256)
        {
            var folder = pending.Pop();
            var contents = provider.GetDirectoryContents(folder.Length == 0 ? root : Path.Combine(root, folder));
            if (!contents.Exists)
            {
                continue;
            }

            foreach (var entry in contents.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                var relative = folder.Length == 0 ? entry.Name : folder + "/" + entry.Name;
                if (entry.IsDirectory)
                {
                    pending.Push(relative);
                }
                else if (entry.Name.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                {
                    yield return (relative, entry);
                }
            }
        }
    }

    private long ContentRootStamp()
    {
        var stamp = 0L;
        foreach (var (_, file) in ContentRootFiles())
        {
            stamp = Mix(stamp, file);
        }

        return stamp;
    }

    private static long Mix(long stamp, IFileInfo file) => unchecked((stamp * 31) + file.LastModified.UtcTicks + file.Length + file.Name.GetHashCode(StringComparison.Ordinal));

    private IEnumerable<Assembly> Assemblies()
    {
        var seen = new HashSet<Assembly>();
        foreach (var assembly in registry.Assemblies.Concat(options.Value.ScreenAssemblies))
        {
            if (!assembly.IsDynamic && seen.Add(assembly))
            {
                yield return assembly;
            }
        }
    }

    private sealed record Snapshot(
        IReadOnlyDictionary<string, ScreenFile> Screens,
        (string Xaml, string Source)? Theme,
        DateTimeOffset LoadedAt,
        bool HasContentRootFiles,
        long Stamp);
}
