using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace XamlR.Protocol.Expressions;

/// <summary>Functions of the rule language (ARCHITECTURE §17).</summary>
public sealed partial class RuleExpression
{
    /// <summary>Maximum number of elements a list function iterates.</summary>
    public const int MaxListItems = 10_000;

    /// <summary>Maximum nesting of list functions (a lambda inside a lambda inside a lambda).</summary>
    public const int MaxLambdaDepth = 3;

    /// <summary>Maximum list iterations per evaluation, across all (nested) list functions.</summary>
    public const int MaxIterations = 100_000;

    /// <summary>Maximum length of a string built by <c>join</c>.</summary>
    public const int MaxStringLength = 1_000_000;

    /// <summary>Maximum number of arguments of a variadic function.</summary>
    public const int MaxArguments = 32;

    private static readonly Regex FormatRegex = new(@"^(?:[FfNnPp](?:10|[0-9])?|[0#.,%\-]{1,32})$", RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, FunctionInfo> FunctionTable = new(StringComparer.Ordinal)
    {
        ["sum"] = new(2, 2, LambdaMode.Required, 1),
        ["count"] = new(1, 2, LambdaMode.Optional, 1),
        ["avg"] = new(2, 2, LambdaMode.Required, 1),
        ["min"] = new(1, MaxArguments, LambdaMode.MinMax, 1),
        ["max"] = new(1, MaxArguments, LambdaMode.MinMax, 1),
        ["any"] = new(2, 2, LambdaMode.Required, 1),
        ["all"] = new(2, 2, LambdaMode.Required, 1),
        ["join"] = new(2, 3, LambdaMode.Optional, 2),
        ["round"] = new(1, 2, LambdaMode.None, -1),
        ["floor"] = new(1, 1, LambdaMode.None, -1),
        ["ceil"] = new(1, 1, LambdaMode.None, -1),
        ["abs"] = new(1, 1, LambdaMode.None, -1),
        ["upper"] = new(1, 1, LambdaMode.None, -1),
        ["lower"] = new(1, 1, LambdaMode.None, -1),
        ["trim"] = new(1, 1, LambdaMode.None, -1),
        ["contains"] = new(2, 2, LambdaMode.None, -1),
        ["startsWith"] = new(2, 2, LambdaMode.None, -1),
        ["endsWith"] = new(2, 2, LambdaMode.None, -1),
        ["substring"] = new(2, 3, LambdaMode.None, -1),
        ["format"] = new(2, 2, LambdaMode.None, -1),
        ["if"] = new(3, 3, LambdaMode.None, -1),
        ["coalesce"] = new(1, MaxArguments, LambdaMode.None, -1),
        ["isEmpty"] = new(1, 1, LambdaMode.None, -1),
        ["obj"] = new(0, MaxArguments, LambdaMode.None, -1),
        ["where"] = new(2, 2, LambdaMode.Required, 1),
        ["map"] = new(2, 2, LambdaMode.Required, 1),
        ["first"] = new(2, 2, LambdaMode.Required, 1),
        ["append"] = new(2, 2, LambdaMode.None, -1),
        ["prepend"] = new(2, 2, LambdaMode.None, -1),
        ["merge"] = new(1, MaxArguments, LambdaMode.None, -1),
        ["newid"] = new(0, 0, LambdaMode.None, -1),
        ["today"] = new(0, 0, LambdaMode.None, -1),
        ["hour"] = new(0, 0, LambdaMode.None, -1),
        ["daysTo"] = new(1, 1, LambdaMode.None, -1),
    };

    /// <summary>
    /// Structural equality of two values of the language: numbers by value, strings ordinally, lists element by element, objects key by
    /// key. Used where a recomputed list or object with the same content must not count as a change (for example a calc rule over a list).
    /// </summary>
    /// <param name="a">A value.</param>
    /// <param name="b">Another value.</param>
    public static bool DeepEquals(object? a, object? b) => DeepEquals(a, b, 0);

    private static bool DeepEquals(object? a, object? b, int depth)
    {
        if (depth > MaxDepth)
        {
            return false;
        }

        var x = Normalize(a);
        var y = Normalize(b);
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null)
        {
            return false;
        }

        if (Pairs(x) is { } left)
        {
            if (Pairs(y) is not { } right || left.Count != right.Count)
            {
                return false;
            }

            foreach (var (key, value) in left)
            {
                if (!right.TryGetValue(key, out var other) || !DeepEquals(value, other, depth + 1))
                {
                    return false;
                }
            }

            return true;
        }

        if (x is IList xs && x is not string)
        {
            if (y is not IList ys || y is string || xs.Count != ys.Count)
            {
                return false;
            }

            for (var i = 0; i < xs.Count; i++)
            {
                if (!DeepEquals(xs[i], ys[i], depth + 1))
                {
                    return false;
                }
            }

            return true;
        }

        return y is not IList && Pairs(y) is null && Equals(x, y);
    }

