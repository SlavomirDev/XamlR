using XamlR.Protocol.Expressions;

namespace XamlR.Protocol.Tests;

public class RuleFunctionsTests
{
    private static readonly Dictionary<string, object?> Bag = new(StringComparer.Ordinal)
    {
        ["items"] = new List<object?>
        {
            new Dictionary<string, object?> { ["title"] = "Tea", ["price"] = 2.5m, ["qty"] = 2, ["x:tag"] = "hot" },
            new Dictionary<string, object?> { ["title"] = "Cake", ["price"] = 4m, ["qty"] = 1, ["x:tag"] = "sweet" },
            new Dictionary<string, object?> { ["title"] = "Water", ["price"] = null, ["qty"] = 3, ["x:tag"] = null },
        },
        ["numbers"] = new List<object?> { 3, 1, 2 },
        ["empty"] = new List<object?>(),
        ["names"] = new[] { "a", "b", "c" },
        ["nested"] = new List<object?> { new List<object?> { 1, 2 }, new List<object?> { 3 } },
        ["rate"] = 2,
        ["name"] = "  Zoë  ",
        ["expr"] = "1/0",
        ["map"] = new Dictionary<string, object?> { ["k"] = 1 },
        ["big"] = Enumerable.Range(0, 20000).Cast<object?>().ToList(),
        ["seq20k"] = Enumerable.Range(0, 20000).Select(i => (object?)i),
        ["fifty"] = Enumerable.Range(0, 50).Cast<object?>().ToList(),
        ["three00"] = Enumerable.Range(0, 300).Cast<object?>().ToList(),
        ["strs"] = new List<object?> { "x", "y" },
        ["max"] = 79228162514264337593543950335m,
    };

    private static object? E(string expression) => RuleExpression.Parse(expression).Evaluate(Bag);

    private static void Fails(string expression, string? part = null)
    {
        var ex = Assert.Throws<RuleExpressionException>(() => E(expression));
        if (part is not null)
        {
            Assert.Contains(part, ex.Message, StringComparison.Ordinal);
        }
    }

