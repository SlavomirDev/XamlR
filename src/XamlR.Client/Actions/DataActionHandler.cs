using XamlR.Client.Rendering;
using XamlR.Protocol;

namespace XamlR.Client.Actions;

/// <summary>
/// Built-in data actions (ARCHITECTURE §13). Always enabled, available on Static and InteractiveClient screens, never sent as events:
/// <list type="bullet">
/// <item><c>data.load</c>: parameter <c>key</c> or <c>key?page=2&amp;q=text</c>. Reloads the data source the current screen declares
/// under <c>key</c> (<c>ShowScreen.DataSources</c>) through <c>GET {prefix}/data/{screenId}?key=...</c>; the result replaces
/// <c>Values[key]</c>.</item>
/// <item><c>data.append</c>: same parameter. The returned list is appended to the existing <c>Values[key]</c> list (created when
/// absent), for paging with <c>RemainingItemsThresholdReachedCommand</c>.</item>
/// </list>
/// Keys the current screen does not declare are refused (logged) without a request.
/// </summary>
public sealed class DataActionHandler : IActionHandler
{
    private readonly Func<UiHost?> _host;

    /// <summary>Creates the handler. Used by dependency injection (the host is resolved lazily).</summary>
    /// <param name="services">Service provider.</param>
    public DataActionHandler(IServiceProvider services)
        : this(() => services.GetService(typeof(UiHost)) as UiHost)
    {
    }

    internal DataActionHandler(Func<UiHost?> host)
    {
        _host = host;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> ActionNames { get; } = [XamlRConstants.Actions.DataLoad, XamlRConstants.Actions.DataAppend];

    /// <summary>Splits <c>key</c> or <c>key?name=value&amp;...</c> (values unescaped).</summary>
    /// <param name="value">Action parameter.</param>
    /// <param name="parameters">Parameter overrides.</param>
    /// <returns>The data source key.</returns>
    /// <exception cref="ActionException">The key or a parameter is invalid.</exception>
    public static string ParseReference(string? value, out Dictionary<string, string> parameters)
    {
        parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var text = (value ?? string.Empty).Trim();
        var question = text.IndexOf('?', StringComparison.Ordinal);
        var key = question >= 0 ? text.Substring(0, question) : text;
        if (!LocalActionHandler.IsValidKey(key))
        {
            throw new ActionException($"'{key}' is not a valid data source key.");
        }

        if (question >= 0)
        {
            foreach (var part in text.Substring(question + 1).Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=', StringComparison.Ordinal);
                var name = Uri.UnescapeDataString(eq < 0 ? part : part.Substring(0, eq));
                if (name.Length == 0 || name.Length > 64 || name == XamlRConstants.DataKeyQueryKey)
                {
                    throw new ActionException($"Data parameter '{name}' is not valid.");
                }

                parameters[name] = eq < 0 ? string.Empty : Uri.UnescapeDataString(part.Substring(eq + 1));
            }
        }

        return key;
    }

    /// <inheritdoc />
    public Task HandleAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = ParseReference(context.Parameter, out var parameters);
        var host = _host() ?? throw new ActionException("XamlR host is not available.");
        return host.LoadDataAsync(context.RequireScope(), key, parameters, context.Name == XamlRConstants.Actions.DataAppend, context.CancellationToken);
    }
}
