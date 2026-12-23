using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using XamlR.Protocol;
using XamlR.Protocol.Authoring;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;
using XamlR.Server;
using XamlR.Server.Internal;
using XamlR.Server.Storage;

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Maps the XamlR management API v2 used by the designer and CI (ARCHITECTURE §11).</summary>
    public static class XamlRManagementEndpointRouteBuilderExtensions
    {
        /// <summary>
        /// Maps the endpoints of <see cref="XamlRConstants.Management"/> under the XamlR prefix, all protected by
        /// <paramref name="authorizationPolicy"/> (required: the management API is never mapped without authorization):
        /// <c>GET admin/manifest</c>, <c>GET admin/screens</c>, <c>GET/PUT/DELETE admin/screens/{**id}</c>,
        /// <c>POST admin/validate</c>, <c>GET/PUT admin/resources</c>. Saves are validated with
        /// <see cref="XamlLinter.ValidateAuthoring"/> (HTTP 422), versioned (<c>xr:Meta.Version</c>) and guarded by ETags
        /// (<c>expectedETag</c> or <c>If-Match</c>, HTTP 409). Replacing or deleting an existing record without either condition is
        /// refused with HTTP 428 (use <c>*</c> to overwrite any version on purpose); creating a new one needs none.
        /// GET responses carry an <c>ETag</c> and honour <c>If-None-Match</c>.
        /// </summary>
        /// <param name="endpoints">Endpoint route builder.</param>
        /// <param name="authorizationPolicy">Name of an authorization policy registered with <c>AddAuthorization</c>.</param>
        public static IEndpointConventionBuilder MapXamlRManagement(this IEndpointRouteBuilder endpoints, string authorizationPolicy)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            if (string.IsNullOrWhiteSpace(authorizationPolicy))
            {
                throw new ArgumentException("The management API requires an authorization policy.", nameof(authorizationPolicy));
            }

            if (endpoints.ServiceProvider.GetService<XamlRMarker>() is null)
            {
                throw new InvalidOperationException("Call builder.Services.AddXamlR() before MapXamlRManagement().");
            }

            var options = endpoints.ServiceProvider.GetRequiredService<IOptions<XamlROptions>>().Value;
            var group = endpoints.MapGroup(XamlRPaths.Normalize(options.PathPrefix).Value ?? string.Empty);
            group.RequireAuthorization(authorizationPolicy);
            ManagementEndpoints.Map(group);
            return group;
        }
    }
}

namespace XamlR.Server.Internal
{
    /// <summary>Handlers of the management API v2.</summary>
    internal static class ManagementEndpoints
    {
        private const long MaxBodyBytes = 4 * 1024 * 1024;

        private static readonly string[] BuiltInActions =
        [
            XamlRConstants.Actions.NavPush, XamlRConstants.Actions.NavBack, XamlRConstants.Actions.NavReplace,
            XamlRConstants.Actions.NavNative, XamlRConstants.Actions.DeviceCall, XamlRConstants.Actions.DeviceOpenUrl,
            XamlRConstants.Actions.DeviceShare, XamlRConstants.Actions.DeviceCamera, XamlRConstants.Actions.DeviceClipboard,
            XamlRConstants.Actions.DeviceGeo, XamlRConstants.Actions.LocalSet, XamlRConstants.Actions.LocalToggle,
            XamlRConstants.Actions.LocalInc, XamlRConstants.Actions.DataLoad, XamlRConstants.Actions.DataAppend,
        ];

        public static void Map(IEndpointRouteBuilder group)
        {
            var screens = "/" + XamlRConstants.Management.ScreensPath;
            group.MapGet("/" + XamlRConstants.Management.ManifestPath, (RequestDelegate)ManifestAsync);
            group.MapGet(screens, (RequestDelegate)ListAsync);
            group.MapGet(screens + "/{**id}", (RequestDelegate)GetScreenAsync);
            group.MapPut(screens + "/{**id}", (RequestDelegate)PutScreenAsync);
            group.MapDelete(screens + "/{**id}", (RequestDelegate)DeleteScreenAsync);
            group.MapPost("/" + XamlRConstants.Management.ValidatePath, (RequestDelegate)ValidateAsync);
            group.MapGet("/" + XamlRConstants.Management.ResourcesPath, (RequestDelegate)GetResourcesAsync);
            group.MapPut("/" + XamlRConstants.Management.ResourcesPath, (RequestDelegate)PutResourcesAsync);
        }

