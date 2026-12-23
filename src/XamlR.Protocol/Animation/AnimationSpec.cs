using System.Globalization;

namespace XamlR.Protocol.Animation;

/// <summary>Animation primitives implemented by the client (ARCHITECTURE §16).</summary>
public enum AnimationStepKind
{
    /// <summary><c>FadeIn</c>: opacity to 1.</summary>
    FadeIn,

    /// <summary><c>FadeOut</c>: opacity to 0.</summary>
    FadeOut,

    /// <summary><c>FadeTo(opacity)</c>: <see cref="AnimationStep.Values"/> = [opacity 0..1].</summary>
    FadeTo,

    /// <summary><c>SlideIn(dir[, distance])</c>: from <see cref="AnimationStep.Direction"/> offset to the resting position; <see cref="AnimationStep.Values"/> = [distance].</summary>
    SlideIn,

    /// <summary><c>SlideOut(dir[, distance])</c>: from the resting position towards <see cref="AnimationStep.Direction"/>; <see cref="AnimationStep.Values"/> = [distance].</summary>
    SlideOut,

    /// <summary><c>TranslateTo(x, y)</c>: <see cref="AnimationStep.Values"/> = [x, y].</summary>
    TranslateTo,

    /// <summary><c>ScaleTo(s)</c>: <see cref="AnimationStep.Values"/> = [scale].</summary>
    ScaleTo,

    /// <summary><c>Scale(from, to)</c>: <see cref="AnimationStep.Values"/> = [from, to].</summary>
    Scale,

    /// <summary><c>RotateTo(deg)</c>: absolute rotation; <see cref="AnimationStep.Values"/> = [degrees].</summary>
    RotateTo,

    /// <summary><c>Rotate(deg)</c>: rotation relative to the current one; <see cref="AnimationStep.Values"/> = [degrees].</summary>
    Rotate,

    /// <summary><c>Pulse</c>: scale up and back.</summary>
    Pulse,

    /// <summary><c>Shake</c>: horizontal shake.</summary>
    Shake,

    /// <summary><c>Bounce</c>: vertical bounce.</summary>
    Bounce,

    /// <summary><c>Wait(ms)</c>: pause; the pause is <see cref="AnimationStep.DurationMs"/>.</summary>
    Wait,
}

/// <summary>Easing functions (map to MAUI <c>Easing.*</c>).</summary>
public enum AnimationEasing
{
    /// <summary>Linear.</summary>
    Linear,

    /// <summary>SinIn.</summary>
    SinIn,

    /// <summary>SinOut.</summary>
    SinOut,

    /// <summary>SinInOut.</summary>
    SinInOut,

    /// <summary>CubicIn.</summary>
    CubicIn,

    /// <summary>CubicOut.</summary>
    CubicOut,

    /// <summary>CubicInOut.</summary>
    CubicInOut,

    /// <summary>BounceIn.</summary>
    BounceIn,

    /// <summary>BounceOut.</summary>
    BounceOut,

    /// <summary>SpringIn.</summary>
    SpringIn,

    /// <summary>SpringOut.</summary>
    SpringOut,
}

/// <summary>Direction of <c>SlideIn</c>/<c>SlideOut</c>.</summary>
public enum SlideDirection
{
    /// <summary>Up (towards negative Y).</summary>
    Up,

    /// <summary>Down (towards positive Y).</summary>
    Down,

    /// <summary>Left (towards negative X).</summary>
    Left,

    /// <summary>Right (towards positive X).</summary>
    Right,
}

/// <summary>A node of a parsed animation: an <see cref="AnimationStep"/> or a parenthesized <see cref="AnimationSequence"/>.</summary>
public abstract class AnimationNode
{
    private protected AnimationNode()
    {
    }

    /// <summary>Number of steps this node runs, with finite repeats expanded (a <c>forever</c> body counts once).</summary>
    public abstract int ExpandedStepCount { get; }

    /// <summary>Duration in ms (delays included) of one run, with finite repeats expanded (a <c>forever</c> body counts once).</summary>
    public abstract int DurationMs { get; }

