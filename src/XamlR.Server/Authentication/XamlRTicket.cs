using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Server;
using XamlR.Server.Internal;

namespace XamlR.Server
{
    /// <summary>Default values of the XamlR Ticket authentication scheme.</summary>
    public static class XamlRTicketDefaults
    {
        /// <summary>Scheme name used by <c>AddXamlRTicket()</c>: <c>XamlRTicket</c>.</summary>
        public const string AuthenticationScheme = "XamlRTicket";

        /// <summary>Request header that carries the ticket (<see cref="XamlRConstants.TicketHeader"/>).</summary>
        public const string HeaderName = XamlRConstants.TicketHeader;
    }

    /// <summary>
    /// Options of the XamlR Ticket scheme, the XamlR counterpart of cookie authentication. The server issues an encrypted, signed
    /// <see cref="AuthenticationTicket"/> when a handler calls <c>ui.SignIn(...)</c> (or <c>HttpContext.SignInAsync</c>); the client keeps
    /// it in secure storage and sends it in the <c>XamlR-Ticket</c> header; the scheme turns it back into <c>HttpContext.User</c>, so
    /// <c>[Authorize]</c>, policies and roles work as usual.
    /// </summary>
    public class XamlRTicketOptions : AuthenticationSchemeOptions
    {
        /// <summary>Creates the options.</summary>
        public XamlRTicketOptions() => Events = new XamlRTicketEvents();

        /// <summary>How long a ticket is valid after it was issued (or renewed). Default 14 days, like cookie authentication.</summary>
        public TimeSpan ExpireTimeSpan { get; set; } = TimeSpan.FromDays(14);

        /// <summary>
        /// When <see langword="true"/> (default), a ticket used after half of its lifetime is renewed: the response carries a new
        /// <c>SetTicket</c>, so an active user stays signed in.
        /// </summary>
        public bool SlidingExpiration { get; set; } = true;

        /// <summary>
        /// Data protection used for the default <see cref="TicketDataFormat"/>. Default: the application's provider. With several
        /// server nodes, share the key ring (<c>AddDataProtection().PersistKeysTo…()</c>), as for cookies.
        /// </summary>
        public IDataProtectionProvider? DataProtectionProvider { get; set; }

        /// <summary>Protects and unprotects tickets. Default: a <see cref="Microsoft.AspNetCore.Authentication.TicketDataFormat"/> over <see cref="DataProtectionProvider"/>.</summary>
        public ISecureDataFormat<AuthenticationTicket>? TicketDataFormat { get; set; }

        /// <summary>Hooks, e.g. <see cref="XamlRTicketEvents.OnValidatePrincipal"/> to revoke tickets (a changed password, a disabled user).</summary>
        public new XamlRTicketEvents Events
        {
            get => (XamlRTicketEvents)base.Events!;
            set => base.Events = value;
        }
    }

    /// <summary>Events of the XamlR Ticket scheme.</summary>
    public class XamlRTicketEvents
    {
        /// <summary>
        /// Called for every request that carries a valid, unexpired ticket. Call <see cref="XamlRTicketValidatePrincipalContext.RejectPrincipal"/>
        /// to refuse it (the client is told to forget it), <see cref="XamlRTicketValidatePrincipalContext.ReplacePrincipal"/> to refresh its
        /// claims, and set <see cref="XamlRTicketValidatePrincipalContext.ShouldRenew"/> to issue a new ticket with them.
        /// </summary>
        public Func<XamlRTicketValidatePrincipalContext, Task> OnValidatePrincipal { get; set; } = _ => Task.CompletedTask;

        /// <summary>Invokes <see cref="OnValidatePrincipal"/>.</summary>
        /// <param name="context">The context.</param>
        public virtual Task ValidatePrincipal(XamlRTicketValidatePrincipalContext context) => OnValidatePrincipal(context);
    }

    /// <summary>Context of <see cref="XamlRTicketEvents.OnValidatePrincipal"/>.</summary>
    public class XamlRTicketValidatePrincipalContext : PrincipalContext<XamlRTicketOptions>
    {
        /// <summary>Creates the context.</summary>
        /// <param name="context">The request.</param>
        /// <param name="scheme">The scheme.</param>
        /// <param name="options">The scheme options.</param>
        /// <param name="ticket">The ticket read from the request.</param>
        public XamlRTicketValidatePrincipalContext(HttpContext context, AuthenticationScheme scheme, XamlRTicketOptions options, AuthenticationTicket ticket)
            : base(context, scheme, options, ticket?.Properties)
        {
            ArgumentNullException.ThrowIfNull(ticket);
            Principal = ticket.Principal;
        }

