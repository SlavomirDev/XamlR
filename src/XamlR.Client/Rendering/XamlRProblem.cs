namespace XamlR.Client;

/// <summary>Why a screen could not be shown. The app can render its own view for it through <see cref="XamlRClientOptions.ErrorView"/> (ARCHITECTURE §24).</summary>
public enum XamlRProblemKind
{
    /// <summary>The server is unreachable (no network or server down) and no cached copy of the screen exists.</summary>
    Offline,

    /// <summary>The screen was received but cannot be shown (invalid markup or a template that failed to load).</summary>
    CannotDisplay,

    /// <summary>The server has no screen to show here.</summary>
    NoScreen,

    /// <summary>The screen needs a signed-in user.</summary>
    SignInRequired,

    /// <summary>The server no longer supports this app version.</summary>
    UpdateRequired,

    /// <summary>The live session could not be restored.</summary>
    SessionLost,

    /// <summary>Any other failure; <see cref="XamlRProblem.Message"/> describes it and may come from the server.</summary>
    Failed,
}

/// <summary>A screen that could not be shown: the failure kind, a client-side message (English) and, where useful, a retry callback.</summary>
/// <param name="Kind">What went wrong.</param>
/// <param name="Message">Non-sensitive, human-readable message (English; the server's message for <see cref="XamlRProblemKind.Failed"/>).</param>
/// <param name="Retry">Retries the load, or <see langword="null"/> when a retry cannot help.</param>
public sealed record XamlRProblem(XamlRProblemKind Kind, string Message, System.Action? Retry);