    private static void ParseFails(string expression, string? part = null)
    {
        var ex = Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse(expression));
        if (part is not null)
        {
            Assert.Contains(part, ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("sum(Values.items, 'item.price * item.qty')", 9)]
    [InlineData("sum(Values.items, 'item.qty * Values.rate')", 12)]
    [InlineData("sum(Values.items, 'item.price')", 6.5)]
    [InlineData("sum(Values.numbers, 'item')", 6)]
    [InlineData("sum(Values.numbers, 'item * index')", 5)]
    [InlineData("sum(Values.empty, 'item')", 0)]
    [InlineData("sum(Values.missing, 'item')", 0)]
    [InlineData("count(Values.items)", 3)]
    [InlineData("count(Values.items, 'item.price != null')", 2)]
    [InlineData("count(Values.items, 'item[\"x:tag\"] == \"hot\"')", 1)]
    [InlineData("count(Values.items, 'item[\\'x:tag\\'] == \\'hot\\'')", 1)]
    [InlineData("count(Values.names)", 3)]
    [InlineData("count(null)", 0)]
    [InlineData("count(Values.empty, 'true')", 0)]
    [InlineData("avg(Values.items, 'item.price')", 3.25)]
    [InlineData("avg(Values.numbers, 'item')", 2)]
    [InlineData("min(Values.items, 'item.price')", 2.5)]
    [InlineData("max(Values.items, 'item.qty')", 3)]
    [InlineData("min(Values.numbers)", 1)]
    [InlineData("max(Values.numbers)", 3)]
    [InlineData("min(3, 1, 2)", 1)]
    [InlineData("max(3, '10', 2)", 10)]
    [InlineData("min(null, 5, Values.missing)", 5)]
    [InlineData("max(-1)", -1)]
    [InlineData("sum(Values.nested, 'sum(item, \\'item\\')')", 6)]
    [InlineData("sum(Values.nested, 'count(item, \\'count(Values.numbers, \\\\\\'item > 1\\\\\\') > 0\\')')", 3)]
    [InlineData("round(2.5)", 3)]
    [InlineData("round(-2.5)", -3)]
    [InlineData("round(1.2345, 2)", 1.23)]
    [InlineData("round(1.235, 2)", 1.24)]
    [InlineData("round('7.5')", 8)]
    [InlineData("floor(-1.5)", -2)]
    [InlineData("ceil(-1.5)", -1)]
    [InlineData("ceil(1.01)", 2)]
    [InlineData("abs(-3)", 3)]
    [InlineData("abs('-4.5')", 4.5)]
    [InlineData("if(true, 1, 1 / 0)", 1)]
    [InlineData("if(0, 1 / 0, 2)", 2)]
    [InlineData("coalesce(null, Values.missing, 5, 1 / 0)", 5)]
    [InlineData("len(join(Values.names, ''))", 3)]
    public void Numbers(string expression, double expected)
    {
        Assert.Equal((decimal)expected, Assert.IsType<decimal>(E(expression)));
    }

    [Theory]
    [InlineData("avg(Values.empty, 'item')")]
    [InlineData("avg(Values.items, 'null')")]
    [InlineData("min(Values.empty)")]
    [InlineData("max(Values.empty, 'item')")]
    [InlineData("min(null, Values.missing)")]
    [InlineData("round(null)")]
    [InlineData("floor(Values.missing)")]
    [InlineData("upper(null)")]
    [InlineData("substring(null, 1)")]
    [InlineData("format(null, 'N0')")]
    [InlineData("coalesce(null, Values.missing)")]
    [InlineData("if(false, 1, null)")]
    public void NullResults(string expression)
    {
        Assert.Null(E(expression));
    }

    [Theory]
    [InlineData("join(Values.names, ', ')", "a, b, c")]
    [InlineData("join(Values.items, ' / ', 'item.title')", "Tea / Cake / Water")]
    [InlineData("join(Values.items, ',', 'index + \\':\\' + item.title')", "0:Tea,1:Cake,2:Water")]
    [InlineData("join(Values.items, null, 'item.price')", "2.54")]
    [InlineData("join(null, ',')", "")]
    [InlineData("join(Values.numbers, 1)", "31112")]
    [InlineData("upper('abc')", "ABC")]
    [InlineData("lower('ÄBC')", "äbc")]
    [InlineData("trim(Values.name)", "Zoë")]
    [InlineData("upper(5)", "5")]
    [InlineData("substring('hello', 1, 3)", "ell")]
    [InlineData("substring('hello', 10)", "")]
    [InlineData("substring('hello', -5, 2)", "he")]
    [InlineData("substring('hello', 2, -1)", "")]
    [InlineData("substring('hello', 3, 100)", "lo")]
    [InlineData("substring(12345, 1, 2)", "23")]
    [InlineData("format(1234.5, 'N2')", "1,234.50")]
    [InlineData("format(1234.56, 'F1')", "1234.6")]
    [InlineData("format(3, '0.00')", "3.00")]
    [InlineData("format(1234567, '#,##0')", "1,234,567")]
    [InlineData("format('2', 'F2')", "2.00")]
    [InlineData("if(Values.rate > 1, 'many', 'one')", "many")]
    [InlineData("coalesce(Values.missing, 'fallback')", "fallback")]
    public void Text(string expression, string expected)
    {
        Assert.Equal(expected, E(expression));
    }

    [Fact]
    public void Format_Percent()
    {
        Assert.Contains("12.5", (string)E("format(0.125, 'P1')")!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("any(Values.items, 'item.qty > 2')", true)]
    [InlineData("any(Values.items, 'item.qty > 5')", false)]
    [InlineData("any(Values.empty, 'true')", false)]
    [InlineData("all(Values.items, 'item.qty > 0')", true)]
    [InlineData("all(Values.items, 'item.price')", false)]
    [InlineData("all(Values.empty, 'false')", true)]
    [InlineData("contains('hello', 'ell')", true)]
    [InlineData("contains('hello', 'Ell')", false)]
    [InlineData("contains('hello', null)", false)]
    [InlineData("contains(null, 'a')", false)]
    [InlineData("contains(Values.numbers, 2)", true)]
    [InlineData("contains(Values.numbers, '2')", true)]
    [InlineData("contains(Values.numbers, 7)", false)]
    [InlineData("contains(Values.names, 'b')", true)]
    [InlineData("contains(Values.map, 'k')", true)]
    [InlineData("contains(Values.map, 'z')", false)]
    [InlineData("contains(12345, 34)", true)]
    [InlineData("startsWith('hello', 'he')", true)]
    [InlineData("startsWith('hello', 'lo')", false)]
    [InlineData("endsWith('hello', 'lo')", true)]
    [InlineData("endsWith(null, 'lo')", false)]
    [InlineData("startsWith('a', null)", false)]
    [InlineData("isEmpty(null)", true)]
    [InlineData("isEmpty('')", true)]
    [InlineData("isEmpty(' ')", false)]
    [InlineData("isEmpty(Values.empty)", true)]
    [InlineData("isEmpty(Values.items)", false)]
    [InlineData("isEmpty(obj())", true)]
    [InlineData("isEmpty(Values.map)", false)]
    [InlineData("isEmpty(0)", false)]
    [InlineData("isEmpty(Values.missing)", true)]
    public void Booleans(string expression, bool expected)
    {
        Assert.Equal(expected, E(expression));
    }

    [Fact]
    public void Obj_BuildsDictionaries()
    {
        var map = Assert.IsType<Dictionary<string, object?>>(E("obj('title', trim(Values.name), 'qty', 1, 'none', null)"));
        Assert.Equal("Zoë", map["title"]);
        Assert.Equal(1m, map["qty"]);
        Assert.Null(map["none"]);
        Assert.Empty(Assert.IsType<Dictionary<string, object?>>(E("obj()")));
        Assert.Equal("Tea", E("obj('a', Values.items[0]).a.title"));
        Fails("obj(1, 2)", "names");
        Fails("obj('', 2)", "names");
        Fails("obj('a', 1, 'a', 2)", "twice");
        ParseFails("obj('a')", "pairs");
    }

    [Theory]
    [InlineData("sum(Values.items, 'item.title')", "expects numbers")]
    [InlineData("sum(Values.name, 'item')", "expects a list")]
    [InlineData("sum(Values.map, 'item')", "expects a list")]
    [InlineData("count(5)", "expects a list")]
    [InlineData("min(Values.strs)", "expects numbers")]
    [InlineData("max(1, Values.name)", "expects numbers")]
    [InlineData("max(1, 'x', 2)", "expects numbers")]
    [InlineData("sum(Values.big, 'item')", "10000")]
    [InlineData("count(Values.seq20k)", "10000")]
    [InlineData("sum(Values.fifty, 'count(Values.fifty, \\'count(Values.fifty, \\\\\\'true\\\\\\')\\')')", "iterations")]
    [InlineData("sum(Values.three00, 'sum(Values.three00, \\'item\\')') + sum(Values.three00, 'sum(Values.three00, \\'item\\')')", "iterations")]
    [InlineData("sum(Values.numbers, 'Values.max')", "overflow")]
    [InlineData("round(1, 11)", "digits")]
    [InlineData("round(1, 0.5)", "digits")]
    [InlineData("round('x')", "expects numbers")]
    [InlineData("substring('abc', 'x')", "expects numbers")]
    [InlineData("substring('abc', 1.5)", "start")]
    [InlineData("format(1, 'C')", "pattern")]
    [InlineData("format(1, 'D')", "pattern")]
    [InlineData("format(1, 'X')", "pattern")]
    [InlineData("format(1, 'E2')", "pattern")]
    [InlineData("format(1, 'N11')", "pattern")]
    [InlineData("format(1, '{0}')", "pattern")]
    [InlineData("format(1, '0.00;neg')", "pattern")]
    [InlineData("format(1, 'yyyy')", "pattern")]
    [InlineData("format(1, null)", "pattern")]
    [InlineData("format('abc', 'N0')", "expects numbers")]
    [InlineData("if(true, 1 / 0, 2)", "Division by zero")]
    public void RuntimeErrors(string expression, string part)
    {
        Fails(expression, part);
    }

    [Fact]
    public void Iterations_UnderBudgetSucceed()
    {
        // 300 + 300 × 300 = 90 300 iterations < 100 000.
        Assert.Equal(300m * 44850m, E("sum(Values.three00, 'sum(Values.three00, \\'item\\')')"));
    }

    [Theory]
    [InlineData("sum(Values.items)", "takes 2")]
    [InlineData("sum(Values.items, Values.expr)", "quoted expression literal")]
    [InlineData("sum(Values.items, 'item.price' + '1')", "quoted expression literal")]
    [InlineData("sum(Values.items, ('item.price'))", "quoted expression literal")]
    [InlineData("avg(Values.items, 5)", "quoted expression literal")]
    [InlineData("count(Values.items, Values.expr)", "quoted expression literal")]
    [InlineData("join(Values.items, ',', Values.expr)", "quoted expression literal")]
    [InlineData("sum(Values.items, 'item.price +')", "quoted expression")]
    [InlineData("sum(Values.items, 'System.IO.File')", "quoted expression")]
    [InlineData("sum(Values.items, '')", "quoted expression")]
    [InlineData("sum(Values.items, 'x; y')", "quoted expression")]
    [InlineData("sum(Values.a, 'sum(Values.b, \\'sum(Values.c, \\\\\\'sum(Values.d, \\\\\\\\\\\\\\'1\\\\\\\\\\\\\\')\\\\\\')\\')')", "deeper than 3")]
    [InlineData("sum(Values.items, 'item', 'x')", "takes 2")]
    [InlineData("round()", "takes 1 to 2")]
    [InlineData("upper('a', 'b')", "takes 1")]
    [InlineData("if(true, 1)", "takes 3")]
    [InlineData("min()", "takes 1 to 32")]
    [InlineData("sum(Values.items,", "quoted expression literal")]
    [InlineData("count(Values.items,", "quoted expression literal")]
    [InlineData("foo(1)", "Unknown name")]
    [InlineData("Sum(Values.items, 'item')", "Unknown name")]
    [InlineData("sum", "Unknown name")]
    [InlineData("sum Values.items", "Unknown name")]
    public void ParseErrors(string expression, string part)
    {
        ParseFails(expression, part);
    }

    [Fact]
    public void ArgumentCountLimit()
    {
        Assert.Equal(1m, E("min(" + string.Join(", ", Enumerable.Range(1, 32)) + ")"));
        ParseFails("min(" + string.Join(", ", Enumerable.Range(1, 33)) + ")", "at most 32");
        ParseFails("coalesce(" + string.Join(", ", Enumerable.Repeat("null", 40)) + ")", "at most 32");
    }

    [Fact]
    public void LambdaDepth_ThreeIsAllowed()
    {
        Assert.Equal(6m, E("sum(Values.nested, 'sum(item, \\'sum(Values.numbers, \\\\\\'1\\\\\\') * 0 + item\\')')"));
    }

    [Fact]
    public void ItemAndIndex_TemplateContext()
    {
        var expression = RuleExpression.Parse("item.title + ' #' + index");
        Assert.True(expression.UsesItem);
        var item = new Dictionary<string, object?> { ["title"] = "Tea" };
        Assert.Equal("Tea #4", expression.Evaluate(Bag, item, 4));
        Assert.Equal("Tea #4", expression.Evaluate(k => Bag.TryGetValue(k, out var v) ? v : null, item, 4));
        Assert.Equal(" #", expression.Evaluate(Bag));
        Assert.True(RuleExpression.Parse("index == 2").EvaluateBoolean(Bag, null, 2));
        Assert.False(RuleExpression.Parse("index == 2").EvaluateBoolean(_ => null, null, 3));
        Assert.Equal("hot", RuleExpression.Parse("item['x:tag']").Evaluate(Bag, ((List<object?>)Bag["items"]!)[0], 0));
        Assert.Equal(2m, RuleExpression.Parse("item[1]").Evaluate(Bag, new List<object?> { 1, 2 }, 0));
        Assert.Equal(5m, RuleExpression.Parse("item * 5").Evaluate(Bag, 1, 0));

        // Lambdas shadow the template item and do not make the outer expression item-dependent.
        var lambdaOnly = RuleExpression.Parse("sum(Values.numbers, 'item')");
        Assert.False(lambdaOnly.UsesItem);
        Assert.Equal(6m, lambdaOnly.Evaluate(Bag, 100, 7));
        Assert.Equal(107m, RuleExpression.Parse("sum(Values.numbers, 'index') + item + index - 4").Evaluate(Bag, 100, 8));

        Assert.Throws<ArgumentNullException>(() => expression.Evaluate((IReadOnlyDictionary<string, object?>)null!, null, 0));
        Assert.Throws<ArgumentNullException>(() => expression.Evaluate((Func<string, object?>)null!, null, 0));
    }

    [Fact]
    public void ReferencedKeys_IncludeLambdaBodies()
    {
        var expression = RuleExpression.Parse("sum(Values.items, 'item.qty * Values.rate') + count(Values.other, 'Values.flag')");
        Assert.Equal(["flag", "items", "other", "rate"], expression.ReferencedKeys.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public void QuotedValuesAreNeverCode()
    {
        // A value that looks like an expression stays a string everywhere.
        Assert.Equal("a1/0b1/0c", E("join(Values.names, Values.expr)"));
        Assert.Equal("1/0", E("coalesce(Values.expr)"));
        Assert.Equal(false, E("contains(Values.names, Values.expr)"));
    }

    [Fact]
    public void FunctionNamesStayUsableAsValueKeys()
    {
        var bag = new Dictionary<string, object?> { ["sum"] = 1, ["item"] = 2, ["index"] = 3, ["if"] = 4 };
        Assert.Equal(10m, RuleExpression.Parse("Values.sum + Values.item + Values.index + Values['if']").Evaluate(bag));
    }

    [Fact]
    public void Catalogue()
    {
        Assert.Equal(35, RuleExpression.FunctionNames.Count);
        Assert.Contains("where", RuleExpression.FunctionNames);
        Assert.Contains("len", RuleExpression.FunctionNames);
        Assert.Contains("obj", RuleExpression.FunctionNames);
        Assert.Equal(RuleExpression.FunctionNames.Count, RuleExpression.FunctionNames.Distinct().Count());
    }

    [Fact]
    public void ParsedLambdas_AreThreadSafe()
    {
        var expression = RuleExpression.Parse("sum(Values.list, 'item * Values.k')");
        Parallel.For(0, 300, i =>
        {
            var bag = new Dictionary<string, object?> { ["list"] = new List<object?> { 1, 2, 3 }, ["k"] = i };
            Assert.Equal(6m * i, expression.Evaluate(bag));
        });
    }

    [Fact]
    public void Fuzz_OnlyRuleExpressionExceptionEscapes()
    {
        string[] alphabet =
        [
            "sum(", "count(", "min(", "max(", "join(", "round(", "substring(", "format(", "if(", "obj(", "contains(", "isEmpty(",
            "Values.items", "Values.numbers", "Values.name", "Values.big", "item", "index", "'item.price'", "'item'", "'index > 1'",
            "'N2'", "'0.00'", ",", ")", "1", "-2", "null", "true", "+", "*", "/", "==", " ", "'", "\\'", ".qty", "[0]",
        ];
        var random = new Random(17);
        var parsed = 0;
        for (var i = 0; i < 20000; i++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 14)).Select(_ => alphabet[random.Next(alphabet.Length)]));
            RuleExpression expression;
            try
            {
                expression = RuleExpression.Parse(text);
            }
            catch (RuleExpressionException)
            {
                continue;
            }

            parsed++;
            try
            {
                expression.Evaluate(Bag, Bag["items"], 1);
            }
            catch (RuleExpressionException)
            {
            }
        }

        Assert.True(parsed > 100, $"Fuzzer parsed only {parsed}.");
    }
}
