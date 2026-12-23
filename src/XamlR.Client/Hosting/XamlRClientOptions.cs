using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using XamlR.Protocol;
using XamlR.Protocol.Xaml;

namespace XamlR.Client;

/// <summary>Options of the XamlR client, configured in <c>UseXamlR(o =&gt; ...)</c>.</summary>
public sealed class XamlRClientOptions
{
    /// <summary>
    /// Address of the XamlR server (BFF), e.g. <c>https://bff.example.com</c>. Must be https while
    /// <see cref="RequireHttps"/> is on (default). A path is allowed (<c>https://host/app/</c>); the endpoint prefix is appended.
    /// </summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>
    /// Name of the origin these options belong to (ARCHITECTURE §21): <see langword="null"/> for the server registered with
    /// <c>UseXamlR</c>, otherwise the name given to <see cref="XamlROrigins.GetOrAdd"/>.
    /// </summary>
    public string? Origin { get; internal set; }

    /// <summary>Returns a shallow copy of these options; <see cref="XamlROrigins"/> starts every named origin from a copy of the default options.</summary>
    /// <returns>The copy.</returns>
    public XamlRClientOptions Clone() => (XamlRClientOptions)MemberwiseClone();

    /// <summary>
    /// Render mode the app expects by default. Informational and kept for parity with the server API: the server's
    /// <c>ShowScreen.RenderMode</c> always decides how a screen behaves. Validated at startup: an interactive default
    /// requires the matching <c>AddInteractiveServer()</c>/<c>AddInteractiveClient()</c> call.
    /// </summary>
    public RenderMode DefaultRenderMode { get; set; } = RenderMode.Static;

    /// <summary>
    /// Returns the bearer token sent as <c>Authorization: Bearer ...</c> on HTTP requests and the hub connection, e.g.
    /// <c>o.AccessTokenProvider = sp =&gt; sp.GetRequiredService&lt;IAuth&gt;().GetTokenAsync();</c>. A <see langword="null"/>
    /// provider, or a <see langword="null"/>/empty token, sends no token.
    /// </summary>
    /// <remarks>
    /// Declared nullable-oblivious on purpose: providers returning <c>Task&lt;string&gt;</c> and <c>Task&lt;string?&gt;</c> must both
    /// compile without nullability warnings (Task is invariant), so any token API can be plugged in.
    /// </remarks>
#nullable disable annotations
    public Func<IServiceProvider, Task<string>> AccessTokenProvider { get; set; }
#nullable restore annotations

    /// <summary>Endpoint prefix; must match the server. Default <see cref="XamlRConstants.DefaultPathPrefix"/>.</summary>
    public string PathPrefix { get; set; } = XamlRConstants.DefaultPathPrefix;

    /// <summary>
    /// Requires HTTPS (default <see langword="true"/>): <see cref="BaseAddress"/> must be https (checked at startup,
    /// <see cref="InvalidOperationException"/> otherwise), so the hub uses wss and every URL the client fetches from the server
    /// (screens, events, the template endpoint) is https; images in server XAML must be literal https URLs either way.
    /// Set to <see langword="false"/> only for local development (e.g. the Android emulator talking to
    /// <c>http://10.0.2.2:5080</c>); a warning is then logged once at startup.
    /// </summary>
    public bool RequireHttps { get; set; } = true;

    /// <summary>
    /// Optional certificate pinning hook applied to HTTP requests and the hub connection. Receives the server
    /// certificate, chain and the platform policy errors; return <see langword="true"/> to accept. When set it
    /// replaces default validation, so check the <see cref="SslPolicyErrors"/> argument yourself.
    /// </summary>
    public Func<X509Certificate2?, X509Chain?, SslPolicyErrors, bool>? ServerCertificateValidator { get; set; }

    /// <summary>
    /// Optional factory for the HTTP message handler (advanced: custom platform handler, proxies, tests). When set,
    /// <see cref="ServerCertificateValidator"/> is not applied to HTTP requests automatically.
    /// </summary>
    public Func<HttpMessageHandler>? HttpMessageHandlerFactory { get; set; }

