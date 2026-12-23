using System.Globalization;
using XamlR.Protocol;

namespace XamlR.Client.Actions;

/// <summary>
/// Built-in <c>nav.push</c>, <c>nav.replace</c> (parameter <c>screenId</c> or <c>screenId?parameter</c>), <c>nav.back</c>
/// (optional count) and <c>nav.native</c> (Shell route; only routes in <see cref="XamlRClientOptions.AllowedNativeRoutes"/>).
/// </summary>
public sealed class NavigationActionHandler : IActionHandler
{
    private readonly INavigator _navigator;
    private readonly XamlRClientOptions _options;

    /// <summary>Creates the handler.</summary>
    /// <param name="navigator">Navigator.</param>
    /// <param name="options">Client options (native route allow-list).</param>
    public NavigationActionHandler(INavigator navigator, XamlRClientOptions options)
    {
        _navigator = navigator;
        _options = options;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> ActionNames { get; } =
    [
        XamlRConstants.Actions.NavPush,
        XamlRConstants.Actions.NavBack,
        XamlRConstants.Actions.NavReplace,
        XamlRConstants.Actions.NavNative,
    ];

    /// <summary>Splits <c>screenId?parameter</c>. The screen id must be a relative route of letters, digits, <c>_ - /</c>.</summary>
    /// <param name="value">Action parameter.</param>
    /// <param name="parameter">Navigation parameter (unescaped), if any.</param>
    /// <returns>The screen id.</returns>
    /// <exception cref="ActionException">The value is not a valid screen reference.</exception>
    public static string ParseScreenReference(string? value, out string? parameter)
    {
        parameter = null;
        var text = (value ?? string.Empty).Trim();
        var question = text.IndexOf('?', StringComparison.Ordinal);
        var screenId = question >= 0 ? text.Substring(0, question) : text;
        if (question >= 0)
        {
            var raw = text.Substring(question + 1);
            if (raw.StartsWith(XamlRConstants.ScreenParameterQueryKey + "=", StringComparison.Ordinal))
            {
                raw = raw.Substring(XamlRConstants.ScreenParameterQueryKey.Length + 1);
            }

            parameter = Uri.UnescapeDataString(raw);
        }

        if (!IsValidScreenId(screenId))
        {
            throw new ActionException($"'{value}' is not a valid screen id.");
        }

        return screenId;
    }

    /// <summary>Checks a screen id: 1–128 characters of letters, digits, <c>_</c>, <c>-</c> and <c>/</c>, no empty or dot segments.</summary>
    /// <param name="screenId">Screen id.</param>
    public static bool IsValidScreenId(string? screenId)
    {
        if (string.IsNullOrEmpty(screenId) || screenId.Length > 128 || screenId[0] == '/' || screenId[^1] == '/' || screenId.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var c in screenId)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '/'))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public Task HandleAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        switch (context.Name)
        {
            case XamlRConstants.Actions.NavPush:
            {
                var screenId = ParseScreenReference(context.Parameter, out var parameter);
                return _navigator.PushAsync(screenId, parameter);
            }

            case XamlRConstants.Actions.NavReplace:
            {
                var screenId = ParseScreenReference(context.Parameter, out var parameter);
                return _navigator.ReplaceAsync(screenId, parameter);
            }

            case XamlRConstants.Actions.NavBack:
            {
                var count = 1;
                if (!string.IsNullOrWhiteSpace(context.Parameter) &&
                    (!int.TryParse(context.Parameter, NumberStyles.None, CultureInfo.InvariantCulture, out count) || count < 1 || count > 64))
                {
                    throw new ActionException($"nav.back count '{context.Parameter}' must be an integer from 1 to 64.");
                }

                return _navigator.BackAsync(count);
            }

            case XamlRConstants.Actions.NavNative:
            {
                var route = (context.Parameter ?? string.Empty).Trim();
                if (route.Length == 0 || !_options.AllowedNativeRoutes.Contains(route))
                {
                    throw new ActionException($"Native route '{route}' is not on the allow-list.");
                }

                return _navigator.NavigateNativeAsync(route);
            }

            default:
                throw new ActionException($"Unsupported navigation action '{context.Name}'.");
        }
    }
}
