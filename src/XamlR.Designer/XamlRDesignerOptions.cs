using XamlR.Management.Client;
using XamlR.Protocol;

namespace XamlR.Designer;

/// <summary>Configuration of the XamlR designer components (<c>AddXamlRDesigner</c>).</summary>
public sealed class XamlRDesignerOptions
{
    /// <summary>Configuration section conventionally bound to these options (<c>XamlR:Designer</c>).</summary>
    public const string SectionName = "XamlR:Designer";

    /// <summary>
    /// Root address of the XamlR BFF whose management API the designer uses. In Blazor WebAssembly hosted by the same
    /// BFF use <c>builder.HostEnvironment.BaseAddress</c>; when <see langword="null"/>, the injected
    /// <see cref="HttpClient.BaseAddress"/> is used.
    /// </summary>
    public string? ServerUrl { get; set; }

    /// <summary>Route prefix of the XamlR endpoints on the server (default <c>/_xamlr</c>).</summary>
    public string PathPrefix { get; set; } = XamlRConstants.DefaultPathPrefix;

    /// <summary>
    /// API key for the management policy. Do not set it in WebAssembly (it would be shipped to every browser); prefer a
    /// same-origin cookie or <see cref="AccessTokenProvider"/>.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>Header carrying <see cref="ApiKey"/> (default <see cref="XamlRManagementClientOptions.DefaultApiKeyHeader"/>).</summary>
    public string ApiKeyHeader { get; set; } = XamlRManagementClientOptions.DefaultApiKeyHeader;

    /// <summary>Optional bearer token source (e.g. from the host's authentication state).</summary>
    public Func<CancellationToken, ValueTask<string?>>? AccessTokenProvider { get; set; }

    /// <summary>Platforms offered in the metadata editor.</summary>
    public List<string> Platforms { get; set; } = ["Android", "iOS", "MacCatalyst", "Windows"];
}
