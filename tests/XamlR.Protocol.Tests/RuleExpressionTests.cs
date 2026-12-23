using System.Collections;
using System.Diagnostics.CodeAnalysis;
using XamlR.Protocol.Expressions;

namespace XamlR.Protocol.Tests;

public class RuleExpressionTests
{
    private static readonly Dictionary<string, object?> Bag = new(StringComparer.Ordinal)
    {
        ["qty"] = 3,
        ["price"] = 12.5m,
        ["zero"] = 0,
        ["name"] = "Joël",
        ["empty"] = string.Empty,
        ["numText"] = "42",
        ["flag"] = true,
        ["off"] = false,
        ["nothing"] = null,
        ["k:x"] = "colon",
        ["a b"] = "space",
        ["$valid"] = true,
        ["keyName"] = "qty",
        ["naïve"] = "unicode",
        ["items"] = new List<object?>
        {
            new Dictionary<string, object?> { ["title"] = "first", ["qty"] = 1 },
            new Dictionary<string, object?> { ["title"] = "second", ["qty"] = 2L },
        },
        ["matrix"] = new object?[] { new List<object?> { 1, 2 }, new List<object?> { 3, 4 } },
        ["user"] = new Dictionary<string, object?> { ["name"] = "Bob", ["address"] = new Dictionary<string, object?> { ["city"] = "Riga" } },
        ["ro"] = new ReadOnlyOnly(new Dictionary<string, object?> { ["k"] = 7 }),
        ["hash"] = new Hashtable { ["k"] = "legacy" },
        ["typed"] = new Dictionary<string, string> { ["a"] = "x" },
        ["intKeys"] = new Dictionary<int, string> { [1] = "one" },
        ["seq"] = Enumerable.Range(0, 4).Select(i => i),
        ["emptyList"] = new List<object?>(),
        ["emptyMap"] = new Dictionary<string, object?>(),
        ["nan"] = double.NaN,
        ["dbl"] = 2.5d,
    };

    private static object? E(string expression) => RuleExpression.Parse(expression).Evaluate(Bag);

