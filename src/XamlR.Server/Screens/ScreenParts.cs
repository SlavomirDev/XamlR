using System.Text;
using System.Text.RegularExpressions;

namespace XamlR.Server;

/// <summary>
/// Partials for file screens (ARCHITECTURE §20): shared markup in a file whose path starts with <c>_</c>, inlined into screens when
/// they are read, so a screen can be composed from pieces (dashboard widgets, a header shared by many templates):
/// <code>
/// &lt;xr:Part Src="_parts/head" Sub="{Binding [room]}" /&gt;            Screens/_parts/head.xaml with {{Sub}} replaced
/// &lt;xr:Part Src="_parts/card"&gt;…&lt;/xr:Part&gt;                         element content replaces {{Content}}
/// &lt;xr:Part Src="_widgets/*" /&gt;                                   every file in the folder, ordered by name
/// </code>
/// <c>{{Name|text}}</c> declares a default; a placeholder with no value and no default becomes empty. Attribute values and content
/// are inserted verbatim (already escaped). Parts can nest. Expansion is textual and runs before parsing, so the client and the
/// sanitizer see one ordinary screen.
/// </summary>
public static partial class ScreenParts
{
    /// <summary>Maximum nesting depth of parts. This limit also rejects a part that includes itself.</summary>
    public const int MaxDepth = 8;

    private const string Open = "<xr:Part";
    private const string Close = "</xr:Part>";

    /// <summary>Returns the screen markup with all parts expanded.</summary>
    /// <param name="xaml">Screen markup as written.</param>
    /// <param name="parts">Part markup keyed by path without the extension, e.g. <c>_parts/head</c>.</param>
    /// <exception cref="FormatException">A part is missing, a tag is not closed, <c>Src</c> is missing, or nesting exceeds <see cref="MaxDepth"/>.</exception>
    public static string Expand(string xaml, IReadOnlyDictionary<string, string> parts) => Expand(xaml, parts, 0);

    private static string Expand(string xaml, IReadOnlyDictionary<string, string> parts, int depth)
    {
        if (Next(xaml, 0) < 0)
        {
            return xaml;
        }

        if (depth >= MaxDepth)
        {
            throw new FormatException($"Parts stand in each other deeper than {MaxDepth}.");
        }

        var result = new StringBuilder(xaml.Length * 2);
        var at = 0;
        for (var start = Next(xaml, 0); start >= 0; start = Next(xaml, at))
        {
            result.Append(xaml, at, start - at);
            var end = TagEnd(xaml, start);
            var closed = xaml[end - 2] == '/';
            var attributes = Attributes().Matches(xaml[(start + Open.Length)..end]).ToDictionary(m => m.Groups["name"].Value, m => m.Groups["value"].Value, StringComparer.Ordinal);
            var content = string.Empty;
            at = end;
            if (!closed)
            {
                var close = Closing(xaml, end);
                content = xaml[end..close];
                at = close + Close.Length;
            }

            if (!attributes.Remove("Src", out var source) || source.Length == 0)
            {
                throw new FormatException("<xr:Part> needs Src.");
            }

            attributes["Content"] = content;
            foreach (var part in Named(source, parts))
            {
                result.Append(Expand(Fill(part, attributes), parts, depth + 1));
            }
        }

        return result.Append(xaml, at, xaml.Length - at).ToString();
    }

    private static IEnumerable<string> Named(string source, IReadOnlyDictionary<string, string> parts)
    {
        if (source.EndsWith("/*", StringComparison.Ordinal))
        {
            var folder = source[..^1];
            return parts.Where(p => p.Key.StartsWith(folder, StringComparison.Ordinal) && !p.Key[folder.Length..].Contains('/', StringComparison.Ordinal))
                .OrderBy(static p => p.Key, StringComparer.Ordinal)
                .Select(static p => p.Value);
        }

        return parts.TryGetValue(source, out var part) ? [part] : throw new FormatException($"Part '{source}' is not there.");
    }

    private static string Fill(string part, Dictionary<string, string> values) =>
        Places().Replace(part, m => values.TryGetValue(m.Groups["name"].Value, out var value) ? value : m.Groups["default"].Value);

    // The next <xr:Part …> outside a comment.
    private static int Next(string xaml, int from)
    {
        while (true)
        {
            var start = xaml.IndexOf(Open, from, StringComparison.Ordinal);
            if (start < 0)
            {
                return -1;
            }

            var comment = xaml.LastIndexOf("<!--", start, start - from + 1, StringComparison.Ordinal);
            if (comment >= 0)
            {
                var over = xaml.IndexOf("-->", comment, StringComparison.Ordinal);
                if (over < 0)
                {
                    return -1;
                }

                if (over > start)
                {
                    from = over;
                    continue;
                }
            }

            if (start + Open.Length < xaml.Length && (char.IsWhiteSpace(xaml[start + Open.Length]) || xaml[start + Open.Length] is '/' or '>'))
            {
                return start;
            }

            from = start + Open.Length;
        }
    }

    // Index just past the '>' closing the tag at start; a '>' inside a quoted value is skipped.
    private static int TagEnd(string xaml, int start)
    {
        var quote = '\0';
        for (var i = start; i < xaml.Length; i++)
        {
            var c = xaml[i];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '>')
            {
                return i + 1;
            }
        }

        throw new FormatException("<xr:Part> is not closed.");
    }

    private static int Closing(string xaml, int from)
    {
        var open = 1;
        var at = from;
        while (true)
        {
            var close = xaml.IndexOf(Close, at, StringComparison.Ordinal);
            if (close < 0)
            {
                throw new FormatException("<xr:Part> has no </xr:Part>.");
            }

            for (var inner = Next(xaml, at); inner >= 0 && inner < close; inner = Next(xaml, at))
            {
                at = TagEnd(xaml, inner);
                open += xaml[at - 2] == '/' ? 0 : 1;
            }

            open--;
            if (open == 0)
            {
                return close;
            }

            at = close + Close.Length;
        }
    }

    [GeneratedRegex("""(?<name>[A-Za-z][A-Za-z0-9]*)\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)')""")]
    private static partial Regex Attributes();

    [GeneratedRegex(@"\{\{(?<name>[A-Za-z][A-Za-z0-9]*)(?:\|(?<default>(?:(?!\}\}).)*))?\}\}", RegexOptions.Singleline)]
    private static partial Regex Places();
}
