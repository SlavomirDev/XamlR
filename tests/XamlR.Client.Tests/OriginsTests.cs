using System.Net;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Client.Rendering;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Tests;

/// <summary>Several servers in one app (ARCHITECTURE §21).</summary>
public class OriginsTests
{
    [Fact]
    public async Task Each_origin_talks_to_its_own_server_with_its_own_session_and_the_same_token()
    {
        var handler = new HelloHandler();
        await using var provider = Build(handler);
        var origins = provider.GetRequiredService<XamlROrigins>();

        var home = origins.GetOrAdd("home", o => o.BaseAddress = new Uri("https://home.example.com"));
        await origins.Default.StartAsync();
        await home.StartAsync();
        await Wait.UntilAsync(() => origins.Default.Session.SessionId is not null && home.Session.SessionId is not null);

        Assert.Equal("s-platform.example.com", origins.Default.Session.SessionId);
        Assert.Equal("s-home.example.com", home.Session.SessionId);
        Assert.Contains(handler.Requests, r => r.Uri == "https://platform.example.com/_xamlr/hello");
        Assert.Contains(handler.Requests, r => r.Uri == "https://home.example.com/_xamlr/hello");
        Assert.All(handler.Requests, r => Assert.Equal("Bearer token-1", r.Authorization));
    }

    [Fact]
    public async Task An_origin_is_created_once_and_announces_the_same_client_actions()
    {
        await using var provider = Build(new HelloHandler());
        var origins = provider.GetRequiredService<XamlROrigins>();

        var first = origins.GetOrAdd("shop", o => o.BaseAddress = new Uri("https://shop.example.com"));
        var second = origins.GetOrAdd("shop", o => o.BaseAddress = new Uri("https://other.example.com"));

        Assert.Same(first, second);
        Assert.NotSame(origins.Default, first);
        Assert.Equal(["shop"], origins.Names);
        Assert.True(origins.TryGet("shop", out var found));
        Assert.Same(first, found);
        Assert.Equal(origins.Default.CreateHello().SupportedActions, first.CreateHello().SupportedActions);
        Assert.Contains("nav.push", first.CreateHello().SupportedActions);
        Assert.Contains("data.load", first.CreateHello().SupportedActions);
    }

    [Fact]
    public async Task A_removed_origin_is_gone_and_can_be_added_again()
    {
        await using var provider = Build(new HelloHandler());
        var origins = provider.GetRequiredService<XamlROrigins>();
        var first = origins.GetOrAdd("home", o => o.BaseAddress = new Uri("https://home.example.com"));

        Assert.True(await origins.RemoveAsync("home"));
        Assert.False(await origins.RemoveAsync("home"));
        Assert.False(origins.TryGet("home", out _));
        Assert.Empty(origins.Names);

        var again = origins.GetOrAdd("home", o => o.BaseAddress = new Uri("https://home.example.com"));
        Assert.NotSame(first, again);
    }

