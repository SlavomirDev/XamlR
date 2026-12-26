using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Transport;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Tests;

public class TransportTests
{
    [Fact]
    public async Task Http_transport_posts_hello_and_writes_the_answer_to_incoming()
    {
        var handler = new RecordingHandler(_ => Ok(new HelloAck { SessionId = "abc" }));
        var (transport, session) = Create(handler, o => o.AccessTokenProvider = _ => Task.FromResult<string?>("tok"));

        await transport.SendAsync(new ClientHello { Platform = "Test" }, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://bff.example.com/app/_xamlr/hello", request.Uri);
        Assert.Equal(ProtocolVersion.Current, request.Headers[XamlRConstants.ProtocolHeader]);
        Assert.Equal("Bearer tok", request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey(XamlRConstants.SessionHeader));
        Assert.Contains("\"t\":\"hello\"", request.Body, StringComparison.Ordinal);

        Assert.True(transport.Incoming.TryRead(out var payload));
        Assert.IsType<HelloAck>(Assert.Single(ProtocolSerializer.DeserializeBatch(payload!)));
        Assert.Null(session.SessionId);
    }

    [Fact]
    public void A_large_body_has_the_time_a_slow_line_needs()
    {
        var usual = TimeSpan.FromSeconds(12);

        Assert.Equal(usual, HttpTransport.TimeFor(usual, null));
        Assert.Equal(TimeSpan.FromSeconds(12 + 32), HttpTransport.TimeFor(usual, 1024 * 1024));
    }

    [Fact]
    public async Task Http_transport_sends_the_session_header_and_escapes_screen_ids()
    {
        var handler = new RecordingHandler(_ => Ok(new ShowScreen { ScreenId = "orders/details" }));
        var (transport, session) = Create(handler);
        session.Start("sess-1");

        await transport.RequestScreenAsync("orders/details", "a b&c", false, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://bff.example.com/app/_xamlr/screen/orders/details?p=a%20b%26c", request.Uri);
        Assert.Equal("sess-1", request.Headers[XamlRConstants.SessionHeader]);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task Http_failures_become_transport_exceptions(HttpStatusCode status, bool transient)
    {
        var (transport, _) = Create(new RecordingHandler(_ => new HttpResponseMessage(status)));

        var ex = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(new ClientEvent { Action = "a" }, CancellationToken.None));

        Assert.Equal((int)status, ex.StatusCode);
        Assert.Equal(transient, ex.IsTransient);
    }

    [Fact]
    public async Task Rate_limited_answers_are_delivered_as_messages()
    {
        var (transport, _) = Create(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(ProtocolSerializer.SerializeBatch([new ErrorMessage { Code = ErrorCodes.RateLimited }])),
        }));

        await transport.SendAsync(new ClientEvent { Action = "a" }, CancellationToken.None);

        Assert.True(transport.Incoming.TryRead(out var payload));
        Assert.Equal(ErrorCodes.RateLimited, Assert.IsType<ErrorMessage>(Assert.Single(ProtocolSerializer.DeserializeBatch(payload!))).Code);
    }

    [Fact]
    public async Task Network_errors_are_transient_transport_exceptions()
    {
        var (transport, _) = Create(new RecordingHandler(_ => throw new HttpRequestException("offline")));
        var ex = await Assert.ThrowsAsync<TransportException>(() => transport.RequestScreenAsync("cart", null, false, CancellationToken.None));
        Assert.True(ex.IsTransient);
    }

