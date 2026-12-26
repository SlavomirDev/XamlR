using Microsoft.Extensions.Logging;
using XamlR.Protocol.Expressions;
using XamlR.Protocol.Messages;

namespace XamlR.Client.Rules;

/// <summary>
/// Evaluates <c>ShowScreen.Rules</c> on InteractiveClient screens (ARCHITECTURE §3): after every value change, <c>calc</c>
/// rules run first in declaration order (repeated up to <see cref="MaxCalcPasses"/> passes until stable), then
/// <c>validate</c> rules (writing <c>{target}:error</c> and <c>$valid</c>), then <c>visible</c>/<c>enabled</c> rules on named
/// elements. Expression errors are logged and leave the target unchanged. Rules give immediate feedback only; the server stays authoritative.
/// </summary>
public sealed class RulesEngine : IDisposable
{
    /// <summary>Maximum number of calc passes per run.</summary>
    public const int MaxCalcPasses = 8;

    /// <summary>Value key set to <see langword="true"/> when every validate rule passes.</summary>
    public const string ValidKey = "$valid";

    /// <summary>Suffix of the value key that receives a validate rule's message.</summary>
    public const string ErrorSuffix = ":error";

    private readonly List<CompiledRule> _calc = [];
    private readonly List<CompiledRule> _validate = [];
    private readonly List<CompiledRule> _elements = [];
    private readonly ValueBag _values;
    private readonly Func<string, object?> _findElement;
    private readonly Func<string, bool>? _waiting;
    // A deferred part with named elements was built while the rules ran: their element rules are applied once more before the run ends.
    private bool _elementsAgain;
    private readonly ILogger _logger;
    private readonly HashSet<string> _reportedMissing = new(StringComparer.Ordinal);
    // When each value last changed, counted in changes of this bag: a rule whose values are as they were gives what it gave (§37).
    private readonly Dictionary<string, long> _changed = new(StringComparer.Ordinal);
    private long _clock;
    private bool _running;
    private bool _disposed;

    /// <summary>Creates the engine and subscribes to value changes. Call <see cref="Run"/> once after the screen is shown.</summary>
    /// <param name="rules">Rules from <c>ShowScreen.Rules</c>; unparsable rules are logged and skipped.</param>
    /// <param name="values">The screen's values.</param>
    /// <param name="findElement">Finds an element by <c>x:Name</c> (returns <see langword="null"/> when missing).</param>
    /// <param name="logger">Logger.</param>
    public RulesEngine(IEnumerable<ScreenRule> rules, ValueBag values, Func<string, object?> findElement, ILogger logger)
        : this(rules, values, findElement, logger, null)
    {
    }

