using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using XamlR.Management.Client;
using XamlR.Protocol.Management;
using XamlR.Protocol.Serialization;

namespace XamlR.Designer.Tests;

/// <summary>A recorded request (body read eagerly, because the client disposes the request).</summary>
public sealed record RecordedRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string? Body);

/// <summary>In-memory <see cref="HttpMessageHandler"/>: routes by "METHOD /path" and records every request.</summary>
public sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly Dictionary<string, Func<RecordedRequest, HttpResponseMessage>> _routes = new(StringComparer.Ordinal);

    public List<RecordedRequest> Requests { get; } = [];

    public FakeHttpHandler On(string method, string path, Func<RecordedRequest, HttpResponseMessage> respond)
    {
        _routes[method + " " + path] = respond;
        return this;
    }

    public FakeHttpHandler OnJson<T>(string method, string path, T value, JsonTypeInfo<T> typeInfo, HttpStatusCode status = HttpStatusCode.OK)
        => On(method, path, _ => Json(value, typeInfo, status));

    public FakeHttpHandler OnReport(string method, string path, params XamlDiagnostic[] diagnostics)
        => OnJson(method, path, new ValidationReport { IsValid = false, Diagnostics = [.. diagnostics] }, XamlRJsonContext.Default.ValidationReport, HttpStatusCode.UnprocessableEntity);

    public static HttpResponseMessage Json<T>(T value, JsonTypeInfo<T> typeInfo, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(JsonSerializer.Serialize(value, typeInfo), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(HttpStatusCode status, string body = "") => new(status) { Content = new StringContent(body) };

    public XamlRManagementClient CreateClient(Action<XamlRManagementClientOptions>? configure = null)
    {
        var options = new XamlRManagementClientOptions { BaseAddress = new Uri("http://server.test") };
        configure?.Invoke(options);
        return new XamlRManagementClient(new HttpClient(this), options);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        if (request.Content?.Headers.ContentType is { } contentType)
        {
            headers["Content-Type"] = contentType.MediaType ?? string.Empty;
        }

        var recorded = new RecordedRequest(request.Method, request.RequestUri!, headers, body);
        Requests.Add(recorded);
        var key = request.Method.Method + " " + request.RequestUri!.AbsolutePath;
        var response = _routes.TryGetValue(key, out var respond) ? respond(recorded) : Status(HttpStatusCode.NotFound);
        response.RequestMessage = request;
        return response;
    }
}
