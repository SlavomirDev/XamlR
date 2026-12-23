using Microsoft.Extensions.Options;
using XamlR.Designer;
using XamlR.Designer.Model;
using XamlR.Management.Client;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the services used by the XamlR designer components.</summary>
public static class XamlRDesignerServiceCollectionExtensions
{
    /// <summary>
    /// Registers a <see cref="XamlRManagementClient"/> configured from <see cref="XamlRDesignerOptions"/> and the scoped
    /// <see cref="DesignerSession"/>. It does not register Razor Components hosting or a render mode; the host does that,
    /// so the components work in Blazor WebAssembly, Server and Auto.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Options callback, e.g. <c>o =&gt; o.ServerUrl = builder.HostEnvironment.BaseAddress</c>.</param>
    /// <returns>The HTTP client builder of the management client, for extra handlers.</returns>
    public static IHttpClientBuilder AddXamlRDesigner(this IServiceCollection services, Action<XamlRDesignerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<XamlRDesignerOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.AddScoped<DesignerSession>();
        var builder = services.AddXamlRManagementClient(_ => { });
        services.AddOptions<XamlRManagementClientOptions>().Configure<IOptions<XamlRDesignerOptions>>((client, designer) =>
        {
            var d = designer.Value;
            if (!string.IsNullOrWhiteSpace(d.ServerUrl))
            {
                client.BaseAddress = Uri.TryCreate(d.ServerUrl, UriKind.Absolute, out var uri)
                    ? uri
                    : throw new OptionsValidationException(nameof(XamlRDesignerOptions), typeof(XamlRDesignerOptions), [$"XamlRDesignerOptions.ServerUrl '{d.ServerUrl}' is not an absolute URL."]);
            }

            client.PathPrefix = d.PathPrefix;
            client.ApiKey = d.ApiKey;
            client.ApiKeyHeader = d.ApiKeyHeader;
            client.AccessTokenProvider = d.AccessTokenProvider;
        });
        return builder;
    }
}
