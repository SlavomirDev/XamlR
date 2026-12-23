using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Server;

namespace XamlR.Server.Tests;

/// <summary>
/// The sample server in memory, with generous rate limits so tests do not trip them. Like production it requires
/// HTTPS (the sample relaxes that in Development), so clients use an https base address.
/// </summary>
public sealed class SampleAppFactory : WebApplicationFactory<Program>
{
    public static readonly Uri HttpsBase = new("https://localhost/");

    public SampleAppFactory() => ClientOptions.BaseAddress = HttpsBase;

    public Action<XamlROptions>? Configure { get; init; }

    /// <summary>Extra service configuration (e.g. XamlR Ticket options).</summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureServices(services =>
        {
            services.Configure<XamlROptions>(o =>
            {
                o.RateLimit.EventPermitLimit = 10_000;
                o.RateLimit.HelloPermitLimit = 10_000;
                o.RateLimit.RequestPermitLimitPerAddress = 10_000;
                o.RequireHttps = true;
                Configure?.Invoke(o);
            });
            ConfigureServices?.Invoke(services);
        });
    }

    public TnClient CreateTnClient() => new(CreateClient());

    public HubConnection CreateHub(string? ticket = null) => Hubs.Create(Server, ticket: ticket);
}

public static class Hubs
{
    public static HubConnection Create(TestServer server, string prefix = "/_xamlr", Uri? baseAddress = null, string? ticket = null) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(baseAddress ?? SampleAppFactory.HttpsBase, prefix.TrimStart('/') + "/hub"), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
                if (ticket is not null)
                {
                    // The negotiate request must carry it too: the server refuses a connection whose user differs from the negotiated one.
                    o.Headers[XamlRConstants.TicketHeader] = ticket;
                }

                o.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = server.CreateWebSocketClient();
                    if (ticket is not null)
                    {
                        client.ConfigureRequest = request => request.Headers[XamlRConstants.TicketHeader] = ticket;
                    }

                    return await client.ConnectAsync(context.Uri, cancellationToken);
                };
            })
            .Build();

    public static async Task<IReadOnlyList<ServerMessage>> InvokeAsync(this HubConnection hub, string method, ClientMessage message)
    {
        var json = await hub.InvokeAsync<string>(method, ProtocolSerializer.Serialize(message));
        return ProtocolSerializer.DeserializeBatch(json);
    }
}

/// <summary>Minimal protocol client over HTTP (what the MAUI HttpTransport does).</summary>
public sealed class TnClient(HttpClient http) : IDisposable
{
    private int _events;

    public HttpClient Http { get; } = http;

    public string? SessionId { get; set; }

    public long Rev { get; private set; }

    /// <summary>HTTP status of the last screen or event request (401/403 for authorization outcomes).</summary>
    public HttpStatusCode LastStatus { get; private set; }

    public static ClientHello DefaultHello(params RenderMode[] modes) => new()
    {
        AppVersion = "1.0.0",
        ProtocolVersion = ProtocolVersion.Current,
        Platform = "Test",
        Locale = "en-US",
        SupportedActions = ["nav.push", "nav.back", "device.openUrl", "local.inc", "local.set"],
        SupportedRenderModes = modes.ToList(),
    };

    public static Dictionary<string, JsonElement> ToValues(object? values)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (values is null)
        {
            return result;
        }

        if (values is IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            foreach (var pair in pairs)
            {
                result[pair.Key] = JsonValues.FromObject(pair.Value);
            }

            return result;
        }

        foreach (var property in values.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            result[property.Name] = JsonValues.FromObject(property.GetValue(values));
        }

