using System.Globalization;
using XamlR.Protocol;
using XamlR.Protocol.Files;

namespace XamlR.Client.Actions;

/// <summary>
/// Built-in device actions (enabled by <c>AddDeviceActions()</c>):
/// <list type="bullet">
/// <item><c>device.call</c>:phone number (digits, spaces, <c>+ - ( )</c>; <c>* #</c> only with
/// <see cref="XamlRClientOptions.AllowPhoneServiceCodes"/>).</item>
/// <item><c>device.openUrl</c>:an https URL; the host must be allowed by <see cref="XamlRClientOptions.IsOpenUrlHostAllowed"/>
/// (<see cref="XamlRClientOptions.AllowedUrlHosts"/>; when empty, the host of <see cref="XamlRClientOptions.BaseAddress"/> unless
/// <see cref="XamlRClientOptions.AllowAnyUrlHost"/>).</item>
/// <item><c>device.share</c>:text to share.</item>
/// <item><c>device.clipboard</c>:text to copy.</item>
/// <item><c>device.camera</c>:value key that receives the local photo path (or <see langword="null"/> when cancelled);
/// with options (<c>key?maxSize=5MB&amp;upload=...</c>) it behaves like <c>device.pickFile</c> with the camera as source.</item>
/// <item><c>device.pickFile</c>: <c>key?types=image/*,.pdf&amp;maxSize=5MB&amp;maxCount=3&amp;upload=handler&amp;source=gallery</c>
/// (parsed by <see cref="FilePickOptions"/>, ARCHITECTURE §19). Files violating type/size/count are rejected locally with a message
/// in <c>Values[key:error]</c>. Without <c>upload</c>, <c>Values[key]</c> gets metadata only (<c>[{name, size, contentType}]</c>) and
/// the bytes stay in memory for the screen's lifetime; with <c>upload</c>, each file is posted to the server handler with progress
/// in <c>Values[key:progress]</c> (0..1) and the server's response is applied.</item>
/// <item><c>device.geo</c>:value key that receives <c>"lat,lon"</c> (invariant culture).</item>
/// </list>
/// </summary>
public sealed class DeviceActionHandler : IActionHandler
{
    private const int MaxTextLength = 4096;
    private readonly IDeviceServices _device;
    private readonly XamlRClientOptions _options;
    private readonly Func<Rendering.UiHost?> _host;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IActionScope, Dictionary<string, IReadOnlyList<PickedFile>>> _picked = new();

    /// <summary>Creates the handler (without a host, uploads are refused; used by tests and custom routers).</summary>
    /// <param name="device">Device services.</param>
    /// <param name="options">Client options (URL host allow-list, file size cap).</param>
    public DeviceActionHandler(IDeviceServices device, XamlRClientOptions options)
        : this(device, options, static () => null)
    {
    }

    /// <summary>Creates the handler. Used by dependency injection (the host is resolved lazily for uploads).</summary>
    /// <param name="device">Device services.</param>
    /// <param name="options">Client options.</param>
    /// <param name="services">Service provider.</param>
    public DeviceActionHandler(IDeviceServices device, XamlRClientOptions options, IServiceProvider services)
        : this(device, options, () => services.GetService(typeof(Rendering.UiHost)) as Rendering.UiHost)
    {
    }

