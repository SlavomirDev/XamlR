using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XamlR.Protocol;
using XamlR.Protocol.Files;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;
using XamlR.Server.Internal;

namespace XamlR.Server
{
    /// <summary>
    /// Receives files uploaded with <c>device.pickFile</c>/<c>device.camera</c> and <c>upload=name</c> (ARCHITECTURE §19).
    /// Register with <c>AddXamlR(...).AddUploadHandler&lt;T&gt;("avatar.upload", o =&gt; ...)</c>; an instance is created per file
    /// from a DI scope. Standard <c>[Authorize]</c>/<c>[AllowAnonymous]</c> attributes on the class apply. The server re-validates
    /// every limit before the handler runs.
    /// </summary>
    public interface IUploadHandler
    {
        /// <summary>Handles one validated file. The result becomes <c>Values[key]</c> (a list when several files were sent).</summary>
        /// <param name="context">The file, the user, the screen and services.</param>
        Task<object?> HandleAsync(UploadContext context);
    }

    /// <summary>Limits of an upload handler (the screen's <c>device.pickFile</c> options are enforced too; the stricter wins).</summary>
    public sealed class UploadHandlerOptions
    {
        /// <summary>Maximum size of one file in bytes. Default 10 MB.</summary>
        public long MaxSize { get; set; } = FilePickOptions.DefaultMaxSizeBytes;

        /// <summary>Allowed types: MIME patterns (<c>image/*</c>, <c>application/pdf</c>) and/or extensions (<c>.pdf</c>). Empty = any.</summary>
        public IList<string> AllowedTypes { get; } = new List<string>();

        /// <summary>Maximum number of files per request. Default 1.</summary>
        public int MaxCount { get; set; } = 1;

        /// <summary>Optional description for the designer.</summary>
        public string? Description { get; set; }
    }

    /// <summary>One uploaded file and its request, given to <see cref="IUploadHandler.HandleAsync"/>.</summary>
    public sealed class UploadContext
    {
        private readonly IFormFile _file;

        internal UploadContext(string handler, string key, IFormFile file, string contentType, int index, int count, ClaimsPrincipal user, string screenId, string? screenParameter, IServiceProvider services, HttpContext httpContext, IDictionary<string, object?> values, CancellationToken cancellationToken)
        {
            _file = file;
            Values = values;
            ScreenValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            Handler = handler;
            Key = key;
            FileName = Path.GetFileName(file.FileName ?? string.Empty);
            ContentType = contentType;
            Size = file.Length;
            Index = index;
            Count = count;
            User = user;
            ScreenId = screenId;
            ScreenParameter = screenParameter;
            Services = services;
            HttpContext = httpContext;
            CancellationToken = cancellationToken;
        }

        /// <summary>Handler name, e.g. <c>avatar.upload</c>.</summary>
        public string Handler { get; }

        /// <summary>Value key that receives the result.</summary>
        public string Key { get; }

        /// <summary>File name sent by the client, without directories (untrusted; never use it as a path).</summary>
        public string FileName { get; }

        /// <summary>Content type: detected from the file signature when known, otherwise the client's (untrusted).</summary>
        public string ContentType { get; }

        /// <summary>Size in bytes.</summary>
        public long Size { get; }

        /// <summary>Index of this file in the request (0-based).</summary>
        public int Index { get; }

        /// <summary>Number of files in the request.</summary>
        public int Count { get; }

        /// <summary>The authenticated user.</summary>
        public ClaimsPrincipal User { get; }

        /// <summary>The session's current screen.</summary>
        public string ScreenId { get; }

        /// <summary>The screen's navigation parameter.</summary>
        public string? ScreenParameter { get; }

        /// <summary>Services of the handler's DI scope.</summary>
        public IServiceProvider Services { get; }

        /// <summary>The HTTP request.</summary>
        public HttpContext HttpContext { get; }

        /// <summary>Cancelled when the request is aborted.</summary>
        public CancellationToken CancellationToken { get; }

