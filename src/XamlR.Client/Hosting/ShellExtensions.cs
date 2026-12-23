using Microsoft.Extensions.DependencyInjection;
using XamlR.Client.Rendering;

namespace XamlR.Client;

/// <summary>Shell integration: <c>Shell.RegisterXamlRRoute("cart", "cart")</c>.</summary>
public static class XamlRShellExtensions
{
    extension(Shell)
    {
        /// <summary>
        /// Registers a Shell route that opens a <see cref="XamlRPage"/> for <paramref name="screenId"/>
        /// (<c>await Shell.Current.GoToAsync("cart?p=42")</c> passes <c>42</c> as the screen parameter).
        /// </summary>
        /// <param name="route">Shell route.</param>
        /// <param name="screenId">Server screen id.</param>
        public static void RegisterXamlRRoute(string route, string screenId)
        {
            ArgumentException.ThrowIfNullOrEmpty(route);
            ArgumentException.ThrowIfNullOrEmpty(screenId);
            Routing.RegisterRoute(route, new XamlRRouteFactory(screenId));
        }
    }

    private sealed class XamlRRouteFactory(string screenId) : RouteFactory
    {
        public override Element GetOrCreate() => new XamlRPage(screenId);

        public override Element GetOrCreate(IServiceProvider services) =>
            services.GetService<UiHost>() is { } host ? new XamlRPage(host, screenId) : new XamlRPage(screenId);
    }
}
