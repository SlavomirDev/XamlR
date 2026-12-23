using System.Text.RegularExpressions;
using XamlR.Protocol.Expressions;

namespace XamlR.Protocol.Actions;

/// <summary>Kind of a client-local list action (ARCHITECTURE §18).</summary>
public enum LocalListOperation
{
    /// <summary><c>local.add key=expression</c>: append.</summary>
    Add,

    /// <summary><c>local.insert key,index=expression</c>: insert before <c>index</c> (0..count).</summary>
    Insert,

    /// <summary><c>local.remove key</c> (the current template item) or <c>local.remove key,index</c>.</summary>
    Remove,

    /// <summary><c>local.move key,delta</c> (the current template item ± delta) or <c>local.move key,from,to</c>.</summary>
    Move,

    /// <summary><c>local.clear key</c>: remove every element.</summary>
    Clear,
}

/// <summary>
/// A parsed <c>local.add</c> / <c>local.insert</c> / <c>local.remove</c> / <c>local.move</c> / <c>local.clear</c> action
/// parameter, shared by the client (execution) and the linter (validation) so both agree on the syntax.
/// Index, delta, from and to are rule expressions too (e.g. <c>index + 1</c>, <c>Values.selected</c>), evaluated by the client
/// with the template's <c>item</c>/<c>index</c> context and converted with <see cref="TryGetIndex"/>.
/// </summary>
public sealed class LocalListAction
{
    private static readonly Regex KeyRegex = new(@"^[A-Za-z_$][A-Za-z0-9_:$]*$", RegexOptions.CultureInvariant);

    private LocalListAction(LocalListOperation operation, string key, RuleExpression? value, RuleExpression? index, RuleExpression? to, RuleExpression? delta)
    {
        Operation = operation;
        Key = key;
        Value = value;
        Index = index;
        To = to;
        Delta = delta;
    }

    /// <summary>The action names this class parses.</summary>
    public static IReadOnlyList<string> ActionNames { get; } =
    [
        XamlRConstants.Actions.LocalAdd, XamlRConstants.Actions.LocalInsert, XamlRConstants.Actions.LocalRemove,
        XamlRConstants.Actions.LocalMove, XamlRConstants.Actions.LocalClear,
    ];

    /// <summary>The operation.</summary>
    public LocalListOperation Operation { get; }

    /// <summary>Value key of the list (no dots).</summary>
    public string Key { get; }

    /// <summary>Element to add/insert (<see cref="LocalListOperation.Add"/>, <see cref="LocalListOperation.Insert"/>).</summary>
    public RuleExpression? Value { get; }

    /// <summary>Index for insert/remove, or the <c>from</c> index of a move; <see langword="null"/> when the current item is meant.</summary>
    public RuleExpression? Index { get; }

    /// <summary>Target index of <c>local.move key,from,to</c>.</summary>
    public RuleExpression? To { get; }

    /// <summary>Offset of <c>local.move key,delta</c> (relative to the current template item).</summary>
    public RuleExpression? Delta { get; }

    /// <summary><see langword="true"/> when the action needs the current template item (<c>local.remove key</c>, <c>local.move key,delta</c>).</summary>
    public bool TargetsCurrentItem => (Operation == LocalListOperation.Remove && Index is null) || (Operation == LocalListOperation.Move && Delta is not null);

    /// <summary>Returns <see langword="true"/> for one of <see cref="ActionNames"/>.</summary>
    /// <param name="actionName">Action name.</param>
    public static bool IsListAction(string? actionName) => actionName is not null && ActionNames.Contains(actionName, StringComparer.Ordinal);

    /// <summary>Returns <see langword="true"/> when <paramref name="key"/> is a valid value key (letters, digits, <c>_</c>, <c>:</c>, <c>$</c>; no dots).</summary>
    /// <param name="key">Candidate.</param>
    public static bool IsValidKey(string? key) => key is not null && KeyRegex.IsMatch(key);

