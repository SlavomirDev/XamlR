using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using XamlR.Server.Internal;

namespace XamlR.Server;

/// <summary>
/// Registers <see cref="XamlRAuthorizationResultHandler"/> as a decorator of the application's
/// <see cref="IAuthorizationMiddlewareResultHandler"/> rather than a replacement. The wrapped handler is resolved on first use,
/// not when <c>AddXamlR</c> runs, so an application handler registered before XamlR is found. A handler registered after
/// XamlR replaces the decorator (DI uses the last registration); <c>UseXamlR()</c> then logs a warning, because XamlR paths
/// lose their protocol-shaped 401/403 responses.
/// </summary>
internal static class AuthorizationResultHandlerDecoration
{
    /// <summary>Adds the decorator once per service collection.</summary>
    /// <param name="services">Application services.</param>
    public static void Apply(IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(DecorationMarker)))
        {
            return;
        }

        services.AddSingleton<DecorationMarker>();
        Func<IServiceProvider, object>? factory = null;
        factory = sp => new XamlRAuthorizationResultHandler(
            sp.GetRequiredService<IOptions<XamlROptions>>(),
            CreateInner(sp, services, factory!));
        services.Add(ServiceDescriptor.Singleton(typeof(IAuthorizationMiddlewareResultHandler), factory));
    }

    private static IAuthorizationMiddlewareResultHandler CreateInner(IServiceProvider services, IServiceCollection descriptors, Func<IServiceProvider, object> own)
    {
        // The last non-keyed registration that is not ours, wherever it was added.
        var descriptor = descriptors.LastOrDefault(d =>
            d.ServiceType == typeof(IAuthorizationMiddlewareResultHandler)
            && !d.IsKeyedService
            && !ReferenceEquals(d.ImplementationFactory, own));

        return descriptor switch
        {
            null => new AuthorizationMiddlewareResultHandler(),
            { ImplementationInstance: IAuthorizationMiddlewareResultHandler instance } => instance,
            { ImplementationFactory: { } factory } => (IAuthorizationMiddlewareResultHandler)factory(services),
            { ImplementationType: { } type } => (IAuthorizationMiddlewareResultHandler)ActivatorUtilities.CreateInstance(services, type),
            _ => new AuthorizationMiddlewareResultHandler(),
        };
    }

    /// <summary>Makes <see cref="Apply"/> idempotent when <c>AddXamlR</c> is called more than once.</summary>
    internal sealed class DecorationMarker;
}
