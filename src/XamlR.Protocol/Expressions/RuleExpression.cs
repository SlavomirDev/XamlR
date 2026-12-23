using System.Collections;
using System.Globalization;
using System.Text;

namespace XamlR.Protocol.Expressions;

/// <summary>
/// A parsed expression of the XamlR rule language. Interpreted (no code generation, no reflection), so it
/// is trimming and NativeAOT safe and cannot execute arbitrary code.
/// </summary>
/// <remarks>
/// <para>Grammar (lowest to highest precedence):</para>
/// <code>
/// expr    := or
/// or      := and (('or' | '||') and)*
/// and     := not (('and' | '&amp;&amp;') not)*
/// not     := ('not' | '!') not | compare
/// compare := add (('==' | '!=' | '&lt;' | '&lt;=' | '&gt;' | '&gt;=') add)?
/// add     := mul (('+' | '-') mul)*
/// mul     := unary (('*' | '/' | '%') unary)*
/// unary   := '-' unary | postfix
/// postfix := primary ('.' ident | '[' expr ']')*
/// primary := number | string | 'true' | 'false' | 'null' | '(' expr ')' | 'len' '(' expr ')' | 'Values'
/// </code>
/// <para>
/// Values: <c>null</c>, booleans, <see cref="decimal"/> numbers, strings, lists and string-keyed dictionaries.
/// Strings that parse as invariant numbers are treated as numbers in arithmetic and ordering. Arithmetic with
/// <c>null</c> yields <c>null</c>; ordering comparisons with <c>null</c> are <c>false</c>. <c>+</c> concatenates
/// when either side is a non-numeric string. Truthiness: <c>null</c>, <c>false</c>, <c>0</c>, empty string and
/// empty list are false.
/// </para>
/// </remarks>
public sealed partial class RuleExpression
{
    /// <summary>Maximum accepted expression length in characters.</summary>
    public const int MaxLength = 2048;

    /// <summary>Maximum syntactic nesting depth.</summary>
    public const int MaxDepth = 64;

    private readonly Node _root;

    private RuleExpression(string text, Node root, IReadOnlyCollection<string> referencedKeys, bool usesItem)
    {
        Text = text;
        _root = root;
        ReferencedKeys = referencedKeys;
        UsesItem = usesItem;
    }

    /// <summary>
    /// <see langword="true"/> when the expression reads <c>item</c> or <c>index</c> outside list-function lambdas, i.e. it needs
    /// the template context passed to <see cref="Evaluate(Func{string, object}, object, int)"/>.
    /// </summary>
    public bool UsesItem { get; }

    /// <summary>The source text.</summary>
    public string Text { get; }

    /// <summary>Top-level value keys the expression reads (<c>Values.key</c> / <c>Values['key']</c> with a literal key).</summary>
    public IReadOnlyCollection<string> ReferencedKeys { get; }

    /// <summary>Parses <paramref name="text"/>.</summary>
    /// <param name="text">Expression source.</param>
    /// <exception cref="RuleExpressionException">Syntax error or limits exceeded.</exception>
    public static RuleExpression Parse(string text)
    {
        if (text is null)
        {
            throw new RuleExpressionException("Expression is null.");
        }

        if (text.Length > MaxLength)
        {
            throw new RuleExpressionException($"Expression is longer than {MaxLength} characters.");
        }

        var tokens = Lexer.Tokenize(text);
        var parser = new Parser(tokens);
        var root = parser.ParseRoot();
        return new RuleExpression(text, root, parser.ReferencedKeys, parser.UsesItem);
    }