    private static void Fails(string expression, string? messagePart = null)
    {
        var ex = Assert.Throws<RuleExpressionException>(() => E(expression));
        if (messagePart is not null)
        {
            Assert.Contains(messagePart, ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("1 + 2 * 3", 7)]
    [InlineData("(1 + 2) * 3", 9)]
    [InlineData("10 - 4 - 3", 3)]
    [InlineData("100 / 10 / 5", 2)]
    [InlineData("2 * 3 % 4", 2)]
    [InlineData("7 % 3", 1)]
    [InlineData("-2 * 3", -6)]
    [InlineData("2 * -3", -6)]
    [InlineData("- -2", 2)]
    [InlineData("1 - -1", 2)]
    [InlineData("-(1 + 2)", -3)]
    [InlineData("007", 7)]
    [InlineData("Values.qty * Values.price", 37.5)]
    [InlineData("Values.items[1].qty + Values.items[0].qty", 3)]
    [InlineData("Values.matrix[1][0]", 3)]
    [InlineData("Values.dbl * 2", 5)]
    public void Arithmetic(string expression, double expected)
    {
        Assert.Equal((decimal)expected, Assert.IsType<decimal>(E(expression)));
    }

    [Fact]
    public void DecimalSemantics()
    {
        Assert.Equal(true, E("0.1 + 0.2 == 0.3"));
        Assert.Equal(1.50m, E("1.50"));
        Assert.Equal("1.50", E("'' + 1.50"));
        Assert.Equal(79228162514264337593543950335m, E("79228162514264337593543950335"));
    }

    [Theory]
    [InlineData("true or false and false", true)]
    [InlineData("(true or false) and false", false)]
    [InlineData("false and false or true", true)]
    [InlineData("not true or true", true)]
    [InlineData("not (true or true)", false)]
    [InlineData("not 1 == 2", true)]
    [InlineData("!false && false", false)]
    [InlineData("! false || false", true)]
    [InlineData("not not true", true)]
    [InlineData("!!true", true)]
    [InlineData("1 + 1 == 2 and 2 * 2 == 4", true)]
    [InlineData("(1 < 2) == true", true)]
    [InlineData("Values.qty > 0 && Values.flag", true)]
    [InlineData("Values.qty > 5 || Values.off", false)]
    public void LogicAndPrecedence(string expression, bool expected)
    {
        Assert.Equal(expected, E(expression));
    }

    [Theory]
    [InlineData("1 == 1", true)]
    [InlineData("1 != 1", false)]
    [InlineData("1 < 2", true)]
    [InlineData("2 <= 2", true)]
    [InlineData("3 > 2", true)]
    [InlineData("2 >= 3", false)]
    [InlineData("'10' > '9'", true)]
    [InlineData("'10' > 9", true)]
    [InlineData("Values.numText >= 42", true)]
    [InlineData("'abc' < 'abd'", true)]
    [InlineData("'B' < 'a'", true)]
    [InlineData("'b' >= 'a'", true)]
    [InlineData("1 == '1'", true)]
    [InlineData("'1.0' == 1", true)]
    [InlineData("'1' == '1.0'", false)]
    [InlineData("'a' == 'A'", false)]
    [InlineData("'a' != 'A'", true)]
    [InlineData("true == 1", false)]
    [InlineData("true == 'true'", false)]
    [InlineData("true != false", true)]
    [InlineData("Values.flag == true", true)]
    [InlineData("Values.items == Values.items", true)]
    [InlineData("Values.name == 'Joël'", true)]
    public void Comparisons(string expression, bool expected)
    {
        Assert.Equal(expected, E(expression));
    }

    [Theory]
    [InlineData("'3' + 4", 7)]
    [InlineData("'3' * '4'", 12)]
    [InlineData("' 2.5 ' * 2", 5)]
    [InlineData("'1' + '2'", 3)]
    [InlineData("'-1' + 0", -1)]
    [InlineData("'+5' + 0", 5)]
    [InlineData("-'3'", -3)]
    [InlineData("Values.numText / 2", 21)]
    public void NumericStrings_AreNumbers(string expression, double expected)
    {
        Assert.Equal((decimal)expected, E(expression));
    }

    [Theory]
    [InlineData("'a' + 1", "a1")]
    [InlineData("1 + 'a'", "1a")]
    [InlineData("'a' + true", "atrue")]
    [InlineData("false + 'a'", "falsea")]
    [InlineData("'a' + null", "a")]
    [InlineData("null + 'a'", "a")]
    [InlineData("'x' + 1.50", "x1.50")]
    [InlineData("'1e3' + 1", "1e31")]
    [InlineData("Values.name + ', ' + Values.qty", "Joël, 3")]
    [InlineData("'it\\'s'", "it's")]
    [InlineData("\"dq 'single'\"", "dq 'single'")]
    [InlineData("'a\\nb'", "a\nb")]
    [InlineData("'\\t'", "\t")]
    [InlineData("'\\\\'", "\\")]
    [InlineData("'\\q'", "q")]
    public void Strings(string expression, string expected)
    {
        Assert.Equal(expected, E(expression));
    }

    [Theory]
    [InlineData("null + 1")]
    [InlineData("1 - null")]
    [InlineData("null * null")]
    [InlineData("-null")]
    [InlineData("Values.missing * 2")]
    [InlineData("Values.nothing / 0")]
    [InlineData("Values.missing")]
    [InlineData("Values.missing.deep.deeper")]
    [InlineData("Values.user.missing")]
    [InlineData("Values.items[5]")]
    [InlineData("Values.items[-1]")]
    [InlineData("Values.items[0.5]")]
    [InlineData("Values.nan")]
    [InlineData("Values.hash.none")]
    [InlineData("Values.ro.none")]
    [InlineData("Values.intKeys['1']")]
    [InlineData("null")]
    public void NullSemantics_YieldNull(string expression)
    {
        Assert.Null(E(expression));
    }

    [Theory]
    [InlineData("null == null", true)]
    [InlineData("null != 0", true)]
    [InlineData("null == false", false)]
    [InlineData("Values.missing == null", true)]
    [InlineData("Values.nothing != null", false)]
    [InlineData("null < 1", false)]
    [InlineData("null >= null", false)]
    [InlineData("1 > null", false)]
    [InlineData("not null", true)]
    [InlineData("not Values.missing", true)]
    public void NullSemantics_Comparisons(string expression, bool expected)
    {
        Assert.Equal(expected, E(expression));
    }

    [Theory]
    [InlineData("len('abc')", 3)]
    [InlineData("len('')", 0)]
    [InlineData("len(null)", 0)]
    [InlineData("len(Values.missing)", 0)]
    [InlineData("len(Values.name)", 4)]
    [InlineData("len(Values.items)", 2)]
    [InlineData("len(Values.matrix[0])", 2)]
    [InlineData("len(Values.user)", 2)]
    [InlineData("len(Values.seq)", 4)]
    [InlineData("len('ab' + 'c')", 3)]
    [InlineData("len(Values.qty + '')", 1)]
    public void Len(string expression, int expected)
    {
        Assert.Equal((decimal)expected, E(expression));
    }

    [Theory]
    [InlineData("Values.qty", 3)]
    [InlineData("Values['qty']", 3)]
    [InlineData("Values[\"qty\"]", 3)]
    [InlineData("Values[Values.keyName]", 3)]
    [InlineData("Values['q' + 'ty']", 3)]
    [InlineData("Values.ro.k", 7)]
    [InlineData("Values.ro['k']", 7)]
    public void ValueAccess_Numbers(string expression, int expected)
    {
        Assert.Equal((decimal)expected, E(expression));
    }

    [Theory]
    [InlineData("Values['k:x']", "colon")]
    [InlineData("Values['a b']", "space")]
    [InlineData("Values.naïve", "unicode")]
    [InlineData("Values.user.name", "Bob")]
    [InlineData("Values.user['name']", "Bob")]
    [InlineData("Values.user.address.city", "Riga")]
    [InlineData("Values['user']['address']['city']", "Riga")]
    [InlineData("Values.items[1].title", "second")]
    [InlineData("Values.items[1]['title']", "second")]
    [InlineData("Values.hash.k", "legacy")]
    [InlineData("Values.typed.a", "x")]
    public void ValueAccess_Strings(string expression, string expected)
    {
        Assert.Equal(expected, E(expression));
    }

    [Fact]
    public void ValueAccess_DollarKey_And_Keywords()
    {
        Assert.Equal(true, E("Values.$valid"));
        var bag = new Dictionary<string, object?> { ["and"] = 1, ["not"] = 2, ["len"] = 3, ["true"] = 4, ["Values"] = 5 };
        Assert.Equal(15m, RuleExpression.Parse("Values.and + Values.not + Values.len + Values.true + Values.Values").Evaluate(bag));
    }

    [Theory]
    [InlineData("1 / 0", "Division by zero")]
    [InlineData("1 % 0", "Division by zero")]
    [InlineData("Values.qty / Values.zero", "Division by zero")]
    [InlineData("Values.qty % '0'", "Division by zero")]
    [InlineData("79228162514264337593543950335 * 2", "overflow")]
    [InlineData("79228162514264337593543950335 + 1", "overflow")]
    [InlineData("-79228162514264337593543950335 - 1", "overflow")]
    [InlineData("79228162514264337593543950335 / 0.1", "overflow")]
    [InlineData("'a' - 1", "expects numbers")]
    [InlineData("true + 1", "expects numbers")]
    [InlineData("true * 2", "expects numbers")]
    [InlineData("Values.items * 2", "expects numbers")]
    [InlineData("-'abc'", "expects a number")]
    [InlineData("-true", "expects a number")]
    [InlineData("'abc' < 1", "cannot compare")]
    [InlineData("true < false", "cannot compare")]
    [InlineData("Values.items > 1", "cannot compare")]
    [InlineData("len(5)", "len()")]
    [InlineData("len(true)", "len()")]
    [InlineData("Values.qty.x", "Indexing")]
    [InlineData("'abc'[0]", "Indexing")]
    [InlineData("Values.items['x']", "Indexing")]
    [InlineData("Values.user[0]", "Indexing")]
    [InlineData("Values[1]", "string key")]
    [InlineData("Values[null]", "string key")]
    public void RuntimeErrors(string expression, string messagePart)
    {
        Fails(expression, messagePart);
    }

    [Fact]
    public void ShortCircuit_SkipsTheRightSide()
    {
        Assert.Equal(false, E("false and 1 / 0"));
        Assert.Equal(true, E("true or 1 / 0"));
        Assert.Equal(false, E("Values.off && Values.qty.x"));
        Fails("true and 1 / 0", "Division by zero");
    }

    [Theory]
    [InlineData("1 and 'x'", true)]
    [InlineData("0 or ''", false)]
    [InlineData("Values.name and Values.items", true)]
    [InlineData("Values.emptyList or Values.emptyMap", false)]
    public void Logic_ReturnsBooleans(string expression, bool expected)
    {
        Assert.Equal(expected, Assert.IsType<bool>(E(expression)));
    }

    public static TheoryData<object?, bool> TruthinessData => new()
    {
        { null, false },
        { false, false },
        { true, true },
        { 0m, false },
        { 0, false },
        { 0L, false },
        { 0.0d, false },
        { double.NaN, false },
        { -1, true },
        { 0.001m, true },
        { string.Empty, false },
        { "0", true },
        { "false", true },
        { " ", true },
        { new List<object?>(), false },
        { new List<object?> { null }, true },
        { Array.Empty<int>(), false },
        { new Dictionary<string, object?>(), false },
        { new Dictionary<string, object?> { ["a"] = null }, true },
        { new object(), true },
        { 'c', true },
    };

    [Theory]
    [MemberData(nameof(TruthinessData))]
    public void Truthiness(object? value, bool expected)
    {
        Assert.Equal(expected, RuleExpression.IsTruthy(value));
        Assert.Equal(expected, RuleExpression.Parse("Values.v").EvaluateBoolean(new Dictionary<string, object?> { ["v"] = value }));
        Assert.Equal(expected, RuleExpression.Parse("Values.v").EvaluateBoolean(_ => value));
        Assert.Equal(!expected, RuleExpression.Parse("not Values.v").EvaluateBoolean(_ => value));
    }

    [Fact]
    public void Normalize_ConvertsAllNumericTypes()
    {
        Assert.Equal(5m, RuleExpression.Normalize(5));
        Assert.Equal(5m, RuleExpression.Normalize(5L));
        Assert.Equal(5m, RuleExpression.Normalize((short)5));
        Assert.Equal(5m, RuleExpression.Normalize((byte)5));
        Assert.Equal(5m, RuleExpression.Normalize(5u));
        Assert.Equal(18446744073709551615m, RuleExpression.Normalize(ulong.MaxValue));
        Assert.Equal(5m, RuleExpression.Normalize((ushort)5));
        Assert.Equal(-5m, RuleExpression.Normalize((sbyte)-5));
        Assert.Equal(2.5m, RuleExpression.Normalize(2.5d));
        Assert.Equal(2.5m, RuleExpression.Normalize(2.5f));
        Assert.Equal(1.5m, RuleExpression.Normalize(1.5m));
        Assert.Equal("s", RuleExpression.Normalize("s"));
        Assert.Equal(true, RuleExpression.Normalize(true));
        Assert.Null(RuleExpression.Normalize(null));
        var obj = new object();
        Assert.Same(obj, RuleExpression.Normalize(obj));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.MaxValue)]
    [InlineData(-1e30)]
    public void Normalize_NonRepresentableDoubles_BecomeNull(double value)
    {
        Assert.Null(RuleExpression.Normalize(value));
        Assert.Null(RuleExpression.Normalize((float)value));
    }

    [Fact]
    public void Normalize_EdgeDoubles_DoNotThrow()
    {
        // (double)decimal.MaxValue is 2^96, just outside decimal range: it must map to null, not throw.
        Assert.Null(RuleExpression.Normalize((double)decimal.MaxValue));
        Assert.Null(RuleExpression.Normalize((double)decimal.MinValue));
        Assert.IsType<decimal>(RuleExpression.Normalize(7.9e28));
        Assert.Null(RuleExpression.Parse("Values.big + 1").Evaluate(_ => (double)decimal.MaxValue));
        Assert.Null(RuleExpression.Normalize(float.MaxValue));
        Assert.IsType<decimal>(RuleExpression.Normalize(1e-30));
        Assert.IsType<decimal>(RuleExpression.Normalize(double.Epsilon));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1 +")]
    [InlineData("(1")]
    [InlineData("1)")]
    [InlineData("(")]
    [InlineData("()")]
    [InlineData("Values")]
    [InlineData("Values.")]
    [InlineData("Values.1")]
    [InlineData("Values[")]
    [InlineData("Values['a'")]
    [InlineData("Values['a')")]
    [InlineData("(Values).a")]
    [InlineData("Values + 1")]
    [InlineData("len")]
    [InlineData("len 1")]
    [InlineData("len(1")]
    [InlineData("len()")]
    [InlineData("foo")]
    [InlineData("qty > 0")]
    [InlineData("Values.a b")]
    [InlineData("1 = 1")]
    [InlineData("1 === 1")]
    [InlineData("a & b")]
    [InlineData("1 | 2")]
    [InlineData("'unterminated")]
    [InlineData("\"x")]
    [InlineData("'x\\")]
    [InlineData("1..2")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("@")]
    [InlineData("#x")]
    [InlineData("1 2")]
    [InlineData(",")]
    [InlineData("1, 2")]
    [InlineData("[1]")]
    [InlineData("true()")]
    [InlineData("not")]
    [InlineData("-")]
    [InlineData("1 < 2 < 3")]
    [InlineData("1 == 1 == 1")]
    [InlineData("and")]
    [InlineData("1 and")]
    [InlineData("79228162514264337593543950336")]
    [InlineData("1٣")]
    [InlineData("٣")]
    [InlineData("Values.x ? 1 : 2")]
    [InlineData("Values.x; 1")]
    [InlineData("System.IO.File")]
    [InlineData("typeof(string)")]
    public void SyntaxErrors(string expression)
    {
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(expression));
        Assert.False(RuleExpression.TryParse(expression, out var parsed, out var error));
        Assert.Null(parsed);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void UnknownName_SuggestsValues()
    {
        var ex = Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse("qty > 0"));
        Assert.Contains("Values.qty", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Limits_Length()
    {
        Assert.Equal(1m, RuleExpression.Parse(new string(' ', RuleExpression.MaxLength - 1) + "1").Evaluate(Bag));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(new string(' ', RuleExpression.MaxLength) + "1"));
        Assert.Equal(new string('a', 2000), RuleExpression.Parse("'" + new string('a', 2000) + "'").Evaluate(Bag));
    }

    [Fact]
    public void Limits_Tokens()
    {
        // 1023 tokens is fine and a left-deep chain of that size evaluates without stack issues.
        Assert.Equal(512m, RuleExpression.Parse("1" + string.Concat(Enumerable.Repeat("+1", 511))).Evaluate(Bag));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse("1" + string.Concat(Enumerable.Repeat("+1", 600))));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse("Values.a" + string.Concat(Enumerable.Repeat(".b", 600))));
    }

