using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Protocol.Caching;

/// <summary>
/// The client's cached state of a screen, sent in the <c>XamlR-Have</c> header (ARCHITECTURE §28): the tag of its saved copy of the
/// screen and the tags of its shared data source values, by key. The server produces the tags; the client treats them as opaque.
/// </summary>
/// <param name="screen">Tag of the saved screen, or <see langword="null"/>.</param>
/// <param name="values">Tags of the sources' values, by key.</param>
public sealed class SourceTags(string? screen, IReadOnlyDictionary<string, string> values)
{
    private const int MaxHeader = 6 * 1024;

    /// <summary>Tag of the saved screen, or <see langword="null"/>.</summary>
    public string? Screen { get; } = screen;

    /// <summary>Tags of the sources' values, by key.</summary>
    public IReadOnlyDictionary<string, string> Values { get; } = values;

    /// <summary>Computes the tag of a value.</summary>
    /// <param name="value">The value as sent on the wire.</param>
    public static string Of(JsonElement value) => Of(value.GetRawText());

    /// <summary>
    /// Computes the tag of a screen. It covers everything except the revision, the XAML text (its hash is included instead)
    /// and the values of the <paramref name="shared"/> sources.
    /// </summary>
    /// <param name="show">The complete screen.</param>
    /// <param name="shared">Keys of the shared sources.</param>
    public static string OfScreen(ShowScreen show, ISet<string> shared)
    {
        ArgumentNullExceptionShim.ThrowIfNull(show, nameof(show));
        ArgumentNullExceptionShim.ThrowIfNull(shared, nameof(shared));
        var text = new StringBuilder();
        Part(show.XamlHash).Append((int)show.RenderMode);
        Part(show.Title);
        Part(show.Parameter);
        foreach (var pair in show.Values.Where(v => !shared.Contains(v.Key)).OrderBy(static v => v.Key, StringComparer.Ordinal))
        {
            Part(pair.Key);
            Part(pair.Value.ValueKind == JsonValueKind.Undefined ? null : pair.Value.GetRawText());
        }

        foreach (var source in show.DataSources)
        {
            Part(source.Key);
            Part(source.Name).Append(source.Shared ? '1' : '0').Append(source.NotSent ? '1' : '0');
            foreach (var pair in source.Parameters.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                Part(pair.Key);
                Part(pair.Value);
            }
        }

        foreach (var action in show.OfflineActions)
        {
            Part(action);
        }

        return Of(text.ToString());

        StringBuilder Part(string? part) => text.Append(part?.Length ?? -1).Append(':').Append(part).Append('\n');
    }

    /// <summary>Parses the header. A missing, oversized or malformed header returns <see langword="null"/>, which means nothing is cached.</summary>
    /// <param name="header">The header value.</param>
    public static SourceTags? Parse(string? header)
    {
        if (string.IsNullOrEmpty(header) || header.Length > MaxHeader)
        {
            return null;
        }

        var cut = header.IndexOf(';', StringComparison.Ordinal);
        if (cut < 0)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in header[(cut + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                values[pair[..eq]] = pair[(eq + 1)..];
            }
        }

        return new SourceTags(cut == 0 ? null : header[..cut], values);
    }

    /// <summary>
    /// Formats the header value. Returns <see langword="null"/> when there is nothing to send, or when the result exceeds the size
    /// limit or contains characters outside printable ASCII.
    /// </summary>
    public string? ToHeader()
    {
        if (string.IsNullOrEmpty(Screen) && Values.Count == 0)
        {
            return null;
        }

        var text = Screen + ";" + string.Join(',', Values.Where(static v => !string.IsNullOrEmpty(v.Value)).Select(static v => v.Key + "=" + v.Value));
        return text.Length <= MaxHeader && text.All(static c => c is > ' ' and < '\u007f') ? text : null;
    }

    private static string Of(string text) =>
        Convert.ToBase64String(Sha256(Encoding.UTF8.GetBytes(text)), 0, 12).Replace('+', '-').Replace('/', '_');

    private static byte[] Sha256(byte[] data)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(data);
    }
}