        /// <summary>Builds the designer manifest: allow-lists, control packs, actions, screens, data sources, resource keys, root screen.</summary>
        public static async Task<DesignerManifest> BuildManifestAsync(IServiceProvider services, CancellationToken cancellationToken)
        {
            var options = services.GetRequiredService<IOptions<XamlROptions>>().Value;
            var registry = services.GetRequiredService<ScreenRegistry>();
            var controls = services.GetRequiredService<ControlManifestRegistry>();
            var resources = services.GetRequiredService<IResourcePackProvider>();
            var store = services.GetRequiredService<StoredScreenCache>().Store;
            var dataSources = services.GetRequiredService<DataSourceLoader>();

            var manifest = DesignerManifest.FromSanitizerOptions(options.Sanitizer);
            manifest.DialectVersion = XamlDialect.Version;
            manifest.ControlPacks = controls.Manifests.ToList();
            if (options.LearnControlsFromClients && controls.Learned is { Count: > 0 } learned)
            {
                // Controls described by clients in hello, reported as one pseudo pack.
                manifest.ControlPacks.Add(new ControlManifest { Name = "apps", Version = controls.LearnedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), Controls = [.. learned] });
            }

            var globalActions = services.GetRequiredService<GlobalActionRegistry>();
            manifest.KnownActions = registry.ActionNames.Concat(globalActions.Names).Concat(BuiltInActions).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var stored = await store.ListAsync(cancellationToken).ConfigureAwait(false);
            manifest.ScreenIds = registry.ScreenIds
                .Concat(services.GetRequiredService<ScreenFileCatalog>().Ids)
                .Concat(stored.Select(r => r.Key).Where(k => k != ScreenIds.ResourcePackKey))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            manifest.ResourcePackVersion = resources.Current?.Version;
            manifest.ResourceKeys = resources.Keys.ToList();
            manifest.DataSources = dataSources.Descriptors.ToList();
            manifest.UploadHandlers = services.GetRequiredService<UploadRegistry>().All.Select(r => new UploadHandlerDescriptor
            {
                Name = r.Name,
                Description = r.Options.Description,
                AllowedTypes = [.. r.Options.AllowedTypes],
                MaxSizeBytes = r.Options.MaxSize,
                MaxCount = r.Options.MaxCount,
            }).ToList();
            manifest.RootScreen = options.RootScreen;
            return manifest;
        }

        private static async Task ManifestAsync(HttpContext http)
        {
            var manifest = await BuildManifestAsync(http.RequestServices, http.RequestAborted).ConfigureAwait(false);
            await WriteAsync(http, StatusCodes.Status200OK, manifest, XamlRJsonContext.Default.DesignerManifest, etag: BodyTag).ConfigureAwait(false);
        }

        private static async Task ListAsync(HttpContext http)
        {
            var records = await Store(http).ListAsync(http.RequestAborted).ConfigureAwait(false);
            var summaries = records
                .Where(r => r.Key != ScreenIds.ResourcePackKey)
                .Select(r =>
                {
                    var meta = AuthoringXaml.ReadMeta(r.Xaml);
                    return new ScreenSummary
                    {
                        Id = r.Key,
                        Title = meta.Title,
                        Version = meta.Version,
                        RenderMode = meta.RenderMode,
                        ETag = r.ETag,
                        UpdatedAt = r.UpdatedAt,
                        UpdatedBy = r.UpdatedBy,
                    };
                })
                .ToList();

            // Screens that exist only as project files are listed too; saving one creates a store override.
            var registry = http.RequestServices.GetRequiredService<ScreenRegistry>();
            foreach (var file in http.RequestServices.GetRequiredService<ScreenFileCatalog>().All)
            {
                if (registry.Contains(file.Id) || summaries.Any(s => s.Id == file.Id))
                {
                    continue;
                }

                var meta = AuthoringXaml.ReadMeta(file.Record.Xaml);
                summaries.Add(new ScreenSummary
                {
                    Id = file.Id,
                    Title = meta.Title,
                    Version = meta.Version,
                    RenderMode = meta.RenderMode,
                    ETag = string.Empty,
                    UpdatedAt = file.Record.UpdatedAt,
                    Source = file.Source,
                });
            }

            await WriteAsync(http, StatusCodes.Status200OK, summaries, XamlRJsonContext.Default.ListScreenSummary, etag: BodyTag).ConfigureAwait(false);
        }

