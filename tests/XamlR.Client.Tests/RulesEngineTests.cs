using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Rules;
using XamlR.Protocol.Messages;

namespace XamlR.Client.Tests;

public class RulesEngineTests
{
    [Fact]
    public void Calc_rules_recompute_on_every_value_change()
    {
        var values = new ValueBag { ["price1"] = 10m, ["qty1"] = 1m, ["price2"] = 2.5m, ["qty2"] = 2m };
        using var engine = Create(values, [Rule(RuleKind.Calc, "total", "Values.price1 * Values.qty1 + Values.price2 * Values.qty2")]);
        engine.Run();
        Assert.Equal(15m, values["total"]);

        values["qty1"] = 3m;
        Assert.Equal(35m, values["total"]);

        values["qty2"] = "4";
        Assert.Equal(40m, values["total"]);
    }

    [Fact]
    public void Calc_rules_run_in_order_and_settle_dependencies_declared_later()
    {
        var values = new ValueBag { ["a"] = 1m };
        using var engine = Create(values, [Rule(RuleKind.Calc, "c", "Values.b * 10"), Rule(RuleKind.Calc, "b", "Values.a + 1")]);
        engine.Run();

        Assert.Equal(2m, values["b"]);
        Assert.Equal(20m, values["c"]);

        values["a"] = 4m;
        Assert.Equal(50m, values["c"]);
    }

    [Fact]
    public void Validate_rules_write_error_keys_and_valid_flag()
    {
        var values = new ValueBag { ["email"] = "", ["age"] = 20m };
        using var engine = Create(values,
        [
            Rule(RuleKind.Validate, "email", "len(Values.email) > 3", "Email is required"),
            Rule(RuleKind.Validate, "age", "Values.age >= 18", "Adults only"),
        ]);
        engine.Run();

        Assert.Equal("Email is required", values["email:error"]);
        Assert.Null(values["age:error"]);
        Assert.Equal(false, values["$valid"]);

        values["email"] = "me@example.com";
        Assert.Null(values["email:error"]);
        Assert.Equal(true, values["$valid"]);
    }

    [Fact]
    public void Visible_and_enabled_rules_drive_named_elements()
    {
        var button = new Button();
        var label = new Label();
        var elements = new Dictionary<string, object> { ["checkoutButton"] = button, ["empty"] = label };
        var values = new ValueBag { ["total"] = 0m };
        using var engine = new RulesEngine(
            [Rule(RuleKind.Enabled, "checkoutButton", "Values.total > 0"), Rule(RuleKind.Visible, "empty", "Values.total == 0")],
            values,
            name => elements.GetValueOrDefault(name),
            NullLogger.Instance);
        engine.Run();

        Assert.False(button.IsEnabled);
        Assert.True(label.IsVisible);

        values["total"] = 12m;
        Assert.True(button.IsEnabled);
        Assert.False(label.IsVisible);
    }

    [Fact]
    public void Expression_errors_are_logged_and_leave_the_target_unchanged()
    {
        var logger = new ListLogger<RulesEngineTests>();
        var values = new ValueBag { ["total"] = 5m, ["name"] = "x" };
        using var engine = new RulesEngine(
            [Rule(RuleKind.Calc, "total", "Values.name * 2"), Rule(RuleKind.Calc, "broken", "(((")],
            values,
            _ => null,
            logger);
        engine.Run();

        Assert.Equal(5m, values["total"]);
        Assert.False(values.ContainsKey("broken"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("broken", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("total", StringComparison.Ordinal));
    }

    [Fact]
    public void A_missing_target_is_logged_once_with_the_template_hint()
    {
        var logger = new ListLogger<RulesEngineTests>();
        var values = new ValueBag { ["on"] = true };
        using var engine = new RulesEngine([Rule(RuleKind.Visible, "RowLabel", "Values.on")], values, _ => null, logger);
        engine.Run();
        values["on"] = false;

        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("'RowLabel' not found", entry.Message, StringComparison.Ordinal);
        Assert.Contains("DataTemplate", entry.Message, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"{Binding [flag]}\"", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Disposed_engine_stops_reacting()
    {
        var values = new ValueBag { ["a"] = 1m };
        var engine = Create(values, [Rule(RuleKind.Calc, "b", "Values.a * 2")]);
        engine.Run();
        engine.Dispose();

        values["a"] = 10m;
        Assert.Equal(2m, values["b"]);
    }

    private static RulesEngine Create(ValueBag values, IEnumerable<ScreenRule> rules) => new(rules, values, _ => null, NullLogger.Instance);

    private static ScreenRule Rule(RuleKind kind, string target, string expression, string? message = null) =>
        new() { Kind = kind, Target = target, Expression = expression, Message = message };
}