    /// <summary>Parses an action parameter.</summary>
    /// <param name="actionName">One of <see cref="ActionNames"/>.</param>
    /// <param name="parameter">The parameter text.</param>
    /// <exception cref="FormatException">The parameter is invalid.</exception>
    public static LocalListAction Parse(string actionName, string? parameter)
    {
        var p = parameter?.Trim() ?? string.Empty;
        switch (actionName)
        {
            case XamlRConstants.Actions.LocalAdd:
            {
                var eq = FindAssignment(p);
                if (eq < 0)
                {
                    throw new FormatException("local.add expects 'key=expression'.");
                }

                return new LocalListAction(LocalListOperation.Add, ParseKey(p.Substring(0, eq)), Expression(p.Substring(eq + 1), "value"), null, null, null);
            }

            case XamlRConstants.Actions.LocalInsert:
            {
                var eq = FindAssignment(p);
                var parts = eq < 0 ? new List<string>() : SplitTopLevel(p.Substring(0, eq));
                if (eq < 0 || parts.Count != 2)
                {
                    throw new FormatException("local.insert expects 'key,index=expression'.");
                }

                return new LocalListAction(LocalListOperation.Insert, ParseKey(parts[0]), Expression(p.Substring(eq + 1), "value"), Expression(parts[1], "index"), null, null);
            }

            case XamlRConstants.Actions.LocalRemove:
            {
                var parts = SplitTopLevel(p);
                return parts.Count switch
                {
                    1 => new LocalListAction(LocalListOperation.Remove, ParseKey(parts[0]), null, null, null, null),
                    2 => new LocalListAction(LocalListOperation.Remove, ParseKey(parts[0]), null, Expression(parts[1], "index"), null, null),
                    _ => throw new FormatException("local.remove expects 'key' or 'key,index'."),
                };
            }

            case XamlRConstants.Actions.LocalMove:
            {
                var parts = SplitTopLevel(p);
                return parts.Count switch
                {
                    2 => new LocalListAction(LocalListOperation.Move, ParseKey(parts[0]), null, null, null, Expression(parts[1], "delta")),
                    3 => new LocalListAction(LocalListOperation.Move, ParseKey(parts[0]), null, Expression(parts[1], "from"), Expression(parts[2], "to"), null),
                    _ => throw new FormatException("local.move expects 'key,delta' or 'key,from,to'."),
                };
            }

            case XamlRConstants.Actions.LocalClear:
                return new LocalListAction(LocalListOperation.Clear, ParseKey(p), null, null, null, null);

            default:
                throw new FormatException($"'{actionName}' is not a local list action.");
        }
    }

    /// <summary>Parses an action parameter without throwing.</summary>
    /// <param name="actionName">One of <see cref="ActionNames"/>.</param>
    /// <param name="parameter">The parameter text.</param>
    /// <param name="action">The action on success.</param>
    /// <param name="error">The error on failure.</param>
    public static bool TryParse(string actionName, string? parameter, out LocalListAction? action, out string? error)
    {
        try
        {
            action = Parse(actionName, parameter);
            error = null;
            return true;
        }
        catch (FormatException ex)
        {
            action = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Converts an evaluated index/delta to <see cref="int"/>: integral numbers (or numeric strings) within <see cref="int"/> range.
    /// </summary>
    /// <param name="value">Evaluated expression result.</param>
    /// <param name="index">The index.</param>
    public static bool TryGetIndex(object? value, out int index)
    {
        index = 0;
        var normalized = RuleExpression.Normalize(value);
        decimal number;
        if (normalized is decimal d)
        {
            number = d;
        }
        else if (normalized is string s && decimal.TryParse(s.Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            number = parsed;
        }
        else
        {
            return false;
        }

        if (number != decimal.Truncate(number) || number < int.MinValue || number > int.MaxValue)
        {
            return false;
        }

        index = (int)number;
        return true;
    }

    private static string ParseKey(string text)
    {
        var key = text.Trim();
        if (!IsValidKey(key))
        {
            throw new FormatException($"'{key}' is not a valid value key (letters, digits, '_', ':', '$'; no dots).");
        }

        return key;
    }

    private static RuleExpression Expression(string text, string what)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new FormatException($"The {what} expression is empty.");
        }

        if (!RuleExpression.TryParse(text.Trim(), out var expression, out var error))
        {
            throw new FormatException($"Invalid {what} expression: {error}");
        }

        return expression!;
    }

    /// <summary>Index of the first assignment '=' outside quotes/brackets that is not part of ==, !=, &lt;=, &gt;=.</summary>
    private static int FindAssignment(string text)
    {
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\'' or '"')
            {
                i = SkipQuoted(text, i);
                continue;
            }

            if (c is '(' or '[')
            {
                depth++;
            }
            else if (c is ')' or ']')
            {
                depth--;
            }
            else if (c == '=' && depth == 0)
            {
                var prev = i > 0 ? text[i - 1] : '\0';
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                if (next == '=')
                {
                    i++;
                    continue;
                }

                if (prev is not ('!' or '<' or '>' or '='))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    /// <summary>Splits on commas outside quotes and brackets (so <c>max(1, 2)</c> stays one part).</summary>
    private static List<string> SplitTopLevel(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\'' or '"')
            {
                i = SkipQuoted(text, i);
                continue;
            }

            if (c is '(' or '[')
            {
                depth++;
            }
            else if (c is ')' or ']')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                parts.Add(text.Substring(start, i - start));
                start = i + 1;
            }
        }

        parts.Add(text.Substring(start));
        return parts;
    }

    private static int SkipQuoted(string text, int start)
    {
        var quote = text[start];
        for (var i = start + 1; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                i++;
                continue;
            }

            if (text[i] == quote)
            {
                return i;
            }
        }

        return text.Length;
    }
}
