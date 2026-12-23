using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Server.Internal;

namespace XamlR.Server
{
    /// <summary>
    /// Hooks that customize XamlR failure responses (<c>o.Responses</c>, ARCHITECTURE §12). Each returns the messages to
    /// send instead of the default, or <see langword="null"/> to keep the default (<see cref="XamlRResponseContext.Messages"/>).
    /// The HTTP status code does not change (401, 403 or 200).
    /// </summary>
    public sealed class XamlRResponseOptions
    {
        /// <summary>Not authenticated (HTTP 401, <c>unauthorized</c>). Example: return <c>[ErrorMessage{unauthorized}, Navigate("login", Root)]</c>.</summary>
        public Func<XamlRResponseContext, ValueTask<IReadOnlyList<ServerMessage>?>>? OnUnauthorized { get; set; }

        /// <summary>Authenticated but denied (HTTP 403, <c>forbidden</c>).</summary>
        public Func<XamlRResponseContext, ValueTask<IReadOnlyList<ServerMessage>?>>? OnForbidden { get; set; }

        /// <summary>Unknown screen or data source key (<c>not_found</c>).</summary>
        public Func<XamlRResponseContext, ValueTask<IReadOnlyList<ServerMessage>?>>? OnNotFound { get; set; }

        /// <summary>Unhandled server error (<c>internal</c>).</summary>
        public Func<XamlRResponseContext, ValueTask<IReadOnlyList<ServerMessage>?>>? OnError { get; set; }

        /// <summary>The app is below the minimum version (<c>update_required</c>).</summary>
        public Func<XamlRResponseContext, ValueTask<IReadOnlyList<ServerMessage>?>>? OnUpdateRequired { get; set; }
    }

    /// <summary>Input of a response hook (<see cref="XamlRResponseOptions"/>).</summary>
    public sealed class XamlRResponseContext
    {
        internal XamlRResponseContext(HttpContext? httpContext, ClaimsPrincipal user, string? screenId, ClientEvent? clientEvent, IServiceProvider services, ErrorMessage error, IReadOnlyList<ServerMessage> messages)
        {
            HttpContext = httpContext;
            User = user;
            ScreenId = screenId;
            Event = clientEvent;
            Services = services;
            Error = error;
            Messages = messages;
        }

        /// <summary>The HTTP request (or the hub connection's HTTP context).</summary>
        public HttpContext? HttpContext { get; }

        /// <summary>The user.</summary>
        public ClaimsPrincipal User { get; }

        /// <summary>The screen involved, if known.</summary>
        public string? ScreenId { get; }

        /// <summary>The client event, for event requests.</summary>
        public ClientEvent? Event { get; }

        /// <summary>Request services.</summary>
        public IServiceProvider Services { get; }

        /// <summary>The error that triggered the hook.</summary>
        public ErrorMessage Error { get; }

        /// <summary>The default response.</summary>
        public IReadOnlyList<ServerMessage> Messages { get; }
    }
}

namespace XamlR.Server.Internal
{
    /// <summary>Maps an engine response to its HTTP status and applies <see cref="XamlRResponseOptions"/> hooks.</summary>
    internal static class ResponseMapper
    {
        public static async Task<(int Status, IReadOnlyList<ServerMessage> Messages)> MapAsync(
            IReadOnlyList<ServerMessage> messages,
            HttpContext? http,
            ClaimsPrincipal user,
            IServiceProvider services,
            string? screenId,
            ClientEvent? clientEvent)
        {
            if (messages.OfType<ErrorMessage>().FirstOrDefault() is not { } error)
            {
                return (StatusCodes.Status200OK, messages);
            }

            var options = services.GetService<IOptions<XamlROptions>>()?.Value;
            var responses = options?.Responses;
            var (status, hook) = error.Code switch
            {
                ErrorCodes.Unauthorized => (StatusCodes.Status401Unauthorized, responses?.OnUnauthorized),
                ErrorCodes.Forbidden => (StatusCodes.Status403Forbidden, responses?.OnForbidden),
                ErrorCodes.NotFound => (StatusCodes.Status200OK, responses?.OnNotFound),
                ErrorCodes.PayloadTooLarge => (StatusCodes.Status413PayloadTooLarge, null),
                ErrorCodes.UnsupportedMediaType => (StatusCodes.Status415UnsupportedMediaType, null),
                ErrorCodes.Internal => (StatusCodes.Status200OK, responses?.OnError),
                ErrorCodes.UpdateRequired => (StatusCodes.Status200OK, responses?.OnUpdateRequired),
                _ => (StatusCodes.Status200OK, null),
            };

            if (hook is not null)
            {
                var replaced = await hook(new XamlRResponseContext(http, user, screenId ?? error.ScreenId, clientEvent, services, error, messages)).ConfigureAwait(false);
                if (replaced is not null)
                {
                    return (status, replaced);
                }
            }

            // Counterpart of a cookie LoginPath: navigate to the login screen, unless the login screen itself was refused.
            if (error.Code == ErrorCodes.Unauthorized
                && options?.LoginScreen is { Length: > 0 } login
                && !string.Equals(screenId ?? error.ScreenId, login, StringComparison.Ordinal)
                && !messages.OfType<Navigate>().Any())
            {
                messages = [.. messages, ViewCompiler.CreateNavigate(login, null, NavigateMode.Replace)];
            }

            return (status, messages);
        }
    }

    /// <summary>
    /// Responds to endpoint policy failures (<c>MapXamlR(...).RequireAuthorization()</c>) on protocol paths (everything under
    /// the XamlR prefix except the hub and <c>admin/</c>) with 401/403 and a <c>ServerMessage[]</c> body, after applying the
    /// response hooks, instead of a challenge or redirect. Everything else (successful authorization, other paths, the hub and
    /// the management API) goes to <paramref name="inner"/>: the application's handler if it was registered before
    /// <c>AddXamlR</c>, otherwise the ASP.NET Core default.
    /// </summary>
    /// <param name="options">XamlR options (path prefix).</param>
    /// <param name="inner">The handler that was registered before XamlR's, or the default one.</param>
    internal sealed class XamlRAuthorizationResultHandler(IOptions<XamlROptions> options, IAuthorizationMiddlewareResultHandler inner) : IAuthorizationMiddlewareResultHandler
    {
        /// <summary>The wrapped handler (for diagnostics and tests).</summary>
        public IAuthorizationMiddlewareResultHandler Inner { get; } = inner;

        public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
        {
            if (authorizeResult.Succeeded || !IsProtocolPath(context.Request.Path))
            {
                await Inner.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
                return;
            }

            var error = authorizeResult.Forbidden && context.User.Identity?.IsAuthenticated == true
                ? ViewCompiler.CreateError(ErrorCodes.Forbidden, "You are not allowed to use this application.")
                : ViewCompiler.CreateError(ErrorCodes.Unauthorized, "Authentication is required.");
            var (status, messages) = await ResponseMapper.MapAsync([error], context, context.User, context.RequestServices, null, null).ConfigureAwait(false);
            await HttpEndpoints.WriteAsync(context, status, messages).ConfigureAwait(false);
        }

        private bool IsProtocolPath(PathString path) =>
            path.StartsWithSegments(XamlRPaths.Normalize(options.Value.PathPrefix), out var rest)
            && !rest.StartsWithSegments("/admin")
            && !rest.StartsWithSegments("/" + XamlRConstants.HubPath);
    }
}