    /// <summary>Creates the engine; <paramref name="waiting"/> tells an element of a deferred part not built yet (ARCHITECTURE §34): its rules apply once it is built.</summary>
    internal RulesEngine(IEnumerable<ScreenRule> rules, ValueBag values, Func<string, object?> findElement, ILogger logger, Func<string, bool>? waiting)
    {
        _waiting = waiting;
        ArgumentNullException.ThrowIfNull(rules);
        _values = values ?? throw new ArgumentNullException(nameof(values));
        _findElement = findElement ?? throw new ArgumentNullException(nameof(findElement));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        foreach (var rule in rules)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.Target))
            {
                _logger.LogError("XamlR: rule without a target ignored.");
                continue;
            }

            if (!RuleExpression.TryParse(rule.Expression ?? string.Empty, out var expression, out var error))
            {
                _logger.LogError("XamlR: rule {Kind} '{Target}' has an invalid expression '{Expression}': {Error}", rule.Kind, rule.Target, rule.Expression, error);
                continue;
            }

            var compiled = new CompiledRule(rule, expression!);
            switch (rule.Kind)
            {
                case RuleKind.Calc:
                    _calc.Add(compiled);
                    break;
                case RuleKind.Validate:
                    _validate.Add(compiled);
                    break;
                case RuleKind.Visible:
                case RuleKind.Enabled:
                    _elements.Add(compiled);
                    break;
                default:
                    _logger.LogError("XamlR: unknown rule kind {Kind} ignored.", rule.Kind);
                    break;
            }
        }

        _values.ValueChanged += OnValueChanged;
    }

    /// <summary>Whether a compiled <c>visible</c> rule targets <paramref name="target"/>.</summary>
    internal bool Governs(string target) => _elements.Exists(r => r.Rule.Kind == RuleKind.Visible && r.Rule.Target == target);

    /// <summary>The keys <c>calc</c> rules write.</summary>
    internal IEnumerable<string> Computed => _calc.Select(static r => r.Rule.Target);

    /// <summary>Number of rules that compiled.</summary>
    public int RuleCount => _calc.Count + _validate.Count + _elements.Count;

    /// <summary>Runs all rules now.</summary>
    public void Run()
    {
        if (_disposed)
        {
            return;
        }

        // Changes made by the rules themselves do not trigger another run: the calc loop iterates to a fixed point.
        if (_running)
        {
            return;
        }

        _running = true;
        Rendering.ScreenProbe.Count("rules.run");
        try
        {
            using (Xaml.Action.Suppress())
            {
                RunCalc();
                RunValidate();
                RunElements();
                while (_elementsAgain)
                {
                    _elementsAgain = false;
                    RunElements();
                }
            }
        }
        finally
        {
            _running = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _values.ValueChanged -= OnValueChanged;
        }
    }

    /// <summary>Applies the element rules now: a deferred part with named elements was just built (ARCHITECTURE §34).</summary>
    internal void ApplyElements()
    {
        if (_disposed)
        {
            return;
        }

        if (_running)
        {
            _elementsAgain = true;
            return;
        }

        _running = true;
        try
        {
            using (Xaml.Action.Suppress())
            {
                RunElements();
                while (_elementsAgain)
                {
                    _elementsAgain = false;
                    RunElements();
                }
            }
        }
        finally
        {
            _running = false;
        }
    }

    // Calc rules that build a list or an object (where, map, merge) return a new instance on every run. Comparing by content avoids
    // rebinding unchanged values and lets the calc loop reach a fixed point.
    private static bool Same(object? a, object? b) => RuleExpression.DeepEquals(a, b);

    private void OnValueChanged(object? sender, ValueKeyChangedEventArgs e)
    {
        _changed[e.Key] = ++_clock;
        if (_running)
        {
            return;
        }

        Run();
    }

    private void RunCalc()
    {
        for (var pass = 0; pass < MaxCalcPasses; pass++)
        {
            var changed = false;
            foreach (var rule in _calc)
            {
                var target = rule.Rule.Target;
                if (Fresh(rule) && ChangedAt(target) <= rule.Settled)
                {
                    continue;
                }

                if (!TryEvaluate(rule, out var result))
                {
                    continue;
                }

                if (!Same(_values[target], result))
                {
                    // Only this change is the rule's own; a binding that answers it with another value brings the rule back.
                    rule.Settled = _clock + 1;
                    _values[target] = result;
                    changed = true;
                }
                else
                {
                    rule.Settled = _clock;
                }
            }

            if (!changed)
            {
                return;
            }
        }

        _logger.LogWarning("XamlR: calc rules did not stabilize after {Passes} passes.", MaxCalcPasses);
    }

    private void RunValidate()
    {
        if (_validate.Count == 0)
        {
            return;
        }

        var allValid = true;
        foreach (var rule in _validate)
        {
            if (!TryEvaluate(rule, out var result))
            {
                allValid = false;
                continue;
            }

            var ok = RuleExpression.IsTruthy(result);
            allValid &= ok;
            var key = rule.Rule.Target + ErrorSuffix;
            var message = ok ? null : (rule.Rule.Message ?? "Invalid value.");
            if (!Same(_values[key], message) || !_values.ContainsKey(key))
            {
                _values[key] = message;
            }
        }

        if (!Same(_values[ValidKey], allValid))
        {
            _values[ValidKey] = allValid;
        }
    }

    private void RunElements()
    {
        foreach (var rule in _elements)
        {
            var element = _findElement(rule.Rule.Target);
            if (element is not VisualElement visual)
            {
                if (element is null && _waiting?.Invoke(rule.Rule.Target) == true)
                {
                    continue;
                }

                if (_reportedMissing.Add(rule.Rule.Target))
                {
                    // The usual cause is a rule on an element inside a DataTemplate/ControlTemplate (a list row): its content lives
                    // in a name scope of its own, so the screen cannot find it. The server compiler warns about it (rule/in-template).
                    _logger.LogWarning(
                        "XamlR: rule target element '{Target}' not found; the rule is skipped. Rules reach only elements of the screen itself, " +
                        "never elements inside a DataTemplate or ControlTemplate (list rows): bind IsVisible/IsEnabled to a field of the item there, " +
                        "e.g. IsVisible=\"{{Binding [flag]}}\".",
                        rule.Rule.Target);
                }

                continue;
            }

            if (!TryEvaluate(rule, out var result))
            {
                continue;
            }

            var flag = RuleExpression.IsTruthy(result);
            if (rule.Rule.Kind == RuleKind.Visible)
            {
                if (flag)
                {
                    Xaml.Animate.Show(visual);
                }
                else
                {
                    // xr:Animate.Disappear runs first; the element is hidden when it ends.
                    Xaml.Animate.Hide(visual);
                }
            }
            else
            {
                visual.IsEnabled = flag;
            }
        }
    }

    private long ChangedAt(string key) => _changed.TryGetValue(key, out var at) ? at : 0;

    // Nothing the rule read has changed since. What stands inside an object or a list may change without a word from the bag itself.
    private bool Fresh(CompiledRule rule)
    {
        if (!rule.Evaluated || rule.OfTheMoment || (rule.ReadContainer && rule.Inner != ValueBag.InnerChanges))
        {
            return false;
        }

        foreach (var key in rule.Reads)
        {
            if (ChangedAt(key) > rule.At)
            {
                return false;
            }
        }

        return true;
    }

    private bool TryEvaluate(CompiledRule rule, out object? result)
    {
        if (Fresh(rule))
        {
            result = rule.Result;
            return true;
        }

        (rule.Evaluated, rule.ReadContainer, rule.At, rule.Inner) = (false, false, _clock, ValueBag.InnerChanges);
        rule.Reads.Clear();
        try
        {
            result = rule.Expression.Evaluate(Read, Values.UserNumbers.Parse);
            (rule.Result, rule.Evaluated) = (result, true);
            return true;

            object? Read(string key)
            {
                rule.Reads.Add(key);
                var value = _values[key];
                rule.ReadContainer |= value is not (null or string or ValueType);
                return value;
            }
        }
        catch (RuleExpressionException ex)
        {
            _logger.LogError("XamlR: rule {Kind} '{Target}' failed: {Error}", rule.Rule.Kind, rule.Rule.Target, ex.Message);
            result = null;
            return false;
        }
    }

    private sealed class CompiledRule(ScreenRule rule, RuleExpression expression)
    {
        public ScreenRule Rule => rule;
        public RuleExpression Expression => expression;

        /// <summary>The clock of the device or chance is in it: never the same as before.</summary>
        public bool OfTheMoment { get; } = Moment.Any(name => rule.Expression!.Contains(name, StringComparison.Ordinal));

        public HashSet<string> Reads { get; } = new(StringComparer.Ordinal);
        public bool Evaluated { get; set; }
        public bool ReadContainer { get; set; }
        public object? Result { get; set; }
        public long At { get; set; }
        public long Inner { get; set; }

        /// <summary>A calc rule: when its target took the result.</summary>
        public long Settled { get; set; }

        private static readonly string[] Moment = ["today", "hour", "daysTo", "newid"];
    }
}