    /// <summary>Parses <paramref name="text"/> without throwing.</summary>
    /// <param name="text">Expression source.</param>
    /// <param name="expression">The parsed expression on success.</param>
    /// <param name="error">The error message on failure.</param>
    public static bool TryParse(string text, out RuleExpression? expression, out string? error)
    {
        try
        {
            expression = Parse(text);
            error = null;
            return true;
        }
        catch (RuleExpressionException ex)
        {
            expression = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Evaluates against a dictionary of values.</summary>
    /// <param name="values">Current values (keys without the <c>Values.</c> prefix).</param>
    /// <returns><c>null</c>, <see cref="bool"/>, <see cref="decimal"/>, <see cref="string"/>, a list or a dictionary.</returns>
    /// <exception cref="RuleExpressionException">Runtime type error or division by zero.</exception>
    public object? Evaluate(IReadOnlyDictionary<string, object?> values)
    {
        if (values is null)
        {
            throw new ArgumentNullException(nameof(values));
        }

        return Evaluate(key => values.TryGetValue(key, out var v) ? v : null);
    }

    /// <summary>Evaluates using a value lookup.</summary>
    /// <param name="lookup">Returns the value for a key, or <c>null</c> when absent.</param>
    /// <returns><c>null</c>, <see cref="bool"/>, <see cref="decimal"/>, <see cref="string"/>, a list or a dictionary.</returns>
    /// <exception cref="RuleExpressionException">Runtime type error or division by zero.</exception>
    public object? Evaluate(Func<string, object?> lookup) => Evaluate(lookup, userNumber: null);

    /// <summary>
    /// Evaluates using a value lookup; where a number is needed (arithmetic, ordering, number functions) a string that is not an
    /// invariant number is also tried with <paramref name="userNumber"/> (e.g. <c>1,5</c> typed on a device with a decimal comma).
    /// Strings stay strings otherwise, so <c>Values.size == '1,5'</c> still compares text.
    /// </summary>
    /// <param name="lookup">Returns the value for a key, or <c>null</c> when absent.</param>
    /// <param name="userNumber">Parses a user-typed number, or returns <see langword="null"/>; <see langword="null"/> = invariant only.</param>
    /// <returns><c>null</c>, <see cref="bool"/>, <see cref="decimal"/>, <see cref="string"/>, a list or a dictionary.</returns>
    /// <exception cref="RuleExpressionException">Runtime type error or division by zero.</exception>
    public object? Evaluate(Func<string, object?> lookup, Func<string, decimal?>? userNumber)
    {
        if (lookup is null)
        {
            throw new ArgumentNullException(nameof(lookup));
        }

        return Run(new Context(lookup, null, null, new Budget()), userNumber);
    }

    /// <summary>Evaluates against a dictionary of values with a template context (<c>item</c>, <c>index</c>).</summary>
    /// <param name="values">Current values.</param>
    /// <param name="item">The current element (e.g. of a <c>CollectionView</c> item template).</param>
    /// <param name="index">The element's index.</param>
    /// <exception cref="RuleExpressionException">Runtime type error, division by zero or a limit was exceeded.</exception>
    public object? Evaluate(IReadOnlyDictionary<string, object?> values, object? item, int index)
    {
        if (values is null)
        {
            throw new ArgumentNullException(nameof(values));
        }

        return Evaluate(key => values.TryGetValue(key, out var v) ? v : null, item, index);
    }

    /// <summary>Evaluates using a value lookup with a template context (<c>item</c>, <c>index</c>).</summary>
    /// <param name="lookup">Returns the value for a key, or <c>null</c> when absent.</param>
    /// <param name="item">The current element.</param>
    /// <param name="index">The element's index.</param>
    /// <exception cref="RuleExpressionException">Runtime type error, division by zero or a limit was exceeded.</exception>
    public object? Evaluate(Func<string, object?> lookup, object? item, int index) => Evaluate(lookup, item, index, userNumber: null);

    /// <summary>Evaluates with a template context and a parser for user-typed numbers (see <see cref="Evaluate(Func{string, object}, Func{string, decimal?})"/>).</summary>
    /// <param name="lookup">Returns the value for a key, or <c>null</c> when absent.</param>
    /// <param name="item">The current element.</param>
    /// <param name="index">The element's index.</param>
    /// <param name="userNumber">Parses a user-typed number, or returns <see langword="null"/>.</param>
    /// <exception cref="RuleExpressionException">Runtime type error, division by zero or a limit was exceeded.</exception>
    public object? Evaluate(Func<string, object?> lookup, object? item, int index, Func<string, decimal?>? userNumber)
    {
        if (lookup is null)
        {
            throw new ArgumentNullException(nameof(lookup));
        }

        return Run(new Context(lookup, item, index, new Budget()), userNumber);
    }

    [ThreadStatic]
    private static Func<string, decimal?>? t_userNumber;

    /// <summary>Evaluation is synchronous, so the parser is scoped to this thread for exactly this call.</summary>
    private object? Run(Context context, Func<string, decimal?>? userNumber)
    {
        var previous = t_userNumber;
        t_userNumber = userNumber;
        try
        {
            return _root.Eval(context);
        }
        finally
        {
            t_userNumber = previous;
        }
    }

    /// <summary>Evaluates with a template context and converts the result with <see cref="IsTruthy(object)"/>.</summary>
    /// <param name="values">Current values.</param>
    /// <param name="item">The current element.</param>
    /// <param name="index">The element's index.</param>
    public bool EvaluateBoolean(IReadOnlyDictionary<string, object?> values, object? item, int index) => IsTruthy(Evaluate(values, item, index));

    /// <summary>Evaluates with a template context and converts the result with <see cref="IsTruthy(object)"/>.</summary>
    /// <param name="lookup">Value lookup.</param>
    /// <param name="item">The current element.</param>
    /// <param name="index">The element's index.</param>
    public bool EvaluateBoolean(Func<string, object?> lookup, object? item, int index) => IsTruthy(Evaluate(lookup, item, index));

    /// <summary>Evaluates and converts the result with <see cref="IsTruthy(object)"/>.</summary>
    /// <param name="values">Current values.</param>
    public bool EvaluateBoolean(IReadOnlyDictionary<string, object?> values) => IsTruthy(Evaluate(values));

    /// <summary>Evaluates and converts the result with <see cref="IsTruthy(object)"/>.</summary>
    /// <param name="lookup">Value lookup.</param>
    public bool EvaluateBoolean(Func<string, object?> lookup) => IsTruthy(Evaluate(lookup));

    /// <summary>Truthiness used by <c>and</c>/<c>or</c>/<c>not</c> and boolean rules.</summary>
    /// <param name="value">Any value.</param>
    public static bool IsTruthy(object? value) => Normalize(value) switch
    {
        null => false,
        bool b => b,
        decimal d => d != 0m,
        string s => s.Length > 0,
        IList list => list.Count > 0,
        IDictionary map => map.Count > 0,
        _ => true,
    };

    /// <summary>
    /// Converts CLR values to the language's value domain: integral and floating numbers become
    /// <see cref="decimal"/>; other values are returned unchanged.
    /// </summary>
    /// <param name="value">Any value.</param>
    public static object? Normalize(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case decimal or bool or string:
                return value;
            case int i:
                return (decimal)i;
            case long l:
                return (decimal)l;
            case short s:
                return (decimal)s;
            case byte b:
                return (decimal)b;
            case uint ui:
                return (decimal)ui;
            case ulong ul:
                return (decimal)ul;
            case ushort us:
                return (decimal)us;
            case sbyte sb:
                return (decimal)sb;
            case double d:
                return ToDecimal(d);
            case float f:
                return ToDecimal(f);
            default:
                return value;
        }
    }

    /// <inheritdoc />
    public override string ToString() => Text;

    private static object? ToDecimal(double d)
    {
        // (double)decimal.MaxValue rounds up to 2^96, which itself overflows the cast; hence >= / <=.
        if (double.IsNaN(d) || double.IsInfinity(d) || d >= (double)decimal.MaxValue || d <= (double)decimal.MinValue)
        {
            return null;
        }

        try
        {
            return (decimal)d;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private sealed class Context(Func<string, object?> lookup, object? item, int? index, Budget budget)
    {
        public object? Item => Normalize(item);

        public int? Index => index;

        public Budget Budget => budget;

        public object? Lookup(string key) => Normalize(lookup(key));

        public Context WithItem(object? newItem, int newIndex) => new(lookup, newItem, newIndex, budget);
    }

    /// <summary>Iteration budget shared by one evaluation (nested list functions could otherwise multiply to 10^12 steps).</summary>
    private sealed class Budget
    {
        private int _remaining = MaxIterations;

        public void Spend()
        {
            if (--_remaining < 0)
            {
                throw new RuleExpressionException($"Expression evaluation exceeded {MaxIterations} list iterations.");
            }
        }
    }

    private enum TokenKind
    {
        Number,
        String,
        Identifier,
        Operator,
        End,
    }

    private readonly struct Token(TokenKind kind, string text, int position, decimal number = 0m)
    {
        public TokenKind Kind { get; } = kind;

        public string Text { get; } = text;

        public int Position { get; } = position;

        public decimal Number { get; } = number;

        public bool Is(string op) => (Kind == TokenKind.Operator || Kind == TokenKind.Identifier) && Text == op;
    }

    private static class Lexer
    {
        private static readonly string[] Operators = ["==", "!=", "<=", ">=", "&&", "||", "<", ">", "+", "-", "*", "/", "%", "(", ")", "[", "]", ".", ",", "!"];

        public static List<Token> Tokenize(string text)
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

                if (tokens.Count > 1024)
                {
                    throw new RuleExpressionException("Expression has too many tokens.");
                }

                if (char.IsDigit(c))
                {
                    var start = i;
                    while (i < text.Length && char.IsDigit(text[i]))
                    {
                        i++;
                    }

                    if (i + 1 < text.Length && text[i] == '.' && char.IsDigit(text[i + 1]))
                    {
                        i++;
                        while (i < text.Length && char.IsDigit(text[i]))
                        {
                            i++;
                        }
                    }

                    var literal = text.Substring(start, i - start);
                    if (!decimal.TryParse(literal, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                    {
                        throw new RuleExpressionException($"Invalid number '{literal}' at {start}.");
                    }

                    tokens.Add(new Token(TokenKind.Number, literal, start, number));
                    continue;
                }

                if (c == '\'' || c == '"')
                {
                    var start = i;
                    var quote = c;
                    i++;
                    var sb = new StringBuilder();
                    var closed = false;
                    while (i < text.Length)
                    {
                        var ch = text[i];
                        if (ch == '\\' && i + 1 < text.Length)
                        {
                            var next = text[i + 1];
                            sb.Append(next switch
                            {
                                'n' => '\n',
                                't' => '\t',
                                _ => next,
                            });
                            i += 2;
                            continue;
                        }

                        if (ch == quote)
                        {
                            closed = true;
                            i++;
                            break;
                        }

                        sb.Append(ch);
                        i++;
                    }

                    if (!closed)
                    {
                        throw new RuleExpressionException($"Unterminated string starting at {start}.");
                    }

                    tokens.Add(new Token(TokenKind.String, sb.ToString(), start));
                    continue;
                }

                if (char.IsLetter(c) || c == '_' || c == '$')
                {
                    var start = i;
                    i++;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '$'))
                    {
                        i++;
                    }

                    tokens.Add(new Token(TokenKind.Identifier, text.Substring(start, i - start), start));
                    continue;
                }

                var matched = false;
                foreach (var op in Operators)
                {
                    if (string.CompareOrdinal(text, i, op, 0, op.Length) == 0)
                    {
                        tokens.Add(new Token(TokenKind.Operator, op, i));
                        i += op.Length;
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    throw new RuleExpressionException($"Unexpected character '{c}' at {i}.");
                }
            }

            tokens.Add(new Token(TokenKind.End, string.Empty, text.Length));
            return tokens;
        }
    }

    private sealed partial class Parser(List<Token> tokens, HashSet<string> keys, int lambdaDepth)
    {
        private readonly HashSet<string> _keys = keys;
        private int _index;
        private int _depth;

        public Parser(List<Token> tokens)
            : this(tokens, new HashSet<string>(StringComparer.Ordinal), 0)
        {
        }

        public IReadOnlyCollection<string> ReferencedKeys => _keys;

        /// <summary>The expression reads <c>item</c>/<c>index</c> outside lambdas.</summary>
        public bool UsesItem { get; private set; }

        private int LambdaDepth => lambdaDepth;

        private Token Current => tokens[_index];

        public Node ParseRoot()
        {
            if (Current.Kind == TokenKind.End)
            {
                throw new RuleExpressionException("Expression is empty.");
            }

            var node = ParseOr();
            if (Current.Kind != TokenKind.End)
            {
                throw new RuleExpressionException($"Unexpected '{Current.Text}' at {Current.Position}.");
            }

            return node;
        }

        private Node ParseOr()
        {
            Enter();
            var left = ParseAnd();
            while (Current.Is("or") || Current.Is("||"))
            {
                _index++;
                left = new LogicalNode(left, ParseAnd(), isAnd: false);
            }

            Leave();
            return left;
        }

        private Node ParseAnd()
        {
            var left = ParseNot();
            while (Current.Is("and") || Current.Is("&&"))
            {
                _index++;
                left = new LogicalNode(left, ParseNot(), isAnd: true);
            }

            return left;
        }

        private Node ParseNot()
        {
            if (Current.Is("not") || Current.Is("!"))
            {
                _index++;
                Enter();
                var operand = ParseNot();
                Leave();
                return new NotNode(operand);
            }

            return ParseCompare();
        }

        private Node ParseCompare()
        {
            var left = ParseAdd();
            if (Current.Kind == TokenKind.Operator && Current.Text is "==" or "!=" or "<" or "<=" or ">" or ">=")
            {
                var op = Current.Text;
                _index++;
                var right = ParseAdd();
                return new CompareNode(op, left, right);
            }

            return left;
        }

        private Node ParseAdd()
        {
            var left = ParseMul();
            while (Current.Kind == TokenKind.Operator && Current.Text is "+" or "-")
            {
                var op = Current.Text[0];
                _index++;
                left = new ArithmeticNode(op, left, ParseMul());
            }

            return left;
        }

        private Node ParseMul()
        {
            var left = ParseUnary();
            while (Current.Kind == TokenKind.Operator && Current.Text is "*" or "/" or "%")
            {
                var op = Current.Text[0];
                _index++;
                left = new ArithmeticNode(op, left, ParseUnary());
            }

            return left;
        }

        private Node ParseUnary()
        {
            if (Current.Kind == TokenKind.Operator && Current.Text == "-")
            {
                _index++;
                Enter();
                var operand = ParseUnary();
                Leave();
                return new NegateNode(operand);
            }

            return ParsePostfix();
        }

        private Node ParsePostfix()
        {
            var node = ParsePrimary();
            while (true)
            {
                if (Current.Kind == TokenKind.Operator && Current.Text == ".")
                {
                    _index++;
                    if (Current.Kind != TokenKind.Identifier)
                    {
                        throw new RuleExpressionException($"Expected a name after '.' at {Current.Position}.");
                    }

                    var name = Current.Text;
                    _index++;
                    node = Member(node, new LiteralNode(name), name);
                    continue;
                }

                if (Current.Kind == TokenKind.Operator && Current.Text == "[")
                {
                    _index++;
                    var index = ParseOr();
                    Expect("]");
                    node = Member(node, index, index is LiteralNode { Value: string s } ? s : null);
                    continue;
                }

                return node;
            }
        }

        private Node Member(Node target, Node index, string? literalKey)
        {
            if (target is ValuesNode)
            {
                if (literalKey is not null)
                {
                    _keys.Add(literalKey);
                    return new ValueRefNode(literalKey);
                }

                return new DynamicValueRefNode(index);
            }

            return new IndexNode(target, index);
        }

        private Node ParsePrimary()
        {
            var token = Current;
            switch (token.Kind)
            {
                case TokenKind.Number:
                    _index++;
                    return new LiteralNode(token.Number);
                case TokenKind.String:
                    _index++;
                    return new LiteralNode(token.Text);
                case TokenKind.Identifier:
                    _index++;
                    switch (token.Text)
                    {
                        case "true":
                            return new LiteralNode(true);
                        case "false":
                            return new LiteralNode(false);
                        case "null":
                            return new LiteralNode(null);
                        case "Values":
                            if (!(Current.Kind == TokenKind.Operator && Current.Text is "." or "["))
                            {
                                throw new RuleExpressionException($"'Values' must be followed by '.key' or '[key]' at {Current.Position}.");
                            }

                            return ValuesNode.Instance;
                        case "len":
                            Expect("(");
                            var argument = ParseOr();
                            Expect(")");
                            return new LenNode(argument);
                        case "item":
                            UsesItem = true;
                            return ItemNode.Instance;
                        case "index":
                            UsesItem = true;
                            return IndexValueNode.Instance;
                        default:
                            if (Current.Kind == TokenKind.Operator && Current.Text == "(" && FunctionTable.ContainsKey(token.Text))
                            {
                                return ParseCall(token);
                            }

                            throw new RuleExpressionException($"Unknown name '{token.Text}' at {token.Position}. Use Values.{token.Text} to read a value.");
                    }

                case TokenKind.Operator when token.Text == "(":
                    _index++;
                    var inner = ParseOr();
                    Expect(")");
                    return inner;
                case TokenKind.End:
                    throw new RuleExpressionException("Unexpected end of expression.");
                default:
                    throw new RuleExpressionException($"Unexpected '{token.Text}' at {token.Position}.");
            }
        }

        private void Expect(string op)
        {
            if (!(Current.Kind == TokenKind.Operator && Current.Text == op))
            {
                throw new RuleExpressionException($"Expected '{op}' at {Current.Position}.");
            }

            _index++;
        }

        private void Enter()
        {
            if (++_depth > MaxDepth)
            {
                throw new RuleExpressionException($"Expression nesting exceeds {MaxDepth}.");
            }
        }

        private void Leave() => _depth--;
    }

    private abstract class Node
    {
        public abstract object? Eval(Context context);
    }

    private sealed class LiteralNode(object? value) : Node
    {
        public object? Value { get; } = value;

        public override object? Eval(Context context) => Value;
    }

    private sealed class ValuesNode : Node
    {
        public static readonly ValuesNode Instance = new();

        public override object? Eval(Context context) => throw new RuleExpressionException("'Values' cannot be used as a value.");
    }

    private sealed class ValueRefNode(string key) : Node
    {
        public override object? Eval(Context context) => context.Lookup(key);
    }

    private sealed class DynamicValueRefNode(Node key) : Node
    {
        public override object? Eval(Context context)
        {
            var k = Normalize(key.Eval(context));
            return k is string s ? context.Lookup(s) : throw new RuleExpressionException("Values[...] requires a string key.");
        }
    }

    private sealed class IndexNode(Node target, Node index) : Node
    {
        public override object? Eval(Context context)
        {
            var t = Normalize(target.Eval(context));
            var i = Normalize(index.Eval(context));
            switch (t)
            {
                case null:
                    return null;
                case IDictionary<string, object?> map when i is string key:
                    return Normalize(map.TryGetValue(key, out var v) ? v : null);
                case IReadOnlyDictionary<string, object?> roMap when i is string roKey:
                    return Normalize(roMap.TryGetValue(roKey, out var rv) ? rv : null);
                case IDictionary legacy when i is string legacyKey:
                    return Normalize(legacy.Contains(legacyKey) ? legacy[legacyKey] : null);
                case IList list when i is decimal d:
                    if (d != decimal.Truncate(d) || d < 0 || d >= list.Count)
                    {
                        return null;
                    }

                    return Normalize(list[(int)d]);
                default:
                    throw new RuleExpressionException("Indexing is only supported on dictionaries (by string) and lists (by number).");
            }
        }
    }

    private sealed class LenNode(Node argument) : Node
    {
        public override object? Eval(Context context) => Normalize(argument.Eval(context)) switch
        {
            null => 0m,
            string s => (decimal)s.Length,
            ICollection c => (decimal)c.Count,
            IEnumerable e => (decimal)e.Cast<object?>().Count(),
            _ => throw new RuleExpressionException("len() expects a string or a list."),
        };
    }

    private sealed class NotNode(Node operand) : Node
    {
        public override object? Eval(Context context) => !IsTruthy(operand.Eval(context));
    }

    private sealed class LogicalNode(Node left, Node right, bool isAnd) : Node
    {
        public override object? Eval(Context context)
        {
            var l = IsTruthy(left.Eval(context));
            if (isAnd)
            {
                return l && IsTruthy(right.Eval(context));
            }

            return l || IsTruthy(right.Eval(context));
        }
    }

    private sealed class NegateNode(Node operand) : Node
    {
        public override object? Eval(Context context)
        {
            var v = Normalize(operand.Eval(context));
            if (v is null)
            {
                return null;
            }

            if (TryNumber(v, out var d))
            {
                return -d;
            }

            throw new RuleExpressionException("Unary '-' expects a number.");
        }
    }

    private sealed class ArithmeticNode(char op, Node left, Node right) : Node
    {
        public override object? Eval(Context context)
        {
            var l = Normalize(left.Eval(context));
            var r = Normalize(right.Eval(context));

            if (op == '+' && ((l is string ls && !TryNumber(ls, out _)) || (r is string rs && !TryNumber(rs, out _))))
            {
                return Text(l) + Text(r);
            }

            if (l is null || r is null)
            {
                return null;
            }

            if (!TryNumber(l, out var a) || !TryNumber(r, out var b))
            {
                throw new RuleExpressionException($"Operator '{op}' expects numbers.");
            }

            try
            {
                return op switch
                {
                    '+' => a + b,
                    '-' => a - b,
                    '*' => a * b,
                    '/' => b == 0m ? throw new RuleExpressionException("Division by zero.") : a / b,
                    '%' => b == 0m ? throw new RuleExpressionException("Division by zero.") : a % b,
                    _ => throw new RuleExpressionException($"Unknown operator '{op}'."),
                };
            }
            catch (OverflowException)
            {
                throw new RuleExpressionException("Numeric overflow.");
            }
        }

        internal static string Text(object? value) => value switch
        {
            null => string.Empty,
            bool b => b ? "true" : "false",
            decimal d => d.ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        };
    }

    private sealed class CompareNode(string op, Node left, Node right) : Node
    {
        public override object? Eval(Context context)
        {
            var l = Normalize(left.Eval(context));
            var r = Normalize(right.Eval(context));

            if (op is "==" or "!=")
            {
                var equal = AreEqual(l, r);
                return op == "==" ? equal : !equal;
            }

            if (l is null || r is null)
            {
                return false;
            }

            int cmp;
            if (TryNumber(l, out var a) && TryNumber(r, out var b))
            {
                cmp = a.CompareTo(b);
            }
            else if (l is string ls && r is string rs)
            {
                cmp = string.CompareOrdinal(ls, rs);
            }
            else
            {
                throw new RuleExpressionException($"Operator '{op}' cannot compare these values.");
            }

            return op switch
            {
                "<" => cmp < 0,
                "<=" => cmp <= 0,
                ">" => cmp > 0,
                _ => cmp >= 0,
            };
        }

        internal static bool AreEqual(object? l, object? r)
        {
            if (l is null || r is null)
            {
                return l is null && r is null;
            }

            if ((l is decimal || r is decimal) && TryNumber(l, out var a) && TryNumber(r, out var b))
            {
                return a == b;
            }

            if (l is bool lb && r is bool rb)
            {
                return lb == rb;
            }

            if (l is string ls && r is string rs)
            {
                return string.Equals(ls, rs, StringComparison.Ordinal);
            }

            return Equals(l, r);
        }
    }

    private static bool TryNumber(object? value, out decimal number)
    {
        switch (value)
        {
            case decimal d:
                number = d;
                return true;
            case string s when decimal.TryParse(s.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed):
                number = parsed;
                return true;
            case string s when t_userNumber?.Invoke(s) is { } typed:
                number = typed;
                return true;
            default:
                number = 0m;
                return false;
        }
    }
}

/// <summary>Syntax or evaluation error in a <see cref="RuleExpression"/>.</summary>
public sealed class RuleExpressionException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Description.</param>
    public RuleExpressionException(string message)
        : base(message)
    {
    }
}
