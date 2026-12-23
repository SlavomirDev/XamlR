using XamlR.Protocol;

namespace XamlR.Management.Client;

/// <summary>Configuration of a <see cref="XamlRManagementClient"/>.</summary>
public sealed class XamlRManagementClientOptions
{
    /// <summary>Default header carrying <see cref="ApiKey"/>.</summary>
    public const string DefaultApiKeyHeader = "XamlR-Api-Key";

    /// <summary>
    /// Root address of the XamlR server (e.g. <c>http://localhost:5080</c>). When <see langword="null"/>, the
    /// <see cref="HttpClient.BaseAddress"/> of the supplied <see cref="HttpClient"/> is used.
    /// </summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>Route prefix of the XamlR endpoints on the server (default <c>/_xamlr</c>).</summary>
    public string PathPrefix { get; set; } = XamlRConstants.DefaultPathPrefix;

    /// <summary>API key sent in <see cref="ApiKeyHeader"/> on every request, if set.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Header name for <see cref="ApiKey"/> (default <see cref="DefaultApiKeyHeader"/>).</summary>
    public string ApiKeyHeader { get; set; } = DefaultApiKeyHeader;

    /// <summary>
    /// Optional bearer token source. When it returns a non-empty token, requests carry
    /// <c>Authorization: Bearer {token}</c>.
    /// </summary>
    public Func<CancellationToken, ValueTask<string?>>? AccessTokenProvider { get; set; }

    /// <summary>Creates a copy of these options.</summary>
    public XamlRManagementClientOptions Clone() => new()
    {
        BaseAddress = BaseAddress,
        PathPrefix = PathPrefix,
        ApiKey = ApiKey,
        ApiKeyHeader = ApiKeyHeader,
        AccessTokenProvider = AccessTokenProvider,
    };
}