    [Fact]
    public async Task A_forgotten_origin_is_gone_with_its_saved_screens_and_queue()
    {
        await using var provider = Build(new HelloHandler());
        var origins = provider.GetRequiredService<XamlROrigins>();
        var first = origins.GetOrAdd("home", o => o.BaseAddress = new Uri("https://home.example.com"));
        first.Offline.SaveRoot("home");
        first.Offline.SaveQueue([new QueuedEvent { EventId = "q1", ScreenId = "home", Action = "a" }]);

        await origins.ForgetAsync("home");
        await origins.ForgetAsync("home");

        Assert.False(origins.TryGet("home", out _));
        Assert.Null(first.Offline.LoadRoot());
        Assert.Empty(first.Offline.LoadQueue());
        await Assert.ThrowsAsync<ArgumentException>(async () => await origins.ForgetAsync("Home"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Home")]
    [InlineData("home.ru")]
    [InlineData("-home")]
    [InlineData("home/1")]
    public async Task Invalid_names_are_rejected(string name)
    {
        await using var provider = Build(new HelloHandler());
        var origins = provider.GetRequiredService<XamlROrigins>();

        Assert.False(XamlROrigins.IsValidName(name));
        Assert.Throws<ArgumentException>(() => origins.GetOrAdd(name, o => o.BaseAddress = new Uri("https://x.example.com")));
    }

    [Fact]
    public async Task An_origin_keeps_the_https_rule_and_a_failed_origin_is_not_added()
    {
        await using var provider = Build(new HelloHandler());
        var origins = provider.GetRequiredService<XamlROrigins>();

        Assert.Throws<InvalidOperationException>(() => origins.GetOrAdd("home", o => o.BaseAddress = new Uri("http://home.example.com")));
        Assert.Empty(origins.Names);

        var allowed = origins.GetOrAdd("home", o =>
        {
            o.BaseAddress = new Uri("http://home.example.com");
            o.RequireHttps = false;
        });
        Assert.NotNull(allowed);
    }

    [Fact]
    public async Task Configure_does_not_change_the_default_options()
    {
        await using var provider = Build(new HelloHandler());
        var origins = provider.GetRequiredService<XamlROrigins>();
        var defaults = provider.GetRequiredService<XamlRClientOptions>();

        origins.GetOrAdd("home", o =>
        {
            o.BaseAddress = new Uri("https://home.example.com");
            o.PathPrefix = "ui";
        });

        Assert.Equal(new Uri("https://platform.example.com"), defaults.BaseAddress);
        Assert.Equal(XamlRConstants.DefaultPathPrefix, defaults.PathPrefix);
        Assert.Null(defaults.Origin);
    }

    [Fact]
    public async Task A_file_picked_on_a_screen_of_an_origin_goes_to_that_origin()
    {
        var handler = new HelloHandler();
        var device = new FakeDevice();
        device.FilesToPick.Add(new Actions.PickedFile("pet.png", "image/png", 3, new byte[] { 1, 2, 3 }));
        await using var provider = Build(handler, s => s.AddSingleton<Actions.IDeviceServices>(device), b => b.AddDeviceActions());
        var origins = provider.GetRequiredService<XamlROrigins>();
        var shop = origins.GetOrAdd("shop", o => o.BaseAddress = new Uri("https://shop.example.com"));
        await shop.StartAsync();
        await shop.ProcessPayloadAsync(ProtocolSerializer.SerializeBatch([UiHostTests.Show("pets", 1, mode: RenderMode.Static)]));

        Assert.Equal(Actions.ActionOutcome.Handled, await shop.InvokeActionAsync("device.pickFile", "photo?upload=pet.photo"));

        Assert.Contains(handler.Requests, r => r.Uri.StartsWith("https://shop.example.com/_xamlr/upload/pets", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, r => r.Uri.StartsWith("https://platform.example.com/_xamlr/upload", StringComparison.Ordinal));
    }

    private static ServiceProvider Build(HelloHandler handler, Action<IServiceCollection>? configure = null, Action<XamlRClientBuilder>? client = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IUiDispatcher, InlineDispatcher>();
        configure?.Invoke(services);
        var builder = services.AddXamlRClient(o =>
        {
            o.BaseAddress = new Uri("https://platform.example.com");
            o.HttpMessageHandlerFactory = () => handler;
            o.AccessTokenProvider = _ => Task.FromResult("token-1");
        });
        client?.Invoke(builder);
        return services.BuildServiceProvider();
    }

    private sealed class HelloHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<(string Uri, string? Authorization)> _requests = [];

        public IReadOnlyList<(string Uri, string? Authorization)> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToArray();
                }
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
            }

            var ack = new HelloAck { SessionId = "s-" + request.RequestUri!.Host };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ProtocolSerializer.SerializeBatch([ack])),
            });
        }
    }
}
