using System.Text.Json;
using System.Text.Json.Serialization;

namespace XamlR.Protocol.Messages;

/// <summary>
/// Base type of every message sent from the server to the client. Serialized polymorphically with the
/// discriminator property <c>t</c>. Always serialize through <see cref="Serialization.ProtocolSerializer"/>
/// so the discriminator is written and unknown message types are skipped instead of failing the batch.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(ShowScreen), "show")]
[JsonDerivedType(typeof(UpdateValues), "update")]
[JsonDerivedType(typeof(Navigate), "navigate")]
[JsonDerivedType(typeof(Back), "back")]
[JsonDerivedType(typeof(DeviceCall), "device")]
[JsonDerivedType(typeof(ReplaceNode), "replace")]
[JsonDerivedType(typeof(ErrorMessage), "error")]
[JsonDerivedType(typeof(ResumeAck), "resumeAck")]
[JsonDerivedType(typeof(HelloAck), "helloAck")]
[JsonDerivedType(typeof(ResourcePack), "resources")]
[JsonDerivedType(typeof(ReplayAck), "replayAck")]
[JsonDerivedType(typeof(SetTicket), "ticket")]
[JsonDerivedType(typeof(StaleSources), "stale")]
[JsonDerivedType(typeof(SourceValues), "sources")]
public abstract class ServerMessage
{
}

/// <summary>Replaces the whole content of the current screen host with new XAML and values.</summary>
public sealed class ShowScreen : ServerMessage
{
    /// <summary>Screen identifier (route), e.g. <c>cart</c>.</summary>
    public string ScreenId { get; set; } = string.Empty;

    /// <summary>Session revision of this message. Clients ignore messages with a revision lower than the current one.</summary>
    public long Rev { get; set; }

    /// <summary>Render mode the server chose for this screen (after attribute/meta/default resolution and client capability checks).</summary>
    public RenderMode RenderMode { get; set; }

    /// <summary>Optional page title.</summary>
    public string? Title { get; set; }

    /// <summary>Navigation parameter the screen was opened with, echoed back.</summary>
    public string? Parameter { get; set; }

    /// <summary>XAML whose root element is <c>ContentView</c>. Must pass the XAML sanitizer on both sides.</summary>
    public string Xaml { get; set; } = string.Empty;

    /// <summary>Initial values (keys must not contain <c>.</c>). Bound as <c>{Binding Values[key]}</c>.</summary>
    public Dictionary<string, JsonElement> Values { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Declarative client rules (used in <see cref="RenderMode.InteractiveClient"/>; ignored otherwise).</summary>
    public List<ScreenRule> Rules { get; set; } = [];

    /// <summary>
    /// Content hash of <see cref="Xaml"/> + <see cref="Rules"/> (<see cref="Caching.TemplateHash.Compute"/>). When the
    /// server knows the client already has this template cached, <see cref="Xaml"/> is empty and <see cref="Rules"/>
    /// is empty; the client takes both from its cache, or fetches them from <c>GET {prefix}/template/{hash}</c> on a miss.
    /// </summary>
    public string? XamlHash { get; set; }

    /// <summary>
    /// Data sources the screen declares (already loaded into <see cref="Values"/>). In
    /// <see cref="RenderMode.InteractiveClient"/> the client may reload them by key with <c>data.load</c>/<c>data.append</c>.
    /// </summary>
    public List<DataSourceRef> DataSources { get; set; } = [];

    /// <summary>Server actions of this screen that may be queued while the server is unreachable (ARCHITECTURE §23).</summary>
    public List<string> OfflineActions { get; set; } = [];

    /// <summary>
    /// Tags of the shared data source values, by key (ARCHITECTURE §28). A key that has a tag but no entry in <see cref="Values"/>
    /// means the cached value the client announced is current.
    /// </summary>
    public Dictionary<string, string>? Tags { get; set; }

    /// <summary>Tag of the screen as a whole, excluding the revision and the shared source values (ARCHITECTURE §28).</summary>
    public string? Tag { get; set; }

    /// <summary>
    /// The screen matches the client's saved copy (the client sent this <see cref="Tag"/>). Only <see cref="Rev"/>, <see cref="Tags"/>
    /// and the values of changed sources are present; the client takes everything else from its saved copy.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Same { get; set; }
}

/// <summary>
/// Tells the client that an action changed these data sources, so its cached values for them are stale (ARCHITECTURE §28).
/// The client requests them again when their screen is shown or when it is idle.
/// </summary>
public sealed class StaleSources : ServerMessage
{
    /// <summary>Source names; a trailing <c>*</c> matches any ending (<c>shop.*</c>).</summary>
    public List<string> Names { get; set; } = [];
}

/// <summary>Response to <see cref="ClientSources"/>: one value per requested item, in the same order.</summary>
public sealed class SourceValues : ServerMessage
{
    /// <summary>The values.</summary>
    public List<SourceValue> Items { get; set; } = [];
}

/// <summary>Merges values into the current screen's value bag. A <c>null</c> JSON value removes the key.</summary>
public sealed class UpdateValues : ServerMessage
{
    /// <summary>Screen the update belongs to. Clients drop updates for a screen that is not displayed.</summary>
    public string ScreenId { get; set; } = string.Empty;