    /// <summary>The name/value pairs of an object value (a dictionary of any kind); null for anything else.</summary>
    private static Dictionary<string, object?>? Pairs(object? value)
    {
        switch (value)
        {
            case string:
                return null;
            case IEnumerable<KeyValuePair<string, object?>> map:
            {
                var result = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var pair in map)
                {
                    result[pair.Key] = pair.Value;
                }

                return result;
            }

            case IDictionary legacy:
            {
                var result = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (DictionaryEntry entry in legacy)
                {
                    if (entry.Key is string key)
                    {
                        result[key] = entry.Value;
                    }
                }

                return result;
            }

            default:
                return null;
        }
    }

    private enum LambdaMode
    {
        None,
        Required,
        Optional,
        MinMax,
    }

    /// <summary>Function names (plus <c>len</c>) for the designer.</summary>
    public static IReadOnlyList<string> FunctionNames { get; } = ["len", .. FunctionTable.Keys];

    private static List<object?> Items(object? value, Context context, string function)
    {
        var normalized = Normalize(value);
        switch (normalized)
        {
            case null:
                return [];
            case string or IDictionary or IReadOnlyDictionary<string, object?>:
                throw new RuleExpressionException($"{function}() expects a list.");
            case IList list:
                if (list.Count > MaxListItems)
                {
                    throw new RuleExpressionException($"{function}() iterates at most {MaxListItems} elements.");
                }

                var result = new List<object?>(list.Count);
                foreach (var element in list)
                {
                    context.Budget.Spend();
                    result.Add(Normalize(element));
                }

                return result;
            case IEnumerable enumerable:
                var items = new List<object?>();
                foreach (var element in enumerable)
                {
                    if (items.Count >= MaxListItems)
                    {
                        throw new RuleExpressionException($"{function}() iterates at most {MaxListItems} elements.");
                    }

                    context.Budget.Spend();
                    items.Add(Normalize(element));
                }

                return items;
            default:
                throw new RuleExpressionException($"{function}() expects a list.");
        }
    }

    private static decimal Number(object? value, string function)
    {
        if (!TryNumber(Normalize(value), out var number))
        {
            throw new RuleExpressionException($"{function}() expects numbers.");
        }

        return number;
    }

    private static int Integer(object? value, string function, string what, int min, int max)
    {
        var number = Number(value, function);
        if (number != decimal.Truncate(number) || number < min || number > max)
        {
            throw new RuleExpressionException($"{function}() {what} must be a whole number from {min} to {max}.");
        }

        return (int)number;
    }

    private static decimal Checked(Func<decimal> operation)
    {
        try
        {
            return operation();
        }
        catch (OverflowException)
        {
            throw new RuleExpressionException("Numeric overflow.");
        }
    }

    private sealed class FunctionInfo(int min, int max, LambdaMode mode, int lambdaIndex)
    {
        public int Min { get; } = min;

        public int Max { get; } = max;

        public LambdaMode Mode { get; } = mode;

        public int LambdaIndex { get; } = lambdaIndex;
    }

    private sealed class ItemNode : Node
    {
        public static readonly ItemNode Instance = new();

        public override object? Eval(Context context) => context.Item;
    }

    private sealed class IndexValueNode : Node
    {
        public static readonly IndexValueNode Instance = new();

        public override object? Eval(Context context) => context.Index is int i ? (decimal)i : null;
    }

    /// <summary>A quoted expression parsed once and evaluated per element with <c>item</c>/<c>index</c>.</summary>
    private sealed class LambdaNode(Node body) : Node
    {
        public override object? Eval(Context context) => throw new RuleExpressionException("A quoted expression can only be used as a list function argument.");

        public object? Invoke(Context context, object? item, int index) => Normalize(body.Eval(context.WithItem(item, index)));
    }

    private sealed partial class Parser
    {
        private Node ParseCall(Token name)
        {
            var info = FunctionTable[name.Text];
            Expect("(");
            Enter();
            var args = new List<Node>();
            if (!(Current.Kind == TokenKind.Operator && Current.Text == ")"))
            {
                while (true)
                {
                    if (args.Count >= MaxArguments)
                    {
                        throw new RuleExpressionException($"{name.Text}() takes at most {MaxArguments} arguments.");
                    }

                    var isLambdaPosition = args.Count == info.LambdaIndex && info.Mode switch
                    {
                        LambdaMode.Required or LambdaMode.Optional => true,

                        // min/max(list, 'expr'): a quoted literal as the last of exactly two arguments.
                        LambdaMode.MinMax => Current.Kind == TokenKind.String && tokens[_index + 1].Kind == TokenKind.Operator && tokens[_index + 1].Text == ")",
                        _ => false,
                    };
                    args.Add(isLambdaPosition ? ParseLambda(name) : ParseOr());
                    if (Current.Kind == TokenKind.Operator && Current.Text == ",")
                    {
                        _index++;
                        continue;
                    }

                    break;
                }
            }

            Expect(")");
            Leave();
            if (args.Count < info.Min || args.Count > info.Max)
            {
                throw new RuleExpressionException(info.Min == info.Max
                    ? $"{name.Text}() takes {info.Min} argument{(info.Min == 1 ? string.Empty : "s")} at {name.Position}."
                    : $"{name.Text}() takes {info.Min} to {info.Max} arguments at {name.Position}.");
            }

            if (info.Mode == LambdaMode.Required && args.Count <= info.LambdaIndex)
            {
                throw new RuleExpressionException($"{name.Text}() needs a quoted expression, e.g. {name.Text}(Values.items, 'item.price').");
            }

            if (name.Text == "obj" && args.Count % 2 != 0)
            {
                throw new RuleExpressionException($"obj() takes name/value pairs at {name.Position}.");
            }

            return new FunctionNode(name.Text, args);
        }

        private Node ParseLambda(Token function)
        {
            var token = Current;

            // Check the kind first: at the end of input there is no next token.
            if (token.Kind != TokenKind.String || !(tokens[_index + 1] is { Kind: TokenKind.Operator, Text: "," or ")" }))
            {
                throw new RuleExpressionException($"{function.Text}() needs a quoted expression literal at {token.Position} (e.g. 'item.price'); computed expressions are not allowed.");
            }

            if (LambdaDepth + 1 > MaxLambdaDepth)
            {
                throw new RuleExpressionException($"List functions nest deeper than {MaxLambdaDepth}.");
            }

            _index++;
            try
            {
                var body = new Parser(Lexer.Tokenize(token.Text), _keys, LambdaDepth + 1).ParseRoot();
                return new LambdaNode(body);
            }
            catch (RuleExpressionException ex)
            {
                throw new RuleExpressionException($"In the quoted expression of {function.Text}() at {token.Position}: {ex.Message}");
            }
        }
    }

    private sealed class FunctionNode(string name, List<Node> args) : Node
    {
        public override object? Eval(Context context)
        {
            switch (name)
            {
                case "sum":
                {
                    var total = 0m;
                    foreach (var value in Mapped(context))
                    {
                        if (value is not null)
                        {
                            var number = Number(value, name);
                            total = Checked(() => total + number);
                        }
                    }

                    return total;
                }

                case "avg":
                {
                    var total = 0m;
                    var n = 0;
                    foreach (var value in Mapped(context))
                    {
                        if (value is not null)
                        {
                            var number = Number(value, name);
                            total = Checked(() => total + number);
                            n++;
                        }
                    }

                    return n == 0 ? null : total / n;
                }

                case "count":
                    return args.Count == 1 ? (decimal)Items(args[0].Eval(context), context, name).Count : (decimal)Mapped(context).Count(IsTruthy);
                case "any":
                    return Mapped(context).Any(IsTruthy);
                case "all":
                    return Mapped(context).All(IsTruthy);
                case "min" or "max":
                {
                    IEnumerable<object?> values;
                    if (args.Count == 2 && args[1] is LambdaNode)
                    {
                        values = Mapped(context);
                    }
                    else if (args.Count == 1)
                    {
                        // min(list) → over the elements; min(x) → x.
                        var single = Normalize(args[0].Eval(context));
                        values = single is IEnumerable and not string ? Items(single, context, name) : [single];
                    }
                    else
                    {
                        values = args.Select(a => Normalize(a.Eval(context)));
                    }
                    decimal? best = null;
                    foreach (var value in values)
                    {
                        if (value is null)
                        {
                            continue;
                        }

                        var number = Number(value, name);
                        if (best is null || (name == "min" ? number < best : number > best))
                        {
                            best = number;
                        }
                    }

                    return best;
                }

                case "join":
                {
                    var separator = ArithmeticNode.Text(Normalize(args[1].Eval(context)));
                    var items = args.Count == 3 ? Mapped(context, lambdaIndex: 2) : Items(args[0].Eval(context), context, name);
                    var sb = new StringBuilder();
                    var first = true;
                    foreach (var value in items)
                    {
                        if (!first)
                        {
                            sb.Append(separator);
                        }

                        first = false;
                        sb.Append(ArithmeticNode.Text(value));
                        if (sb.Length > MaxStringLength)
                        {
                            throw new RuleExpressionException($"join() result is longer than {MaxStringLength} characters.");
                        }
                    }

                    return sb.ToString();
                }

                case "round":
                {
                    var value = Normalize(args[0].Eval(context));
                    if (value is null)
                    {
                        return null;
                    }

                    var digits = args.Count == 2 ? Integer(args[1].Eval(context), name, "digits", 0, 10) : 0;
                    return Math.Round(Number(value, name), digits, MidpointRounding.AwayFromZero);
                }

                case "floor" or "ceil" or "abs":
                {
                    var value = Normalize(args[0].Eval(context));
                    if (value is null)
                    {
                        return null;
                    }

                    var number = Number(value, name);
                    return name switch
                    {
                        "floor" => decimal.Floor(number),
                        "ceil" => decimal.Ceiling(number),
                        _ => Math.Abs(number),
                    };
                }

                case "upper" or "lower" or "trim":
                {
                    var value = Normalize(args[0].Eval(context));
                    if (value is null)
                    {
                        return null;
                    }

                    var text = ArithmeticNode.Text(value);
                    return name switch
                    {
                        "upper" => text.ToUpperInvariant(),
                        "lower" => text.ToLowerInvariant(),
                        _ => text.Trim(),
                    };
                }

                case "contains":
                {
                    var haystack = Normalize(args[0].Eval(context));
                    var needle = Normalize(args[1].Eval(context));
                    switch (haystack)
                    {
                        case null:
                            return false;
                        case string s:
                            return needle is not null && s.IndexOf(ArithmeticNode.Text(needle), StringComparison.Ordinal) >= 0;
                        case IDictionary<string, object?> map:
                            return needle is string k && map.ContainsKey(k);
                        case IReadOnlyDictionary<string, object?> roMap:
                            return needle is string rk && roMap.ContainsKey(rk);
                        case IDictionary legacy:
                            return needle is string lk && legacy.Contains(lk);
                        case IEnumerable:
                            return Items(haystack, context, name).Any(element => CompareNode.AreEqual(element, needle));
                        default:
                            return needle is not null && ArithmeticNode.Text(haystack).IndexOf(ArithmeticNode.Text(needle), StringComparison.Ordinal) >= 0;
                    }
                }

                case "startsWith" or "endsWith":
                {
                    var value = Normalize(args[0].Eval(context));
                    var affix = Normalize(args[1].Eval(context));
                    if (value is null || affix is null)
                    {
                        return false;
                    }

                    return name == "startsWith"
                        ? ArithmeticNode.Text(value).StartsWith(ArithmeticNode.Text(affix), StringComparison.Ordinal)
                        : ArithmeticNode.Text(value).EndsWith(ArithmeticNode.Text(affix), StringComparison.Ordinal);
                }

                case "substring":
                {
                    var value = Normalize(args[0].Eval(context));
                    if (value is null)
                    {
                        return null;
                    }

                    var text = ArithmeticNode.Text(value);
                    var start = Math.Min(Math.Max(Integer(args[1].Eval(context), name, "start", int.MinValue, int.MaxValue), 0), text.Length);
                    var length = args.Count == 3 ? Math.Max(Integer(args[2].Eval(context), name, "length", int.MinValue, int.MaxValue), 0) : int.MaxValue;
                    return text.Substring(start, (int)Math.Min(length, (long)text.Length - start));
                }

                case "format":
                {
                    var value = Normalize(args[0].Eval(context));
                    var pattern = Normalize(args[1].Eval(context)) as string;
                    if (pattern is null || !FormatRegex.IsMatch(pattern))
                    {
                        throw new RuleExpressionException("format() pattern must be F/N/P with up to 10 digits (e.g. 'N0', 'F2', 'P1') or a pattern of 0 # . , % - characters.");
                    }

                    return value is null ? null : Number(value, name).ToString(pattern, CultureInfo.InvariantCulture);
                }

                case "if":
                    return IsTruthy(args[0].Eval(context)) ? Normalize(args[1].Eval(context)) : Normalize(args[2].Eval(context));
                case "coalesce":
                    foreach (var arg in args)
                    {
                        var value = Normalize(arg.Eval(context));
                        if (value is not null)
                        {
                            return value;
                        }
                    }

                    return null;
                case "isEmpty":
                    return Normalize(args[0].Eval(context)) switch
                    {
                        null => true,
                        string s => s.Length == 0,
                        ICollection c => c.Count == 0,
                        IReadOnlyCollection<KeyValuePair<string, object?>> map => map.Count == 0,
                        _ => false,
                    };
                case "obj":
                {
                    var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (var i = 0; i < args.Count; i += 2)
                    {
                        if (Normalize(args[i].Eval(context)) is not string key || key.Length == 0)
                        {
                            throw new RuleExpressionException("obj() names must be non-empty strings.");
                        }

                        if (map.ContainsKey(key))
                        {
                            throw new RuleExpressionException($"obj() name '{key}' is given twice.");
                        }

                        map[key] = Normalize(args[i + 1].Eval(context));
                    }

                    return map;
                }

                case "where":
                {
                    // The elements themselves (not the predicate's results) for which the predicate holds.
                    var items = Items(args[0].Eval(context), context, name);
                    var lambda = (LambdaNode)args[1];
                    var kept = new List<object?>();
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (IsTruthy(lambda.Invoke(context, items[i], i)))
                        {
                            kept.Add(items[i]);
                        }
                    }

                    return kept;
                }

                case "map":
                    return Mapped(context);
                case "first":
                {
                    // The first element the predicate holds for; null when none does.
                    var items = Items(args[0].Eval(context), context, name);
                    var lambda = (LambdaNode)args[1];
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (IsTruthy(lambda.Invoke(context, items[i], i)))
                        {
                            return items[i];
                        }
                    }

                    return null;
                }

                case "append" or "prepend":
                {
                    var items = Items(args[0].Eval(context), context, name);
                    if (items.Count >= MaxListItems)
                    {
                        throw new RuleExpressionException($"{name}() makes lists of at most {MaxListItems} elements.");
                    }

                    items.Insert(name == "append" ? items.Count : 0, Normalize(args[1].Eval(context)));
                    return items;
                }

                case "merge":
                {
                    // Objects joined left to right: a later name wins; null arguments are skipped.
                    var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var arg in args)
                    {
                        var value = Normalize(arg.Eval(context));
                        if (value is null)
                        {
                            continue;
                        }

                        foreach (var (key, field) in Pairs(value) ?? throw new RuleExpressionException("merge() expects objects."))
                        {
                            merged[key] = Normalize(field);
                        }
                    }

                    return merged;
                }

                case "newid":
                    // Not deterministic: intended for local actions (a device-generated id for a new record), not for calc rules.
                    return Guid.NewGuid().ToString("N");

                // Uses the device clock, so a screen restored from the local cache hours or days later, without the server, still
                // shows the correct greeting or day count. The results change only per hour or per day, so calc rules stay stable.
                case "today":
                    return DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                case "hour":
                    return (decimal)DateTime.Now.Hour;
                case "daysTo":
                {
                    if (Normalize(args[0].Eval(context)) is not { } given || ArithmeticNode.Text(given) is not { Length: > 0 } text)
                    {
                        return null;
                    }

                    return DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                        ? (decimal)(day - DateTime.Today).Days
                        : throw new RuleExpressionException($"daysTo() expects a day as yyyy-MM-dd, got '{text}'.");
                }

                default:
                    throw new RuleExpressionException($"Unknown function '{name}'.");
            }
        }

        /// <summary>Evaluates the lambda (argument <paramref name="lambdaIndex"/>) for each element of the list (argument 0).</summary>
        private List<object?> Mapped(Context context, int lambdaIndex = 1)
        {
            var items = Items(args[0].Eval(context), context, name);
            if (args.Count <= lambdaIndex || args[lambdaIndex] is not LambdaNode lambda)
            {
                return items;
            }

            var results = new List<object?>(items.Count);
            for (var i = 0; i < items.Count; i++)
            {
                results.Add(lambda.Invoke(context, items[i], i));
            }

            return results;
        }
    }
}
