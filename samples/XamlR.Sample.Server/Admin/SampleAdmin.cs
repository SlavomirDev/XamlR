using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using XamlR.Protocol;
using XamlR.Sample.Admin.Client;
using XamlR.Sample.Server;
using XamlR.Sample.Server.Admin;

namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Sample admin (ARCHITECTURE §15): a Blazor Web App under <c>/admin</c> inside the sample BFF. Its pages run in
/// WebAssembly (<c>XamlR.Sample.Admin.Client</c>, built from the <c>XamlR.Designer</c> components). Development only,
/// like the management API it calls. Sign-in checks the management API key once and issues an HttpOnly, SameSite=Strict
/// cookie. The management policy is extended to accept that cookie, so the browser never holds the key.
/// </summary>
public static class SampleAdminExtensions
{
    /// <summary>Cookie authentication scheme of the admin.</summary>
    public const string CookieScheme = "XamlRAdmin";

    /// <summary>Path of the admin.</summary>
    public const string PathBase = "/admin";

    /// <summary>Registers the admin's services (Development only).</summary>
    /// <param name="builder">Application builder.</param>
    public static WebApplicationBuilder AddSampleAdmin(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!builder.Environment.IsDevelopment())
        {
            return builder;
        }

        builder.Services.AddRazorComponents().AddInteractiveWebAssemblyComponents();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddAuthentication().AddCookie(CookieScheme, o =>
        {
            o.Cookie.Name = "XamlRAdmin";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            o.LoginPath = PathBase + "/login";
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            o.SlidingExpiration = true;

            // Requests to the XamlR endpoints (the designer's API calls) get 401/403 instead of an HTML redirect.
            o.Events.OnRedirectToLogin = context => RedirectOrStatus(context, StatusCodes.Status401Unauthorized);
            o.Events.OnRedirectToAccessDenied = context => RedirectOrStatus(context, StatusCodes.Status403Forbidden);
        });

        // The management API accepts the admin cookie in addition to its API key scheme.
        builder.Services.PostConfigure<AuthorizationOptions>(options =>
        {
            if (options.GetPolicy(ManagementApiKeyHandler.PolicyName) is { } policy)
            {
                options.AddPolicy(ManagementApiKeyHandler.PolicyName, new AuthorizationPolicyBuilder(policy).AddAuthenticationSchemes(CookieScheme).Build());
            }
        });
        return builder;
    }

    /// <summary>Maps the admin under <c>/admin</c> (Development only).</summary>
    /// <param name="app">Application.</param>
    public static WebApplication MapSampleAdmin(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!app.Environment.IsDevelopment())
        {
            return app;
        }

        app.UseAntiforgery();
        app.MapStaticAssets();
        app.MapRazorComponents<App>()
            .AddInteractiveWebAssemblyRenderMode()
            .AddAdditionalAssemblies(AdminClientAssembly.Assembly)
            .RequireAuthorization(new AuthorizeAttribute(ManagementApiKeyHandler.PolicyName) { AuthenticationSchemes = CookieScheme });
        app.MapGet(PathBase + "/logout", async context =>
        {
            await context.SignOutAsync(CookieScheme);
            context.Response.Redirect(PathBase + "/login");
        });
        return app;
    }

    private static Task RedirectOrStatus(RedirectContext<CookieAuthenticationOptions> context, int status)
    {
        if (context.Request.Path.StartsWithSegments(XamlRConstants.DefaultPathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = status;
        }
        else
        {
            context.Response.Redirect(context.RedirectUri);
        }

        return Task.CompletedTask;
    }
}