    [Fact]
    public async Task Resume_cannot_be_sent_over_http()
    {
        var (transport, _) = Create(new RecordingHandler(_ => Ok()));
        await Assert.ThrowsAsync<NotSupportedException>(() => transport.SendAsync(new Resume(), CancellationToken.None));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../../b")]
    public void Screen_ids_with_dot_segments_are_refused(string id)
    {
        Assert.Throws<ArgumentException>(() => HttpTransport.EscapeScreenId(id));
    }

    [Fact]
    public void Plain_http_requires_RequireHttps_off()
    {
        var options = new XamlRClientOptions { BaseAddress = new Uri("http://10.0.2.2:5080") };
        Assert.Throws<InvalidOperationException>(() => options.Validate(false, false));

        Assert.True(new XamlRClientOptions().RequireHttps);
        options.RequireHttps = false;
        options.Validate(false, false);

        Assert.Throws<InvalidOperationException>(() => new XamlRClientOptions { BaseAddress = new Uri("ftp://x") }.Validate(false, false));
        Assert.Throws<InvalidOperationException>(() => new XamlRClientOptions().Validate(false, false));
    }

    [Fact]
    public void Interactive_default_render_modes_require_the_feature()
    {
        var options = new XamlRClientOptions { BaseAddress = new Uri("https://x"), DefaultRenderMode = RenderMode.InteractiveServer };
        Assert.Throws<InvalidOperationException>(() => options.Validate(false, true));
        options.Validate(true, false);
    }

    [Fact]
    public void Endpoints_are_built_from_base_address_and_prefix()
    {
        Assert.Equal("https://h/_xamlr/hub", new XamlRClientOptions { BaseAddress = new Uri("https://h") }.BuildEndpoint("hub").AbsoluteUri);
        Assert.Equal("https://h/bff/api/hello", new XamlRClientOptions { BaseAddress = new Uri("https://h/bff/"), PathPrefix = "/api/" }.BuildEndpoint("hello").AbsoluteUri);
    }

    [Fact]
    public void SignalR_transport_is_registered_only_with_AddInteractiveServer()
    {
        var services = new ServiceCollection();
        services.AddXamlRClient(o => o.BaseAddress = new Uri("https://x"));
        using (var provider = services.BuildServiceProvider())
        {
            Assert.Null(provider.GetService<SignalRTransport>());
            Assert.DoesNotContain(RenderMode.InteractiveServer, provider.GetRequiredService<Rendering.UiHost>().CreateHello().SupportedRenderModes);
        }

        var interactive = new ServiceCollection();
        interactive.AddXamlRClient(o => o.BaseAddress = new Uri("https://x")).AddInteractiveServer().AddInteractiveClient();
        using var provider2 = interactive.BuildServiceProvider();
        Assert.NotNull(provider2.GetService<SignalRTransport>());
        var hello = provider2.GetRequiredService<Rendering.UiHost>().CreateHello();
        Assert.Equal([RenderMode.Static, RenderMode.InteractiveClient, RenderMode.InteractiveServer], hello.SupportedRenderModes);
        Assert.Contains("local.set", hello.SupportedActions);
    }

    [Fact]
    public async Task SignalR_transport_reports_not_connected_before_start()
    {
        var transport = new SignalRTransport(
            new XamlRClientOptions { BaseAddress = new Uri("https://x") }, new IncomingChannel(), new ServiceCollection().BuildServiceProvider(), NullLogger<SignalRTransport>.Instance);

        Assert.False(transport.IsConnected);
        Assert.False(transport.CanRequestScreens);
        await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(new ClientEvent(), CancellationToken.None));
        await transport.DisposeAsync();
    }

    private static (HttpTransport Transport, XamlRSession Session) Create(RecordingHandler handler, Action<XamlRClientOptions>? configure = null)
    {
        var options = new XamlRClientOptions { BaseAddress = new Uri("https://bff.example.com/app"), HttpMessageHandlerFactory = () => handler };
        configure?.Invoke(options);
        var session = new XamlRSession();
        var transport = new HttpTransport(options, session, new IncomingChannel(), new ServiceCollection().BuildServiceProvider(), NullLogger<HttpTransport>.Instance);
        return (transport, session);
    }

    private static HttpResponseMessage Ok(params ServerMessage[] messages) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(ProtocolSerializer.SerializeBatch(messages)),
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri, Dictionary<string, string> Headers, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, headers, body));
            return respond(request);
        }
    }
}