    internal DeviceActionHandler(IDeviceServices device, XamlRClientOptions options, Func<Rendering.UiHost?> host)
    {
        _device = device;
        _options = options;
        _host = host;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> ActionNames { get; } =
    [
        XamlRConstants.Actions.DeviceCall,
        XamlRConstants.Actions.DeviceOpenUrl,
        XamlRConstants.Actions.DeviceShare,
        XamlRConstants.Actions.DeviceCamera,
        XamlRConstants.Actions.DeviceClipboard,
        XamlRConstants.Actions.DeviceGeo,
        XamlRConstants.Actions.DevicePickFile,
    ];

    /// <summary>Files picked on <paramref name="scope"/> under <paramref name="key"/> (kept in memory for the screen's lifetime).</summary>
    /// <param name="scope">Screen.</param>
    /// <param name="key">Value key.</param>
    public IReadOnlyList<PickedFile> GetPickedFiles(IActionScope scope, string key) =>
        _picked.TryGetValue(scope, out var byKey) && byKey.TryGetValue(key, out var files) ? files : [];

    /// <summary>
    /// Validates a <c>device.openUrl</c> parameter: absolute https URI, no user info, host allowed by <paramref name="allowedHosts"/>.
    /// </summary>
    /// <param name="value">Parameter.</param>
    /// <param name="allowedHosts">Host allow-list (empty allows any host).</param>
    /// <exception cref="ActionException">The URL is refused.</exception>
    public static Uri ValidateUrl(string? value, IEnumerable<string> allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        return ValidateUrl(value, host => XamlRClientOptions.IsHostAllowed(allowedHosts, host));
    }

    /// <summary>
    /// Validates a <c>device.openUrl</c> parameter against the client options: absolute https URI, no user info, host allowed by
    /// <see cref="XamlRClientOptions.IsOpenUrlHostAllowed"/>.
    /// </summary>
    /// <param name="value">Parameter.</param>
    /// <param name="options">Client options.</param>
    /// <exception cref="ActionException">The URL is refused.</exception>
    public static Uri ValidateUrl(string? value, XamlRClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ValidateUrl(value, options.IsOpenUrlHostAllowed);
    }

    private static Uri ValidateUrl(string? value, Func<string, bool> isHostAllowed)
    {
        if (!Uri.TryCreate((value ?? string.Empty).Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ActionException($"device.openUrl only opens https URLs; '{value}' refused.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ActionException("device.openUrl refuses URLs with user info.");
        }

        if (!isHostAllowed(uri.Host))
        {
            throw new ActionException($"device.openUrl: host '{uri.Host}' is not on the allow-list.");
        }

        return uri;
    }

    /// <summary>Validates a phone number for <c>device.call</c>.</summary>
    /// <param name="value">Parameter.</param>
    /// <param name="allowServiceCodes">
    /// Whether <c>*</c> and <c>#</c> are allowed (USSD/MMI codes; <see cref="XamlRClientOptions.AllowPhoneServiceCodes"/>).
    /// </param>
    /// <exception cref="ActionException">The number is refused.</exception>
    public static string ValidatePhoneNumber(string? value, bool allowServiceCodes = false)
    {
        var number = (value ?? string.Empty).Trim();
        if (number.Length is 0 or > 32 || number.Count(char.IsAsciiDigit) == 0)
        {
            throw new ActionException("device.call needs a phone number.");
        }

        foreach (var c in number)
        {
            if (c is '*' or '#' && !allowServiceCodes)
            {
                throw new ActionException($"device.call: '{number}' contains '*' or '#' (a service code); set AllowPhoneServiceCodes to allow it.");
            }

            if (!(char.IsAsciiDigit(c) || c is '+' or '-' or '(' or ')' or ' ' or '*' or '#'))
            {
                throw new ActionException($"device.call: '{number}' is not a phone number.");
            }
        }

        return number;
    }

    /// <inheritdoc />
    public async Task HandleAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        switch (context.Name)
        {
            case XamlRConstants.Actions.DeviceCall:
                await _device.DialAsync(ValidatePhoneNumber(context.Parameter, _options.AllowPhoneServiceCodes)).ConfigureAwait(true);
                break;
            case XamlRConstants.Actions.DeviceOpenUrl:
                await _device.OpenUrlAsync(ValidateUrl(context.Parameter, _options)).ConfigureAwait(true);
                break;
            case XamlRConstants.Actions.DeviceShare:
                await _device.ShareTextAsync(RequireText(context)).ConfigureAwait(true);
                break;
            case XamlRConstants.Actions.DeviceClipboard:
                await _device.SetClipboardTextAsync(RequireText(context)).ConfigureAwait(true);
                break;
            case XamlRConstants.Actions.DeviceCamera when context.Parameter?.Contains('?', StringComparison.Ordinal) == true:
                await PickFilesAsync(context, FilePickSource.Camera).ConfigureAwait(true);
                break;
            case XamlRConstants.Actions.DevicePickFile:
                await PickFilesAsync(context, null).ConfigureAwait(true);
                break;
            case XamlRConstants.Actions.DeviceCamera:
            {
                var key = RequireKey(context);
                var path = await _device.CapturePhotoAsync().ConfigureAwait(true);
                context.RequireScope().Values[key] = path;
                break;
            }

            case XamlRConstants.Actions.DeviceGeo:
            {
                var key = RequireKey(context);
                var location = await _device.GetLocationAsync(context.CancellationToken).ConfigureAwait(true);
                context.RequireScope().Values[key] = location is { } l
                    ? string.Create(CultureInfo.InvariantCulture, $"{l.Latitude:0.######},{l.Longitude:0.######}")
                    : null;
                break;
            }

            default:
                throw new ActionException($"Unsupported device action '{context.Name}'.");
        }
    }

    private async Task PickFilesAsync(ActionContext context, FilePickSource? sourceOverride)
    {
        FilePickOptions options;
        try
        {
            options = FilePickOptions.Parse(context.Parameter);
        }
        catch (FormatException ex)
        {
            throw new ActionException($"{context.Name}: {ex.Message}", ex);
        }

        var scope = context.RequireScope();
        var errorKey = options.Key + ":error";
        var maxBytes = options.EffectiveMaxSize(_options.MaxFileSizeBytes);
        var files = await _device.PickFilesAsync(options, sourceOverride ?? options.Source, maxBytes, context.CancellationToken).ConfigureAwait(true);
        if (files.Count == 0)
        {
            return;
        }

        if (files.Count > options.MaxCount)
        {
            scope.Values[errorKey] = options.MaxCount == 1 ? "Select one file." : $"Select at most {options.MaxCount} files.";
            return;
        }

        foreach (var file in files)
        {
            if (file.Size > maxBytes)
            {
                scope.Values[errorKey] = $"The file is larger than {FilePickOptions.FormatSize(maxBytes)}.";
                return;
            }

            if (!options.IsAllowed(file.Name, file.ContentType, file.Size, out var reason))
            {
                scope.Values[errorKey] = reason;
                return;
            }
        }

        scope.Values[errorKey] = null;
        _picked.AddOrUpdate(scope, new Dictionary<string, IReadOnlyList<PickedFile>>(_picked.TryGetValue(scope, out var existing) ? existing : [], StringComparer.Ordinal)
        {
            [options.Key] = files,
        });

        if (options.UploadHandler is not { } handler)
        {
            scope.Values[options.Key] = files.Select(f => (object?)new Dictionary<string, object?>
            {
                ["name"] = f.Name,
                ["size"] = (decimal)f.Size,
                ["contentType"] = f.ContentType,
            }).ToList();
            return;
        }

        var host = _host() ?? throw new ActionException($"{context.Name}: uploads need the XamlR host.");
        await host.UploadFilesAsync(scope, options.Key, handler, files, context.CancellationToken).ConfigureAwait(true);
    }

    private static string RequireText(ActionContext context)
    {
        var text = context.Parameter ?? string.Empty;
        if (text.Length is 0 or > MaxTextLength)
        {
            throw new ActionException($"{context.Name} needs text of 1 to {MaxTextLength} characters.");
        }

        return text;
    }

    private static string RequireKey(ActionContext context)
    {
        var key = (context.Parameter ?? string.Empty).Trim();
        if (!LocalActionHandler.IsValidKey(key))
        {
            throw new ActionException($"{context.Name} needs a value key as its parameter; '{key}' is not valid.");
        }

        return key;
    }
}