    // Nested "x20" repeats can exceed int range; saturate so limit checks can never be bypassed by wrap-around.
    internal static int Saturate(long value) => value > int.MaxValue ? int.MaxValue : (int)value;
}

/// <summary>Groups run one after another (<c>then</c>).</summary>
public sealed class AnimationSequence : AnimationNode
{
    internal AnimationSequence(IReadOnlyList<AnimationGroup> groups)
    {
        Groups = groups;
    }

    /// <summary>The groups, in order.</summary>
    public IReadOnlyList<AnimationGroup> Groups { get; }

    /// <inheritdoc />
    public override int ExpandedStepCount => Saturate(Groups.Sum(g => (long)g.ExpandedStepCount));

    /// <inheritdoc />
    public override int DurationMs => Saturate(Groups.Sum(g => (long)g.DurationMs));
}

/// <summary>Items run in parallel (<c>&amp;</c>); the group ends when every finite item ended.</summary>
public sealed class AnimationGroup
{
    internal AnimationGroup(IReadOnlyList<AnimationRepeat> items)
    {
        Items = items;
    }

    /// <summary>The parallel items.</summary>
    public IReadOnlyList<AnimationRepeat> Items { get; }

    /// <summary>Expanded step count of all items.</summary>
    public int ExpandedStepCount => AnimationNode.Saturate(Items.Sum(i => (long)i.ExpandedStepCount));

    /// <summary>Duration of the longest item.</summary>
    public int DurationMs => Items.Count == 0 ? 0 : Items.Max(i => i.DurationMs);
}

/// <summary>A step or sequence run <see cref="Count"/> times, or until the element unloads (<see cref="Forever"/>).</summary>
public sealed class AnimationRepeat
{
    internal AnimationRepeat(AnimationNode body, int count, bool forever)
    {
        Body = body;
        Count = count;
        Forever = forever;
    }

    /// <summary>What is repeated.</summary>
    public AnimationNode Body { get; }

    /// <summary>Repeat count (1 when not repeated; 1 for <see cref="Forever"/>).</summary>
    public int Count { get; }

    /// <summary><see langword="true"/> for <c>forever</c>: repeat until the element is unloaded or the trigger restarts.</summary>
    public bool Forever { get; }

    /// <summary>Expanded step count (body × count).</summary>
    public int ExpandedStepCount => AnimationNode.Saturate((long)Body.ExpandedStepCount * Count);

    /// <summary>Duration (body × count; one body run for <see cref="Forever"/>).</summary>
    public int DurationMs => AnimationNode.Saturate((long)Body.DurationMs * Count);
}

/// <summary>A single primitive with fully resolved parameters.</summary>
public sealed class AnimationStep : AnimationNode
{
    internal AnimationStep(AnimationStepKind kind, int durationMs, int delayMs, AnimationEasing? easing, SlideDirection? direction, IReadOnlyList<double> values)
    {
        Kind = kind;
        StepDurationMs = durationMs;
        DelayMs = delayMs;
        Easing = easing;
        Direction = direction;
        Values = values;
    }

    /// <summary>The primitive.</summary>
    public AnimationStepKind Kind { get; }

    /// <summary>Animation time in ms (<c>ms=</c>, default <see cref="AnimationSpec.DefaultDurationMs"/>; for <c>Wait</c> the pause).</summary>
    public int StepDurationMs { get; }

    /// <summary>Delay before the step in ms (<c>delay=</c>).</summary>
    public int DelayMs { get; }

    /// <summary><c>ease=</c>, or <see langword="null"/> to use <c>xr:Animate.Easing</c> / the client default.</summary>
    public AnimationEasing? Easing { get; }

    /// <summary>Direction for <c>SlideIn</c>/<c>SlideOut</c>; otherwise <see langword="null"/>.</summary>
    public SlideDirection? Direction { get; }

    /// <summary>Numeric parameters, defaults filled in; meaning per <see cref="AnimationStepKind"/>.</summary>
    public IReadOnlyList<double> Values { get; }

    /// <inheritdoc />
    public override int ExpandedStepCount => 1;

