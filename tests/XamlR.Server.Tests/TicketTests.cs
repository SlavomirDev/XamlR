using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Server.Internal;
using XamlR.Server.Tests.Screens;

namespace XamlR.Server.Tests
{
    /// <summary>XamlR Ticket: the protocol's cookie (<c>ui.SignIn</c> → <c>SetTicket</c> → <c>XamlR-Ticket</c> → <c>HttpContext.User</c>).</summary>
    public sealed class TicketTests(SampleAppFactory factory) : IClassFixture<SampleAppFactory>
    {
        [Fact]
        public async Task An_anonymous_user_is_sent_to_the_login_screen_and_back_to_the_requested_screen()
        {
            using var client = factory.CreateTnClient();
            await client.HelloAsync();

            var denied = await client.ScreenAsync("checkout");
            Assert.Equal(HttpStatusCode.Unauthorized, client.LastStatus);
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(denied[0]).Code);
            var toLogin = Assert.IsType<Navigate>(denied[1]);
            Assert.Equal(("login", NavigateMode.Replace), (toLogin.ScreenId, toLogin.Mode));

            await client.ScreenAsync("login");
            var signedIn = await client.EventAsync("login", "auth.login", values: new { email = "ann@example.com", password = "demo" });
            Assert.IsType<SetTicket>(signedIn[0]);
            var back = Assert.IsType<Navigate>(signedIn[1]);
            Assert.Equal(("checkout", NavigateMode.Replace), (back.ScreenId, back.Mode));

            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("checkout")));
            Assert.Equal(HttpStatusCode.OK, client.LastStatus);
        }

        [Fact]
        public async Task The_ticket_signs_in_a_new_session_after_an_app_restart()
        {
            using var first = factory.CreateTnClient();
            await first.SignInToSampleAsync("restart@example.com");

            // A new app start: no session, only the stored ticket.
            using var restarted = factory.CreateTnClient();
            restarted.Ticket = first.Ticket;
            await restarted.HelloAsync(null, RenderMode.InteractiveClient);
            var profile = Assert.IsType<ShowScreen>(Assert.Single(await restarted.ScreenAsync("profile")));
            Assert.Equal("restart@example.com", profile.Values["user"].GetString());
        }

        [Fact]
        public async Task Signing_out_forgets_the_ticket_and_moves_to_a_fresh_anonymous_session()
        {
            using var client = factory.CreateTnClient();
            await client.HelloAsync(null, RenderMode.InteractiveClient);
            await client.SignInToSampleAsync();
            await client.ScreenAsync("profile");
            var signedInSession = client.SessionId;

            var batch = await client.EventAsync("profile", "auth.logout");
            var cleared = Assert.IsType<SetTicket>(batch[0]);
            Assert.Null(cleared.Ticket);
            Assert.NotNull(cleared.SessionId);
            Assert.NotEqual(signedInSession, cleared.SessionId);
            var toLogin = Assert.IsType<Navigate>(batch[1]);
            Assert.Equal(("login", NavigateMode.Root), (toLogin.ScreenId, toLogin.Mode));
            Assert.Null(client.Ticket);

            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>((await client.ScreenAsync("profile"))[0]).Code);

            // The signed-in session id is gone.
            using var replay = factory.CreateTnClient();
            replay.SessionId = signedInSession;
            Assert.Equal(ErrorCodes.SessionExpired, Assert.IsType<ErrorMessage>(Assert.Single(await replay.ScreenAsync("cart"))).Code);
        }

        [Fact]
        public async Task Queued_offline_actions_of_a_signed_in_session_are_not_replayed_for_somebody_else()
        {
            using var owner = factory.CreateTnClient();
            await owner.HelloAsync(null, RenderMode.InteractiveClient);
            await owner.SignInToSampleAsync("queue@example.com");

            // The session id without its ticket (another app or user): the queue is not replayed and the caller gets its own session.
            using var stranger = factory.CreateTnClient();
            stranger.SessionId = owner.SessionId;
            var (status, batch) = await stranger.PostAsync(XamlRConstants.ReplayPath, new ClientReplay
            {
                SessionId = owner.SessionId!,
                Events = [new QueuedEvent { EventId = "q1", ScreenId = "cart", Action = "cart.add", Parameter = "1" }],
            });

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(ErrorCodes.SessionExpired, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);
        }

        [Fact]
        public async Task A_forged_ticket_is_ignored_and_the_client_is_told_to_forget_it()
        {
            using var client = factory.CreateTnClient();
            client.Ticket = "not-a-ticket";
            var hello = await client.HelloAsync();

            var forget = Assert.IsType<SetTicket>(hello[0]);
            Assert.Null(forget.Ticket);
            Assert.Null(forget.SessionId);
            Assert.IsType<HelloAck>(hello[1]);
            Assert.Null(client.Ticket);
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>((await client.ScreenAsync("profile"))[0]).Code);
        }

        [Fact]
        public async Task A_ticket_is_renewed_after_half_of_its_lifetime_and_refused_after_it()
        {
            var clock = new ManualTimeProvider();
            await using var app = new SampleAppFactory
            {
                ConfigureServices = services => services.PostConfigure<XamlRTicketOptions>(XamlRTicketDefaults.AuthenticationScheme, o =>
                {
                    o.TimeProvider = clock;
                    o.ExpireTimeSpan = TimeSpan.FromDays(10);
                }),
            };
            using var client = app.CreateTnClient();
            await client.HelloAsync(null, RenderMode.InteractiveClient);
            await client.SignInToSampleAsync();
            var issued = client.Ticket;

            clock.Advance(TimeSpan.FromDays(6));
            var renewed = await client.ScreenAsync("profile");
            var ticket = Assert.IsType<SetTicket>(renewed[0]);
            Assert.NotNull(ticket.Ticket);
            Assert.NotEqual(issued, ticket.Ticket);
            Assert.Null(ticket.SessionId);
            Assert.IsType<ShowScreen>(renewed[1]);

            clock.Advance(TimeSpan.FromDays(11));
            var expired = await client.ScreenAsync("profile");
            Assert.Null(Assert.IsType<SetTicket>(expired[0]).Ticket);
            Assert.Equal(ErrorCodes.SessionExpired, Assert.IsType<ErrorMessage>(expired[1]).Code);
        }

        [Fact]
        public async Task A_hub_connection_opened_with_the_ticket_resumes_the_signed_in_session()
        {
            using var client = factory.CreateTnClient();
            await client.HelloAsync(null, RenderMode.InteractiveServer);
            await client.SignInToSampleAsync();
            await client.ScreenAsync("clock");

            var anonymous = factory.CreateHub();
            await anonymous.StartAsync();
            var refused = await anonymous.InvokeAsync(XamlRConstants.HubMethods.Resume, new Resume { SessionId = client.SessionId!, ScreenId = "clock" });
            Assert.False(Assert.IsType<ResumeAck>(refused[0]).Resumed);
            await anonymous.DisposeAsync();

            var hub = factory.CreateHub(client.Ticket);
            await hub.StartAsync();
            var resumed = await hub.InvokeAsync(XamlRConstants.HubMethods.Resume, new Resume { SessionId = client.SessionId!, ScreenId = "clock" });
            Assert.True(Assert.IsType<ResumeAck>(resumed[0]).Resumed);
            await hub.DisposeAsync();
        }

        [Fact]
        public async Task A_hub_connection_delivers_the_renewal_and_the_rejection_of_its_ticket()
        {
            var clock = new ManualTimeProvider();
            await using var app = new SampleAppFactory
            {
                ConfigureServices = services => services.PostConfigure<XamlRTicketOptions>(XamlRTicketDefaults.AuthenticationScheme, o =>
                {
                    o.TimeProvider = clock;
                    o.ExpireTimeSpan = TimeSpan.FromDays(10);
                }),
            };
            using var client = app.CreateTnClient();
            await client.HelloAsync(null, RenderMode.InteractiveServer);
            await client.SignInToSampleAsync();
            await client.ScreenAsync("clock");
            clock.Advance(TimeSpan.FromDays(6));

            var hub = app.CreateHub(client.Ticket);
            await hub.StartAsync();
            var resume = new Resume { SessionId = client.SessionId!, ScreenId = "clock" };
            var first = await hub.InvokeAsync(XamlRConstants.HubMethods.Resume, resume);
            var renewal = Assert.IsType<SetTicket>(first[0]);
            Assert.NotNull(renewal.Ticket);
            Assert.NotEqual(client.Ticket, renewal.Ticket);
            Assert.True(Assert.IsType<ResumeAck>(first[1]).Resumed);

            // Once per connection.
            Assert.IsType<ResumeAck>((await hub.InvokeAsync(XamlRConstants.HubMethods.Resume, resume))[0]);
            await hub.DisposeAsync();

            var forged = app.CreateHub("not-a-ticket");
            await forged.StartAsync();
            var hello = await forged.InvokeAsync(XamlRConstants.HubMethods.Hello, TnClient.DefaultHello(RenderMode.InteractiveServer));
            Assert.Null(Assert.IsType<SetTicket>(hello[0]).Ticket);
            Assert.IsType<HelloAck>(hello[1]);
            await forged.DisposeAsync();
        }
    }

    /// <summary>XamlR Ticket next to another default scheme, and the standard <c>HttpContext.SignInAsync</c>.</summary>
    public sealed class TicketWithOtherSchemesTests
    {
        private static Task<TestApp> StartAsync() =>
            TestApp.StartAsync(configure: services => services.AddAuthentication().AddXamlRTicket());

        [Fact]
        public async Task HttpContext_SignInAsync_issues_a_ticket_that_works_when_another_scheme_is_the_default()
        {
            await using var app = await StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync();
            Assert.Contains("nobody", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("ticket-login"))).Xaml, StringComparison.Ordinal);

            var batch = await client.EventAsync("ticket-login", "ticket.http");
            Assert.NotNull(Assert.IsType<SetTicket>(Assert.Single(batch)).Ticket);

            Assert.Contains("bob", Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("ticket-login"))).Xaml, StringComparison.Ordinal);
            Assert.IsType<ShowScreen>(Assert.Single(await client.ScreenAsync("profile")));
        }

        [Fact]
        public async Task Signing_in_without_the_ticket_scheme_is_a_server_error_not_a_silent_success()
        {
            await using var app = await TestApp.StartAsync();
            using var client = app.CreateClient();
            await client.HelloAsync();
            await client.ScreenAsync("ticket-login");

            var batch = await client.EventAsync("ticket-login", "ticket.ui");
            Assert.Equal(ErrorCodes.Internal, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);
            Assert.Null(client.Ticket);
        }

        [Fact]
        public async Task Renewal_keeps_the_lifetime_the_ticket_was_issued_with_and_respects_AllowRefresh()
        {
            var clock = new ManualTimeProvider();
            await using var app = await TestApp.StartAsync(configure: services => services.AddAuthentication().AddXamlRTicket(o => o.TimeProvider = clock));

            // A short sign-in ("not remembered", one hour) stays one hour when renewed instead of becoming ExpireTimeSpan.
            using var client = app.CreateClient();
            await client.HelloAsync();
            await client.ScreenAsync("ticket-login");
            var signedIn = Assert.IsType<SetTicket>((await client.EventAsync("ticket-login", "ticket.short"))[0]);
            AssertAbout(clock.GetUtcNow().AddHours(1), signedIn.ExpiresAt);

            clock.Advance(TimeSpan.FromMinutes(40));
            var renewed = Assert.IsType<SetTicket>((await client.ScreenAsync("ticket-login"))[0]);
            AssertAbout(clock.GetUtcNow().AddHours(1), renewed.ExpiresAt);

            // AllowRefresh = false: an absolute lifetime, never renewed.
            using var fixedLife = app.CreateClient();
            await fixedLife.HelloAsync();
            await fixedLife.ScreenAsync("ticket-login");
            await fixedLife.EventAsync("ticket-login", "ticket.fixed");
            clock.Advance(TimeSpan.FromDays(8));
            Assert.IsType<ShowScreen>(Assert.Single(await fixedLife.ScreenAsync("ticket-login")));
        }

        /// <summary>AuthenticationProperties keeps dates to the second.</summary>
        private static void AssertAbout(DateTimeOffset expected, DateTimeOffset? actual) =>
            Assert.InRange((expected - actual!.Value).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));

        [Fact]
        public async Task An_authenticated_principal_without_an_id_claim_gets_no_session()
        {
            await using var app = await StartAsync();
            using var client = app.CreateClient();
            client.Http.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, TestAuthHandler.NoIdUser);
            var (status, batch) = await client.PostAsync(XamlRConstants.HelloPath, TnClient.DefaultHello());
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(batch)).Code);
        }
    }

    /// <summary>Session ownership: sign-in only where the response can carry a ticket, and sessions stored with a legacy bare user id.</summary>
    public sealed class SessionOwnershipTests
    {
        private static ClaimsPrincipal User(string id) =>
            new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "test"));

        [Fact]
        public void Sign_in_is_refused_where_the_answer_cannot_carry_a_ticket()
        {
            var lease = new SessionLease(new SessionData { Id = "s" });
            Assert.Throws<InvalidOperationException>(() => lease.RequestAuthChange(new PendingAuthChange(User("bob"), null)));

            lease.AuthChangeAllowed = true;
            lease.RequestAuthChange(new PendingAuthChange(User("bob"), null));
            Assert.NotNull(lease.PendingAuth);
        }

        [Fact]
        public void A_session_stored_with_a_bare_user_id_is_accepted_once_and_upgraded()
        {
            var session = new SessionData { Id = "s", UserKey = "bob" };
            Assert.Equal(SessionUserCheck.Ok, SessionManager.CheckUser(session, User("bob")));
            Assert.Equal(SessionManager.GetUserKey(User("bob")), session.UserKey);

            Assert.Equal(SessionUserCheck.Expired, SessionManager.CheckUser(new SessionData { Id = "t", UserKey = "bob" }, User("eve")));
        }

        [Fact]
        public void A_user_id_shaped_like_a_new_key_does_not_match_another_users_session()
        {
            var session = new SessionData { Id = "s", UserKey = SessionManager.GetUserKey(User("bob")) };
            Assert.Equal(SessionUserCheck.Expired, SessionManager.CheckUser(session, User(session.UserKey!)));
        }
    }
}

