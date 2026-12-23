using System.Globalization;
using System.Text.RegularExpressions;

namespace XamlR.Protocol.Files;

/// <summary>Where the client picks files from.</summary>
public enum FilePickSource
{
    /// <summary>The system file picker (default).</summary>
    Files,

    /// <summary>The photo gallery.</summary>
    Gallery,

    /// <summary>The camera.</summary>
    Camera,
}

/// <summary>
/// Options of <c>device.pickFile</c> / <c>device.camera</c> (ARCHITECTURE §19), parsed from the action parameter
/// <c>key?types=image/*,.pdf&amp;maxSize=5MB&amp;maxCount=3&amp;upload=avatar.upload&amp;source=gallery</c>.
/// Shared by the client (local checks), the server (re-validation, since client checks are not trusted) and the designer.
/// </summary>
public sealed class FilePickOptions
{
    /// <summary>Default <see cref="MaxSizeBytes"/> (10 MB).</summary>
    public const long DefaultMaxSizeBytes = 10L * 1024 * 1024;

    /// <summary>Largest <c>maxSize</c> accepted by the parser (1 GB); clients apply their own, usually lower, hard cap.</summary>
    public const long MaxAllowedSizeBytes = 1024L * 1024 * 1024;

    /// <summary>Largest <c>maxCount</c>.</summary>
    public const int MaxAllowedCount = 50;

    /// <summary>Largest number of <c>types</c> entries.</summary>
    public const int MaxTypes = 32;

    /// <summary>Query keys understood in the parameter.</summary>
    public static IReadOnlyList<string> QueryKeys { get; } = ["types", "maxSize", "maxCount", "upload", "source", "resize"];

