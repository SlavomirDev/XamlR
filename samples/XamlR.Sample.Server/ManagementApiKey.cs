using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace XamlR.Sample.Server;

/// <summary>
/// Development-only API-key authentication for the XamlR management API (used by the designer).
/// The key comes from <c>XamlR:Management:ApiKey</c> and is sent as <c>XamlR-Api-Key</c> or <c>Authorization: Bearer</c>.
/// </summary>
public sealed class ManagementApiKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <summary>Authentication scheme name.</summary>
    public const string SchemeName = "XamlRApiKey";

    /// <summary>Authorization policy name for <c>MapXamlRManagement</c>.</summary>
    public const string PolicyName = "XamlRManagement";

    /// <summary>Header carrying the key.</summary>
    public const string HeaderName = "XamlR-Api-Key";

    /// <summary>Configuration key of the expected API key.</summary>
    public const string ConfigurationKey = "XamlR:Management:ApiKey";

    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var expected = configuration[ConfigurationKey];
        if (string.IsNullOrEmpty(expected))
        {
            return Task.FromResult(AuthenticateResult.Fail("No management API key is configured."));
        }

        var provided = Request.Headers[HeaderName].ToString();
        var authorization = Request.Headers.Authorization.ToString();
        if (provided.Length == 0 && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            provided = authorization["Bearer ".Length..].Trim();
        }

        if (provided.Length == 0)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected)))
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "designer"), new Claim(ClaimTypes.Name, "designer")], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
