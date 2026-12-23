namespace XamlR.Protocol.Messages;

/// <summary>Kind of a declarative client rule.</summary>
public enum RuleKind
{
    /// <summary><c>visible:</c> sets <c>IsVisible</c> of the element named <see cref="ScreenRule.Target"/>.</summary>
    Visible = 0,

    /// <summary><c>enabled:</c> sets <c>IsEnabled</c> of the element named <see cref="ScreenRule.Target"/>.</summary>
    Enabled = 1,

    /// <summary><c>calc:</c> writes the expression result into the value <see cref="ScreenRule.Target"/>.</summary>
    Calc = 2,

    /// <summary>
    /// <c>validate:</c> when the expression is false, writes <see cref="ScreenRule.Message"/> into the value
    /// <c>{Target}:error</c> (otherwise <c>null</c>); the value <c>$valid</c> is <see langword="true"/> only when every
    /// validate rule passes.
    /// </summary>
    Validate = 3,
}

/// <summary>
/// A declarative rule evaluated on the client in <see cref="RenderMode.InteractiveClient"/>. Rules are a
/// preview only; the server always makes the final decision.
/// </summary>
public sealed class ScreenRule
{
    /// <summary>Rule kind.</summary>
    public RuleKind Kind { get; set; }

    /// <summary>Element <c>x:Name</c> (visible/enabled) or value key (calc/validate).</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>Expression in the rule language (see <see cref="Expressions.RuleExpression"/>).</summary>
    public string Expression { get; set; } = string.Empty;

    /// <summary>Validation message for <see cref="RuleKind.Validate"/>.</summary>
    public string? Message { get; set; }
}