    /// <summary>Session revision of this message. Clients ignore messages with a revision lower than the current one.</summary>
    public long Rev { get; set; }

    /// <summary>Values to merge.</summary>
    public Dictionary<string, JsonElement> Values { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Tags of the values that belong to shared data sources of the screen, by key (ARCHITECTURE §28).</summary>
    public Dictionary<string, string>? Tags { get; set; }
}

/// <summary>Navigation style of a <see cref="Navigate"/> message.</summary>
public enum NavigateMode
{
    /// <summary>Push the screen on top of the navigation stack.</summary>
    Push = 0,

    /// <summary>Replace the current screen.</summary>
    Replace = 1,

    /// <summary>Clear the stack and make the screen the root.</summary>
    Root = 2,
}

/// <summary>Asks the client to navigate to another server screen. The client then loads it with <c>GET screen</c>.</summary>
public sealed class Navigate : ServerMessage
{
    /// <summary>Target screen identifier.</summary>
    public string ScreenId { get; set; } = string.Empty;

    /// <summary>Optional parameter passed to the target screen.</summary>
    public string? Parameter { get; set; }

    /// <summary>Navigation style.</summary>
    public NavigateMode Mode { get; set; }
}

/// <summary>Asks the client to go back.</summary>
public sealed class Back : ServerMessage
{
    /// <summary>Number of screens to pop (at least 1).</summary>
    public int Count { get; set; } = 1;
}

/// <summary>Asks the client to run a client-side action (normally <c>device.*</c>, <c>nav.*</c> or <c>local.*</c>).</summary>
public sealed class DeviceCall : ServerMessage
{
    /// <summary>Action name, e.g. <c>device.openUrl</c>. The client still applies its own allow-lists.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Action parameter.</summary>
    public string? Parameter { get; set; }
}

/// <summary>Replaces one named element (<c>x:Name</c>) of the current screen with new XAML.</summary>
public sealed class ReplaceNode : ServerMessage
{
    /// <summary>Screen the node belongs to.</summary>
    public string ScreenId { get; set; } = string.Empty;

    /// <summary>Session revision of this message.</summary>
    public long Rev { get; set; }

    /// <summary><c>x:Name</c> of the element to replace.</summary>
    public string NodeName { get; set; } = string.Empty;

    /// <summary>Content hash of <see cref="Xaml"/>; <see cref="Xaml"/> is empty when the client already has it cached (see <see cref="ShowScreen.XamlHash"/>).</summary>
    public string? XamlHash { get; set; }

    /// <summary>Replacement XAML fragment with a <c>ContentView</c> root. Must pass the XAML sanitizer.</summary>
    public string Xaml { get; set; } = string.Empty;
}

/// <summary>Reports a failure. Codes are listed in <see cref="ErrorCodes"/>; messages are safe for display.</summary>
public sealed class ErrorMessage : ServerMessage
{
    /// <summary>Machine-readable code, see <see cref="ErrorCodes"/>.</summary>
    public string Code { get; set; } = ErrorCodes.Internal;

    /// <summary>Human-readable, non-sensitive description.</summary>
    public string? Message { get; set; }

    /// <summary>The event this error responds to, if any.</summary>
    public string? EventId { get; set; }

    /// <summary>The screen this error relates to, if any.</summary>
    public string? ScreenId { get; set; }

    /// <summary>
    /// For <c>session_expired</c>: the session id the failed request carried. A client that has moved on to another session in the
    /// meantime (a sign-in, a concurrent restart) ignores the error instead of starting over again.
    /// </summary>
    public string? SessionId { get; set; }
}

/// <summary>Response to <see cref="Resume"/>.</summary>
public sealed class ResumeAck : ServerMessage
{
    /// <summary>The resumed session id.</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>Current session revision on the server.</summary>
    public long Rev { get; set; }

    /// <summary>
    /// <see langword="true"/> when the server still had the session; it then follows up with the current state
    /// (normally a fresh <see cref="ShowScreen"/>). <see langword="false"/> means the client must say hello again.
    /// </summary>
    public bool Resumed { get; set; }
}

/// <summary>Response to <see cref="ClientHello"/>.</summary>
public sealed class HelloAck : ServerMessage
{
    /// <summary>Session id to send with every subsequent request.</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>
    /// The session's user: a hash of the user id, or <see langword="null"/> when anonymous. A client that has cached screens and data
    /// of a different user discards them (ARCHITECTURE §28).
    /// </summary>
    public string? Person { get; set; }

