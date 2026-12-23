using System.Globalization;
using XamlR.Protocol;
using XamlR.Protocol.Actions;
using XamlR.Protocol.Expressions;

namespace XamlR.Client.Actions;

/// <summary>
/// Built-in local actions (enabled by <c>AddInteractiveClient()</c>, only on InteractiveClient screens, never sent to the server):
/// <list type="bullet">
/// <item><c>local.set</c>: parameter <c>key=expression</c> (rule expression language, evaluated against the current values), or
/// several assignments separated by <c>;</c>, applied in order.</item>
/// <item><c>local.toggle</c>: parameter <c>key</c>; sets the negated truthiness of the value.</item>
/// <item><c>local.inc</c>: parameter <c>key</c> or <c>key,delta</c> (invariant decimal, may be negative; default 1). A missing value counts as 0.</item>
/// <item>List operations (ARCHITECTURE §18, syntax parsed by <see cref="LocalListAction"/>): <c>local.add key=expression</c>,
/// <c>local.insert key,index=expression</c>, <c>local.remove key</c> (inside an item template: the current item) or
/// <c>key,index</c>, <c>local.move key,delta</c> (current item ± delta) or <c>key,from,to</c>, <c>local.clear key</c>. Lists are
/// <see cref="ValueList"/>s, so <c>CollectionView</c> updates incrementally and rules re-run after every change.</item>
/// </list>
/// Inside a <c>DataTemplate</c> expressions see the implicit <c>item</c> and <c>index</c>.
/// </summary>
public sealed class LocalActionHandler : IActionHandler
{
    /// <inheritdoc />
    public IReadOnlyCollection<string> ActionNames { get; } =
    [
        XamlRConstants.Actions.LocalSet,
        XamlRConstants.Actions.LocalToggle,
        XamlRConstants.Actions.LocalInc,
        XamlRConstants.Actions.LocalAdd,
        XamlRConstants.Actions.LocalInsert,
        XamlRConstants.Actions.LocalRemove,
        XamlRConstants.Actions.LocalMove,
        XamlRConstants.Actions.LocalClear,
    ];