    /// <inheritdoc />
    public override int DurationMs => DelayMs + StepDurationMs;
}

/// <summary>Invalid animation spec.</summary>
public sealed class AnimationSpecException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Description.</param>
    public AnimationSpecException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// A parsed animation spec (ARCHITECTURE §16), e.g. <c>FadeIn(ms=200) &amp; SlideIn(Up, 24, ease=CubicOut)</c>,
/// <c>(Scale(0.95, 1, ms=120) then Pulse) x3</c>, <c>Rotate(360, ms=1000, ease=Linear) forever</c>. Immutable and safe
/// to share; the client executes <see cref="Root"/>.
/// </summary>
/// <remarks>
/// <code>
/// sequence := group ('then' group)*
/// group    := repeat ('&amp;' repeat)*
/// repeat   := step ('x' INT | 'forever')?
/// step     := NAME ('(' args ')')? | '(' sequence ')'
/// args     := arg (',' arg)*      arg := value | NAME '=' value     (named: ms, delay, ease)
/// </code>
/// Names and keywords are case-insensitive. <c>forever</c> is allowed only on items of the last top-level group, and its
/// body must last at least <see cref="MinForeverDurationMs"/>.
/// </remarks>
public sealed class AnimationSpec
{
    /// <summary>Maximum spec length in characters.</summary>
    public const int MaxLength = 1024;

    /// <summary>Maximum number of steps after expanding finite repeats.</summary>
    public const int MaxSteps = 32;

    /// <summary>Maximum total duration (ms) of the finite part.</summary>
    public const int MaxTotalDurationMs = 10_000;

    /// <summary>Maximum parenthesis nesting.</summary>
    public const int MaxNesting = 4;

    /// <summary>Maximum repeat count for <c>x N</c>.</summary>
    public const int MaxRepeat = 20;

    /// <summary>Default step duration (ms).</summary>
    public const int DefaultDurationMs = 250;

    /// <summary>Maximum <c>ms=</c> / <c>delay=</c> / <c>Wait</c> value.</summary>
    public const int MaxStepDurationMs = 5000;

    /// <summary>Minimum duration of a <c>forever</c> body (prevents busy loops on the device).</summary>
    public const int MinForeverDurationMs = 100;

    /// <summary>Default <c>SlideIn</c>/<c>SlideOut</c> distance (device-independent units).</summary>
    public const double DefaultSlideDistance = 40;

    private const int MaxTokens = 256;

    private AnimationSpec(string text, AnimationSequence root)
    {
        Text = text;
        Root = root;
    }

    /// <summary>Step names in catalogue order (for the designer).</summary>
    public static IReadOnlyList<string> StepNames { get; } = Enum.GetNames(typeof(AnimationStepKind));

    /// <summary>Step signatures for the designer, e.g. <c>SlideIn(Up|Down|Left|Right[, distance])</c>.</summary>
    public static IReadOnlyDictionary<string, string> StepSignatures { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["FadeIn"] = "FadeIn",
        ["FadeOut"] = "FadeOut",
        ["FadeTo"] = "FadeTo(opacity)",
        ["SlideIn"] = "SlideIn(Up|Down|Left|Right[, distance])",
        ["SlideOut"] = "SlideOut(Up|Down|Left|Right[, distance])",
        ["TranslateTo"] = "TranslateTo(x, y)",
        ["ScaleTo"] = "ScaleTo(scale)",
        ["Scale"] = "Scale(from, to)",
        ["RotateTo"] = "RotateTo(degrees)",
        ["Rotate"] = "Rotate(degrees)",
        ["Pulse"] = "Pulse",
        ["Shake"] = "Shake",
        ["Bounce"] = "Bounce",
        ["Wait"] = "Wait(ms)",
    };

    /// <summary>Easing names (for <c>ease=</c> and <c>xr:Animate.Easing</c>).</summary>
    public static IReadOnlyList<string> EasingNames { get; } = Enum.GetNames(typeof(AnimationEasing));

    /// <summary>Slide directions.</summary>
    public static IReadOnlyList<string> DirectionNames { get; } = Enum.GetNames(typeof(SlideDirection));

