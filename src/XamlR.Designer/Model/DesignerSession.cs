using Microsoft.Extensions.Options;
using XamlR.Management.Client;
using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Model;

/// <summary>
/// Per-user designer state (scoped): the management client, the server manifest and the derived
/// <see cref="ElementCatalog"/>. Loaded by <c>&lt;DesignerManifestProvider&gt;</c> and cascaded to the other components.
/// </summary>
public sealed class DesignerSession
{
    private Task<bool>? _loading;

    /// <summary>Creates the session.</summary>
    /// <param name="client">Management client.</param>
    /// <param name="options">Designer options.</param>
    public DesignerSession(XamlRManagementClient client, IOptions<XamlRDesignerOptions> options)
    {
        Client = client ?? throw new ArgumentNullException(nameof(client));
        Options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Raised when the manifest was (re)loaded or the session went offline.</summary>
    public event Action? Changed;

    /// <summary>Management client.</summary>
    public XamlRManagementClient Client { get; }

    /// <summary>Designer options.</summary>
    public XamlRDesignerOptions Options { get; }

    /// <summary>Catalog for the loaded manifest, or <see langword="null"/> before <see cref="LoadManifestAsync"/> succeeds.</summary>
    public ElementCatalog? Catalog { get; private set; }

    /// <summary>Whether the catalog was built from the built-in default allow-lists by <see cref="UseOfflineManifest"/>.</summary>
    public bool IsOffline { get; private set; }

    /// <summary>Last error loading the manifest, or <see langword="null"/>.</summary>
    public string? Error { get; private set; }

    /// <summary>Whether the last failure was an authorization failure (401/403).</summary>
    public bool IsUnauthorized { get; private set; }

    /// <summary>Loads the manifest once (concurrent callers share the request); use <see cref="LoadManifestAsync"/> to reload.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    public Task<bool> EnsureLoadedAsync(CancellationToken cancellationToken = default)
        => Catalog is not null ? Task.FromResult(true) : _loading ??= LoadManifestAsync(cancellationToken);

    /// <summary>Loads (or reloads) the manifest from the server.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns><see langword="true"/> on success.</returns>
    public async Task<bool> LoadManifestAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var manifest = await Client.GetManifestAsync(cancellationToken).ConfigureAwait(false);
            Catalog = new ElementCatalog(manifest);
            IsOffline = false;
            Error = null;
            IsUnauthorized = false;
            return true;
        }
        catch (XamlRManagementException ex)
        {
            Error = ex.Message;
            IsUnauthorized = ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;
            return false;
        }
        catch (InvalidOperationException ex)
        {
            Error = ex.Message;
            return false;
        }
        finally
        {
            _loading = null;
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Switches to the built-in default allow-lists so XAML can be drafted and validated without a server. Nothing can
    /// be saved in this mode; the server may be stricter or know more controls.
    /// </summary>
    public void UseOfflineManifest()
    {
        Catalog = new ElementCatalog(DesignerManifest.FromSanitizerOptions(XamlSanitizerOptions.CreateDefault()));
        IsOffline = true;
        Changed?.Invoke();
    }
}
