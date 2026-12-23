using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using XamlR.Management.Client;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="XamlRManagementClient"/> with <see cref="IHttpClientFactory"/>.</summary>
public static class XamlRManagementServiceCollectionExtensions
{
    /// <summary>Name of the <see cref="HttpClient"/> used by the management client.</summary>
    public const string HttpClientName = "XamlR.Management";

    /// <summary>
    /// Registers a typed <see cref="XamlRManagementClient"/>. Configure <see cref="XamlRManagementClientOptions.BaseAddress"/>
    /// (server root), <see cref="XamlRManagementClientOptions.PathPrefix"/> and the API key or token provider.
    /// </summary>
    /// <param name="services">Services.</param>
    /// <param name="configure">Options callback.</param>
    /// <returns>The HTTP client builder, for adding handlers, resilience or a primary handler.</returns>
    public static IHttpClientBuilder AddXamlRManagementClient(this IServiceCollection services, Action<XamlRManagementClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddOptions<XamlRManagementClientOptions>().Configure(configure);
        return services
            .AddHttpClient(HttpClientName)
            .AddTypedClient((http, sp) => new XamlRManagementClient(http, sp.GetRequiredService<IOptions<XamlRManagementClientOptions>>().Value));
    }
}