    /// <summary>Named arguments every step accepts.</summary>
    public static IReadOnlyList<string> NamedArguments { get; } = ["ms", "delay", "ease"];

    /// <summary><c>xr:</c> attributes whose value is a spec (without the <c>xr:</c> prefix).</summary>
    public static IReadOnlyList<string> SpecAttributes { get; } = ["Animate.Appear", "Animate.Disappear", "Animate.Tap", "Animate.OnChange"];

    /// <summary>All animation <c>xr:</c> attributes (without the prefix).</summary>
    public static IReadOnlyList<string> Attributes { get; } = ["Animate.Appear", "Animate.Disappear", "Animate.Tap", "Animate.OnChange", "Animate.When", "Animate.Easing", "Animate.Delay"];

    /// <summary>The source text.</summary>
    public string Text { get; }

    /// <summary>The parsed animation.</summary>
    public AnimationSequence Root { get; }

    /// <summary>Steps after expanding finite repeats.</summary>
    public int ExpandedStepCount => Root.ExpandedStepCount;

    /// <summary>Duration of the finite part in ms (a <c>forever</c> body counted once).</summary>
    public int TotalDurationMs => Root.DurationMs;

    /// <summary><see langword="true"/> when an item repeats <c>forever</c>.</summary>
    public bool HasForever => Root.Groups.Count > 0 && Root.Groups[Root.Groups.Count - 1].Items.Any(i => i.Forever);

    /// <summary>Parses a spec.</summary>
    /// <param name="text">Spec text.</param>
    /// <exception cref="AnimationSpecException">Syntax error or a limit is exceeded.</exception>
    public static AnimationSpec Parse(string text)
    {
        if (text is null)
        {
            throw new AnimationSpecException("Animation is empty.");
        }

        if (text.Length > MaxLength)
        {
            throw new AnimationSpecException($"Animation is longer than {MaxLength} characters.");
        }

        var parser = new Parser(Tokenize(text));
        var root = parser.ParseRoot();
        if (root.ExpandedStepCount > MaxSteps)
        {
            throw new AnimationSpecException($"Animation has {root.ExpandedStepCount} steps after expanding repeats; the limit is {MaxSteps}.");
        }

        if (root.DurationMs > MaxTotalDurationMs)
        {
            throw new AnimationSpecException($"Animation lasts {root.DurationMs} ms; the limit is {MaxTotalDurationMs} ms (use 'forever' for loops).");
        }

        return new AnimationSpec(text, root);
    }