        /// <summary>When <see langword="true"/>, a new ticket is issued for <see cref="PrincipalContext{TOptions}.Principal"/> in this response.</summary>
        public bool ShouldRenew { get; set; }

        /// <summary>Uses <paramref name="principal"/> for this request (combine with <see cref="ShouldRenew"/> to store it in the ticket).</summary>
        /// <param name="principal">The new principal.</param>
        public void ReplacePrincipal(ClaimsPrincipal principal) => Principal = principal;

        /// <summary>Refuses the ticket: the request is anonymous and the client is told to forget the ticket.</summary>
        public void RejectPrincipal() => Principal = null;
    }

    /// <summary>
    /// The XamlR Ticket authentication handler: reads <c>XamlR-Ticket</c>, checks expiry and <see cref="XamlRTicketEvents"/>, renews
    /// it (sliding expiration) and implements <see cref="IAuthenticationSignInHandler"/> so <c>HttpContext.SignInAsync(XamlRTicketDefaults.AuthenticationScheme, user)</c>
    /// inside a XamlR action works like <c>ui.SignIn(user)</c>.
    /// </summary>
    public class XamlRTicketHandler : SignInAuthenticationHandler<XamlRTicketOptions>
    {
        /// <summary>Maximum accepted ticket length, in characters of header text.</summary>
        public const int MaxTicketLength = 16 * 1024;

        /// <summary><c>HttpContext.Items</c> key of a <see cref="SetTicket"/> the response must carry (renewal or rejection).</summary>
        internal const string OutgoingItemKey = "XamlR.Ticket.Outgoing";

        /// <summary>Creates the handler. Used by the authentication system.</summary>
        /// <param name="options">Options monitor.</param>
        /// <param name="logger">Logger factory.</param>
        /// <param name="encoder">URL encoder.</param>
        public XamlRTicketHandler(IOptionsMonitor<XamlRTicketOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        /// <summary>The scheme events.</summary>
        protected new XamlRTicketEvents Events
        {
            get => (XamlRTicketEvents)base.Events!;
            set => base.Events = value;
        }

        /// <inheritdoc />
        protected override Task<object> CreateEventsAsync() => Task.FromResult<object>(new XamlRTicketEvents());

        /// <inheritdoc />
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var raw = Request.Headers[XamlRTicketDefaults.HeaderName].ToString();
            if (raw.Length == 0)
            {
                return AuthenticateResult.NoResult();
            }

            var ticket = raw.Length <= MaxTicketLength ? Options.TicketDataFormat!.Unprotect(raw) : null;
            if (ticket is null)
            {
                return Reject("The XamlR ticket is invalid.");
            }

            var now = Now;
            if (ticket.Properties.ExpiresUtc is not { } expires || expires <= now)
            {
                return Reject("The XamlR ticket has expired.");
            }

            var context = new XamlRTicketValidatePrincipalContext(Context, Scheme, Options, ticket);
            await Events.ValidatePrincipal(context).ConfigureAwait(false);
            if (context.Principal is not { } principal)
            {
                return Reject("The XamlR ticket was rejected.");
            }

            if (context.ShouldRenew || ShouldSlide(Options, ticket.Properties, now))
            {
                Context.Items[OutgoingItemKey] = Renew(Options, principal, context.Properties, Scheme.Name, now);
            }

            return AuthenticateResult.Success(new AuthenticationTicket(principal, context.Properties, Scheme.Name));
        }