    private static readonly Regex KeyRegex = new(@"^[A-Za-z_$][A-Za-z0-9_:$]*$", RegexOptions.CultureInvariant);
    private static readonly Regex ExtensionRegex = new(@"^\.[a-z0-9]{1,16}$", RegexOptions.CultureInvariant);
    private static readonly Regex MimeRegex = new(@"^(\*/\*|[a-z0-9][a-z0-9!#$&^_.+\-]{0,63}/(\*|[a-z0-9][a-z0-9!#$&^_.+\-]{0,63}))$", RegexOptions.CultureInvariant);
    private static readonly Regex HandlerRegex = new(@"^[A-Za-z][A-Za-z0-9_.\-]{0,127}$", RegexOptions.CultureInvariant);
    private static readonly Regex SizeRegex = new(@"^(?<n>[0-9]{1,15}(\.[0-9]{1,6})?)\s*(?<u>b|kb|mb)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private FilePickOptions(string key, IReadOnlyList<string> types, long maxSizeBytes, int maxCount, string? uploadHandler, FilePickSource source, int? resize = null)
    {
        Resize = resize;
        Key = key;
        Types = types;
        MaxSizeBytes = maxSizeBytes;
        MaxCount = maxCount;
        UploadHandler = uploadHandler;
        Source = source;
    }

    /// <summary>
    /// Maximum length of the longest side of a camera or gallery photo, in pixels (<c>resize=1200</c>). The device downscales the
    /// photo to JPEG before any other processing, so a 12 MP photo is sent as a few hundred KB. <see langword="null"/> keeps the
    /// original size.
    /// </summary>
    public int? Resize { get; }

    /// <summary>Value key that receives the file metadata (or the upload result); <c>{Key}:error</c> and <c>{Key}:progress</c> are derived.</summary>
    public string Key { get; }

    /// <summary>Allowed types, normalized to lower case: MIME patterns (<c>image/*</c>, <c>application/pdf</c>, <c>*/*</c>) and extensions (<c>.pdf</c>). Empty = any.</summary>
    public IReadOnlyList<string> Types { get; }

    /// <summary>Maximum size of one file in bytes.</summary>
    public long MaxSizeBytes { get; }

    /// <summary>Maximum number of files (1 = single pick).</summary>
    public int MaxCount { get; }

    /// <summary>Server upload handler name, or <see langword="null"/> to keep files on the device (metadata only in <see cref="Key"/>).</summary>
    public string? UploadHandler { get; }

    /// <summary>Where to pick from.</summary>
    public FilePickSource Source { get; }

    /// <summary>Parses a parameter.</summary>
    /// <param name="parameter"><c>key</c> or <c>key?query</c>.</param>
    /// <exception cref="FormatException">The parameter is invalid.</exception>
    public static FilePickOptions Parse(string? parameter)
    {
        var text = parameter?.Trim() ?? string.Empty;
        var q = text.IndexOf('?');
        var key = (q < 0 ? text : text.Substring(0, q)).Trim();
        if (!KeyRegex.IsMatch(key))
        {
            throw new FormatException($"'{key}' is not a valid value key (letters, digits, '_', ':', '$'; no dots).");
        }

        var types = new List<string>();
        var maxSize = DefaultMaxSizeBytes;
        var maxCount = 1;
        string? upload = null;
        int? resize = null;
        var source = FilePickSource.Files;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (q >= 0)
        {
            foreach (var pair in text.Substring(q + 1).Split(['&'], StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var name = Uri.UnescapeDataString(eq < 0 ? pair : pair.Substring(0, eq)).Trim();
                var value = eq < 0 ? string.Empty : Uri.UnescapeDataString(pair.Substring(eq + 1)).Trim();
                var known = QueryKeys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new FormatException($"Unknown option '{name}'. Known: {string.Join(", ", QueryKeys)}.");
                if (!seen.Add(known))
                {
                    throw new FormatException($"Option '{known}' is given twice.");
                }

                switch (known)
                {
                    case "types":
                        types = ParseTypes(value);
                        break;
                    case "maxSize":
                        if (!TryParseSize(value, out maxSize))
                        {
                            throw new FormatException($"maxSize '{value}' must be a size such as 500KB or 5MB (B, KB, MB), greater than 0 and at most {MaxAllowedSizeBytes / (1024 * 1024)} MB.");
                        }

                        break;
                    case "maxCount":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out maxCount) || maxCount < 1 || maxCount > MaxAllowedCount)
                        {
                            throw new FormatException($"maxCount '{value}' must be an integer from 1 to {MaxAllowedCount}.");
                        }

                        break;
                    case "upload":
                        if (!HandlerRegex.IsMatch(value))
                        {
                            throw new FormatException($"upload '{value}' must be a handler name such as 'avatar.upload'.");
                        }

                        upload = value;
                        break;
                    case "resize":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var side) || side is < 64 or > 8192)
                        {
                            throw new FormatException($"resize '{value}' must be the longest side in pixels, from 64 to 8192.");
                        }

                        resize = side;
                        break;
                    case "source":
                        source = value.ToLowerInvariant() switch
                        {
                            "files" => FilePickSource.Files,
                            "gallery" => FilePickSource.Gallery,
                            "camera" => FilePickSource.Camera,
                            _ => throw new FormatException($"source '{value}' must be files, gallery or camera."),
                        };
                        break;
                }
            }
        }

        if (source == FilePickSource.Camera && maxCount > 1)
        {
            throw new FormatException("source=camera captures one photo; maxCount must be 1.");
        }

        return new FilePickOptions(key, types.AsReadOnly(), maxSize, maxCount, upload, source, resize);
    }

    /// <summary>Parses a parameter without throwing.</summary>
    /// <param name="parameter"><c>key</c> or <c>key?query</c>.</param>
    /// <param name="options">The options on success.</param>
    /// <param name="error">The error on failure.</param>
    public static bool TryParse(string? parameter, out FilePickOptions? options, out string? error)
    {
        try
        {
            options = Parse(parameter);
            error = null;
            return true;
        }
        catch (FormatException ex)
        {
            options = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Parses a size such as <c>500</c>, <c>500B</c>, <c>200KB</c>, <c>1.5MB</c> (1 KB = 1024 B). Must be &gt; 0 and ≤ <see cref="MaxAllowedSizeBytes"/>.</summary>
    /// <param name="text">Size text.</param>
    /// <param name="bytes">Size in bytes.</param>
    public static bool TryParseSize(string? text, out long bytes)
    {
        bytes = 0;
        var match = text is null ? Match.Empty : SizeRegex.Match(text.Trim());
        if (!match.Success)
        {
            return false;
        }

        var number = decimal.Parse(match.Groups["n"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        var multiplier = match.Groups["u"].Value.ToLowerInvariant() switch
        {
            "kb" => 1024m,
            "mb" => 1024m * 1024m,
            _ => 1m,
        };
        var value = decimal.Floor(number * multiplier);
        if (value <= 0 || value > MaxAllowedSizeBytes)
        {
            return false;
        }

        bytes = (long)value;
        return true;
    }

    /// <summary>The effective size limit given the client's hard cap.</summary>
    /// <param name="hardCapBytes">Client (or server) hard cap.</param>
    public long EffectiveMaxSize(long hardCapBytes) => Math.Min(MaxSizeBytes, Math.Max(0, hardCapBytes));

    /// <summary>Returns <see langword="true"/> when the file matches any entry of <see cref="Types"/>, by extension or by MIME type.</summary>
    /// <param name="fileName">File name (directories are ignored).</param>
    /// <param name="contentType">MIME type reported by the platform, if any (parameters such as <c>;charset</c> are ignored).</param>
    public bool IsTypeAllowed(string? fileName, string? contentType)
    {
        if (Types.Count == 0)
        {
            return true;
        }

        var extension = ExtensionOf(fileName);
        var mime = NormalizeMime(contentType);
        foreach (var type in Types)
        {
            if (type[0] == '.')
            {
                if (extension is not null && string.Equals(type, extension, StringComparison.Ordinal))
                {
                    return true;
                }

                continue;
            }

            if (type == "*/*")
            {
                return true;
            }

            if (mime is null)
            {
                continue;
            }

            if (type.EndsWith("/*", StringComparison.Ordinal) ? mime.StartsWith(type.Substring(0, type.Length - 1), StringComparison.Ordinal) : mime == type)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns <see langword="true"/> when one file passes the type and size checks.</summary>
    /// <param name="fileName">File name.</param>
    /// <param name="contentType">MIME type, if known.</param>
    /// <param name="size">Size in bytes.</param>
    public bool IsAllowed(string? fileName, string? contentType, long size) => IsAllowed(fileName, contentType, size, out _);

    /// <summary>Returns <see langword="true"/> when one file passes the type and size checks; otherwise a user-facing reason.</summary>
    /// <param name="fileName">File name.</param>
    /// <param name="contentType">MIME type, if known.</param>
    /// <param name="size">Size in bytes.</param>
    /// <param name="reason">Why the file is rejected.</param>
    public bool IsAllowed(string? fileName, string? contentType, long size, out string? reason)
    {
        if (size < 0 || size > MaxSizeBytes)
        {
            reason = $"The file is larger than {FormatSize(MaxSizeBytes)}.";
            return false;
        }

        if (!IsTypeAllowed(fileName, contentType))
        {
            reason = $"This file type is not allowed ({string.Join(", ", Types)}).";
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>Formats a size for messages (<c>5 MB</c>, <c>200 KB</c>, <c>17 B</c>).</summary>
    /// <param name="bytes">Size.</param>
    public static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 && bytes % (1024 * 1024) == 0 ? $"{bytes / (1024 * 1024)} MB"
        : bytes >= 1024 && bytes % 1024 == 0 ? $"{bytes / 1024} KB"
        : $"{bytes} B";

    private static List<string> ParseTypes(string value)
    {
        var result = new List<string>();
        foreach (var raw in value.Split([','], StringSplitOptions.RemoveEmptyEntries))
        {
            var type = raw.Trim().ToLowerInvariant();
            if (type.Length == 0)
            {
                continue;
            }

            if (!(type[0] == '.' ? ExtensionRegex.IsMatch(type) : MimeRegex.IsMatch(type)))
            {
                throw new FormatException($"Type '{raw.Trim()}' must be a MIME pattern (image/*, application/pdf) or an extension (.pdf).");
            }

            if (!result.Contains(type))
            {
                result.Add(type);
            }
        }

        if (result.Count == 0)
        {
            throw new FormatException("types is empty; omit it to allow any type.");
        }

        if (result.Count > MaxTypes)
        {
            throw new FormatException($"types has more than {MaxTypes} entries.");
        }

        return result;
    }

    private static string? ExtensionOf(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return null;
        }

        var name = fileName!;
        var slash = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
        if (slash >= 0)
        {
            name = name.Substring(slash + 1);
        }

        // File systems drop trailing dots and spaces ("a.pdf." is saved as "a.pdf").
        name = name.TrimEnd('.', ' ');
        var dot = name.LastIndexOf('.');
        return dot <= 0 || dot == name.Length - 1 ? null : name.Substring(dot).ToLowerInvariant();
    }

    private static string? NormalizeMime(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return null;
        }

        var semicolon = contentType!.IndexOf(';');
        var mime = (semicolon < 0 ? contentType : contentType.Substring(0, semicolon)).Trim().ToLowerInvariant();
        return mime.IndexOf('/') > 0 ? mime : null;
    }
}
