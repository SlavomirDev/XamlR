using System.Collections;
using XamlR.Protocol.Expressions;

namespace XamlR.Protocol.Tests;

/// <summary>The list functions where, map, append, merge and newid, which change lists on the device for optimistic updates (ARCHITECTURE §17).</summary>
public class RuleListFunctionsTests
{
    private static readonly Dictionary<string, object?> Bag = new(StringComparer.Ordinal)
    {
        ["entries"] = new List<object?>
        {
            new Dictionary<string, object?> { ["id"] = "a", ["meal"] = "lunch", ["kcal"] = 120 },
            new Dictionary<string, object?> { ["id"] = "b", ["meal"] = "dinner", ["kcal"] = 300 },
            new Dictionary<string, object?> { ["id"] = "c", ["meal"] = "lunch", ["kcal"] = 80 },
        },
        ["meal"] = "lunch",
        ["gone"] = "b",
    };

    private static object? E(string expression) => RuleExpression.Parse(expression).Evaluate(Bag);

    private static List<string?> Ids(object? list) =>
        [.. ((IEnumerable)list!).Cast<object?>().Select(static e => ((IReadOnlyDictionary<string, object?>)e!)["id"] as string)];

    [Fact]
    public void Where_keeps_the_elements_the_predicate_holds_for_and_reads_the_values()
    {
        Assert.Equal(["a", "c"], Ids(E("where(Values.entries, 'item.meal == Values.meal')")));
        Assert.Equal(["a", "c"], Ids(E("where(Values.entries, 'item.id != Values.gone')")));
        Assert.Empty((IList)E("where(Values.missing, 'item.x')")!);
        Assert.Equal(200m, E("sum(where(Values.entries, 'item.meal == \\'lunch\\''), 'item.kcal')"));
    }

    [Fact]
    public void Map_changes_one_element_and_keeps_the_others()
    {
        var mapped = (IList)E("map(Values.entries, 'if(item.id == \\'b\\', merge(item, obj(\\'meal\\', \\'snack\\')), item)')")!;
        Assert.Equal(3, mapped.Count);
        Assert.Equal("snack", ((IReadOnlyDictionary<string, object?>)mapped[1]!)["meal"]);
        Assert.Equal(300m, ((IReadOnlyDictionary<string, object?>)mapped[1]!)["kcal"]);
        Assert.Equal("lunch", ((IReadOnlyDictionary<string, object?>)mapped[0]!)["meal"]);
    }

    [Fact]
    public void Append_gives_a_new_list_with_the_value_at_the_end()
    {
        Assert.Equal(["a", "b", "c", "d"], Ids(E("append(Values.entries, obj('id', 'd'))")));
        Assert.Equal(3, ((IList)Bag["entries"]!).Count);
        Assert.Equal(1m, E("len(append(Values.missing, 1))"));
    }

    [Fact]
    public void First_finds_one_element_and_prepend_puts_one_in_front()
    {
        Assert.Equal(300m, E("first(Values.entries, 'item.id == Values.gone').kcal"));
        Assert.Null(E("first(Values.entries, 'item.id == \\'zz\\'').kcal"));
        Assert.Equal(["d", "a", "b", "c"], Ids(E("prepend(Values.entries, obj('id', 'd'))")));
    }

    [Fact]
    public void Merge_joins_objects_left_to_right_and_skips_null()
    {
        var merged = (IReadOnlyDictionary<string, object?>)E("merge(obj('a', 1, 'b', 2), null, obj('b', 3))")!;
        Assert.Equal(1m, merged["a"]);
        Assert.Equal(3m, merged["b"]);
        Assert.Throws<RuleExpressionException>(() => E("merge(obj('a', 1), 'text')"));
    }

    [Fact]
    public void The_clock_of_the_device_tells_the_day_the_hour_and_the_days_to_a_day()
    {
        static string Day(int days) => DateTime.Today.AddDays(days).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(Day(0), E("today()"));
        Assert.InRange(Assert.IsType<decimal>(E("hour()")), 0, 23);
        Assert.Equal(0m, E("daysTo(today())"));
        Assert.Equal(12m, E($"daysTo('{Day(12)}')"));
        Assert.Equal(-3m, E($"daysTo('{Day(-3)}')"));
        Assert.Null(E("daysTo(null)"));
        Assert.Null(E("daysTo('')"));
        Assert.Throws<RuleExpressionException>(() => E("daysTo('tomorrow')"));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse("today(1)"));
    }

    [Fact]
    public void Newid_is_a_fresh_32_hex_id_each_time()
    {
        var a = Assert.IsType<string>(E("newid()"));
        var b = Assert.IsType<string>(E("newid()"));
        Assert.Matches("^[0-9a-f]{32}$", a);
        Assert.NotEqual(a, b);
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse("newid(1)"));
    }

    [Fact]
    public void Where_and_map_need_a_quoted_expression()
    {
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse("where(Values.entries)"));
        Assert.Throws<RuleExpressionException>(() => RuleExpression.Parse("map(Values.entries, Values.meal)"));
    }

    [Fact]
    public void DeepEquals_compares_lists_and_objects_by_content()
    {
        var one = E("where(Values.entries, 'item.meal == Values.meal')");
        var two = E("where(Values.entries, 'item.meal == Values.meal')");
        Assert.NotSame(one, two);
        Assert.True(RuleExpression.DeepEquals(one, two));
        Assert.False(RuleExpression.DeepEquals(one, E("Values.entries")));
        Assert.True(RuleExpression.DeepEquals(1, 1.0m));
        Assert.False(RuleExpression.DeepEquals("1", 1));
        Assert.False(RuleExpression.DeepEquals(new List<object?> { 1 }, new Dictionary<string, object?> { ["0"] = 1 }));
        Assert.True(RuleExpression.DeepEquals(null, null));
    }
}
