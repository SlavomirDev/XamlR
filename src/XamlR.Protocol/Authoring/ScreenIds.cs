using System.Text;

namespace XamlR.Protocol.Authoring;

/// <summary>
/// Screen identifiers: lower-case kebab-case segments separated by <c>/</c>, e.g. <c>home</c>, <c>machine-info</c>,
/// <c>settings/profile</c>. Derived from a display or class name with <see cref="FromName"/>.
/// </summary>
public static class ScreenIds
{
    /// <summary>Maximum identifier length.</summary>
    public const int MaxLength = 200;

    /// <summary>
    /// Storage key of the resource pack (ARCHITECTURE §7). It starts with <c>_</c>, so it can never collide with a
    /// valid screen id.
    /// </summary>
    public const string ResourcePackKey = "_resources";

    private static readonly string[] Suffixes = ["Page", "Screen", "View"];

    /// <summary>
    /// Builds an id from a name: <c>HomePage</c> → <c>home</c>, <c>MachineInfoPage</c> → <c>machine-info</c>,
    /// <c>Machine info</c> → <c>machine-info</c>, <c>Settings/ProfileScreen</c> → <c>settings/profile</c>.
    /// A trailing <c>Page</c>, <c>Screen</c> or <c>View</c> word is dropped (unless it is the whole name).
    /// Characters other than ASCII letters and digits act as separators.
    /// </summary>
    /// <param name="name">Display or class name.</param>
    /// <returns>The id, or an empty string when <paramref name="name"/> has no letters or digits.</returns>
    public static string FromName(string? name)
    {
        if (name is null)
        {
            return string.Empty;
        }

        var segments = name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Select(ConvertSegment)
            .Where(s => s.Length > 0)
            .ToArray();
        var id = string.Join("/", segments);
        return id.Length > MaxLength ? id.Substring(0, MaxLength).TrimEnd('-', '/') : id;
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="id"/> is a valid screen id.</summary>
    /// <param name="id">Candidate.</param>
    public static bool IsValid(string? id)
    {
        if (id is null || id.Length is 0 or > MaxLength)
        {
            return false;
        }

        foreach (var segment in id.Split('/'))
        {
            if (segment.Length == 0 || segment[0] == '-' || segment[segment.Length - 1] == '-' || segment.Contains("--"))
            {
                return false;
            }

            foreach (var c in segment)
            {
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-'))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static string ConvertSegment(string segment)
    {
        // Split into words at case changes (fooBar, HTMLPage → html page), digits stay with their word, separators split.
        var words = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            var isLetterOrDigit = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
            if (!isLetterOrDigit)
            {
                Flush(words, current);
                continue;
            }

            if (current.Length > 0)
            {
                var prev = segment[i - 1];
                var next = i + 1 < segment.Length ? segment[i + 1] : '\0';
                var upper = c >= 'A' && c <= 'Z';
                var prevLower = (prev >= 'a' && prev <= 'z') || (prev >= '0' && prev <= '9');
                var prevUpper = prev >= 'A' && prev <= 'Z';
                var nextLower = next >= 'a' && next <= 'z';
                if (upper && (prevLower || (prevUpper && nextLower)))
                {
                    Flush(words, current);
                }
            }

            current.Append(char.ToLowerInvariant(c));
        }

        Flush(words, current);
        if (words.Count > 1 && Suffixes.Any(s => string.Equals(words[words.Count - 1], s, StringComparison.OrdinalIgnoreCase)))
        {
            words.RemoveAt(words.Count - 1);
        }

        return string.Join("-", words);
    }

    private static void Flush(List<string> words, StringBuilder current)
    {
        if (current.Length > 0)
        {
            words.Add(current.ToString());
            current.Clear();
        }
    }
}