    /// <summary>Checks a value key: 1–128 characters of letters, digits, <c>_</c>, <c>:</c> and <c>$</c> (no <c>.</c>).</summary>
    /// <param name="key">Key.</param>
    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 128)
        {
            return false;
        }

        foreach (var c in key)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or ':' or '$'))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public Task HandleAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var values = context.RequireScope().Values;
        var parameter = (context.Parameter ?? string.Empty).Trim();
        if (LocalListAction.IsListAction(context.Name))
        {
            RunListAction(context, values, parameter);
            return Task.CompletedTask;
        }

        switch (context.Name)
        {
            case XamlRConstants.Actions.LocalSet:
            {
                // Several assignments ('a=1; b=Values.x + 1') run in order, each seeing the results of the previous ones. All are parsed
                // before any is applied, so a syntax error in one changes nothing.
                var steps = new List<(string Key, RuleExpression Expression)>();
                foreach (var assignment in Assignments(parameter))
                {
                    var eq = assignment.IndexOf('=', StringComparison.Ordinal);
                    if (eq <= 0)
                    {
                        throw new ActionException($"local.set parameter must be 'key=expression' (several separated by ';'); got '{parameter}'.");
                    }

                    var key = RequireKey(assignment.Substring(0, eq).Trim(), context.Name);
                    var expressionText = assignment.Substring(eq + 1);
                    try
                    {
                        steps.Add((key, RuleExpression.Parse(expressionText)));
                    }
                    catch (RuleExpressionException ex)
                    {
                        throw new ActionException($"local.set expression '{expressionText}' failed: {ex.Message}", ex);
                    }
                }

                if (steps.Count == 0)
                {
                    throw new ActionException($"local.set parameter must be 'key=expression'; got '{parameter}'.");
                }

                foreach (var (key, expression) in steps)
                {
                    object? result;
                    try
                    {
                        result = Evaluate(expression, values, context.Item);
                    }
                    catch (RuleExpressionException ex)
                    {
                        throw new ActionException($"local.set expression '{expression.Text}' failed: {ex.Message}", ex);
                    }

                    values[key] = result;
                }

                break;
            }

            case XamlRConstants.Actions.LocalToggle:
            {
                var key = RequireKey(parameter, context.Name);
                values[key] = !RuleExpression.IsTruthy(values[key]);
                break;
            }

            case XamlRConstants.Actions.LocalInc:
            {
                var comma = parameter.IndexOf(',', StringComparison.Ordinal);
                var key = RequireKey(comma >= 0 ? parameter.Substring(0, comma).Trim() : parameter, context.Name);
                var delta = 1m;
                if (comma >= 0 && !decimal.TryParse(parameter.AsSpan(comma + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out delta))
                {
                    throw new ActionException($"local.inc delta in '{parameter}' is not a number.");
                }

                values[key] = ToNumber(values[key], key) + delta;
                break;
            }

            default:
                throw new ActionException($"Unsupported local action '{context.Name}'.");
        }

        return Task.CompletedTask;
    }

    /// <summary>The assignments of a <c>local.set</c> parameter: split at <c>;</c> outside quotes, parentheses and brackets; empty parts dropped.</summary>
    /// <param name="parameter">The parameter, e.g. <c>open=true; title='a;b'</c>.</param>
    public static IReadOnlyList<string> Assignments(string parameter)
    {
        var parts = new List<string>();
        var depth = 0;
        char quote = '\0';
        var start = 0;
        for (var i = 0; i < parameter.Length; i++)
        {
            var c = parameter[i];
            if (quote != '\0')
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    break;
                case '(' or '[':
                    depth++;
                    break;
                case ')' or ']':
                    depth = Math.Max(0, depth - 1);
                    break;
                case ';' when depth == 0:
                    Add(parameter[start..i]);
                    start = i + 1;
                    break;
            }
        }

        Add(parameter[start..]);
        return parts;

        void Add(string part)
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                parts.Add(part.Trim());
            }
        }
    }

    private static object? Evaluate(RuleExpression expression, ValueBag values, ItemContext? item) =>
        item is null
            ? expression.Evaluate(k => values[k], Values.UserNumbers.Parse)
            : expression.Evaluate(k => values[k], item.Item, item.Index, Values.UserNumbers.Parse);

    private static void RunListAction(ActionContext context, ValueBag values, string parameter)
    {
        LocalListAction action;
        try
        {
            action = LocalListAction.Parse(context.Name, parameter);
        }
        catch (Exception ex) when (ex is FormatException or RuleExpressionException)
        {
            throw new ActionException($"{context.Name}: {ex.Message}", ex);
        }

        var list = values.GetOrCreateList(action.Key)
            ?? throw new ActionException($"{context.Name}: value '{action.Key}' is not a list.");
        try
        {
            switch (action.Operation)
            {
                case LocalListOperation.Add:
                    list.Add(ValueBag.Normalize(Evaluate(action.Value!, values, context.Item)));
                    break;
                case LocalListOperation.Insert:
                {
                    var index = Index(action.Index!, values, context, 0, list.Count);
                    list.Insert(index, ValueBag.Normalize(Evaluate(action.Value!, values, context.Item)));
                    break;
                }

                case LocalListOperation.Remove:
                    list.RemoveAt(action.Index is null ? CurrentIndex(context, list) : Index(action.Index, values, context, 0, list.Count - 1));
                    break;
                case LocalListOperation.Move:
                {
                    int from;
                    int to;
                    if (action.Delta is not null)
                    {
                        from = CurrentIndex(context, list);
                        to = Math.Clamp(from + Number(action.Delta, values, context), 0, list.Count - 1);
                    }
                    else
                    {
                        from = Index(action.Index!, values, context, 0, list.Count - 1);
                        to = Index(action.To!, values, context, 0, list.Count - 1);
                    }

                    if (from != to)
                    {
                        list.Move(from, to);
                    }

                    break;
                }

                case LocalListOperation.Clear:
                    list.Clear();
                    break;
            }
        }
        catch (RuleExpressionException ex)
        {
            throw new ActionException($"{context.Name} failed: {ex.Message}", ex);
        }
    }

    // The current template item, located by reference (indices shift after earlier removals).
    private static int CurrentIndex(ActionContext context, ValueList list)
    {
        if (context.Item is not { } item)
        {
            throw new ActionException($"{context.Name} without an index must be used inside an item template.");
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], item.Item))
            {
                return i;
            }
        }

        if (item.Index >= 0 && item.Index < list.Count && Equals(list[item.Index], item.Item))
        {
            return item.Index;
        }

        // Last resort for value items (strings, numbers) that are equal but not the same instance.
        var byValue = list.IndexOf(item.Item);
        return byValue >= 0 ? byValue : throw new ActionException($"{context.Name}: the current item is not in the list.");
    }

    private static int Index(RuleExpression expression, ValueBag values, ActionContext context, int min, int max)
    {
        var index = Number(expression, values, context);
        if (index < min || index > max)
        {
            throw new ActionException($"{context.Name}: index {index} is out of range {min}..{max}.");
        }

        return index;
    }

    private static int Number(RuleExpression expression, ValueBag values, ActionContext context) =>
        LocalListAction.TryGetIndex(Evaluate(expression, values, context.Item), out var number)
            ? number
            : throw new ActionException($"{context.Name}: '{expression.Text}' is not an integer.");

    private static string RequireKey(string key, string action)
    {
        if (!IsValidKey(key))
        {
            throw new ActionException($"{action}: '{key}' is not a valid value key.");
        }

        return key;
    }

    private static decimal ToNumber(object? value, string key)
    {
        switch (RuleExpression.Normalize(value))
        {
            case null:
                return 0m;
            case decimal d:
                return d;
            case string s when decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                return parsed;
            case string s when Values.UserNumbers.TryParse(s, out var typed):
                return typed;
            case string s when s.Length == 0:
                return 0m;
            default:
                throw new ActionException($"local.inc: value '{key}' is not a number.");
        }
    }
}
