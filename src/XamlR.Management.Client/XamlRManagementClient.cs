using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using XamlR.Protocol;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Management.Client;

/// <summary>
/// Typed client for the XamlR management API (<see cref="XamlRConstants.Management"/>, ARCHITECTURE §11):
/// designer manifest, stored screens (authoring XAML, create-or-replace with optimistic concurrency), validation and the
/// resource pack. All bodies use the source-generated <see cref="XamlRJsonContext"/>, so the client is trimming,
/// NativeAOT and Blazor WebAssembly safe.
/// </summary>
/// <remarks>
/// Validation failures (HTTP 422) and ETag conflicts (HTTP 409) are results, not exceptions (<see cref="SaveResult{T}"/>).
/// Other non-success status codes throw <see cref="XamlRManagementException"/>.
/// </remarks>
public sealed class XamlRManagementClient
{
    private readonly HttpClient _http;
    private readonly XamlRManagementClientOptions _options;

    /// <summary>Creates a client.</summary>
    /// <param name="httpClient">HTTP client; its <see cref="HttpClient.BaseAddress"/> is used when <see cref="XamlRManagementClientOptions.BaseAddress"/> is not set.</param>
    /// <param name="options">Options (defaults when <see langword="null"/>); a copy is kept.</param>
    public XamlRManagementClient(HttpClient httpClient, XamlRManagementClientOptions? options = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Clone() ?? new XamlRManagementClientOptions();
    }

    /// <summary>Absolute root of the management endpoints (<c>{server}{prefix}/</c>).</summary>
    public Uri EndpointRoot
    {
        get
        {
            var server = _options.BaseAddress ?? _http.BaseAddress
                ?? throw new InvalidOperationException("No server address: set XamlRManagementClientOptions.BaseAddress or HttpClient.BaseAddress.");
            var root = server.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? server : new Uri(server.AbsoluteUri + "/");
            var prefix = (_options.PathPrefix ?? string.Empty).Trim('/');
            return prefix.Length == 0 ? root : new Uri(root, prefix + "/");
        }
    }

    /// <summary><c>GET admin/manifest</c>: allow-lists, control packs, actions, data sources, resource keys and the root screen.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<DesignerManifest> GetManifestAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, XamlRConstants.Management.ManifestPath, null, null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(response, XamlRJsonContext.Default.DesignerManifest, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>GET admin/screens</c>: one summary per stored screen.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<IReadOnlyList<ScreenSummary>> ListScreensAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, XamlRConstants.Management.ScreensPath, null, null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(response, XamlRJsonContext.Default.ListScreenSummary, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>GET admin/screens/{id}</c>: the stored screen, or <see langword="null"/> when there is none.</summary>
    /// <param name="id">Screen id (may contain <c>/</c>).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<ScreenRecord?> GetScreenAsync(string id, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, ScreenPath(id), null, null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(response, XamlRJsonContext.Default.ScreenRecord, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>PUT admin/screens/{id}</c>: creates or replaces a screen immediately (no history). The server validates the
    /// authoring XAML, sets <c>xr:Meta.Version</c> and returns the stored record.
    /// </summary>
    /// <param name="id">Screen id.</param>
    /// <param name="xaml">Authoring XAML.</param>
    /// <param name="expectedETag">
    /// The loaded <see cref="ScreenRecord.ETag"/> saves only if the screen is unchanged; an empty string creates only; <c>*</c>
    /// overwrites any version; <see langword="null"/> means no condition, which servers accept only for a new screen (for an
    /// existing one they return HTTP 428, thrown as <see cref="XamlRManagementException"/>).
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<SaveResult<ScreenRecord>> SaveScreenAsync(string id, string xaml, string? expectedETag, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(xaml);
        var request = new SaveScreenRequest { Xaml = xaml, ExpectedETag = expectedETag };
        using var content = JsonContent.Create(request, XamlRJsonContext.Default.SaveScreenRequest);
        using var response = await SendAsync(HttpMethod.Put, ScreenPath(id), content, expectedETag, cancellationToken).ConfigureAwait(false);
        return await ReadSaveAsync(response, XamlRJsonContext.Default.ScreenRecord, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>DELETE admin/screens/{id}</c>.</summary>
    /// <param name="id">Screen id.</param>
    /// <param name="expectedETag">
    /// Delete only if the stored ETag still matches (sent as <c>If-Match</c>); <c>*</c> matches any version. Servers return HTTP 428
    /// (thrown as <see cref="XamlRManagementException"/>) when it is <see langword="null"/> and the screen exists.
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<DeleteStatus> DeleteScreenAsync(string id, string? expectedETag = null, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Delete, ScreenPath(id), null, expectedETag, cancellationToken).ConfigureAwait(false);
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                return DeleteStatus.NotFound;
            case HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed:
                return DeleteStatus.Conflict;
            default:
                await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
                return DeleteStatus.Deleted;
        }
    }