namespace XamlR.Server.Tests.Screens
{
    [Screen("ticket-login")]
    public sealed class TicketLoginScreen(IHttpContextAccessor http, Microsoft.Extensions.Options.IOptionsMonitor<XamlRTicketOptions> tickets) : Screen
    {
        private DateTimeOffset Now => (tickets.Get(XamlRTicketDefaults.AuthenticationScheme).TimeProvider ?? TimeProvider.System).GetUtcNow();

        private static ClaimsPrincipal Person(string id) =>
            new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Name, id)], "password"));

        [OnAction("ticket.short")]
        public Task Short(IUiResponder ui) => ui.SignIn(Person("dave"), new AuthenticationProperties { ExpiresUtc = Now.AddHours(1) });

        [OnAction("ticket.fixed")]
        public Task Fixed(IUiResponder ui) => ui.SignIn(Person("erin"), new AuthenticationProperties { AllowRefresh = false });

        public override Task<ScreenView> RenderAsync(ScreenContext ctx) => Task.FromResult(Views.Text("who: " + (ctx.User.Identity?.Name ?? "nobody")));

        [OnAction("ticket.http")]
        public Task ViaHttpContext() => http.HttpContext!.SignInAsync(
            XamlRTicketDefaults.AuthenticationScheme,
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "bob"), new Claim(ClaimTypes.Name, "bob")], "password")));

        [OnAction("ticket.ui")]
        public Task ViaResponder(IUiResponder ui) => ui.SignIn("carol");
    }
}
