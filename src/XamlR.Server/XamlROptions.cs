using XamlR.Protocol;
using XamlR.Protocol.Xaml;

namespace XamlR.Server;

/// <summary>Global XamlR server options, configured through <c>AddXamlR(o =&gt; ...)</c>.</summary>
public sealed class XamlROptions
{
    /// <summary>Render mode used when neither the screen's <see cref="RenderModeAttribute"/> nor its <see cref="ScreenMeta"/> sets one. Default <see cref="RenderMode.Static"/>.</summary>
    public RenderMode DefaultRenderMode { get; set; } = RenderMode.Static;

    /// <summary>Sliding idle timeout of a session. Default 20 minutes.</summary>
    public TimeSpan SessionTimeout { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>Route prefix of every XamlR endpoint. Default <c>/_xamlr</c>.</summary>
    public string PathPrefix { get; set; } = XamlRConstants.DefaultPathPrefix;

    /// <summary>Number of recent event results kept per session for <c>EventId</c> idempotency. Default 64.</summary>
    public int EventCacheSize { get; set; } = 64;

    /// <summary>Maximum accepted HTTP request body in bytes; larger bodies get HTTP 413. Default 256 KiB. The only limit XamlR puts on a protocol message; the web server and proxies in front have their own.</summary>
    public long MaxRequestBodyBytes { get; set; } = 256 * 1024;

    /// <summary>Maximum incoming SignalR message size in bytes. Default 256 KiB.</summary>
    public long MaxHubMessageBytes { get; set; } = 256 * 1024;

    /// <summary>SignalR keep-alive ping interval. Default 15 seconds.</summary>
    public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Time after which a silent SignalR client is considered disconnected. Default 30 seconds.</summary>
    public TimeSpan ClientTimeoutInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// When <see langword="true"/>, every XamlR request must carry an authenticated <see cref="System.Security.Claims.ClaimsPrincipal"/>
    /// (HTTP 401 otherwise). Per-screen and per-action rules use the standard <c>[Authorize]</c> attribute. Default <see langword="false"/>.
    /// </summary>
    public bool RequireAuthenticatedUser { get; set; }

    /// <summary>
    /// Allow-lists applied to every outgoing XAML. The client's <c>SupportedControls</c> are added per session.
    /// Default <see cref="XamlSanitizerOptions.CreateDefault"/>.
    /// </summary>
    public XamlSanitizerOptions Sanitizer { get; set; } = XamlSanitizerOptions.CreateDefault();

    /// <summary>
    /// When <see langword="true"/> (default), every XamlR endpoint (hello, screen, event, template, hub, management)
    /// rejects requests that are not HTTPS (<c>HttpRequest.IsHttps</c>) with HTTP 400 and
    /// <c>[ErrorMessage{code:"bad_request", message:"HTTPS required"}]</c>; the hub negotiate is refused the same way.
    /// There is no redirect. Behind a TLS-terminating proxy call <c>UseForwardedHeaders</c> before <c>UseXamlR</c>.
    /// When <see langword="false"/>, a warning is logged at startup (use only for local development).
    /// </summary>
    public bool RequireHttps { get; set; } = true;

    /// <summary>
    /// Screen the app starts with (ARCHITECTURE §14): sent as <c>HelloAck.RootScreen</c> and used when a client requests the
    /// empty screen id. Default <see langword="null"/> (no root screen).
    /// </summary>
    public string? RootScreen { get; set; }

    /// <summary>
    /// Login screen, the counterpart of cookie authentication's <c>LoginPath</c>. When a screen, event, data or upload request fails with
    /// <c>unauthorized</c> and <see cref="XamlRResponseOptions.OnUnauthorized"/> does not replace the response, the client is navigated
    /// there (<c>Navigate</c> with <c>Replace</c>) and the requested screen is remembered for <c>ui.ReturnToRequested(...)</c>. Default
    /// <see langword="null"/>: the client only gets the error.
    /// </summary>
    public string? LoginScreen { get; set; }

    /// <summary>How long the cached view of the XAML store (stored screens, resource pack) is used before reloading. Default 5 seconds.</summary>
    public TimeSpan StoreCacheTtl { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Authorization policy required for XAML screens (stored in the XAML store or files under <see cref="ScreensPath"/>) unless
    /// <see cref="ScreenPolicies"/> names one. <see langword="null"/> (default) = <b>anonymous access allowed</b>: file and stored
    /// screens carry no attributes, so without this or a <see cref="ScreenPolicies"/> pattern anyone with a session can open them
    /// (<c>UseXamlR</c> logs a warning for such screens under sensitive-looking prefixes like <c>admin</c>). The policy name is
    /// checked at startup.
    /// </summary>
    public string? StoredScreenPolicy { get; set; }

    /// <summary>
    /// Policies by screen id pattern: an exact id or <c>*</c> wildcards matching any characters, including <c>/</c>. A pattern
    /// ending in <c>/*</c> also matches the bare prefix (<c>admin/*</c> covers <c>admin</c> and <c>admin/users/1</c>), while
    /// <c>admin*</c> is a plain prefix and also covers <c>administrator</c>. The most specific pattern wins: the most literal
    /// (non-<c>*</c>) characters, then the longer pattern, then ordinal order, so the choice is deterministic.
    /// For XAML screens the match replaces <see cref="StoredScreenPolicy"/>; for code screens it is required in addition to
    /// their <c>[Authorize]</c> attributes, <b>also for <c>[AllowAnonymous]</c> screens</b> (a pattern is the operator's override).
    /// Every policy name must be registered with <c>AddAuthorization</c>; <c>UseXamlR</c>/<c>MapXamlR</c> fail fast otherwise.
    /// </summary>
    public Dictionary<string, string> ScreenPolicies { get; } = new(StringComparer.Ordinal);

    /// <summary>Hooks that replace the default 401/403/not-found/error/update-required responses (ARCHITECTURE §12).</summary>
    public XamlRResponseOptions Responses { get; } = new();

    /// <summary>Folder (relative to the content root) searched for <c>.xaml</c> templates. Default <c>Templates</c>.</summary>
    public string TemplatesPath { get; set; } = "Templates";

    /// <summary>
    /// Folder of screen files (ARCHITECTURE §20): every <c>*.xaml</c> in it is a screen in the storage format (metadata in the root),
    /// its id comes from the file name (<c>MachineInfo.xaml</c> → <c>machine-info</c>, sub-folders become <c>/</c>), and
    /// <c>_theme.xaml</c> is the default resource pack. Read from the content root and from embedded resources
    /// <c>XamlR/Screens/…</c> of the screen assemblies (the package adds them automatically). Default <c>Screens</c>.
    /// </summary>
    public string ScreensPath { get; set; } = "Screens";

    /// <summary>
    /// Extra assemblies whose embedded <c>Screens/*.xaml</c> resources are screens (the application assembly and the assembly passed to
    /// <c>MapXamlR</c> are always included).
    /// </summary>
    public IList<System.Reflection.Assembly> ScreenAssemblies { get; } = new List<System.Reflection.Assembly>();

    /// <summary>
    /// When <see langword="true"/>, the server remembers custom controls the apps describe in hello (<c>ClientHello.Controls</c>):
    /// stored and file screens that use them compile, and they appear in the designer manifest, so the admin palette knows them
    /// without a <c>*.controls.json</c> manifest. Descriptors are capped in number and size, but <b>any client, including anonymous
    /// ones, can add entries</b> (and a changed descriptor invalidates the compiled-screen cache), so this is off by default: turn it
    /// on for development or a trusted fleet, and register server manifests (<c>AddControlManifest</c>) in production.
    /// Independent of this switch, a session's own descriptors are always used for that session's outgoing XAML.
    /// Default <see langword="false"/>.
    /// </summary>
    public bool LearnControlsFromClients { get; set; }

    /// <summary>Rate limits: all requests per remote address, events per session, and hello per remote address.</summary>
    public XamlRRateLimitOptions RateLimit { get; } = new();

    /// <summary>App-version compatibility checked in hello (minimum/latest version, update URL, per platform).</summary>
    public XamlRCompatibilityOptions Compatibility { get; } = new();

    /// <summary>
    /// XAML dialect that code screens are written for (default <see cref="XamlDialect.DefaultRequired"/>: decorative attributes of newer
    /// dialects such as <c>xr:Shared</c> are removed for older clients, see <see cref="XamlDialect.ForClient"/>). A client whose
    /// <c>DialectVersion</c> does not satisfy it gets the screen's fallback or <c>unsupported</c>.
    /// </summary>
    public string ScreenDialectVersion { get; set; } = XamlDialect.DefaultRequired;

    /// <summary>Maximum number of template hashes remembered per session as present in the client cache. Default 512.</summary>
    public int KnownTemplateHashLimit { get; set; } = 512;

    /// <summary>Maximum number of sanitized templates kept in server memory for <c>GET template/{hash}</c> and sanitizer reuse. Default 2048.</summary>
    public int TemplateCacheSize { get; set; } = 2048;

    /// <summary>
    /// Whether an event sends the values of the screen's data sources back to the server. Default <see langword="true"/> (a handler can read
    /// them in <c>UiEvent.Values</c>). Set <see langword="false"/> when handlers read only the screen's own values; events then carry only
    /// the user's input, without the lists and objects computed by <c>calc</c> rules (ARCHITECTURE §28).
    /// </summary>
    public bool EventsCarryData { get; set; } = true;

    /// <summary>
    /// Compresses XamlR JSON responses (gzip/brotli) when the client accepts it. Default <see langword="false"/>:
    /// compressing secrets together with attacker-influenced text over HTTPS enables BREACH-style attacks.
    /// </summary>
    public bool EnableResponseCompression { get; set; }
}

/// <summary>Startup compatibility rules evaluated against <c>ClientHello.AppVersion</c> (ARCHITECTURE §6).</summary>
public class XamlRAppVersionRule
{
    /// <summary>Lowest supported app version; older apps get <c>UpdateRequired</c> and no screens.</summary>
    public string? MinAppVersion { get; set; }

    /// <summary>Newest released app version; older apps get <c>UpdateRecommended</c>.</summary>
    public string? LatestAppVersion { get; set; }

    /// <summary>https URL of the store page for updating.</summary>
    public string? UpdateUrl { get; set; }

    /// <summary>Message shown with the update prompt.</summary>
    public string? Message { get; set; }
}

/// <summary>Global app-version rules plus optional per-platform overrides.</summary>
public sealed class XamlRCompatibilityOptions : XamlRAppVersionRule
{
    /// <summary>
    /// Per-platform rules keyed by <c>ClientHello.Platform</c> (case-insensitive, e.g. <c>Android</c>, <c>iOS</c>).
    /// Unset fields fall back to the global values.
    /// </summary>
    public Dictionary<string, XamlRAppVersionRule> Platforms { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Fixed-window rate limits applied by <c>UseXamlR()</c> and the hub.</summary>
public sealed class XamlRRateLimitOptions
{
    /// <summary>Turns rate limiting on or off. Default <see langword="true"/>.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Events, data loads and uploads accepted per session (or per remote address without a session) in one <see cref="Window"/>.
    /// Default 30.
    /// </summary>
    public int EventPermitLimit { get; set; } = 30;

    /// <summary>
    /// Requests of any kind (hello, screen, template, event, data, upload, hub hello/event/resume) accepted per remote address in
    /// one <see cref="Window"/>, applied in addition to the per-session limits, because the session header is chosen by the client.
    /// Clients behind one NAT share the limit. Carrier-grade NAT and offices put hundreds of devices behind one address, and opening a
    /// screen costs several requests (hello, screen, templates, data), so the default is generous: it stops floods from one host, not
    /// busy networks. Behind a reverse proxy call <c>UseForwardedHeaders</c> first so the real client address is used. Default 1000.
    /// </summary>
    public int RequestPermitLimitPerAddress { get; set; } = 1000;

    /// <summary>Hello requests accepted per remote address in one <see cref="Window"/>. Default 30.</summary>
    public int HelloPermitLimit { get; set; } = 30;

    /// <summary>Length of the fixed window. Default 1 second.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromSeconds(1);
}