    /// <summary><c>POST admin/validate</c>: validates authoring XAML (or a resource pack) on the server without storing it.</summary>
    /// <param name="xaml">XAML.</param>
    /// <param name="isResourcePack">Validate as a <c>ResourceDictionary</c> resource pack.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<ValidationReport> ValidateAsync(string xaml, bool isResourcePack = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(xaml);
        var request = new ValidateScreenRequest { Xaml = xaml, IsResourcePack = isResourcePack };
        using var content = JsonContent.Create(request, XamlRJsonContext.Default.ValidateScreenRequest);
        using var response = await SendAsync(HttpMethod.Post, XamlRConstants.Management.ValidatePath, content, null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return await ReadReportAsync(response, cancellationToken).ConfigureAwait(false);
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(response, XamlRJsonContext.Default.ValidationReport, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>GET admin/resources</c>: the current resource pack, or <see langword="null"/> when the server has none.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<ResourcePackRecord?> GetResourcePackAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, XamlRConstants.Management.ResourcesPath, null, null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var pack = await ReadAsync(response, XamlRJsonContext.Default.ResourcePack, cancellationToken).ConfigureAwait(false);
        return ToRecord(pack, response);
    }

    /// <summary><c>PUT admin/resources</c>: replaces the resource pack (validated by the server; pushed to connected apps).</summary>
    /// <param name="xaml"><c>ResourceDictionary</c> XAML.</param>
    /// <param name="expectedETag">
    /// Concurrency token from <see cref="GetResourcePackAsync"/>; <c>*</c> overwrites any version; <see langword="null"/> is accepted
    /// only while the store has no pack (otherwise HTTP 428, thrown as <see cref="XamlRManagementException"/>).
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<SaveResult<ResourcePackRecord>> PutResourcePackAsync(string xaml, string? expectedETag = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(xaml);
        var request = new SaveScreenRequest { Xaml = xaml, ExpectedETag = expectedETag };
        using var content = JsonContent.Create(request, XamlRJsonContext.Default.SaveScreenRequest);
        using var response = await SendAsync(HttpMethod.Put, XamlRConstants.Management.ResourcesPath, content, expectedETag, cancellationToken).ConfigureAwait(false);
        switch (response.StatusCode)
        {
            case HttpStatusCode.UnprocessableEntity:
                return SaveResult<ResourcePackRecord>.Rejected(await ReadReportAsync(response, cancellationToken).ConfigureAwait(false));
            case HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed:
                var current = await TryReadAsync(response, XamlRJsonContext.Default.ResourcePack, cancellationToken).ConfigureAwait(false);
                if (current is null || response.Headers.ETag is null)
                {
                    // The concurrency token is only in the ETag header of GET: re-read to get it.
                    return SaveResult<ResourcePackRecord>.Conflicted(await GetResourcePackAsync(cancellationToken).ConfigureAwait(false));
                }

                return SaveResult<ResourcePackRecord>.Conflicted(ToRecord(current, response));
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var pack = await ReadAsync(response, XamlRJsonContext.Default.ResourcePack, cancellationToken).ConfigureAwait(false);
        var created = response.StatusCode == HttpStatusCode.Created;
        if (response.Headers.ETag is null && await GetResourcePackAsync(cancellationToken).ConfigureAwait(false) is { } stored)
        {
            // The PUT response has no concurrency token; the stored record's ETag comes with GET.
            return SaveResult<ResourcePackRecord>.Saved(created, stored);
        }

        return SaveResult<ResourcePackRecord>.Saved(created, ToRecord(pack, response));
    }

    /// <summary>Builds the relative path of a screen: slashes in the id are kept (the server routes <c>{**id}</c>), each segment is escaped.</summary>
    /// <param name="id">Screen id.</param>
    internal static string ScreenPath(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Screen id is required.", nameof(id));
        }

        return XamlRConstants.Management.ScreensPath + "/" + string.Join('/', id.Trim('/').Split('/').Select(Uri.EscapeDataString));
    }

    private static ResourcePackRecord ToRecord(ResourcePack pack, HttpResponseMessage response)
        => new() { Version = pack.Version, Xaml = pack.Xaml, ETag = Unquote(response.Headers.ETag?.Tag) ?? pack.Version };

    private static string? Unquote(string? tag) => tag is { Length: >= 2 } && tag[0] == '"' && tag[^1] == '"' ? tag[1..^1] : tag;

    private static async Task<SaveResult<T>> ReadSaveAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        where T : class
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.UnprocessableEntity:
                return SaveResult<T>.Rejected(await ReadReportAsync(response, cancellationToken).ConfigureAwait(false));
            case HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed:
                return SaveResult<T>.Conflicted(await TryReadAsync(response, typeInfo, cancellationToken).ConfigureAwait(false));
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return SaveResult<T>.Saved(response.StatusCode == HttpStatusCode.Created, await ReadAsync(response, typeInfo, cancellationToken).ConfigureAwait(false));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, string? ifMatch, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(EndpointRoot, path)) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(XamlRConstants.JsonMediaType));
        request.Headers.TryAddWithoutValidation(XamlRConstants.ProtocolHeader, ProtocolVersion.Current);
        if (!string.IsNullOrEmpty(ifMatch))
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + ifMatch.Trim('"') + "\"");
        }

        if (!string.IsNullOrEmpty(_options.ApiKey))
        {
            request.Headers.TryAddWithoutValidation(_options.ApiKeyHeader, _options.ApiKey);
        }

        if (_options.AccessTokenProvider is { } provider)
        {
            var token = await provider(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new XamlRManagementException(null, $"{method} {request.RequestUri} failed: {ex.Message}", null, ex);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var reason = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "unauthorized (sign in again, or check the API key or token)",
            HttpStatusCode.Forbidden => "forbidden (the credentials lack the management policy)",
            HttpStatusCode.NotFound => "not found (is MapXamlRManagement() called and the prefix correct?)",
            _ => response.ReasonPhrase ?? "error",
        };
        var request = response.RequestMessage;
        throw new XamlRManagementException(
            response.StatusCode,
            $"{request?.Method} {request?.RequestUri} returned {(int)response.StatusCode}: {reason}.",
            body.Length > 4096 ? body[..4096] : body);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        try
        {
            var value = await response.Content.ReadFromJsonAsync(typeInfo, cancellationToken).ConfigureAwait(false);
            return value ?? throw new XamlRManagementException(response.StatusCode, $"The server returned an empty {typeof(T).Name}.", null);
        }
        catch (JsonException ex)
        {
            throw new XamlRManagementException(response.StatusCode, $"The server returned an unreadable {typeof(T).Name}: {ex.Message}", null, ex);
        }
    }

    private static async Task<T?> TryReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        where T : class
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(body, typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<ValidationReport> ReadReportAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var report = await TryReadAsync(response, XamlRJsonContext.Default.ValidationReport, cancellationToken).ConfigureAwait(false);
        if (report is not null && (report.Diagnostics.Count > 0 || !report.IsValid))
        {
            report.IsValid = false;
            return report;
        }

        return new ValidationReport
        {
            IsValid = false,
            Diagnostics =
            [
                new XamlDiagnostic
                {
                    Severity = DiagnosticSeverity.Error,
                    Code = "server/rejected",
                    Message = "The server rejected the request (HTTP 422) without details.",
                },
            ],
        };
    }
}