        return result;
    }

    public async Task<IReadOnlyList<ServerMessage>> HelloAsync(Action<ClientHello>? configure = null, params RenderMode[] modes)
    {
        var hello = DefaultHello(modes);
        configure?.Invoke(hello);
        var (status, batch) = await PostAsync(XamlRConstants.HelloPath, hello);
        Assert.Equal(HttpStatusCode.OK, status);
        Track(batch);
        SessionId = batch.OfType<HelloAck>().SingleOrDefault()?.SessionId ?? SessionId;
        return batch;
    }

    public async Task<IReadOnlyList<ServerMessage>> ScreenAsync(string screenId, string? parameter = null, bool cacheMiss = false)
    {
        var url = "/_xamlr/screen/" + screenId + (parameter is null ? string.Empty : "?p=" + Uri.EscapeDataString(parameter));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (cacheMiss)
        {
            request.Headers.Add(XamlRConstants.TemplateCacheHeader, "miss");
        }

        AddHeaders(request);
        using var response = await Http.SendAsync(request);
        LastStatus = response.StatusCode;
        return Track(ProtocolSerializer.DeserializeBatch(await response.Content.ReadAsStringAsync()));
    }

    public ClientEvent CreateEvent(string screenId, string action, string? parameter = null, object? values = null, string? eventId = null, long? rev = null) => new()
    {
        SessionId = SessionId ?? string.Empty,
        ScreenId = screenId,
        Rev = rev ?? Rev,
        Action = action,
        Parameter = parameter,
        Values = ToValues(values),
        EventId = eventId ?? "ev-" + Interlocked.Increment(ref _events).ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"),
    };

    public async Task<IReadOnlyList<ServerMessage>> EventAsync(string screenId, string action, string? parameter = null, object? values = null, string? eventId = null, long? rev = null)
    {
        var (status, batch) = await SendEventAsync(CreateEvent(screenId, action, parameter, values, eventId, rev));
        LastStatus = status;
        return batch;
    }

    public async Task<(HttpStatusCode Status, IReadOnlyList<ServerMessage> Batch)> SendEventAsync(ClientEvent e)
    {
        var (status, batch) = await PostAsync(XamlRConstants.EventPath, e);
        return (status, Track(batch));
    }

    public async Task<(HttpStatusCode Status, IReadOnlyList<ServerMessage> Batch)> PostAsync(string path, ClientMessage message) =>
        await PostRawAsync(path, ProtocolSerializer.Serialize(message));

    public async Task<(HttpStatusCode Status, IReadOnlyList<ServerMessage> Batch)> PostRawAsync(string path, string body, string? protocolVersion = ProtocolVersion.Current)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/_xamlr/" + path)
        {
            Content = new StringContent(body, Encoding.UTF8, XamlRConstants.JsonMediaType),
        };
        AddHeaders(request, protocolVersion);
        using var response = await Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? [] : ProtocolSerializer.DeserializeBatch(text));
    }

    /// <summary>Posts files to <c>upload/{screenId}?key=&amp;handler=</c> as multipart form data, as the client does (ARCHITECTURE §19).</summary>
    public async Task<(HttpStatusCode Status, IReadOnlyList<ServerMessage> Batch)> UploadAsync(string screenId, string key, string handler, params (string Name, string ContentType, byte[] Data)[] files)
    {
        var url = "/_xamlr/" + XamlRConstants.UploadPath + "/" + screenId
            + "?" + XamlRConstants.UploadKeyQueryKey + "=" + Uri.EscapeDataString(key)
            + "&" + XamlRConstants.UploadHandlerQueryKey + "=" + Uri.EscapeDataString(handler);
        using var content = new MultipartFormDataContent();
        foreach (var file in files)
        {
            var part = new ByteArrayContent(file.Data);
            part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(file.ContentType);
            content.Add(part, "file", file.Name);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        AddHeaders(request);
        using var response = await Http.SendAsync(request);
        LastStatus = response.StatusCode;
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? [] : Track(ProtocolSerializer.DeserializeBatch(text)));
    }

    /// <summary>The XamlR Ticket the server issued (sent back in <c>XamlR-Ticket</c>), like the MAUI client keeps it.</summary>
    public string? Ticket { get; set; }

    /// <summary>Signs in to the sample server (login screen, any email, password <c>demo</c>).</summary>
    public async Task<IReadOnlyList<ServerMessage>> SignInToSampleAsync(string email = "a@b.c")
    {
        if (SessionId is null)
        {
            await HelloAsync();
        }

        await ScreenAsync("login");
        var batch = await EventAsync("login", "auth.login", values: new { email, password = "demo" });
        Assert.NotNull(Ticket);
        return batch;
    }

    public IReadOnlyList<ServerMessage> Track(IReadOnlyList<ServerMessage> batch)
    {
        foreach (var message in batch)
        {
            if (message is SetTicket ticket)
            {
                Ticket = ticket.Ticket;
                SessionId = ticket.SessionId ?? SessionId;
            }

            Rev = message switch
            {
                ShowScreen s => Math.Max(Rev, s.Rev),
                UpdateValues u => Math.Max(Rev, u.Rev),
                ReplaceNode r => Math.Max(Rev, r.Rev),
                _ => Rev,
            };
        }

        return batch;
    }

    public void Dispose() => Http.Dispose();

    private void AddHeaders(HttpRequestMessage request, string? protocolVersion = ProtocolVersion.Current)
    {
        if (protocolVersion is not null)
        {
            request.Headers.Add(XamlRConstants.ProtocolHeader, protocolVersion);
        }

        if (SessionId is not null)
        {
            request.Headers.Add(XamlRConstants.SessionHeader, SessionId);
        }

        if (Ticket is not null)
        {
            request.Headers.Add(XamlRConstants.TicketHeader, Ticket);
        }
    }
}

/// <summary>A clock tests can move forward (expiry); timers still run in real time.</summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public static class TestValues
{
    public static object? Get(IReadOnlyDictionary<string, JsonElement> values, string key) =>
        values.TryGetValue(key, out var value) ? JsonValues.ToObject(value) : null;

    public static async Task<T> WaitForAsync<T>(Func<T?> probe, TimeSpan timeout)
        where T : class
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (probe() is { } value)
            {
                return value;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("Condition was not met in time.");
    }
}
