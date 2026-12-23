using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Actions;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;

namespace XamlR.Client;

/// <summary>Registration of the XamlR client.</summary>
public static class XamlRHostingExtensions
{
    /// <summary>
    /// Adds the XamlR client to a .NET MAUI app:
    /// <code>
    /// builder.UseMauiApp&lt;App&gt;()
    ///        .UseXamlR(o =&gt; { o.BaseAddress = new Uri("https://bff.example.com"); })
    ///        .AddInteractiveServer()
    ///        .AddInteractiveClient()
    ///        .AddDeviceActions();
    /// </code>
    /// Show screens with <see cref="XamlRPage"/>, <see cref="XamlRView"/> or <c>Shell.RegisterXamlRRoute</c>.
    /// </summary>
    /// <param name="builder">The MAUI app builder.</param>
    /// <param name="configure">Configures <see cref="XamlRClientOptions"/>; <see cref="XamlRClientOptions.BaseAddress"/> is required.</param>
    /// <returns>A builder for optional features.</returns>
    public static XamlRClientBuilder UseXamlR(this MauiAppBuilder builder, Action<XamlRClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        // Touching Logging registers the app's logging services before AddXamlRClient adds its no-op fallback, so the app's
        // logging configuration applies whether it is set before or after this call.
        _ = builder.Logging;
        var xamlr = builder.Services.AddXamlRClient(configure);
        xamlr.AppBuilder = builder;
        return xamlr;
    }

    /// <summary>
    /// The short form: adds the XamlR client for the server at <paramref name="baseAddress"/> (ARCHITECTURE §20):
    /// <code>
    /// builder.UseMauiApp&lt;App&gt;().UseXamlR("https://api.example.com");
    /// // App.xaml.cs
    /// protected override Window CreateWindow(IActivationState? state) =&gt; new(new NavigationPage(new XamlRPage()));
    /// </code>
    /// As with Razor components, features are opt-in: Static screens work without extra setup; chain <c>.AddInteractiveClient()</c>,
    /// <c>.AddInteractiveServer()</c>, <c>.AddDeviceActions()</c> and controls as needed.
    /// </summary>
    /// <param name="builder">The MAUI app builder.</param>
    /// <param name="baseAddress">Absolute server URL (https unless <paramref name="configure"/> turns <see cref="XamlRClientOptions.RequireHttps"/> off).</param>
    /// <param name="configure">Optional further options (token provider, app version, ...).</param>
    /// <returns>A builder for optional features.</returns>
    public static XamlRClientBuilder UseXamlR(this MauiAppBuilder builder, string baseAddress, Action<XamlRClientOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAddress);
        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException($"XamlR: '{baseAddress}' is not an absolute URL.", nameof(baseAddress));
        }

        return builder.UseXamlR(o =>
        {
            o.BaseAddress = uri;
            configure?.Invoke(o);
        });
    }

    /// <summary>
    /// Adds the XamlR client to a service collection (what <see cref="UseXamlR(MauiAppBuilder, Action{XamlRClientOptions})"/> does; useful for tests and custom hosts).
    /// </summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configure">Configures <see cref="XamlRClientOptions"/>.</param>
    /// <returns>A builder for optional features.</returns>
    public static XamlRClientBuilder AddXamlRClient(this IServiceCollection services, Action<XamlRClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new XamlRClientOptions();
        configure(options);

        var features = new XamlRClientFeatures();
        services.AddSingleton(options);
        services.AddSingleton(features);
        services.TryAddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.TryAddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);

        services.TryAddSingleton<XamlRSession>();
        services.TryAddSingleton<ITicketStore, SecureTicketStore>();
        services.TryAddSingleton<XamlRTicketHolder>();
        services.TryAddSingleton<IncomingChannel>();
        services.TryAddSingleton<HttpTransport>();
        services.TryAddSingleton<INavigator, MauiNavigator>();
        services.AddSingleton<IActionHandler, NavigationActionHandler>();
        services.AddSingleton<IActionHandler, DataActionHandler>();
        services.TryAddSingleton(sp => new ActionRouter(
            sp.GetServices<IActionHandler>(),
            sp.GetServices<CustomActionHandlerMarker>(),
            sp.GetRequiredService<XamlRClientOptions>(),
            sp.GetRequiredService<ILogger<ActionRouter>>()));
        services.TryAddSingleton<ControlRegistry>();
        services.TryAddSingleton<XamlLoader>();
        services.TryAddSingleton<IUiDispatcher, MauiUiDispatcher>();
        services.TryAddSingleton<IResourcePackCache, FileResourcePackCache>();
        services.TryAddSingleton<ITemplateFileStore, AppDataTemplateFileStore>();
        services.TryAddSingleton<ITemplateCache, TemplateCache>();
        services.TryAddSingleton<IOfflineStore, FileOfflineStore>();
        services.TryAddSingleton<XamlRClient>();
        services.TryAddSingleton<XamlROrigins>();
        services.TryAddSingleton(sp =>
        {
            var features = sp.GetRequiredService<XamlRClientFeatures>();
            return new UiHost(
                sp.GetRequiredService<XamlRClientOptions>(),
                features,
                sp.GetRequiredService<XamlRSession>(),
                sp.GetRequiredService<HttpTransport>(),
                features.InteractiveServer ? sp.GetRequiredService<SignalRTransport>() : null,
                sp.GetRequiredService<ActionRouter>(),
                sp.GetRequiredService<XamlLoader>(),
                sp.GetRequiredService<ControlRegistry>(),
                sp.GetRequiredService<INavigator>(),
                sp.GetRequiredService<IUiDispatcher>(),
                sp.GetRequiredService<IResourcePackCache>(),
                sp.GetRequiredService<ITemplateCache>(),
                sp.GetRequiredService<ILogger<UiHost>>(),
                sp.GetRequiredService<XamlRTicketHolder>())
            {
                Offline = sp.GetRequiredService<IOfflineStore>(),
            };
        });

        return new XamlRClientBuilder(services, features, null);
    }
}
