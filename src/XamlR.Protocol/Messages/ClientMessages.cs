using System.Text.Json;
using System.Text.Json.Serialization;

namespace XamlR.Protocol.Messages;

/// <summary>
/// Base type of every message sent from the client to the server. Serialized polymorphically with the
/// discriminator property <c>t</c>.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(ClientHello), "hello")]
[JsonDerivedType(typeof(ClientEvent), "event")]
[JsonDerivedType(typeof(Resume), "resume")]
[JsonDerivedType(typeof(ClientReplay), "replay")]
[JsonDerivedType(typeof(ClientSources), "sources")]
public abstract class ClientMessage
{
}

/// <summary>First message of a session: announces the client's capabilities.</summary>
public sealed class ClientHello : ClientMessage
{
    /// <summary>Application version (semver), used for <c>[MinAppVersion]</c> screen variants.</summary>
    public string AppVersion { get; set; } = "0.0.0";

    /// <summary>Protocol version spoken by the client.</summary>
    public string ProtocolVersion { get; set; } = Protocol.ProtocolVersion.Current;

    /// <summary>Client-side actions the app can execute (e.g. <c>device.camera</c>), used for <c>[RequiresActions]</c>.</summary>
    public List<string> SupportedActions { get; set; } = [];

    /// <summary>Registered custom control aliases (see <c>AddControl</c>).</summary>
    public List<string> SupportedControls { get; set; } = [];

    /// <summary>
    /// Allow-list descriptors (attributes, property elements, URL attributes, version) of the registered custom controls, so the
    /// server and the designer learn them without a separate manifest. The server uses them only for this session's outgoing XAML
    /// (a manifest registered on the server wins) and caps their number and size; the client's own sanitizer stays authoritative.
    /// Clients without descriptor support send an empty list.
    /// </summary>
    public List<Xaml.XamlControlDescriptor> Controls { get; set; } = [];

    /// <summary>
    /// <see cref="Caching.ControlsHash"/> of the app's descriptors. Once the server has acknowledged the same hash, the client
    /// omits <see cref="Controls"/> (ARCHITECTURE §28).
    /// </summary>
    public string? ControlsHash { get; set; }

    /// <summary>Render modes the client has enabled. Empty means <see cref="RenderMode.Static"/> only.</summary>
    public List<RenderMode> SupportedRenderModes { get; set; } = [];

    /// <summary>Platform name: <c>Android</c>, <c>iOS</c>, <c>MacCatalyst</c>, <c>WinUI</c>, or <c>Test</c>.</summary>
    public string Platform { get; set; } = string.Empty;

    /// <summary>IETF language tag, e.g. <c>ru-RU</c>.</summary>
    public string Locale { get; set; } = string.Empty;

    /// <summary>Existing session id to continue, if the client has one.</summary>
    public string? SessionId { get; set; }

    /// <summary>Version of the .NET MAUI runtime in the app (e.g. <c>10.0.101</c>), for template variant selection.</summary>
    public string? MauiVersion { get; set; }

    /// <summary>
    /// Version of the XAML dialect (allow-lists) the client's sanitizer implements; see <see cref="Xaml.XamlDialect"/>.
    /// The server never sends templates that require a newer dialect.
    /// </summary>
    public string DialectVersion { get; set; } = Xaml.XamlDialect.Version;

    /// <summary>Version of the resource pack the client has cached, if any; the server resends the pack only when it differs.</summary>
    public string? ResourcePackVersion { get; set; }

    /// <summary>
    /// Template hashes (<see cref="Caching.TemplateHash"/>) in the client's persistent cache, most recently used first,
    /// at most <see cref="Caching.TemplateHash.MaxAnnouncedHashes"/>. The server omits XAML for these templates.
    /// </summary>
    public List<string> CachedTemplateHashes { get; set; } = [];
}

/// <summary>A user action that must be handled by the server.</summary>
public sealed class ClientEvent : ClientMessage
{
    /// <summary>Session id obtained from <see cref="HelloAck"/>.</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>Screen that produced the event.</summary>
    public string ScreenId { get; set; } = string.Empty;

    /// <summary>Last revision the client applied. The server rejects events against an outdated screen.</summary>
    public long Rev { get; set; }

    /// <summary>Action name, e.g. <c>cart.setQty</c>.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Action parameter (from <c>CommandParameter</c> / <c>xr:Action.Parameter</c>).</summary>
    public string? Parameter { get; set; }

    /// <summary>Current client values. Untrusted input: the server must validate everything.</summary>
    public Dictionary<string, JsonElement> Values { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Unique id of this event. Retries reuse it; the server responds to duplicates from its cache without re-running the handler.</summary>
    public string EventId { get; set; } = string.Empty;
}

/// <summary>Sent after a reconnect to restore a server session.</summary>
public sealed class Resume : ClientMessage
{
    /// <summary>Session to resume.</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>Last revision the client applied.</summary>
    public long LastRev { get; set; }

    /// <summary>Screen the client is currently showing, if any.</summary>
    public string? ScreenId { get; set; }
}

/// <summary>Events queued while the server was unreachable, replayed in order (ARCHITECTURE §23).</summary>
public sealed class ClientReplay : ClientMessage
{
    /// <summary>Session id from <see cref="HelloAck"/>.</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>Queued events, oldest first.</summary>
    public List<QueuedEvent> Events { get; set; } = [];
}

/// <summary>
/// Requests the latest values of several shared data sources in one call, independent of the screen on display
/// (ARCHITECTURE §28). The response is a <see cref="SourceValues"/>.
/// </summary>
public sealed class ClientSources : ClientMessage
{
    /// <summary>Maximum number of items in one message.</summary>
    public const int MaxItems = 64;

    /// <summary>Session id from <see cref="HelloAck"/>.</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>The requested values.</summary>
    public List<SourceRequest> Items { get; set; } = [];
}

/// <summary>An event queued on the device while offline.</summary>
public sealed class QueuedEvent
{
    /// <summary>Unique id; the server applies each event at most once.</summary>
    public string EventId { get; set; } = string.Empty;

    /// <summary>Screen the action came from; it must list the action in <c>xr:Meta.OfflineActions</c>.</summary>
    public string ScreenId { get; set; } = string.Empty;

    /// <summary>Action name.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Action parameter.</summary>
    public string? Parameter { get; set; }

    /// <summary>Screen values at the moment of the action.</summary>
    public Dictionary<string, JsonElement> Values { get; set; } = new(StringComparer.Ordinal);

    /// <summary>When the user performed the action (exposed to server handlers as <c>UiEvent.QueuedAt</c>).</summary>
    public DateTimeOffset QueuedAt { get; set; }
}
