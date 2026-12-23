using XamlR.Client.Rendering;
using XamlR.Protocol.Messages;

namespace XamlR.Client;

/// <summary>
/// Application-facing facade of the XamlR client (resolve it from DI): startup compatibility, update notifications and
/// errors. The engine itself is <see cref="UiHost"/>.
/// </summary>
public sealed class XamlRClient
{
    /// <summary>Creates the facade. Used by dependency injection.</summary>
    /// <param name="host">The engine.</param>
    public XamlRClient(UiHost host)
    {
        Host = host ?? throw new ArgumentNullException(nameof(host));
        host.UpdateAvailable += (_, e) => UpdateAvailable?.Invoke(this, e);
        host.Error += (_, e) => Error?.Invoke(this, e);
        host.Unauthorized += (_, e) => Unauthorized?.Invoke(this, e);
        host.Forbidden += (_, e) => Forbidden?.Invoke(this, e);
    }

    /// <summary>
    /// Raised (on the UI thread) when the server reports <see cref="AppCompatibility.UpdateRecommended"/> at startup: a newer app
    /// version exists but this one still works. The app decides how to tell the user (the sample shows a dismissible prompt).
    /// <see cref="AppCompatibility.UpdateRequired"/> is handled by the client itself with a blocking page.
    /// </summary>
    public event EventHandler<XamlRUpdateEventArgs>? UpdateAvailable;

    /// <summary>
    /// Raised (on the UI thread) when the server still responds with <c>unauthorized</c> after one token refresh and retry
    /// (ARCHITECTURE §12): the app should sign the user in again. Other server messages in the same response (e.g. a Navigate) are applied.
    /// </summary>
    public event EventHandler<XamlRAuthEventArgs>? Unauthorized;

    /// <summary>Raised (on the UI thread) when the server responds with <c>forbidden</c> (HTTP 403); not retried.</summary>
    public event EventHandler<XamlRAuthEventArgs>? Forbidden;

    /// <summary>Raised (on the UI thread) for server errors and transport failures; see <see cref="UiHost.Error"/>.</summary>
    public event EventHandler<XamlRErrorEventArgs>? Error;

    /// <summary>The engine.</summary>
    public UiHost Host { get; }

    /// <summary>Compatibility reported by the server in the last <c>HelloAck</c>.</summary>
    public AppCompatibility Compatibility => Host.Compatibility;

    /// <summary>Version of the applied resource pack, if any.</summary>
    public string? ResourcePackVersion => Host.ResourcePackVersion;

    /// <summary>Starts the client early (hello, cached resource pack) instead of waiting for the first screen.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    public Task StartAsync(CancellationToken cancellationToken = default) => Host.StartAsync(cancellationToken);
}

/// <summary>Details of <see cref="XamlRClient.UpdateAvailable"/>.</summary>
public sealed class XamlRUpdateEventArgs : EventArgs
{
    /// <summary>Creates the arguments from a <see cref="HelloAck"/>.</summary>
    /// <param name="ack">The server's hello response.</param>
    public XamlRUpdateEventArgs(HelloAck ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        Compatibility = ack.Compatibility;
        MinAppVersion = ack.MinAppVersion;
        LatestAppVersion = ack.LatestAppVersion;
        UpdateUrl = ack.UpdateUrl;
        Message = ack.Message;
    }

    /// <summary>The compatibility verdict.</summary>
    public AppCompatibility Compatibility { get; }

    /// <summary>Lowest supported app version, if the server sent it.</summary>
    public string? MinAppVersion { get; }

    /// <summary>Newest app version, if the server sent it.</summary>
    public string? LatestAppVersion { get; }

    /// <summary>Store URL (https) for the update. Open it with <c>UiHost.InvokeActionAsync("device.openUrl", url)</c> so the openUrl rules apply.</summary>
    public string? UpdateUrl { get; }

    /// <summary>Optional message for the prompt.</summary>
    public string? Message { get; }
}