        /// <summary>
        /// Additional screen values sent in the same <c>UpdateValues</c> as the result (e.g. a status text). Shared by all
        /// files of the request; the result for <see cref="Key"/> always wins. Keys follow the usual value-key rules.
        /// </summary>
        public IDictionary<string, object?> Values { get; }

        /// <summary>
        /// The screen's values at the time the file was picked, e.g. <c>ScreenValues["petId"]</c> to identify the record. Untrusted, like
        /// event values; empty for clients that do not send them.
        /// </summary>
        public IReadOnlyDictionary<string, JsonElement> ScreenValues { get; internal set; }

        /// <summary>When the user picked the file, for an upload queued on the device while offline (ARCHITECTURE §23); otherwise <see langword="null"/>.</summary>
        public DateTimeOffset? QueuedAt { get; internal set; }

        /// <summary>Opens the file content for reading.</summary>
        public Stream OpenReadStream() => _file.OpenReadStream();
    }
}

namespace XamlR.Server.Internal
{
    /// <summary>An upload handler registered with <c>AddUploadHandler</c>.</summary>
    internal sealed class UploadRegistration
    {
        private readonly FilePickOptions? _types;

        public UploadRegistration(string name, Type type, UploadHandlerOptions options)
        {
            Name = name;
            Type = type;
            Options = options;
            Authorize = type.GetCustomAttributes(inherit: true).OfType<IAuthorizeData>().ToArray();
            AllowAnonymous = type.GetCustomAttributes(inherit: true).OfType<IAllowAnonymous>().Any();
            if (options.AllowedTypes.Count > 0)
            {
                _types = FilePickOptions.TryParse("k?types=" + Uri.EscapeDataString(string.Join(",", options.AllowedTypes)), out var parsed, out var error)
                    ? parsed
                    : throw new ArgumentException($"Upload handler '{name}': invalid AllowedTypes ({error}).", nameof(options));
            }
        }

        public string Name { get; }

        public Type Type { get; }

        public UploadHandlerOptions Options { get; }

        public IReadOnlyList<IAuthorizeData> Authorize { get; }

        public bool AllowAnonymous { get; }

        public bool IsTypeAllowed(string fileName, string contentType) => _types is null || _types.IsTypeAllowed(fileName, contentType);

        /// <summary>The configured allow-list (empty = any type).</summary>
        public IReadOnlyList<string> AllowedTypes => _types?.Types ?? [];

        public static void Add(IServiceCollection services, Type type, string name, Action<UploadHandlerOptions>? configure)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (!typeof(IUploadHandler).IsAssignableFrom(type) || type.IsAbstract)
            {
                throw new ArgumentException($"{type} does not implement {nameof(IUploadHandler)}.", nameof(type));
            }

            var options = new UploadHandlerOptions();
            configure?.Invoke(options);
            if (options.MaxSize <= 0 || options.MaxSize > FilePickOptions.MaxAllowedSizeBytes || options.MaxCount is < 1 or > FilePickOptions.MaxAllowedCount)
            {
                throw new ArgumentException($"Upload handler '{name}': MaxSize must be 1..{FilePickOptions.MaxAllowedSizeBytes} and MaxCount 1..{FilePickOptions.MaxAllowedCount}.", nameof(configure));
            }