        private static async Task GetScreenAsync(HttpContext http)
        {
            var id = Id(http);
            var record = ScreenIds.IsValid(id) ? await Store(http).GetAsync(id, http.RequestAborted).ConfigureAwait(false) : null;
            if (record is null && ScreenIds.IsValid(id) && http.RequestServices.GetRequiredService<ScreenFileCatalog>().Find(id) is { } file)
            {
                // A project file without a store record: empty ETag, so the designer's save is create-only (a store override).
                var fromFile = ToRecord(file.Record);
                fromFile.ETag = string.Empty;
                fromFile.UpdatedBy = null;
                fromFile.Source = file.Source;
                await WriteAsync(http, StatusCodes.Status200OK, fromFile, XamlRJsonContext.Default.ScreenRecord, etag: BodyTag).ConfigureAwait(false);
                return;
            }

            if (record is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await WriteAsync(http, StatusCodes.Status200OK, ToRecord(record), XamlRJsonContext.Default.ScreenRecord, etag: _ => Quote(record.ETag)).ConfigureAwait(false);
        }

        private static async Task PutScreenAsync(HttpContext http)
        {
            var id = Id(http);
            if (!ScreenIds.IsValid(id))
            {
                await WriteAsync(http, StatusCodes.Status400BadRequest, Report("screen-id", $"'{id}' is not a valid screen id (lower-case kebab segments, '/' allowed)."), XamlRJsonContext.Default.ValidationReport).ConfigureAwait(false);
                return;
            }

            var body = await ReadAsync(http, XamlRJsonContext.Default.SaveScreenRequest).ConfigureAwait(false);
            if (body is null)
            {
                return;
            }

            var cache = http.RequestServices.GetRequiredService<StoredScreenCache>();
            var report = XamlLinter.ValidateAuthoring(body.Xaml ?? string.Empty, cache.ServingOptions());
            if (!report.IsValid)
            {
                await WriteAsync(http, StatusCodes.Status422UnprocessableEntity, report, XamlRJsonContext.Default.ValidationReport).ConfigureAwait(false);
                return;
            }

            var store = cache.Store;
            var current = await store.GetAsync(id, http.RequestAborted).ConfigureAwait(false);
            var expected = Condition(body.ExpectedETag, http, current);
            if (expected is null && current is not null)
            {
                await PreconditionRequiredAsync(http).ConfigureAwait(false);
                return;
            }

            var version = current is null ? 1 : Math.Max(0, AuthoringXaml.ReadMeta(current.Xaml).Version) + 1;
            XamlRecord saved;
            try
            {
                saved = await store.SaveAsync(id, AuthoringXaml.WithVersion(body.Xaml!, version), expected, http.User.Identity?.Name, http.RequestAborted).ConfigureAwait(false);
            }
            catch (XamlStoreConflictException)
            {
                await ConflictAsync(http, id).ConfigureAwait(false);
                return;
            }

            cache.Invalidate();
            var status = current is null ? StatusCodes.Status201Created : StatusCodes.Status200OK;
            if (current is null)
            {
                http.Response.Headers.Location = $"{http.Request.PathBase}{http.Request.Path}";
            }

            http.Response.Headers.ETag = Quote(saved.ETag);
            await WriteAsync(http, status, ToRecord(saved), XamlRJsonContext.Default.ScreenRecord).ConfigureAwait(false);
        }

        private static async Task DeleteScreenAsync(HttpContext http)
        {
            var id = Id(http);
            if (!ScreenIds.IsValid(id))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var cache = http.RequestServices.GetRequiredService<StoredScreenCache>();
            var current = await cache.Store.GetAsync(id, http.RequestAborted).ConfigureAwait(false);
            if (current is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var expected = IfMatch(http, current);
            if (expected is null)
            {
                await PreconditionRequiredAsync(http).ConfigureAwait(false);
                return;
            }

            try
            {
                var deleted = await cache.Store.DeleteAsync(id, expected, http.RequestAborted).ConfigureAwait(false);
                cache.Invalidate();
                http.Response.StatusCode = deleted ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
            }
            catch (XamlStoreConflictException)
            {
                await ConflictAsync(http, id).ConfigureAwait(false);
            }
        }

        private static async Task ValidateAsync(HttpContext http)
        {
            var body = await ReadAsync(http, XamlRJsonContext.Default.ValidateScreenRequest).ConfigureAwait(false);
            if (body is null)
            {
                return;
            }

            var report = body.IsResourcePack
                ? http.RequestServices.GetRequiredService<IResourcePackProvider>().Validate(body.Xaml ?? string.Empty)
                : XamlLinter.ValidateAuthoring(body.Xaml ?? string.Empty, http.RequestServices.GetRequiredService<StoredScreenCache>().ServingOptions());
            await WriteAsync(http, StatusCodes.Status200OK, report, XamlRJsonContext.Default.ValidationReport).ConfigureAwait(false);
        }

        private static async Task GetResourcesAsync(HttpContext http)
        {
            var provider = http.RequestServices.GetRequiredService<IResourcePackProvider>();
            if (provider.Current is not { } pack)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var storeTag = (provider as ResourcePackProvider)?.StoreETag;
            await WriteAsync(http, StatusCodes.Status200OK, pack, XamlRJsonContext.Default.ResourcePack, etag: storeTag is null ? BodyTag : _ => Quote(storeTag)).ConfigureAwait(false);
        }

        private static async Task PutResourcesAsync(HttpContext http)
        {
            var body = await ReadAsync(http, XamlRJsonContext.Default.SaveScreenRequest).ConfigureAwait(false);
            if (body is null)
            {
                return;
            }

            var provider = http.RequestServices.GetRequiredService<IResourcePackProvider>();
            var current = await Store(http).GetAsync(ScreenIds.ResourcePackKey, http.RequestAborted).ConfigureAwait(false);
            var expected = Condition(body.ExpectedETag, http, current);
            if (expected is null && current is not null)
            {
                // As for screens, invalid XAML gets 422 before the missing precondition gets 428.
                var check = provider.Validate(body.Xaml ?? string.Empty);
                if (!check.IsValid)
                {
                    await WriteAsync(http, StatusCodes.Status422UnprocessableEntity, check, XamlRJsonContext.Default.ValidationReport).ConfigureAwait(false);
                    return;
                }

                await PreconditionRequiredAsync(http).ConfigureAwait(false);
                return;
            }

            try
            {
                var (pack, report) = await provider.UpdateAsync(body.Xaml ?? string.Empty, expected, http.User.Identity?.Name, http.RequestAborted).ConfigureAwait(false);
                if (pack is null)
                {
                    await WriteAsync(http, StatusCodes.Status422UnprocessableEntity, report, XamlRJsonContext.Default.ValidationReport).ConfigureAwait(false);
                    return;
                }

                if ((provider as ResourcePackProvider)?.StoreETag is { } tag)
                {
                    http.Response.Headers.ETag = Quote(tag);
                }

                await WriteAsync(http, StatusCodes.Status200OK, pack, XamlRJsonContext.Default.ResourcePack).ConfigureAwait(false);
            }
            catch (XamlStoreConflictException)
            {
                http.RequestServices.GetRequiredService<StoredScreenCache>().Invalidate();
                if (provider.Current is { } latest)
                {
                    await WriteAsync(http, StatusCodes.Status409Conflict, latest, XamlRJsonContext.Default.ResourcePack).ConfigureAwait(false);
                }
                else
                {
                    http.Response.StatusCode = StatusCodes.Status409Conflict;
                }
            }
        }

        private static async Task ConflictAsync(HttpContext http, string id)
        {
            var latest = await Store(http).GetAsync(id, http.RequestAborted).ConfigureAwait(false);
            if (latest is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            http.Response.Headers.ETag = Quote(latest.ETag);
            await WriteAsync(http, StatusCodes.Status409Conflict, ToRecord(latest), XamlRJsonContext.Default.ScreenRecord).ConfigureAwait(false);
        }

        private static IXamlStore Store(HttpContext http) => http.RequestServices.GetRequiredService<StoredScreenCache>().Store;

        private static string Id(HttpContext http) => http.Request.RouteValues["id"] as string ?? string.Empty;

        private static ScreenRecord ToRecord(XamlRecord record) => new()
        {
            Id = record.Key,
            Xaml = record.Xaml,
            ETag = record.ETag,
            UpdatedAt = record.UpdatedAt,
            UpdatedBy = record.UpdatedBy,
        };

        /// <summary>
        /// The store condition of a write: <c>expectedETag</c> from the body, else <c>If-Match</c>. Returns <see langword="null"/> when
        /// neither is given, which is accepted only when the record does not exist yet (otherwise HTTP 428, because an unconditional
        /// overwrite loses concurrent edits). <c>*</c> in the body or header overwrites whatever version exists.
        /// </summary>
        private static string? Condition(string? expectedETag, HttpContext http, XamlRecord? current) =>
            expectedETag is null ? IfMatch(http, current) : Resolve(expectedETag, current);

        /// <summary>The <c>If-Match</c> condition: a quoted ETag, or <c>*</c> (the record must exist); <see langword="null"/> when absent.</summary>
        private static string? IfMatch(HttpContext http, XamlRecord? current)
        {
            var header = http.Request.Headers.IfMatch.ToString().Trim();
            if (header.Length == 0)
            {
                return null;
            }

            if (header.StartsWith("W/", StringComparison.Ordinal))
            {
                header = header[2..];
            }

            return Resolve(header.Trim('"'), current);
        }

        private static string Resolve(string etag, XamlRecord? current) => etag == "*" ? current?.ETag ?? "\u0000missing" : etag;

        /// <summary>HTTP 428: changing an existing record needs <c>expectedETag</c> or <c>If-Match</c> (use <c>*</c> to overwrite on purpose).</summary>
        private static Task PreconditionRequiredAsync(HttpContext http) => WriteAsync(
            http,
            StatusCodes.Status428PreconditionRequired,
            Report("precondition-required", "The record exists: send its ETag as expectedETag or If-Match (\"*\" overwrites any version)."),
            XamlRJsonContext.Default.ValidationReport);

        private static string Quote(string etag) => "\"" + etag + "\"";

        private static string BodyTag(byte[] body) => "\"" + Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant() + "\"";

        private static ValidationReport Report(string code, string message)
        {
            var report = new ValidationReport { IsValid = false };
            report.Diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Error, Code = code, Message = message });
            return report;
        }

        private static async Task<T?> ReadAsync<T>(HttpContext http, JsonTypeInfo<T> typeInfo)
            where T : class
        {
            if (http.Request.ContentLength > MaxBodyBytes)
            {
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return null;
            }

            try
            {
                using var buffer = new MemoryStream();
                await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
                if (buffer.Length > MaxBodyBytes)
                {
                    http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return null;
                }

                if (JsonSerializer.Deserialize(buffer.ToArray(), typeInfo) is { } value)
                {
                    return value;
                }
            }
            catch (JsonException)
            {
            }
            catch (BadHttpRequestException ex)
            {
                http.Response.StatusCode = ex.StatusCode;
                return null;
            }

            await WriteAsync(http, StatusCodes.Status400BadRequest, Report("json", $"The body is not a valid {typeof(T).Name}."), XamlRJsonContext.Default.ValidationReport).ConfigureAwait(false);
            return null;
        }

        private static async Task WriteAsync<T>(HttpContext http, int status, T value, JsonTypeInfo<T> typeInfo, Func<byte[], string>? etag = null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
            if (etag is not null)
            {
                var tag = etag(bytes);
                http.Response.Headers.ETag = tag;
                http.Response.Headers.CacheControl = "no-cache";
                if (http.Request.Headers.IfNoneMatch.Any(v => v is not null && v.Split(',').Any(t => t.Trim() == tag || t.Trim() == "*")))
                {
                    http.Response.StatusCode = StatusCodes.Status304NotModified;
                    return;
                }
            }
            else
            {
                http.Response.Headers.CacheControl = "no-store";
            }

            http.Response.StatusCode = status;
            http.Response.ContentType = XamlRConstants.JsonMediaType;
            await http.Response.Body.WriteAsync(bytes, http.RequestAborted).ConfigureAwait(false);
        }
    }
}
