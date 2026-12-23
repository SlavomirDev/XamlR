using System.Text.Json;
using System.Text.Json.Serialization;

namespace XamlR.Protocol.Messages;

/// <summary>
/// A screen's reference to a named data source registered on the server (BFF), declared in authoring XAML as
/// <c>&lt;xr:Data&gt;&lt;xr:Source Key="videos" Name="videos.list" Parameters="page=1&amp;size=20" /&gt;&lt;/xr:Data&gt;</c>.
/// The server loads it while rendering (result in <c>Values[Key]</c>); in <see cref="RenderMode.InteractiveClient"/> the
/// client can reload it with the <c>data.load</c> / <c>data.append</c> actions (<c>GET {prefix}/data/{screenId}?key=...</c>).
/// </summary>
public sealed class DataSourceRef
{
    /// <summary>Value key that receives the data (no dots).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Registered data source name on the server, e.g. <c>videos.list</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Default parameters. The value <c>$parameter</c> is replaced by the screen's navigation parameter. A client reload
    /// may override only the parameters listed here.
    /// </summary>
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The value depends only on the user, the source name and the parameters, so every screen that references the same source
    /// gets the same value and the client caches it once for all of them (ARCHITECTURE §28). Set by the server from the
    /// source's registration.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Shared { get; set; }

    /// <summary>
    /// The value stays on the server: events do not send it back (<c>XamlROptions.EventsCarryData</c> is off; ARCHITECTURE §28).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NotSent { get; set; }
}

/// <summary>One item of <see cref="ClientSources"/>: a data source value, identified through a screen that declares the source.</summary>
public sealed class SourceRequest
{
    /// <summary>A screen that declares the source.</summary>
    public string ScreenId { get; set; } = string.Empty;

    /// <summary>The screen's navigation parameter.</summary>
    public string? Parameter { get; set; }

    /// <summary>The source's value key on that screen.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The tag of the client's cached value, if any.</summary>
    public string? Tag { get; set; }
}

/// <summary>The response to one <see cref="SourceRequest"/>.</summary>
public sealed class SourceValue
{
    /// <summary>The value; absent when the client's copy is current (<see cref="Same"/>) or the value is gone (<see cref="Gone"/>).</summary>
    public JsonElement? Value { get; set; }

    /// <summary>The tag of the value.</summary>
    public string? Tag { get; set; }

    /// <summary>The client's cached value is current.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Same { get; set; }

    /// <summary>The screen no longer declares the source, or the user may not see it; the client drops its cached value.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Gone { get; set; }
}

/// <summary>Describes an upload handler registered on the server (<c>AddUploadHandler</c>), for the designer (<c>device.pickFile</c> <c>upload=</c>).</summary>
public sealed class UploadHandlerDescriptor
{
    /// <summary>Handler name, e.g. <c>avatar.upload</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Human description.</summary>
    public string? Description { get; set; }

    /// <summary>Allowed types in <c>FilePickOptions.Types</c> syntax (<c>image/*</c>, <c>.pdf</c>); empty = any.</summary>
    public List<string> AllowedTypes { get; set; } = [];

    /// <summary>Maximum size of one file in bytes.</summary>
    public long MaxSizeBytes { get; set; }

    /// <summary>Maximum number of files per pick.</summary>
    public int MaxCount { get; set; } = 1;
}

/// <summary>Describes a data source registered on the server, for the designer palette (<see cref="Management.DesignerManifest.DataSources"/>).</summary>
public sealed class DataSourceDescriptor
{
    /// <summary>Name, e.g. <c>videos.list</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Human description.</summary>
    public string? Description { get; set; }

    /// <summary>Parameter names the source understands.</summary>
    public List<string> Parameters { get; set; } = [];

    /// <summary>Optional sample result (JSON text) so the designer can preview bindings.</summary>
    public string? SampleJson { get; set; }
}
