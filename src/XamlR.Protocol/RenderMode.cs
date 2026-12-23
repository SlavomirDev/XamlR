namespace XamlR.Protocol;

/// <summary>
/// How a screen is rendered and where its state lives. Mirrors Razor Components render modes.
/// </summary>
public enum RenderMode
{
    /// <summary>
    /// Request/response over HTTP. The server returns a batch of messages per request; state lives on the
    /// client (<c>Values</c>) and is sent back with every event.
    /// </summary>
    Static = 0,

    /// <summary>
    /// Persistent SignalR (WebSocket) connection. State lives in the server session; the server may push
    /// messages at any time.
    /// </summary>
    InteractiveServer = 1,

    /// <summary>
    /// HTTP plus declarative client-side rules (<c>visible</c>, <c>enabled</c>, <c>calc</c>, <c>validate</c>)
    /// and <c>local.*</c> actions evaluated on the device. Rules are a preview only; the server decides.
    /// </summary>
    InteractiveClient = 2,
}