    /// <summary>Hash under which the server knows the app's control descriptors; the next hello may omit them (ARCHITECTURE §28).</summary>
    public string? ControlsHash { get; set; }

    /// <summary>The server does not recognize the controls hash sent in the hello; the client must send hello again with the full descriptors.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ControlsWanted { get; set; }

    /// <summary>Protocol version spoken by the server.</summary>
    public string ProtocolVersion { get; set; } = Protocol.ProtocolVersion.Current;

    /// <summary>Session idle timeout in seconds, for client-side bookkeeping.</summary>
    public int SessionTimeoutSeconds { get; set; }

    /// <summary>Whether the server can serve this app version. Checked once at startup.</summary>
    public AppCompatibility Compatibility { get; set; } = AppCompatibility.Compatible;

    /// <summary>Lowest app version the server supports (for <see cref="AppCompatibility.UpdateRequired"/>).</summary>
    public string? MinAppVersion { get; set; }

    /// <summary>Newest app version known to the server (for <see cref="AppCompatibility.UpdateRecommended"/>).</summary>
    public string? LatestAppVersion { get; set; }

    /// <summary>https URL of the store page to update the app. The client applies its <c>openUrl</c> rules.</summary>
    public string? UpdateUrl { get; set; }

    /// <summary>Optional human-readable message for the update prompt.</summary>
    public string? Message { get; set; }

    /// <summary>XAML dialect version the server will use for this session (≤ the client's).</summary>
    public string DialectVersion { get; set; } = Xaml.XamlDialect.Version;

    /// <summary>
    /// Screen the app starts with (server option <c>RootScreen</c>), so the app can open
    /// <c>new XamlRPage()</c> without knowing ids. <see langword="null"/> when the server does not define one.
    /// </summary>
    public string? RootScreen { get; set; }
}

/// <summary>
/// XamlR Ticket, the protocol's <c>Set-Cookie</c>: sets or clears the sign-in ticket the client keeps (in secure storage) and
/// sends back in the <see cref="XamlRConstants.TicketHeader"/> header on every request and hub connection. The server sends it
/// when a handler signs the user in or out, when it renews a ticket (sliding expiration) and when it rejects one. The client
/// applies it before the messages that follow it in the same batch (normally a <see cref="Navigate"/>).
/// </summary>
public sealed class SetTicket : ServerMessage
{
    /// <summary>The opaque ticket (encrypted and signed by the server), or <see langword="null"/> to clear the stored ticket (signed out).</summary>
    public string? Ticket { get; set; }

    /// <summary>When the ticket expires, for client-side bookkeeping; the server enforces it anyway.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>
    /// The session continues under this new id. Signing in or out always issues a new session id, so an id seen before the
    /// sign-in is useless afterwards. <see langword="null"/> when the session id is unchanged.
    /// </summary>
    public string? SessionId { get; set; }
}

/// <summary>Result of the startup compatibility check reported in <see cref="HelloAck"/>.</summary>
public enum AppCompatibility
{
    /// <summary>The app is fully supported.</summary>
    Compatible = 0,

    /// <summary>The app works, but a newer version exists; the client may show a non-blocking prompt.</summary>
    UpdateRecommended = 1,

    /// <summary>The app is too old; the server serves no screens and the client must show a blocking update prompt.</summary>
    UpdateRequired = 2,
}

/// <summary>
/// Preset, versioned MAUI resources (styles, colors, shared <c>DataTemplate</c>/<c>ControlTemplate</c>s) that the
/// client merges into <c>Application.Current.Resources</c> and caches. Sent after <see cref="HelloAck"/> when the
/// client's cached <see cref="ClientHello.ResourcePackVersion"/> differs, and may be pushed later.
/// </summary>
public sealed class ResourcePack : ServerMessage
{
    /// <summary>Opaque version (e.g. a content hash or semver). Equal versions mean equal content.</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>XAML with a <c>ResourceDictionary</c> root; validated with <see cref="Xaml.XamlSanitizerOptions.CreateForResources"/>.</summary>
    public string Xaml { get; set; } = string.Empty;
}

/// <summary>Response to <see cref="ClientReplay"/>: one result per queued event (ARCHITECTURE §23).</summary>
public sealed class ReplayAck : ServerMessage
{
    /// <summary>Results in the order of the replayed events.</summary>
    public List<ReplayResult> Results { get; set; } = [];
}

/// <summary>The outcome of one queued event.</summary>
public sealed class ReplayResult
{
    /// <summary>The event id.</summary>
    public string EventId { get; set; } = string.Empty;

    /// <summary><see langword="true"/> when the event was applied, by this replay or an earlier delivery of the same id.</summary>
    public bool Ok { get; set; }

    /// <summary>Error code when not applied; the app drops the event because a retry would not succeed.</summary>
    public string? Code { get; set; }
}
