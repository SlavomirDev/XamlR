using System.Globalization;

namespace XamlR.Client.Values;

/// <summary>
/// Numbers typed by the user. An <c>Entry</c> bound two-way to <c>Values[price]</c> holds the text as typed, e.g. <c>1,5</c> on a ru-RU
/// keyboard, while rule expressions parse numbers in the invariant culture. Where a rule or a local action needs a number (arithmetic,
/// ordering), a string written with the user's decimal separator (and not an invariant number) counts as that number; elsewhere it
/// stays text. Thousands separators are not accepted, so <c>1,000</c> in en-US stays text instead of silently becoming one.
/// </summary>
internal static class UserNumbers
{
    /// <summary>
    /// For <c>RuleExpression.Evaluate(lookup, userNumber)</c>: the number <paramref name="text"/> spells in the current culture, or
    /// <see langword="null"/>. Used only where an expression needs a number, so text values are never turned into numbers.
    /// </summary>
    /// <param name="text">A string the expression needs as a number.</param>
    public static decimal? Parse(string text) => TryParse(text, out var number) ? number : null;

    /// <summary>Parses a number written with the current culture's decimal separator (only when it differs from <c>.</c>).</summary>
    /// <param name="text">The text.</param>
    /// <param name="number">The number.</param>
    public static bool TryParse(string text, out decimal number)
    {
        number = 0m;
        var culture = CultureInfo.CurrentCulture;
        var separator = culture.NumberFormat.NumberDecimalSeparator;
        if (separator == "." || string.IsNullOrWhiteSpace(text) || !text.Contains(separator, StringComparison.Ordinal))
        {
            return false;
        }

        var trimmed = text.Trim();
        return !decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
            && decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, culture, out number);
    }
}
