using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Rules;
using XamlR.Client.Transport;
using XamlR.Client.Values;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using static XamlR.Client.Tests.UiHostTests;

namespace XamlR.Client.Tests;

/// <summary>Client edge cases: a loading screen never spins forever, a late response does not replace the current page, sign-in state, and numbers typed with a decimal comma.</summary>
public class ReliabilityTests
{
    [Fact]
    public async Task An_unreadable_answer_to_a_screen_request_shows_an_error_with_retry()
    {
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (_, _) => null;
        var surface = new FakeSurface("cart");
        await harness.Host.AttachAsync(surface);

        // For example, a captive portal returning 200 with HTML.
        harness.Http.PushRaw("<html>Please sign in to the Wi-Fi</html>");

        await Wait.UntilAsync(() => surface.Error is not null);
        Assert.Contains("cannot read", surface.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_screen_that_never_arrives_ends_in_an_error_instead_of_a_spinner()
    {
        await using var harness = new HostHarness();
        harness.Host.LoadWatchdog = TimeSpan.FromMilliseconds(100);
        harness.Http.OnScreen = (_, _) => null;
        var surface = new FakeSurface("cart");
        await harness.Host.AttachAsync(surface);

        await Wait.UntilAsync(() => surface.Error is not null);
        Assert.Contains("did not load", surface.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_screen_that_arrives_in_time_is_not_replaced_by_the_watchdog()
    {
        await using var harness = new HostHarness();
        harness.Host.LoadWatchdog = TimeSpan.FromMilliseconds(100);
        harness.Http.OnScreen = (id, _) => [Show(id, 1)];
        var surface = new FakeSurface("cart");
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        await Task.Delay(300);
        Assert.Null(surface.Error);
    }

    [Fact]
    public async Task Unauthorized_without_a_login_navigation_tells_the_user_to_sign_in()
    {
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (id, _) => [new ErrorMessage { Code = ErrorCodes.Unauthorized, ScreenId = id }];
        var surface = new FakeSurface("orders");
        await harness.Host.AttachAsync(surface);

        await Wait.UntilAsync(() => surface.Error is not null);
        Assert.StartsWith("Sign in required", surface.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_late_answer_for_another_page_is_not_shown_on_the_current_one()
    {
        await using var harness = new HostHarness();
        harness.Http.OnScreen = (id, _) => [Show(id, 1)];
        var surface = new FakeSurface("a");
        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        // The user went back to "a"; the response for "b" (the page just left) arrives afterwards.
        harness.Http.Push([Show("b", 2)]);
        harness.Http.Push([new SetTicket { Ticket = "marker" }]);
        await Wait.UntilAsync(() => harness.Tickets.Current == "marker");

        Assert.Equal(1, surface.PresentCount);
        Assert.Equal("a", surface.ScreenId);

        // The visible page keeps its own state: actions and values still belong to "a".
        Assert.Equal("a", harness.Host.CurrentScreenId);
    }

    [Fact]
    public async Task A_stored_ticket_counts_as_signed_in_before_any_request()
    {
        var store = new InMemoryTicketStore();
        await store.SaveAsync("stored-ticket");
        var holder = new XamlRTicketHolder(store, NullLogger<XamlRTicketHolder>.Instance);

        Assert.False(holder.HasTicket);
        Assert.Equal("stored-ticket", await holder.GetAsync());
        Assert.True(holder.HasTicket);

        await using var harness = new HostHarness();
        await harness.Tickets.SetAsync("t");
        Assert.True(await harness.Host.IsSignedInAsync());
    }

    [Fact]
    public void Text_with_the_users_decimal_comma_stays_text_outside_arithmetic()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            var values = new ValueBag { ["size"] = "1,5", ["price"] = "1,5" };
            using var engine = new RulesEngine(
                [
                    new ScreenRule { Kind = RuleKind.Calc, Target = "same", Expression = "Values.size == '1,5'" },
                    new ScreenRule { Kind = RuleKind.Calc, Target = "more", Expression = "Values.price > 1" },
                ],
                values,
                _ => null,
                NullLogger.Instance);
            engine.Run();
            Assert.Equal(true, values["same"]);
            Assert.Equal(true, values["more"]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Numbers_typed_with_the_users_decimal_comma_are_numbers_for_rules()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            Assert.True(UserNumbers.TryParse("1,5", out var number));
            Assert.Equal(1.5m, number);
            Assert.False(UserNumbers.TryParse("1.5", out _));
            Assert.False(UserNumbers.TryParse("abc", out _));

            var values = new ValueBag { ["price"] = "1,5", ["qty"] = 2m };
            using var engine = new RulesEngine([new ScreenRule { Kind = RuleKind.Calc, Target = "total", Expression = "Values.price * Values.qty" }], values, _ => null, NullLogger.Instance);
            engine.Run();
            Assert.Equal(3.0m, values["total"]);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Assert.False(UserNumbers.TryParse("1,000", out _));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