    [Fact]
    public void Limits_Depth()
    {
        Assert.Equal(1m, E(new string('(', 63) + "1" + new string(')', 63)));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(new string('(', 64) + "1" + new string(')', 64)));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(new string('(', 1000) + "1" + new string(')', 1000)));

        Assert.Equal(-1m, E(new string('-', 63) + "1"));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(new string('-', 64) + "1"));

        Assert.Equal(false, E(string.Concat(Enumerable.Repeat("not ", 63)) + "true"));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(string.Concat(Enumerable.Repeat("not ", 64)) + "true"));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(new string('!', 500) + "true"));

        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(string.Concat(Enumerable.Repeat("Values[", 100)) + "'a'" + new string(']', 100)));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(string.Concat(Enumerable.Repeat("len(", 100)) + "1" + new string(')', 100)));
    }

    [Fact]
    public void ReferencedKeys_AreLiteralTopLevelKeys()
    {
        var expression = RuleExpression.Parse("Values.a + Values['b:c'] + Values.d.e + Values[Values.f] + len(Values.g) + Values.a + Values['x' + 'y'] + Values.h[Values.i]");
        Assert.Equal(["a", "b:c", "d", "f", "g", "h", "i"], expression.ReferencedKeys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Empty(RuleExpression.Parse("1 + 2").ReferencedKeys);
        Assert.Empty(RuleExpression.Parse("Values[1]").ReferencedKeys);
    }

    [Fact]
    public void Lookup_IsCalledLazily_PerReference()
    {
        var requested = new List<string>();
        var expression = RuleExpression.Parse("Values.a > 0 or Values.b > 0");
        Assert.True(expression.EvaluateBoolean(key =>
        {
            requested.Add(key);
            return 1;
        }));
        Assert.Equal(["a"], requested);
    }

    [Fact]
    public void ParsedExpression_IsReusableAndThreadSafe()
    {
        var expression = RuleExpression.Parse("Values.n * 2 + len(Values.s)");
        Parallel.For(0, 500, i =>
        {
            var result = expression.Evaluate(new Dictionary<string, object?> { ["n"] = i, ["s"] = "ab" });
            Assert.Equal((i * 2m) + 2m, result);
        });
    }

    [Fact]
    public void Api_Basics()
    {
        var expression = RuleExpression.Parse("Values.qty > 1");
        Assert.Equal("Values.qty > 1", expression.Text);
        Assert.Equal("Values.qty > 1", expression.ToString());
        Assert.True(expression.EvaluateBoolean(Bag));

        Assert.True(RuleExpression.TryParse("1 + 1", out var parsed, out var error));
        Assert.NotNull(parsed);
        Assert.Null(error);

        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(null!));
        Assert.False(RuleExpression.TryParse(null!, out _, out error));
        Assert.NotNull(error);
        Assert.Throws<ArgumentNullException>(() => expression.Evaluate((IReadOnlyDictionary<string, object?>)null!));
        Assert.Throws<ArgumentNullException>(() => expression.Evaluate((Func<string, object?>)null!));
        Fails("Values.qty > 'x'");
    }

    [Fact]
    public void Fuzz_OnlyRuleExpressionExceptionEscapes()
    {
        string[] alphabet =
        [
            "Values", ".", "[", "]", "(", ")", "'a'", "\"b\"", "1", "0", "2.5", "+", "-", "*", "/", "%", "==", "!=", "<", "<=", ">",
            ">=", "and", "or", "not", "!", "&&", "||", "len", "true", "false", "null", "qty", "items", "name", "user", " ", ",", "'",
            "\\", "$valid", "=", "&", "|", "9999999999999999999999999999", "{", "}",
        ];
        var random = new Random(20261128);
        var parsedCount = 0;
        for (var i = 0; i < 20000; i++)
        {
            var parts = random.Next(1, 14);
            var text = string.Concat(Enumerable.Range(0, parts).Select(_ => alphabet[random.Next(alphabet.Length)]));
            RuleExpression expression;
            try
            {
                expression = RuleExpression.Parse(text);
            }
            catch (RuleExpressionException)
            {
                continue;
            }

            parsedCount++;
            try
            {
                expression.Evaluate(Bag);
            }
            catch (RuleExpressionException)
            {
            }
        }

        Assert.True(parsedCount > 100, $"Fuzzer parsed only {parsedCount} expressions.");
    }

    [Fact]
    public void Exception_HasMessage()
    {
        Assert.Equal("m", new RuleExpressionException("m").Message);
    }

    private sealed class ReadOnlyOnly(Dictionary<string, object?> inner) : IReadOnlyDictionary<string, object?>
    {
        public int Count => inner.Count;

        public IEnumerable<string> Keys => inner.Keys;

        public IEnumerable<object?> Values => inner.Values;

        public object? this[string key] => inner[key];

        public bool ContainsKey(string key) => inner.ContainsKey(key);

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out object? value) => inner.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => inner.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => inner.GetEnumerator();
    }
}