            services.AddSingleton(new UploadRegistration(name, type, options));
        }
    }

    /// <summary>All upload handlers by name.</summary>
    internal sealed class UploadRegistry(IEnumerable<UploadRegistration> registrations)
    {
        private readonly Dictionary<string, UploadRegistration> _byName =
            registrations.GroupBy(r => r.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        public IEnumerable<UploadRegistration> All => _byName.Values.OrderBy(r => r.Name, StringComparer.Ordinal);

        public UploadRegistration? Find(string name) => _byName.TryGetValue(name, out var r) ? r : null;

        /// <summary>Largest request body any handler can legitimately need (files plus multipart overhead).</summary>
        public long MaxRequestBytes => _byName.Count == 0 ? 0 : _byName.Values.Max(r => r.Options.MaxSize * r.Options.MaxCount) + (1024 * 1024);
    }

    /// <summary><c>device.pickFile</c>/<c>device.camera</c> declarations with <c>upload=</c> found in a screen's XAML.</summary>
    internal static class UploadDeclarations
    {
        public static List<string> Extract(string? xaml)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(xaml) || !xaml.Contains("upload=", StringComparison.Ordinal))
            {
                return result;
            }

            var name = XName.Get("Action.Name", XamlNamespaces.XamlR);
            var parameter = XName.Get("Action.Parameter", XamlNamespaces.XamlR);
            foreach (var element in XDocument.Parse(xaml).Descendants())
            {
                var action = element.Attribute(name)?.Value;
                var value = element.Attribute(parameter)?.Value;
                if ((action == XamlRConstants.Actions.DevicePickFile || action == XamlRConstants.Actions.DeviceCamera)
                    && value is not null && !value.TrimStart().StartsWith('{')
                    && FilePickOptions.TryParse(value, out var options, out _) && options!.UploadHandler is not null)
                {
                    result.Add(value);
                }
            }

            return result;
        }

        public static FilePickOptions? Find(IEnumerable<string> declarations, string key, string handler) =>
            declarations
                .Select(d => FilePickOptions.TryParse(d, out var o, out _) ? o : null)
                .FirstOrDefault(o => o is not null && o.Key == key && o.UploadHandler == handler);
    }

    /// <summary>Content detection by magic bytes for common image and PDF types.</summary>
    internal static class FileSignatures
    {
        private static readonly Dictionary<string, string> KnownByExtension = new(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".gif"] = "image/gif",
            [".webp"] = "image/webp",
            [".bmp"] = "image/bmp",
            [".pdf"] = "application/pdf",
        };

        /// <summary>Returns the detected content type, or <see langword="null"/> for unknown content.</summary>
        public static string? Sniff(ReadOnlySpan<byte> head)
        {
            if (head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            {
                return "image/png";
            }

            if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            {
                return "image/jpeg";
            }

            if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
            {
                return "image/gif";
            }

            if (head.Length >= 12 && head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8))
            {
                return "image/webp";
            }

            if (head.StartsWith("BM"u8))
            {
                return "image/bmp";
            }

            return head.StartsWith("%PDF-"u8) ? "application/pdf" : null;
        }

        /// <summary>The known type a file claims through its content type or extension, if any.</summary>
        public static string? Claimed(string fileName, string? contentType)
        {
            var declared = contentType?.Split(';')[0].Trim().ToLowerInvariant();
            if (declared is not null && KnownByExtension.ContainsValue(declared))
            {
                return declared;
            }

            return KnownByExtension.TryGetValue(Path.GetExtension(fileName), out var byExtension) ? byExtension : null;
        }
    }

    /// <summary>The <c>POST upload/{**screenId}?key=&amp;handler=</c> pipeline (ARCHITECTURE §19).</summary>
    internal sealed class UploadProcessor(
        SessionManager sessions,
        ViewCompiler compiler,
        UploadRegistry registry,
        XamlREngine engine,
        OfflineReceipts receipts,
        IServiceScopeFactory scopes,
        ILogger<UploadProcessor> logger)
    {
        private const int MaxValuesChars = 64 * 1024;

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public long MaxRequestBytes => registry.MaxRequestBytes;

        public async Task<(int Status, IReadOnlyList<ServerMessage> Messages)> UploadAsync(HttpContext http, string screenId)
        {
            var key = http.Request.Query[XamlRConstants.UploadKeyQueryKey].ToString();
            var handler = http.Request.Query[XamlRConstants.UploadHandlerQueryKey].ToString();
            var sessionId = http.Request.Headers[XamlRConstants.SessionHeader].ToString();
            if (sessionId.Length == 0)
            {
                return Error(StatusCodes.Status200OK, ErrorCodes.SessionExpired, "Unknown session; say hello again.", screenId);
            }

            if (!ViewCompiler.IsValidKey(key) || handler.Length == 0 || !http.Request.HasFormContentType)
            {
                return Error(StatusCodes.Status400BadRequest, ErrorCodes.BadRequest, "An upload needs a key, a handler and a multipart body.", screenId);
            }

            if (registry.Find(handler) is not { } registration)
            {
                return Error(StatusCodes.Status200OK, ErrorCodes.NotFound, $"Upload handler '{handler}' does not exist.", screenId);
            }

            var user = http.User;

            // A queued offline upload names the screen it was made on. That screen must allow the handler offline, and the upload
            // is applied only once.
            var queued = Queued(http.Request.Headers[XamlRConstants.QueuedHeader].ToString());
            IReadOnlyList<string>? declarations = null;
            if (queued is { } waited)
            {
                if (receipts.Seen(waited.Id))
                {
                    return (StatusCodes.Status200OK, []);
                }

                declarations = await engine.OfflineUploadsAsync(screenId, handler, user, http.RequestServices).ConfigureAwait(false);
                if (declarations is null)
                {
                    return Error(StatusCodes.Status403Forbidden, ErrorCodes.Forbidden, $"The screen does not let '{handler}' wait offline.", screenId);
                }
            }

            // Everything that does not need the body is checked before the multipart body is read (and spooled to disk), so an
            // anonymous or stale caller cannot make the server buffer megabytes. The checks are repeated under the session lock below.
            if (await PrecheckAsync(sessionId, screenId, key, handler, registration, user, declarations, http.RequestAborted).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            IFormFileCollection files;
            Dictionary<string, JsonElement> screenValues;
            try
            {
                http.Features.Set<IFormFeature>(new FormFeature(http.Request, new FormOptions { MultipartBodyLengthLimit = Math.Max(registry.MaxRequestBytes, 1) }));
                var form = await http.Request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false);
                files = form.Files;
                screenValues = ValuesOf(form[XamlRConstants.UploadValuesField].ToString());
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
            {
                return Error(StatusCodes.Status413PayloadTooLarge, ErrorCodes.PayloadTooLarge, "The upload is too large or malformed.", screenId);
            }

            var (found, result) = await sessions.RunLockedAsync(sessionId, slide: true, async lease =>
            {
                var session = lease.Session;
                if (await CheckAsync(session, screenId, key, handler, registration, user, declarations).ConfigureAwait(false) is { } refused)
                {
                    return refused;
                }

                var declared = UploadDeclarations.Find(declarations ?? session.ScreenUploads, key, handler)!;

                var maxCount = Math.Min(declared.MaxCount, registration.Options.MaxCount);
                if (files.Count == 0)
                {
                    return Error(StatusCodes.Status400BadRequest, ErrorCodes.BadRequest, "No file was uploaded.", screenId);
                }

                if (files.Count > maxCount)
                {
                    return Error(StatusCodes.Status413PayloadTooLarge, ErrorCodes.PayloadTooLarge, $"At most {maxCount} file(s) may be uploaded.", screenId);
                }

                var maxSize = declared.EffectiveMaxSize(registration.Options.MaxSize);
                var accepted = new List<(IFormFile File, string ContentType)>();
                foreach (var file in files)
                {
                    var name = Path.GetFileName(file.FileName ?? string.Empty);
                    if (file.Length > maxSize)
                    {
                        return Error(StatusCodes.Status413PayloadTooLarge, ErrorCodes.PayloadTooLarge, $"'{name}' is larger than {FilePickOptions.FormatSize(maxSize)}.", screenId);
                    }

                    var (contentType, verified) = await DetectAsync(file, name).ConfigureAwait(false);
                    var allowed = contentType is not null
                        && declared.IsTypeAllowed(name, contentType) && registration.IsTypeAllowed(name, contentType)
                        && (verified || (NamesExplicitly(declared.Types, name, contentType) && NamesExplicitly(registration.AllowedTypes, name, contentType)));
                    if (!allowed)
                    {
                        return Error(StatusCodes.Status415UnsupportedMediaType, ErrorCodes.UnsupportedMediaType, $"The type of '{name}' is not allowed.", screenId);
                    }

                    accepted.Add((file, contentType!));
                }

                var results = new List<object?>();
                var extra = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < accepted.Count; i++)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    scope.ServiceProvider.GetRequiredService<SessionScopeHolder>().Session = session;
                    var instance = (IUploadHandler)ActivatorUtilities.GetServiceOrCreateInstance(scope.ServiceProvider, registration.Type);
                    var context = new UploadContext(handler, key, accepted[i].File, accepted[i].ContentType, i, accepted.Count, user, screenId, queued is null ? session.ScreenParameter : queued.Value.Parameter, scope.ServiceProvider, http, extra, http.RequestAborted)
                    {
                        ScreenValues = screenValues,
                        QueuedAt = queued?.At,
                    };
                    try
                    {
                        results.Add(await instance.HandleAsync(context).ConfigureAwait(false));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "Upload handler '{Handler}' failed.", handler);
                        return Error(StatusCodes.Status200OK, ErrorCodes.Internal, "The server could not process the upload.", screenId);
                    }
                }

                if (queued is { } done)
                {
                    // The response to a queued upload is not used; the screen requests fresh state once the connection is back.
                    receipts.Add(done.Id);
                    return (StatusCodes.Status200OK, (IReadOnlyList<ServerMessage>)[]);
                }

                var value = accepted.Count == 1 ? results[0] : results;
                var json = value is null ? JsonSerializer.SerializeToElement<object?>(null, Json) : JsonSerializer.SerializeToElement(value, value.GetType(), Json);
                extra[key] = json;
                return (StatusCodes.Status200OK, (IReadOnlyList<ServerMessage>)[compiler.CompileUpdate(lease, screenId, extra)]);
            }, http.RequestAborted).ConfigureAwait(false);

            return found ? result : Error(StatusCodes.Status200OK, ErrorCodes.SessionExpired, "The session has expired; say hello again.", screenId);
        }

        /// <summary>The body-independent checks (session, user, app version, current screen, declaration, authorization) without the lock.</summary>
        private async Task<(int, IReadOnlyList<ServerMessage>)?> PrecheckAsync(string sessionId, string screenId, string key, string handler, UploadRegistration registration, ClaimsPrincipal user, IReadOnlyList<string>? declarations, CancellationToken cancellationToken)
        {
            var session = await sessions.PeekAsync(sessionId, cancellationToken).ConfigureAwait(false);
            return session is null
                ? Error(StatusCodes.Status200OK, ErrorCodes.SessionExpired, "The session has expired; say hello again.", screenId)
                : await CheckAsync(session, screenId, key, handler, registration, user, declarations).ConfigureAwait(false);
        }

        // Parses the XamlR-Queued header: {id};{when};{parameter}, with the parameter URI-escaped.
        private static (string Id, DateTimeOffset? At, string? Parameter)? Queued(string header)
        {
            if (string.IsNullOrEmpty(header))
            {
                return null;
            }

            var parts = header.Split(';', 3);
            return parts[0] is { Length: > 0 and <= 128 } id
                ? (id, parts.Length > 1 && DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null, parts.Length > 2 && parts[2].Length > 0 ? Uri.UnescapeDataString(parts[2]) : null)
                : null;
        }

        private static Dictionary<string, JsonElement> ValuesOf(string text)
        {
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (text.Length is 0 or > MaxValuesChars)
            {
                return values;
            }

            try
            {
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (ViewCompiler.IsValidKey(property.Name))
                        {
                            values[property.Name] = property.Value.Clone();
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Unreadable values are treated as if none were sent.
            }

            return values;
        }

        private async Task<(int, IReadOnlyList<ServerMessage>)?> CheckAsync(SessionData session, string screenId, string key, string handler, UploadRegistration registration, ClaimsPrincipal user, IReadOnlyList<string>? declarations)
        {
            switch (SessionManager.CheckUser(session, user))
            {
                case SessionUserCheck.Unidentified:
                    return Error(StatusCodes.Status401Unauthorized, ErrorCodes.Unauthorized, "The signed-in identity has no user id.", screenId);
                case SessionUserCheck.Expired:
                    return Error(StatusCodes.Status200OK, ErrorCodes.SessionExpired, "The session belongs to another sign-in; say hello again.", screenId);
            }

            if (engine.EvaluateCompatibility(session.Client).Compatibility == AppCompatibility.UpdateRequired)
            {
                return Error(StatusCodes.Status200OK, ErrorCodes.UpdateRequired, "Please update the app to continue.", screenId);
            }

            if (declarations is null && !string.Equals(session.ScreenId, screenId, StringComparison.Ordinal))
            {
                return Error(StatusCodes.Status200OK, ErrorCodes.StaleRevision, "The screen has changed; the upload was not accepted.", screenId);
            }

            if (UploadDeclarations.Find(declarations ?? session.ScreenUploads, key, handler) is null)
            {
                return Error(StatusCodes.Status400BadRequest, ErrorCodes.BadRequest, $"The screen does not declare an upload of '{key}' to '{handler}'.", screenId);
            }

            if (!registration.AllowAnonymous)
            {
                await using var authScope = scopes.CreateAsyncScope();
                var outcome = await Authorizer.AuthorizeAsync(authScope.ServiceProvider, user, registration.Authorize, null, handler).ConfigureAwait(false);
                if (outcome != AuthOutcome.Allowed)
                {
                    return Denied(outcome, screenId);
                }
            }

            return null;
        }

        /// <summary>
        /// Whether an allow-list names the file's type or extension literally. Content whose signature the server cannot verify (SVG,
        /// Office files, ...) is accepted only this way, so that a wildcard such as <c>image/*</c> or an empty list cannot let a client
        /// label arbitrary bytes (an SVG with a script, an HTML page) as an allowed type.
        /// </summary>
        private static bool NamesExplicitly(IReadOnlyList<string> types, string fileName, string contentType)
        {
            var extension = Path.GetExtension(fileName);
            return types.Any(t => !t.Contains('*', StringComparison.Ordinal)
                && (string.Equals(t, contentType, StringComparison.OrdinalIgnoreCase)
                    || (t.StartsWith('.') && string.Equals(t, extension, StringComparison.OrdinalIgnoreCase))));
        }

        /// <summary>
        /// The effective content type. If the file claims a known type (by content type or extension), the signature must match it.
        /// Returns the signature-detected type with <c>Verified</c> = true when the content is a known format, otherwise the client's
        /// type unverified. Returns a <see langword="null"/> type on a mismatch.
        /// </summary>
        private async Task<(string? ContentType, bool Verified)> DetectAsync(IFormFile file, string name)
        {
            var head = new byte[16];
            int read;
            await using (var stream = file.OpenReadStream())
            {
                read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false).ConfigureAwait(false);
            }

            var sniffed = FileSignatures.Sniff(head.AsSpan(0, read));
            var claimed = FileSignatures.Claimed(name, file.ContentType);
            if (claimed is not null && !string.Equals(claimed, sniffed, StringComparison.Ordinal))
            {
                logger.LogWarning("Upload '{File}' claims {Claimed} but its content is {Sniffed}; rejected.", name, claimed, sniffed ?? "unknown");
                return (null, false);
            }

            return sniffed is not null
                ? (sniffed, true)
                : (string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType.Split(';')[0].Trim().ToLowerInvariant(), false);
        }

        private static (int, IReadOnlyList<ServerMessage>) Error(int status, string code, string message, string screenId) =>
            (status, [ViewCompiler.CreateError(code, message, screenId)]);

        private static (int, IReadOnlyList<ServerMessage>) Denied(AuthOutcome outcome, string screenId) =>
            outcome == AuthOutcome.Forbidden
                ? Error(StatusCodes.Status403Forbidden, ErrorCodes.Forbidden, "You are not allowed to do this.", screenId)
                : Error(StatusCodes.Status401Unauthorized, ErrorCodes.Unauthorized, "Authentication is required.", screenId);
    }
}