        /// <inheritdoc />
        protected override Task HandleSignInAsync(ClaimsPrincipal user, AuthenticationProperties? properties)
        {
            ArgumentNullException.ThrowIfNull(user);
            CurrentLease().RequestAuthChange(new PendingAuthChange(user, properties));
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        protected override Task HandleSignOutAsync(AuthenticationProperties? properties)
        {
            CurrentLease().RequestAuthChange(new PendingAuthChange(null, properties));
            return Task.CompletedTask;
        }

        private DateTimeOffset Now => (Options.TimeProvider ?? TimeProvider.System).GetUtcNow();

        private SessionLease CurrentLease() =>
            Context.RequestServices.GetService<SessionManager>()?.Current
            ?? throw new InvalidOperationException(
                "XamlR tickets are issued inside XamlR handlers (MapXamlRAction, [OnAction], RenderAsync): use ui.SignIn(...) or call HttpContext.SignInAsync there.");

        private AuthenticateResult Reject(string reason)
        {
            // Like a cookie handler deleting an invalid cookie: tell the client to forget the ticket so it stops sending it.
            Context.Items[OutgoingItemKey] = new SetTicket();
            return AuthenticateResult.Fail(reason);
        }

        /// <summary>Whether sliding expiration applies: it is enabled, the ticket does not opt out (<c>AllowRefresh = false</c>) and more than half of its lifetime has elapsed.</summary>
        internal static bool ShouldSlide(XamlRTicketOptions options, AuthenticationProperties properties, DateTimeOffset now) =>
            options.SlidingExpiration && properties.AllowRefresh != false
            && properties.IssuedUtc is { } issued && properties.ExpiresUtc is { } expires && now - issued > expires - now;

        /// <summary>
        /// Creates a renewed ticket with the same properties (persistence, items, refresh policy) and the lifetime it was issued with,
        /// so a short sign-in (explicit <c>ExpiresUtc</c>) stays short instead of growing to <see cref="XamlRTicketOptions.ExpireTimeSpan"/>.
        /// </summary>
        internal static SetTicket Renew(XamlRTicketOptions options, ClaimsPrincipal principal, AuthenticationProperties properties, string scheme, DateTimeOffset now)
        {
            var props = properties.Clone();
            var lifetime = props.IssuedUtc is { } issued && props.ExpiresUtc is { } expires && expires > issued ? expires - issued : options.ExpireTimeSpan;
            props.ExpiresUtc = now + lifetime;
            var (ticket, expiresAt) = XamlRTicketIssuer.Protect(options, principal, props, scheme, now);
            return new SetTicket { Ticket = ticket, ExpiresAt = expiresAt };
        }
    }
}

namespace XamlR.Server.Internal
{
    /// <summary>Sets the default <see cref="XamlRTicketOptions.TicketDataFormat"/> from data protection.</summary>
    internal sealed class PostConfigureXamlRTicketOptions(IDataProtectionProvider dataProtection) : IPostConfigureOptions<XamlRTicketOptions>
    {
        public void PostConfigure(string? name, XamlRTicketOptions options)
        {
            options.DataProtectionProvider ??= dataProtection;
            options.TicketDataFormat ??= new TicketDataFormat(
                options.DataProtectionProvider.CreateProtector("XamlR.Ticket", name ?? XamlRTicketDefaults.AuthenticationScheme, "v1"));
        }
    }

    /// <summary>Issues tickets for <c>ui.SignIn</c>: finds the XamlR Ticket scheme and protects a ticket with its options.</summary>
    internal sealed class XamlRTicketIssuer(IServiceProvider services, IOptionsMonitor<XamlRTicketOptions> options, TimeProvider time)
    {
        private string? _scheme;

        /// <summary>Name of the registered XamlR Ticket scheme, or <see langword="null"/> when <c>AddXamlRTicket()</c> was not called.</summary>
        public async Task<string?> FindSchemeAsync()
        {
            if (_scheme is not null)
            {
                return _scheme;
            }

            if (services.GetService<IAuthenticationSchemeProvider>() is not { } provider)
            {
                return null;
            }

            var schemes = await provider.GetAllSchemesAsync().ConfigureAwait(false);
            _scheme = schemes.FirstOrDefault(s => s.HandlerType == typeof(XamlRTicketHandler) || s.HandlerType.IsSubclassOf(typeof(XamlRTicketHandler)))?.Name;
            return _scheme;
        }

        public async Task<(string Ticket, DateTimeOffset ExpiresAt)> IssueAsync(ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            var scheme = await FindSchemeAsync().ConfigureAwait(false)
                ?? throw new InvalidOperationException("Signing in needs the XamlR Ticket scheme: builder.Services.AddAuthentication().AddXamlRTicket().");
            var o = options.Get(scheme);
            return Protect(o, principal, properties, scheme, (o.TimeProvider ?? time).GetUtcNow());
        }

        /// <summary>
        /// Returns the <see cref="SetTicket"/> a hub connection still owes the client for the ticket it was opened with, at most once per
        /// connection: an empty rejection when that ticket is invalid or expired, a renewal once it is past half of its lifetime, otherwise
        /// <see langword="null"/>. The ticket is unprotected once and cached in the connection's <paramref name="items"/>.
        /// </summary>
        /// <param name="items">The connection's items (<c>HubCallerContext.Items</c>).</param>
        /// <param name="raw">The <c>XamlR-Ticket</c> header of the connect request.</param>
        /// <param name="user">The connection's user.</param>
        /// <param name="scheme">The XamlR Ticket scheme.</param>
        public SetTicket? ForConnection(IDictionary<object, object?> items, string? raw, ClaimsPrincipal user, string scheme)
        {
            var o = options.Get(scheme);
            var now = (o.TimeProvider ?? time).GetUtcNow();
            if (!items.TryGetValue(ConnectionItemKey, out var value) || value is not ConnectionTicket state)
            {
                state = new ConnectionTicket();
                items[ConnectionItemKey] = state;
                if (string.IsNullOrEmpty(raw))
                {
                    state.Done = true;
                    return null;
                }

                var ticket = raw.Length <= XamlRTicketHandler.MaxTicketLength ? o.TicketDataFormat?.Unprotect(raw) : null;
                if (ticket?.Properties.ExpiresUtc is not { } expires || expires <= now)
                {
                    state.Done = true;
                    return new SetTicket();
                }

                state.Ticket = ticket;
            }

            if (state.Done || state.Ticket is not { } opened || !XamlRTicketHandler.ShouldSlide(o, opened.Properties, now))
            {
                return null;
            }

            state.Done = true;

            // Renew only for the user the connection was authenticated as; the validation event may have rejected or replaced the principal.
            var key = SessionManager.GetUserKey(user);
            return key is not null && string.Equals(key, SessionManager.GetUserKey(opened.Principal), StringComparison.Ordinal)
                ? XamlRTicketHandler.Renew(o, user, opened.Properties, scheme, now)
                : null;
        }

