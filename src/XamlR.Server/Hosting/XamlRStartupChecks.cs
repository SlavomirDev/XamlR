using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace XamlR.Server.Internal;

/// <summary>Configuration checks run by <c>UseXamlR</c>/<c>MapXamlR</c> at startup.</summary>
internal static class XamlRStartupChecks
{
    /// <summary>First id segments that usually deserve a policy; screens under them without one get a startup warning.</summary>
    internal static readonly string[] SensitivePrefixes = ["admin", "internal", "private", "debug", "manage", "management"];

    /// <summary>
    /// Fails fast when <see cref="XamlROptions.ScreenPolicies"/> or <see cref="XamlROptions.StoredScreenPolicy"/> names a policy the
    /// <see cref="IAuthorizationPolicyProvider"/> does not know, instead of failing the first matching request with HTTP 500.
    /// </summary>
    public static void ValidatePolicies(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<XamlROptions>>().Value;
        var names = options.ScreenPolicies
            .Select(p => (Name: p.Value, Source: $"ScreenPolicies[\"{p.Key}\"]"))
            .Concat(options.StoredScreenPolicy is { } stored ? [(stored, nameof(XamlROptions.StoredScreenPolicy))] : [])
            .ToList();
        if (names.Count == 0)
        {
            return;
        }

        var provider = services.GetService<IAuthorizationPolicyProvider>()
            ?? throw new InvalidOperationException("XamlR screen policies are configured but authorization is not: call builder.Services.AddAuthorization().");
        var missing = names
            .Where(n => string.IsNullOrWhiteSpace(n.Name) || provider.GetPolicyAsync(n.Name).GetAwaiter().GetResult() is null)
            .Select(n => $"{n.Source} = \"{n.Name}\"")
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "XamlR screen policies name authorization policies that are not registered: " + string.Join(", ", missing)
                + ". Register them with builder.Services.AddAuthorization(o => o.AddPolicy(...)) or fix the names.");
        }
    }

    /// <summary>
    /// Logs a warning for every screen whose first id segment looks sensitive (<see cref="SensitivePrefixes"/>) but that anyone can
    /// open: a code screen without <c>[Authorize]</c> (or with <c>[AllowAnonymous]</c>) and no <see cref="XamlROptions.ScreenPolicies"/>
    /// match, or a file screen with neither a matching pattern nor <see cref="XamlROptions.StoredScreenPolicy"/>. Only screen classes
    /// and <c>Screens/</c> files are checked; stored screens are skipped because the store may be unreachable at startup.
    /// </summary>
    public static void WarnAboutAnonymousScreens(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<XamlROptions>>().Value;
        var registry = services.GetRequiredService<ScreenRegistry>();
        var files = services.GetRequiredService<ScreenFileCatalog>();
        var open = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var screen in registry.All)
        {
            if (LooksSensitive(screen.Id) && ScreenPolicyMatcher.Find(options.ScreenPolicies, screen.Id) is null
                && (screen.AllowAnonymous || screen.Authorize.Count == 0))
            {
                open.Add(screen.Id);
            }
        }

        foreach (var file in files.All)
        {
            if (!registry.Contains(file.Id) && LooksSensitive(file.Id) && options.StoredScreenPolicy is null
                && ScreenPolicyMatcher.Find(options.ScreenPolicies, file.Id) is null)
            {
                open.Add(file.Id);
            }
        }

        if (open.Count > 0)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger("XamlR").LogWarning(
                "XamlR screens {Screens} look sensitive but anyone with a session can open them: add [Authorize] to the class, or set "
                + "o.ScreenPolicies[\"admin/*\"] = \"<policy>\" (or o.StoredScreenPolicy for file and stored screens).",
                string.Join(", ", open));
        }
    }

    internal static bool LooksSensitive(string screenId)
    {
        var first = screenId.Split('/', 2)[0];
        return SensitivePrefixes.Any(p => string.Equals(first, p, StringComparison.Ordinal));
    }
}
