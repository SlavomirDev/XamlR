namespace XamlR.Protocol.Management;

/// <summary>
/// A stored screen as returned by the management API: the authoring XAML (with <c>xr:Meta.*</c> in its root) and
/// storage bookkeeping. This is everything the server stores per screen.
/// </summary>
public sealed class ScreenRecord
{
    /// <summary>Screen id (<see cref="Authoring.ScreenIds"/>), e.g. <c>machine-info</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Authoring XAML (see <see cref="Authoring.AuthoringXaml"/>).</summary>
    public string Xaml { get; set; } = string.Empty;

    /// <summary>Opaque concurrency token of this content; send it back as <see cref="SaveScreenRequest.ExpectedETag"/>.</summary>
    public string ETag { get; set; } = string.Empty;

    /// <summary>Last change time (UTC).</summary>
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Authenticated user who saved it last, if known.</summary>
    public string? UpdatedBy { get; set; }

    /// <summary>
    /// Where the screen comes from: <see langword="null"/> for the store, otherwise the project file
    /// (e.g. <c>Screens/Home.xaml</c>) of a screen that has no store record yet. Such a record has an empty <see cref="ETag"/>,
    /// so saving it creates a store record that overrides the file; deleting that record brings the file back.
    /// </summary>
    public string? Source { get; set; }
}

/// <summary>One row of the screen list (<c>GET {prefix}/admin/screens</c>): record bookkeeping plus metadata read from the XAML root.</summary>
public sealed class ScreenSummary
{
    /// <summary>Screen id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary><c>xr:Meta.Title</c>.</summary>
    public string? Title { get; set; }

    /// <summary><c>xr:Meta.Version</c>.</summary>
    public int Version { get; set; }

    /// <summary><c>xr:Meta.RenderMode</c>, when set.</summary>
    public RenderMode? RenderMode { get; set; }

    /// <summary>Concurrency token.</summary>
    public string ETag { get; set; } = string.Empty;

    /// <summary>Last change time (UTC).</summary>
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Last editor.</summary>
    public string? UpdatedBy { get; set; }

    /// <summary>The project file of a screen that exists only as a file (see <see cref="ScreenRecord.Source"/>); <see langword="null"/> for stored screens.</summary>
    public string? Source { get; set; }
}

/// <summary>
/// Body of <c>PUT {prefix}/admin/screens/{id}</c> (create or replace) and <c>PUT {prefix}/admin/resources</c>.
/// </summary>
public sealed class SaveScreenRequest
{
    /// <summary>Authoring XAML to store. The server sets <c>xr:Meta.Version</c> itself.</summary>
    public string Xaml { get; set; } = string.Empty;

    /// <summary>
    /// Optimistic concurrency condition. The loaded <see cref="ScreenRecord.ETag"/> saves only if the record is unchanged
    /// (otherwise HTTP 409); an empty string creates only (409 if the record exists); <c>*</c> overwrites any existing version.
    /// When <see langword="null"/>, the <c>If-Match</c> header is used instead; with neither, the save is accepted only if the
    /// record does not exist yet (otherwise HTTP 428).
    /// </summary>
    public string? ExpectedETag { get; set; }
}

/// <summary>Body of <c>POST {prefix}/admin/validate</c>.</summary>
public sealed class ValidateScreenRequest
{
    /// <summary>Authoring XAML to validate (nothing is stored).</summary>
    public string Xaml { get; set; } = string.Empty;

    /// <summary>
    /// When <see langword="true"/>, the XAML is validated as a resource pack (<c>ResourceDictionary</c> root) instead of a screen.
    /// </summary>
    public bool IsResourcePack { get; set; }
}
