using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Actions;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Tests;

/// <summary>HTTP 401/403 handling, data.load / data.append and the root screen (ARCHITECTURE §12–§14).</summary>
public class AuthDataRootTests
{
    // ----- HTTP 401 refresh and retry, 403 -----

    [Fact]
    public async Task Http_401_refreshes_the_token_and_retries_the_same_event_once()
    {
        var tokens = 0;
        var bodies = new List<string>();
        var authHeaders = new List<string?>();
        var (transport, incoming) = CreateTransport(
            async request =>
            {
                bodies.Add(await request.Content!.ReadAsStringAsync());
                authHeaders.Add(request.Headers.Authorization?.Parameter);
                return bodies.Count == 1
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = Batch(new ErrorMessage { Code = ErrorCodes.Unauthorized }) }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = Batch(new UpdateValues { ScreenId = "s", Rev = 1 }) };
            },
            () => Task.FromResult<string?>("token" + ++tokens));

        await transport.SendAsync(new ClientEvent { Action = "a", EventId = "e1" }, CancellationToken.None);

        Assert.Equal(2, bodies.Count);
        Assert.Equal(bodies[0], bodies[1]);
        Assert.Contains("\"eventId\":\"e1\"", bodies[1], StringComparison.Ordinal);
        Assert.Equal(["token1", "token2"], authHeaders);
        Assert.True(incoming.Reader.TryRead(out var payload));
        Assert.IsType<UpdateValues>(Assert.Single(ProtocolSerializer.DeserializeBatch(payload!)));
        Assert.False(incoming.Reader.TryRead(out _));
    }

    [Fact]
    public async Task A_second_401_delivers_the_server_answer_once_without_more_retries()
    {
        var calls = 0;
        var (transport, incoming) = CreateTransport(
            _ =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = Batch(new ErrorMessage { Code = ErrorCodes.Unauthorized, Message = "Sign in" }, new Navigate { ScreenId = "login", Mode = NavigateMode.Root }),
                });
            },
            () => Task.FromResult<string?>("token"));

        await transport.RequestScreenAsync("cart", null, templateCacheMiss: false, CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.True(incoming.Reader.TryRead(out var payload));
        var messages = ProtocolSerializer.DeserializeBatch(payload!);
        Assert.IsType<ErrorMessage>(messages[0]);
        Assert.IsType<Navigate>(messages[1]);
        Assert.False(incoming.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Bodyless_401_and_403_become_error_messages()
    {
        var (unauthorized, incoming401) = CreateTransport(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        await unauthorized.RequestScreenAsync("cart", null, false, CancellationToken.None);
        Assert.True(incoming401.Reader.TryRead(out var p401));
        Assert.Equal(ErrorCodes.Unauthorized, Assert.IsType<ErrorMessage>(Assert.Single(ProtocolSerializer.DeserializeBatch(p401!))).Code);

        var calls = 0;
        var (forbidden, incoming403) = CreateTransport(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        });
        await forbidden.RequestScreenAsync("cart", null, false, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.True(incoming403.Reader.TryRead(out var p403));
        Assert.Equal(ErrorCodes.Forbidden, Assert.IsType<ErrorMessage>(Assert.Single(ProtocolSerializer.DeserializeBatch(p403!))).Code);
    }

    [Fact]
    public async Task An_unauthorized_error_in_a_200_batch_is_retried_too()
    {
        var calls = 0;
        var (transport, incoming) = CreateTransport(
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = ++calls == 1 ? Batch(new ErrorMessage { Code = ErrorCodes.Unauthorized }) : Batch(new Back()),
            }),
            () => Task.FromResult<string?>("token"));

        await transport.RequestScreenAsync("cart", null, false, CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.True(incoming.Reader.TryRead(out var payload));
        Assert.IsType<Back>(Assert.Single(ProtocolSerializer.DeserializeBatch(payload!)));
    }

    [Fact]
    public async Task Without_a_token_provider_401_is_not_retried()
    {
        // A retry cannot succeed: the server replaces XamlR Tickets (SetTicket); the app does not refresh them.
        var calls = 0;
        var (transport, incoming) = CreateTransport(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = Batch(new ErrorMessage { Code = ErrorCodes.Unauthorized }) });
        });

        await transport.RequestScreenAsync("cart", null, false, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.True(incoming.Reader.TryRead(out _));
    }

    [Fact]
    public async Task The_stored_ticket_travels_in_its_header_until_it_is_cleared()
    {
        var store = new InMemoryTicketStore();
        await store.SaveAsync("from-last-run");
        var tickets = new XamlRTicketHolder(store, NullLogger<XamlRTicketHolder>.Instance);
        var headers = new List<string?>();
        var options = new XamlRClientOptions
        {
            BaseAddress = new Uri("https://bff.example.com"),
            HttpMessageHandlerFactory = () => new LambdaHandler(request =>
            {
                headers.Add(request.Headers.TryGetValues(XamlRConstants.TicketHeader, out var values) ? values.Single() : null);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Batch(new Back()) });
            }),
        };
        var transport = new HttpTransport(options, new XamlRSession(), new IncomingChannel(), new ServiceCollection().BuildServiceProvider(), NullLogger<HttpTransport>.Instance, tickets);

        await transport.RequestScreenAsync("cart", null, false, CancellationToken.None);
        await tickets.SetAsync("renewed");
        await transport.RequestScreenAsync("cart", null, false, CancellationToken.None);
        await tickets.SetAsync(null);
        await transport.RequestScreenAsync("cart", null, false, CancellationToken.None);

        Assert.Equal(["from-last-run", "renewed", null], headers);
        Assert.Null(await store.LoadAsync());
    }

    [Fact]
    public async Task Unauthorized_raises_the_event_applies_the_rest_of_the_batch_and_shows_nothing_else()
    {
        await using var harness = new HostHarness();
        var client = new XamlRClient(harness.Host);
        XamlRAuthEventArgs? raised = null;
        client.Unauthorized += (_, e) => raised = e;
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, UiHostTests.Show("cart", 1));

        await harness.ApplyAsync(new ErrorMessage { Code = ErrorCodes.Unauthorized, Message = "Session ended", EventId = "e1" }, new Navigate { ScreenId = "login", Mode = NavigateMode.Root });

        Assert.Equal("Session ended", raised?.Message);
        Assert.Equal("cart", raised?.ScreenId);
        Assert.Equal(["root:login:"], harness.Navigator.Calls);
        Assert.Null(harness.Host.CurrentViewModel!.Values[UiHost.ErrorValueKey]);
    }

    [Fact]
    public async Task Forbidden_raises_the_event_and_shows_the_error_for_a_screen_load()
    {
        await using var harness = new HostHarness();
        var client = new XamlRClient(harness.Host);
        XamlRAuthEventArgs? raised = null;
        client.Forbidden += (_, e) => raised = e;
        harness.Http.OnScreen = (id, _) => [new ErrorMessage { Code = ErrorCodes.Forbidden, Message = "Admins only", ScreenId = id }];
        var surface = new FakeSurface("admin");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.Error is not null);

        Assert.Equal(ErrorCodes.Forbidden, raised?.Code);
        Assert.Equal("admin", raised?.ScreenId);
        Assert.Single(harness.Http.ScreenRequests);
    }

    // ----- data.load / data.append -----

    [Fact]
    public async Task Data_load_replaces_the_value_with_parameters_from_the_action()
    {
        await using var harness = new HostHarness();
        await ShowCatalogAsync(harness, RenderMode.InteractiveClient);
        harness.Http.OnData = (_, key, p) => [Data(key, new List<object?> { "c", "d" })];

        var outcome = await harness.Host.InvokeActionAsync("data.load", "videos?page=2&q=cats%20%26%20dogs");

        Assert.Equal(ActionOutcome.Handled, outcome);
        var request = Assert.Single(harness.Http.DataRequests);
        Assert.Equal(("catalog", "videos"), (request.ScreenId, request.Key));
        Assert.Equal("2", request.Parameters["page"]);
        Assert.Equal("cats & dogs", request.Parameters["q"]);
        Assert.Equal(["c", "d"], (ValueList)harness.Host.CurrentViewModel!.Values["videos"]!);
        Assert.DoesNotContain(harness.Http.Sent, m => m is ClientEvent);
    }

    [Fact]
    public async Task Data_append_appends_to_the_existing_list_and_creates_it_when_absent()
    {
        await using var harness = new HostHarness();
        await ShowCatalogAsync(harness, RenderMode.Static);
        harness.Http.OnData = (_, key, _) => [Data(key, new List<object?> { "c" })];
        var values = harness.Host.CurrentViewModel!.Values;
        var list = (ValueList)values["videos"]!;
        var added = 0;
        var valueChanged = 0;
        list.CollectionChanged += (_, e) => added += e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add ? 1 : 0;
        values.ValueChanged += (_, e) => valueChanged += e.Key == "videos" ? 1 : 0;

        await harness.Host.InvokeActionAsync("data.append", "videos?page=2");
        Assert.Equal(["a", "b", "c"], (ValueList)values["videos"]!);
        Assert.Same(list, values["videos"]);
        Assert.Equal(1, added);
        Assert.Equal(1, valueChanged);

        values.Remove("videos");
        await harness.Host.InvokeActionAsync("data.append", "videos");
        Assert.Equal(["c"], (ValueList)values["videos"]!);
    }

    [Fact]
    public async Task Unknown_data_keys_are_refused_without_a_request_and_data_actions_are_never_events()
    {
        await using var harness = new HostHarness();
        await ShowCatalogAsync(harness, RenderMode.InteractiveClient);

        Assert.Equal(ActionOutcome.Failed, await harness.Host.InvokeActionAsync("data.load", "secrets"));
        Assert.Equal(ActionOutcome.Failed, await harness.Host.InvokeActionAsync("data.load", "bad.key"));
        Assert.Equal(ActionOutcome.Rejected, await harness.Host.InvokeActionAsync("data.delete", "videos"));

        Assert.Empty(harness.Http.DataRequests);
        Assert.DoesNotContain(harness.Http.Sent, m => m is ClientEvent);
        Assert.Contains("data.load", harness.Host.CreateHello().SupportedActions);
        Assert.Contains("data.append", harness.Host.CreateHello().SupportedActions);
    }

    [Fact]
    public async Task Data_errors_from_the_server_go_through_the_normal_error_handling()
    {
        await using var harness = new HostHarness();
        var client = new XamlRClient(harness.Host);
        XamlRAuthEventArgs? forbidden = null;
        client.Forbidden += (_, e) => forbidden = e;
        await ShowCatalogAsync(harness, RenderMode.InteractiveClient);
        harness.Http.OnData = (_, _, _) => [new ErrorMessage { Code = ErrorCodes.Forbidden, Message = "No", EventId = "x" }];

        await harness.Host.InvokeActionAsync("data.load", "videos");

        Assert.Equal(ErrorCodes.Forbidden, forbidden?.Code);
        Assert.Equal(["a", "b"], (ValueList)harness.Host.CurrentViewModel!.Values["videos"]!);
    }

    [Fact]
    public async Task Debounced_data_append_from_tx_action_sends_one_request()
    {
        await using var harness = new HostHarness();
        var show = UiHostTests.Show("catalog", 1,
            "<Button x:Name=\"more\" Text=\"More\" xr:Action.Name=\"data.append\" xr:Action.Parameter=\"videos?page=2\" xr:Action.Debounce=\"100\" />",
            RenderMode.InteractiveClient, new() { ["videos"] = new List<object?> { "a" } });
        show.DataSources.Add(new DataSourceRef { Key = "videos", Name = "videos.list" });
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, show);
        harness.Http.OnData = (_, key, _) => [Data(key, new List<object?> { "b" })];
        var more = (Button)harness.Host.Current!.FindByName("more")!;

        more.SendClicked();
        more.SendClicked();
        more.SendClicked();

        await Wait.UntilAsync(() => harness.Http.DataRequests.Count == 1);
        await Task.Delay(300);
        Assert.Single(harness.Http.DataRequests);
    }

    // ----- Root screen -----

    [Fact]
    public async Task A_surface_without_a_screen_id_shows_the_root_screen_from_hello()
    {
        await using var harness = new HostHarness();
        harness.Http.OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "s1", RootScreen = "login" }] : null;
        harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1)];
        var surface = new FakeSurface(string.Empty);
        surface.OnNavigate = s => _ = harness.Host.AttachAsync(s);

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        Assert.Equal("login", harness.Host.RootScreen);
        Assert.Equal("login", surface.ScreenId);
        Assert.Equal([("login", (string?)null)], harness.Http.ScreenRequests);
    }

    [Fact]
    public async Task An_explicit_screen_id_wins_over_the_root_screen()
    {
        await using var harness = new HostHarness();
        harness.Http.OnSend = m => m is ClientHello ? [new HelloAck { SessionId = "s1", RootScreen = "login" }] : null;
        harness.Http.OnScreen = (id, _) => [UiHostTests.Show(id, 1)];
        var surface = new FakeSurface("cart");

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.PresentCount == 1);

        Assert.Equal([("cart", (string?)null)], harness.Http.ScreenRequests);
    }

    [Fact]
    public async Task No_screen_id_and_no_root_screen_shows_the_error_view()
    {
        await using var harness = new HostHarness();
        var surface = new FakeSurface(string.Empty);

        await harness.Host.AttachAsync(surface);
        await Wait.UntilAsync(() => surface.Error is not null);

        Assert.Empty(harness.Http.ScreenRequests);
    }

    [Fact]
    public void XamlRPage_can_be_created_without_a_screen_id()
    {
        var page = new XamlRPage(new HostHarness().Host, string.Empty);
        Assert.True(string.IsNullOrEmpty(page.ScreenId));
        Assert.True(string.IsNullOrEmpty(new XamlRPage().ScreenId));
    }

    private static async Task ShowCatalogAsync(HostHarness harness, RenderMode mode)
    {
        var show = UiHostTests.Show("catalog", 1, mode: mode, values: new() { ["videos"] = new List<object?> { "a", "b" } });
        show.DataSources.Add(new DataSourceRef { Key = "videos", Name = "videos.list", Parameters = new() { ["page"] = "1", ["q"] = "" } });
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, show);
    }

    private static UpdateValues Data(string key, object value) => new()
    {
        ScreenId = "catalog",
        Rev = 5,
        Values = JsonValues.FromDictionary([new KeyValuePair<string, object?>(key, value)]),
    };

    private static StringContent Batch(params ServerMessage[] messages) => new(ProtocolSerializer.SerializeBatch(messages));

    private static (HttpTransport Transport, IncomingChannel Incoming) CreateTransport(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> respond, Func<Task<string?>>? token = null)
    {
        var options = new XamlRClientOptions
        {
            BaseAddress = new Uri("https://bff.example.com"),
            HttpMessageHandlerFactory = () => new LambdaHandler(respond),
        };
        if (token is not null)
        {
            options.AccessTokenProvider = _ => token();
        }

        var incoming = new IncomingChannel();
        return (new HttpTransport(options, new XamlRSession(), incoming, new ServiceCollection().BuildServiceProvider(), NullLogger<HttpTransport>.Instance), incoming);
    }

    private sealed class LambdaHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