    /// <summary>Parses a spec without throwing.</summary>
    /// <param name="text">Spec text.</param>
    /// <param name="spec">The spec on success.</param>
    /// <param name="error">The error on failure.</param>
    public static bool TryParse(string? text, out AnimationSpec? spec, out string? error)
    {
        try
        {
            spec = Parse(text!);
            error = null;
            return true;
        }
        catch (AnimationSpecException ex)
        {
            spec = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Parses an easing name (case-insensitive), as used by <c>xr:Animate.Easing</c>.</summary>
    /// <param name="text">Name.</param>
    /// <param name="easing">The easing.</param>
    public static bool TryParseEasing(string? text, out AnimationEasing easing)
    {
        easing = AnimationEasing.Linear;
        var name = text?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var candidate in EasingNames)
        {
            if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
            {
                easing = (AnimationEasing)Enum.Parse(typeof(AnimationEasing), candidate);
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public override string ToString() => Text;

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (tokens.Count >= MaxTokens)
            {
                throw new AnimationSpecException($"Animation has more than {MaxTokens} tokens.");
            }

            var start = i;
            if (IsAsciiLetter(c) || c == '_')
            {
                while (i < text.Length && (IsAsciiLetter(text[i]) || IsAsciiDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new Token(TokenKind.Name, text.Substring(start, i - start), start));
                continue;
            }

            if (IsAsciiDigit(c) || ((c == '-' || c == '.') && i + 1 < text.Length && (IsAsciiDigit(text[i + 1]) || text[i + 1] == '.')))
            {
                i++;
                while (i < text.Length && (IsAsciiDigit(text[i]) || text[i] == '.'))
                {
                    i++;
                }

                var literal = text.Substring(start, i - start);
                if (!double.TryParse(literal, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) || Math.Abs(number) > 1_000_000)
                {
                    throw new AnimationSpecException($"Invalid number '{literal}' at {start}.");
                }

                tokens.Add(new Token(TokenKind.Number, literal, start, number));
                continue;
            }

            if (c is '(' or ')' or ',' or '=' or '&')
            {
                tokens.Add(new Token(TokenKind.Symbol, c.ToString(), start));
                i++;
                continue;
            }

            if (c == '@')
            {
                throw new AnimationSpecException($"Named animation reference at {start} must be resolved before parsing (only authoring XAML supports '@name').");
            }

            throw new AnimationSpecException($"Unexpected character '{c}' at {start}.");
        }

        tokens.Add(new Token(TokenKind.End, string.Empty, text.Length));
        return tokens;
    }

    private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

    private enum TokenKind
    {
        Name,
        Number,
        Symbol,
        End,
    }

    private readonly struct Token(TokenKind kind, string text, int position, double number = 0)
    {
        public TokenKind Kind { get; } = kind;

        public string Text { get; } = text;

        public int Position { get; } = position;

        public double Number { get; } = number;

        public bool IsSymbol(char c) => Kind == TokenKind.Symbol && Text[0] == c;

        public bool IsName(string name) => Kind == TokenKind.Name && string.Equals(Text, name, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Parser(List<Token> tokens)
    {
        private int _index;

        private Token Current => tokens[_index];

        public AnimationSequence ParseRoot()
        {
            if (Current.Kind == TokenKind.End)
            {
                throw new AnimationSpecException("Animation is empty.");
            }

            var root = ParseSequence(0, isTop: true);
            if (Current.Kind != TokenKind.End)
            {
                throw new AnimationSpecException($"Unexpected '{Current.Text}' at {Current.Position}; join steps with 'then' or '&'.");
            }

            return root;
        }

        private AnimationSequence ParseSequence(int depth, bool isTop)
        {
            var groups = new List<AnimationGroup> { ParseGroup(depth) };
            while (Current.IsName("then"))
            {
                _index++;
                groups.Add(ParseGroup(depth));
            }

            for (var g = 0; g < groups.Count; g++)
            {
                if (groups[g].Items.Any(i => i.Forever) && !(isTop && g == groups.Count - 1))
                {
                    throw new AnimationSpecException(isTop
                        ? "'forever' must be in the last group: nothing after it would ever run."
                        : "'forever' is not allowed inside parentheses; put it on the outermost step or group.");
                }
            }

            return new AnimationSequence(groups);
        }

        private AnimationGroup ParseGroup(int depth)
        {
            var items = new List<AnimationRepeat> { ParseRepeat(depth) };
            while (Current.IsSymbol('&'))
            {
                _index++;
                items.Add(ParseRepeat(depth));
            }

            return new AnimationGroup(items);
        }

        private AnimationRepeat ParseRepeat(int depth)
        {
            var body = ParseStep(depth);
            if (Current.IsName("forever"))
            {
                _index++;
                if (body.DurationMs < MinForeverDurationMs)
                {
                    throw new AnimationSpecException($"A 'forever' loop must last at least {MinForeverDurationMs} ms per run.");
                }

                return new AnimationRepeat(body, 1, forever: true);
            }

            if (Current.Kind == TokenKind.Name && (Current.Text is "x" or "X"))
            {
                _index++;
                if (Current.Kind != TokenKind.Number)
                {
                    throw new AnimationSpecException($"Expected a repeat count after 'x' at {Current.Position}.");
                }

                var count = RepeatCount(Current.Text, Current.Position);
                _index++;
                return new AnimationRepeat(body, count, forever: false);
            }

            if (Current.Kind == TokenKind.Name && Current.Text.Length > 1 && (Current.Text[0] is 'x' or 'X') && Current.Text.Skip(1).All(IsAsciiDigit))
            {
                var count = RepeatCount(Current.Text.Substring(1), Current.Position);
                _index++;
                return new AnimationRepeat(body, count, forever: false);
            }

            return new AnimationRepeat(body, 1, forever: false);
        }

        private static int RepeatCount(string text, int position)
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1 || count > MaxRepeat)
            {
                throw new AnimationSpecException($"Repeat count '{text}' at {position} must be an integer from 1 to {MaxRepeat}.");
            }

            return count;
        }

        private AnimationNode ParseStep(int depth)
        {
            var token = Current;
            if (token.IsSymbol('('))
            {
                if (depth + 1 > MaxNesting)
                {
                    throw new AnimationSpecException($"Parentheses nest deeper than {MaxNesting}.");
                }

                _index++;
                var inner = ParseSequence(depth + 1, isTop: false);
                Expect(')');
                return inner;
            }

            if (token.Kind != TokenKind.Name)
            {
                throw new AnimationSpecException(token.Kind == TokenKind.End ? "Unexpected end of animation." : $"Expected a step at {token.Position}, got '{token.Text}'.");
            }

            var kindName = StepNames.FirstOrDefault(n => string.Equals(n, token.Text, StringComparison.OrdinalIgnoreCase))
                ?? throw new AnimationSpecException($"Unknown step '{token.Text}' at {token.Position}. Known: {string.Join(", ", StepNames)}.");
            var kind = (AnimationStepKind)Enum.Parse(typeof(AnimationStepKind), kindName);
            _index++;

            var positional = new List<Token>();
            var named = new Dictionary<string, Token>(StringComparer.OrdinalIgnoreCase);
            if (Current.IsSymbol('('))
            {
                _index++;
                if (!Current.IsSymbol(')'))
                {
                    while (true)
                    {
                        if (Current.Kind == TokenKind.Name && tokens[_index + 1].IsSymbol('='))
                        {
                            var argName = Current;
                            if (!NamedArguments.Contains(argName.Text.ToLowerInvariant()))
                            {
                                throw new AnimationSpecException($"Unknown argument '{argName.Text}' of {kindName} at {argName.Position}; named arguments are ms, delay, ease.");
                            }

                            _index += 2;
                            if (Current.Kind is not (TokenKind.Number or TokenKind.Name))
                            {
                                throw new AnimationSpecException($"Expected a value for '{argName.Text}' at {Current.Position}.");
                            }

                            if (named.ContainsKey(argName.Text))
                            {
                                throw new AnimationSpecException($"Argument '{argName.Text}' of {kindName} is given twice.");
                            }

                            named[argName.Text] = Current;
                            _index++;
                        }
                        else if (Current.Kind is TokenKind.Number or TokenKind.Name)
                        {
                            if (named.Count > 0)
                            {
                                throw new AnimationSpecException($"Positional argument after named arguments at {Current.Position}.");
                            }

                            positional.Add(Current);
                            _index++;
                        }
                        else
                        {
                            throw new AnimationSpecException($"Expected an argument at {Current.Position}.");
                        }

                        if (Current.IsSymbol(','))
                        {
                            _index++;
                            continue;
                        }

                        break;
                    }
                }

                Expect(')');
            }

            return BuildStep(kind, kindName, positional, named, token.Position);
        }

        private static AnimationStep BuildStep(AnimationStepKind kind, string name, List<Token> positional, Dictionary<string, Token> named, int position)
        {
            var duration = named.TryGetValue("ms", out var ms) ? Milliseconds(ms, "ms") : DefaultDurationMs;
            var delay = named.TryGetValue("delay", out var d) ? Milliseconds(d, "delay") : 0;
            AnimationEasing? easing = null;
            if (named.TryGetValue("ease", out var e))
            {
                if (e.Kind != TokenKind.Name || !TryParseEasing(e.Text, out var parsed))
                {
                    throw new AnimationSpecException($"Unknown easing '{e.Text}' at {e.Position}. Known: {string.Join(", ", EasingNames)}.");
                }

                easing = parsed;
            }

            SlideDirection? direction = null;
            var values = new List<double>();
            switch (kind)
            {
                case AnimationStepKind.FadeIn or AnimationStepKind.FadeOut or AnimationStepKind.Pulse or AnimationStepKind.Shake or AnimationStepKind.Bounce:
                    Arity(name, positional, 0, 0, position);
                    break;
                case AnimationStepKind.FadeTo:
                    Arity(name, positional, 1, 1, position);
                    values.Add(Number(positional[0], "opacity", 0, 1));
                    break;
                case AnimationStepKind.SlideIn or AnimationStepKind.SlideOut:
                    Arity(name, positional, 1, 2, position);
                    var dirToken = positional[0];
                    var dirName = DirectionNames.FirstOrDefault(n => dirToken.Kind == TokenKind.Name && string.Equals(n, dirToken.Text, StringComparison.OrdinalIgnoreCase))
                        ?? throw new AnimationSpecException($"{name} direction '{dirToken.Text}' at {dirToken.Position} must be Up, Down, Left or Right.");
                    direction = (SlideDirection)Enum.Parse(typeof(SlideDirection), dirName);
                    values.Add(positional.Count > 1 ? Number(positional[1], "distance", 0, 2000) : DefaultSlideDistance);
                    break;
                case AnimationStepKind.TranslateTo:
                    Arity(name, positional, 2, 2, position);
                    values.Add(Number(positional[0], "x", -5000, 5000));
                    values.Add(Number(positional[1], "y", -5000, 5000));
                    break;
                case AnimationStepKind.ScaleTo:
                    Arity(name, positional, 1, 1, position);
                    values.Add(Number(positional[0], "scale", 0, 10));
                    break;
                case AnimationStepKind.Scale:
                    Arity(name, positional, 2, 2, position);
                    values.Add(Number(positional[0], "from", 0, 10));
                    values.Add(Number(positional[1], "to", 0, 10));
                    break;
                case AnimationStepKind.RotateTo or AnimationStepKind.Rotate:
                    Arity(name, positional, 1, 1, position);
                    values.Add(Number(positional[0], "degrees", -3600, 3600));
                    break;
                case AnimationStepKind.Wait:
                    if (positional.Count == 1 && !named.ContainsKey("ms"))
                    {
                        duration = Milliseconds(positional[0], "Wait");
                    }
                    else if (positional.Count == 0 && named.ContainsKey("ms"))
                    {
                        // Wait(ms=...): the duration was already read from the named argument.
                    }
                    else
                    {
                        throw new AnimationSpecException($"Wait at {position} takes exactly one duration: Wait(500) or Wait(ms=500).");
                    }

                    break;
            }

            return new AnimationStep(kind, duration, delay, easing, direction, values.AsReadOnly());
        }

        private static void Arity(string name, List<Token> positional, int min, int max, int position)
        {
            if (positional.Count < min || positional.Count > max)
            {
                throw new AnimationSpecException(min == max
                    ? $"{name} at {position} takes {min} positional argument{(min == 1 ? string.Empty : "s")}; see {StepSignatures[name]}."
                    : $"{name} at {position} takes {min} to {max} positional arguments; see {StepSignatures[name]}.");
            }
        }

        private static double Number(Token token, string what, double min, double max)
        {
            if (token.Kind != TokenKind.Number || token.Number < min || token.Number > max)
            {
                throw new AnimationSpecException($"{what} '{token.Text}' at {token.Position} must be a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
            }

            return token.Number;
        }

        private static int Milliseconds(Token token, string what)
        {
            if (token.Kind != TokenKind.Number || token.Number < 0 || token.Number > MaxStepDurationMs || token.Number != Math.Floor(token.Number))
            {
                throw new AnimationSpecException($"{what} '{token.Text}' at {token.Position} must be a whole number of milliseconds from 0 to {MaxStepDurationMs}.");
            }

            return (int)token.Number;
        }

        private void Expect(char symbol)
        {
            if (!Current.IsSymbol(symbol))
            {
                throw new AnimationSpecException(Current.Kind == TokenKind.End ? $"Expected '{symbol}' but the animation ended." : $"Expected '{symbol}' at {Current.Position}, got '{Current.Text}'.");
            }

            _index++;
        }
    }
}