        private const string ConnectionItemKey = "XamlR.Ticket.Connection";

        private sealed class ConnectionTicket
        {
            public AuthenticationTicket? Ticket { get; set; }

            public bool Done { get; set; }
        }

        public static (string Ticket, DateTimeOffset ExpiresAt) Protect(XamlRTicketOptions options, ClaimsPrincipal principal, AuthenticationProperties? properties, string scheme, DateTimeOffset now)
        {
            var format = options.TicketDataFormat ?? throw new InvalidOperationException("XamlRTicketOptions.TicketDataFormat is not configured.");
            var props = properties?.Clone() ?? new AuthenticationProperties();
            props.IssuedUtc = now;
            props.ExpiresUtc = properties?.ExpiresUtc is { } explicitExpiry && explicitExpiry > now ? explicitExpiry : now + options.ExpireTimeSpan;
            return (format.Protect(new AuthenticationTicket(principal, props, scheme)), props.ExpiresUtc.Value);
        }
    }

    /// <summary>Lets the hub read the expiry of the ticket the connection was opened with (<c>CloseOnAuthenticationExpiration</c>).</summary>
    internal sealed class XamlRAuthenticateResultFeature(AuthenticateResult result) : Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature
    {
        public AuthenticateResult? AuthenticateResult { get; set; } = result;
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registers the XamlR Ticket authentication scheme.</summary>
    public static class XamlRTicketAuthenticationExtensions
    {
        /// <summary>
        /// Adds the XamlR Ticket scheme (<see cref="XamlRTicketDefaults.AuthenticationScheme"/>), the XamlR counterpart of
        /// <c>AddCookie()</c>/<c>AddJwtBearer()</c>:
        /// <code>
        /// builder.Services.AddAuthentication(XamlRTicketDefaults.AuthenticationScheme).AddXamlRTicket();
        /// app.MapXamlRAction("auth.login", async (string email, string password, IUsers users, IUiResponder ui) =&gt;
        /// {
        ///     if (await users.CheckAsync(email, password) is not { } user) { await ui.Update("error", "Wrong email or password"); return; }
        ///     await ui.SignIn(user.Id, user.Name);
        ///     await ui.ReturnToRequested("home");
        /// });
        /// </code>
        /// </summary>
        /// <param name="builder">The authentication builder.</param>
        /// <param name="configure">Optional options (lifetime, sliding expiration, events).</param>
        public static AuthenticationBuilder AddXamlRTicket(this AuthenticationBuilder builder, Action<XamlRTicketOptions>? configure = null) =>
            builder.AddXamlRTicket(XamlRTicketDefaults.AuthenticationScheme, configure);

        /// <summary>Adds the XamlR Ticket scheme under a custom name (see <see cref="AddXamlRTicket(AuthenticationBuilder, Action{XamlRTicketOptions}?)"/>).</summary>
        /// <param name="builder">The authentication builder.</param>
        /// <param name="authenticationScheme">Scheme name.</param>
        /// <param name="configure">Optional options.</param>
        public static AuthenticationBuilder AddXamlRTicket(this AuthenticationBuilder builder, string authenticationScheme, Action<XamlRTicketOptions>? configure)
        {
            ArgumentNullException.ThrowIfNull(builder);
            builder.Services.AddDataProtection();
            builder.Services.TryAddSingleton(TimeProvider.System);
            builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<XamlRTicketOptions>, PostConfigureXamlRTicketOptions>());
            builder.Services.TryAddSingleton<XamlRTicketIssuer>();
            return builder.AddScheme<XamlRTicketOptions, XamlRTicketHandler>(authenticationScheme, "XamlR Ticket", configure);
        }
    }
}