    /// <summary>
    /// Hosts that <c>device.openUrl</c> may open (case-insensitive; <c>*.example.com</c> matches the host and its sub-domains). The scheme
    /// must always be https. When empty, only the host of <see cref="BaseAddress"/> is allowed, unless
    /// <see cref="AllowAnyUrlHost"/> is set. Add store hosts (e.g. <c>apps.apple.com</c>, <c>play.google.com</c>) here if the
    /// update page or <c>XamlRClient.UpdateAvailable</c> should open <c>UpdateUrl</c>.
    /// </summary>
    public ISet<string> AllowedUrlHosts { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Lets <c>device.openUrl</c> open https URLs on any host while <see cref="AllowedUrlHosts"/> is empty.
    /// Default <see langword="false"/>: an empty list allows only the host of <see cref="BaseAddress"/>.
    /// Ignored when <see cref="AllowedUrlHosts"/> has entries.
    /// </summary>
    public bool AllowAnyUrlHost { get; set; }

    /// <summary>
    /// <c>device.*</c> and <c>nav.native</c> actions that a server <c>DeviceCall</c> may run without a user gesture, e.g.
    /// <c>device.openUrl</c>. Empty (default) means none: those actions then run only from a user interaction with a screen
    /// (or from app code), so a malicious or intercepted server cannot open URLs, dial, read the location, write the clipboard
    /// or open a file picker on its own. Listed actions still go through their own allow-lists.
    /// </summary>
    public ISet<string> AllowedServerInitiatedActions { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Lets <c>device.call</c> dial numbers containing <c>*</c> or <c>#</c> (USSD / MMI service codes such as <c>*#06#</c>,
    /// which can change device or carrier settings). Default <see langword="false"/>.
    /// </summary>
    public bool AllowPhoneServiceCodes { get; set; }

    /// <summary>Shell routes that <c>nav.native</c> may navigate to. Empty (default) means none.</summary>
    public ISet<string> AllowedNativeRoutes { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Application version announced in <c>ClientHello</c>. Default: the platform app version, or <c>0.0.0</c>.</summary>
    public string? AppVersion { get; set; }

    /// <summary>Locale announced in <c>ClientHello</c>. Default: <see cref="System.Globalization.CultureInfo.CurrentUICulture"/>.</summary>
    public string? Locale { get; set; }

    /// <summary>Timeout of a single HTTP request. Default 30 seconds.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Delays between hub reconnect attempts. After the last delay the client keeps retrying with that delay.
    /// Default: 0, 2, 5, 10, 30 seconds.
    /// </summary>
    public IList<TimeSpan> ReconnectDelays { get; } =
    [
        TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30),
    ];

    /// <summary>
    /// Skips every <c>xr:Animate</c> animation (ARCHITECTURE §16); elements jump to their final state. Shared elements do not fly
    /// (§29): the new screen only fades in with <see cref="ScreenFadeIn"/>. Map it to the platform
    /// "reduce motion" accessibility setting if the app has one. Default <see langword="false"/>.
    /// May be changed on the same options instance while the app runs (the person chose calmer motion in the app's settings): it is read
    /// at each animation, scroll effect and screen change, so the change takes effect at once.
    /// </summary>
    public bool ReduceMotion { get; set; }

    /// <summary>
    /// How fast every motion XamlR runs goes: the steps and delays of <c>xr:Animate</c> (ARCHITECTURE §16), a flight of shared elements
    /// (§29), <see cref="ScreenFadeIn"/> (§30) and a change of screens (§32). Lengths are divided by it: 1 (default) — as written,
    /// 0.25 — four times slower, 2 — twice as fast. Kept within 0.1…4. Screens and the dialect do not change. Like
    /// <see cref="ReduceMotion"/> it may be changed on the same options instance while the app runs: it is read at each motion, so the
    /// next one already runs at the new speed. What follows the finger (scroll effects, §33) and what the platform moves itself has no
    /// length of XamlR's and keeps its speed.
    /// </summary>
    public double MotionSpeed { get; set; } = 1;

    /// <summary>
    /// When a surface reattaches to the screen it already shows (a tab selected again, a page uncovered by going back), requests
    /// the screen again in the background so its values are fresh (ARCHITECTURE §22). The current screen stays until the response
    /// arrives, and stays if the server is unreachable. InteractiveServer screens are not re-requested: the server keeps them
    /// up to date. Default <see langword="false"/>: the current screen is kept as is.
    /// </summary>
    public bool RefreshOnReturn { get; set; }

    /// <summary>
    /// Creates the view shown when a screen cannot be displayed (offline with no saved copy, sign-in required, app too old, ...),
    /// so it matches the app's language and design (ARCHITECTURE §24). Return <see langword="null"/> to use the built-in view.
    /// Called on the UI thread; call <see cref="XamlRProblem.Retry"/> from a button to try again. Default <see langword="null"/>.
    /// </summary>
    public Func<XamlRProblem, View?>? ErrorView { get; set; }

    /// <summary>
    /// Creates the view shown while a screen loads and there is no previous screen to keep, i.e. the first screen of a page or view
    /// (for example a skeleton in the app's colors; ARCHITECTURE §25). Navigating within the same view keeps the current screen
    /// instead, non-interactive until the next one arrives. Return <see langword="null"/> to use the built-in spinner. Called on
    /// the UI thread. Default <see langword="null"/>.
    /// </summary>
    public Func<View?>? LoadingView { get; set; }

    /// <summary>
    /// Behavior when navigating to another screen in the same view (<c>nav.replace</c>, switching tabs): <see langword="true"/>
    /// keeps the current screen visible but non-interactive until the next one is presented; <see langword="false"/> shows
    /// <see cref="LoadingView"/> immediately, so the tap gets visible feedback. Default <see langword="true"/>.
    /// </summary>
    public bool KeepScreenWhileNavigating { get; set; } = true;

    /// <summary>
    /// How many built Static and InteractiveClient screens the host keeps after they leave the view. Returning to a kept screen
    /// (for example selecting a tab again) shows it immediately as it was left, without parsing and binding; the server's fresh
    /// response then updates its values in place (ARCHITECTURE §26). The least recently shown screen is evicted first.
    /// Default 0: every screen is rebuilt.
    /// </summary>
    public int KeepScreens { get; set; }

    /// <summary>
    /// Fade-in duration for a screen presented for the first time. Kept screens and values updated in place never fade.
    /// Default zero (no fade).
    /// </summary>
    public TimeSpan ScreenFadeIn { get; set; }

    /// <summary>
    /// A screen built ahead (<see cref="Rendering.UiHost.Prepare"/>, <see cref="Rendering.UiHost.PrepareAsync"/>) also gets its platform
    /// views then, not when it is first shown (ARCHITECTURE §30): putting a screen of some hundred elements on the display took most of
    /// the frame it appeared in. Default <see langword="true"/>.
    /// </summary>
    public bool RealizeAhead { get; set; } = true;

    /// <summary>
    /// How long <see cref="Rendering.UiHost.PrepareAsync"/> may hold the UI thread at a time while it makes platform views, before it lets
    /// a frame be drawn (ARCHITECTURE §30). Default 6 ms.
    /// </summary>
    public TimeSpan PrepareSlice { get; set; } = TimeSpan.FromMilliseconds(6);

    /// <summary>
    /// How <see cref="Rendering.UiHost.PrepareAsync"/> waits between its steps; it completes on the UI thread when the next step may run.
    /// An app may wait for the person to stop touching the screen here (on iOS: the default mode of the main run loop, which a scroll
    /// leaves). <see langword="null"/> (default): the next turn of the UI thread.
    /// </summary>
    public Func<CancellationToken, Task>? PrepareTurn { get; set; }

    /// <summary>
    /// Shared elements (<c>xr:Shared</c>, ARCHITECTURE §29): when a view replaces its screen (<c>nav.replace</c>, tabs, kept screens,
    /// and the pages the engine pushes or pops for <c>nav.push</c>/<c>nav.back</c>), an element of the new screen whose key was on the
    /// old one flies from the old element's bounds to its own on a spring (response 0.4 s, damping 1); the rest of the screen fades
    /// in with <see cref="ScreenFadeIn"/> as before. Nothing flies when <see cref="ReduceMotion"/> is set. Default <see langword="true"/>.
    /// </summary>
    public bool SharedFlights { get; set; } = true;

    /// <summary>
    /// Read-only server actions (for example loading a device's details or a list of scenes). The response of each is stored on the
    /// device per screen and parameter, applied immediately the next time the action is invoked, then replaced by the server's fresh
    /// response; it stays while the server is unreachable (ARCHITECTURE §27). Never list an action that changes state. Default empty.
    /// </summary>
    public ISet<string> RememberedActions { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Maximum number of saved screens (and, separately, remembered responses) per origin on the device; least recently used are evicted first. Default 200.</summary>
    public int OfflineMaxEntries { get; set; } = 200;

    /// <summary>Maximum total size in bytes of an origin's saved screens on the device; least recently used are evicted first. Default 24 MiB.</summary>
    public long OfflineMaxBytes { get; set; } = 24L * 1024 * 1024;

    /// <summary>
    /// Shows the saved copy of a screen immediately and requests the fresh one in the background (ARCHITECTURE §23). Otherwise
    /// the saved copy is shown only when the server is unreachable. Default <see langword="false"/>.
    /// </summary>
    public bool OfflineFirst { get; set; }

    /// <summary>Maximum number of templates in the persistent template cache (ARCHITECTURE §10). Default 200.</summary>
    public int TemplateCacheMaxEntries { get; set; } = 200;

    /// <summary>Maximum total size of the persistent template cache in bytes. Default 8 MiB.</summary>
    public long TemplateCacheMaxBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>Number of times an event is re-sent (with the same <c>EventId</c>) after a transport failure. Default 2.</summary>
    public int EventRetryCount { get; set; } = 2;

    /// <summary>
    /// Hard cap for one picked file in bytes (<c>device.pickFile</c>, <c>device.camera</c> with options; ARCHITECTURE §19). The
    /// effective limit is the smaller of this and the action's <c>maxSize</c>. Default 25 MiB.
    /// </summary>
    public long MaxFileSizeBytes { get; set; } = 25L * 1024 * 1024;

    /// <summary>
    /// Extends the client-side XAML allow-lists (second line of defence, independent of the server). Registered control
    /// aliases are added automatically. Only extend; never remove the built-in restrictions.
    /// </summary>
    public Action<XamlSanitizerOptions>? ConfigureSanitizer { get; set; }

    /// <summary>Validates the options and throws <see cref="InvalidOperationException"/> with a clear message when invalid.</summary>
    /// <param name="interactiveServer">Whether <c>AddInteractiveServer()</c> was called.</param>
    /// <param name="interactiveClient">Whether <c>AddInteractiveClient()</c> was called.</param>
    public void Validate(bool interactiveServer, bool interactiveClient)
    {
        if (BaseAddress is null || !BaseAddress.IsAbsoluteUri)
        {
            throw new InvalidOperationException("XamlR: BaseAddress must be an absolute URI.");
        }

        var scheme = BaseAddress.Scheme;
        if (scheme != Uri.UriSchemeHttps && !(!RequireHttps && scheme == Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException(RequireHttps
                ? $"XamlR: BaseAddress must use https (got '{scheme}'). Set RequireHttps = false only for local development."
                : $"XamlR: BaseAddress must use http or https (got '{scheme}').");
        }

        if (string.IsNullOrWhiteSpace(PathPrefix))
        {
            throw new InvalidOperationException("XamlR: PathPrefix must not be empty.");
        }

        if (RequestTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("XamlR: RequestTimeout must be positive.");
        }

        if (KeepScreens < 0)
        {
            throw new InvalidOperationException("XamlR: KeepScreens must not be negative.");
        }

        if (PrepareSlice <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("XamlR: PrepareSlice must be positive.");
        }

        if (EventRetryCount < 0)
        {
            throw new InvalidOperationException("XamlR: EventRetryCount must not be negative.");
        }

        if (DefaultRenderMode == RenderMode.InteractiveServer && !interactiveServer)
        {
            throw new InvalidOperationException("XamlR: DefaultRenderMode is InteractiveServer but AddInteractiveServer() was not called.");
        }

        if (DefaultRenderMode == RenderMode.InteractiveClient && !interactiveClient)
        {
            throw new InvalidOperationException("XamlR: DefaultRenderMode is InteractiveClient but AddInteractiveClient() was not called.");
        }
    }

    /// <summary>Builds an absolute endpoint URI: <c>{BaseAddress}/{PathPrefix}/{relative}</c>.</summary>
    /// <param name="relative">Path below the prefix, already escaped (may contain a query string).</param>
    public Uri BuildEndpoint(string relative)
    {
        if (BaseAddress is null)
        {
            throw new InvalidOperationException("XamlR: BaseAddress is not set.");
        }

        var root = BaseAddress.GetLeftPart(UriPartial.Path).TrimEnd('/');
        var prefix = PathPrefix.Trim('/');
        var text = prefix.Length == 0 ? $"{root}/{relative}" : $"{root}/{prefix}/{relative}";
        return new Uri(text, UriKind.Absolute);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <c>device.openUrl</c> may open <paramref name="host"/>: it matches
    /// <see cref="AllowedUrlHosts"/>, or (list empty) <see cref="AllowAnyUrlHost"/> is set or it is the host of
    /// <see cref="BaseAddress"/>.
    /// </summary>
    /// <param name="host">Host to check.</param>
    public bool IsOpenUrlHostAllowed(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (AllowedUrlHosts.Count > 0)
        {
            return IsHostAllowed(AllowedUrlHosts, host);
        }

        return AllowAnyUrlHost || (BaseAddress is { IsAbsoluteUri: true } b && string.Equals(b.Host, host, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="host"/> matches <paramref name="allowList"/> (an empty list allows all).</summary>
    /// <param name="allowList">Allowed hosts; entries starting with <c>*.</c> also match sub-domains.</param>
    /// <param name="host">Host to check.</param>
    public static bool IsHostAllowed(IEnumerable<string> allowList, string host)
    {
        ArgumentNullException.ThrowIfNull(allowList);
        var any = false;
        foreach (var allowed in allowList)
        {
            any = true;
            if (allowed.StartsWith("*.", StringComparison.Ordinal))
            {
                var bare = allowed.Substring(2);
                if (string.Equals(host, bare, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + bare, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return !any;
    }
}
