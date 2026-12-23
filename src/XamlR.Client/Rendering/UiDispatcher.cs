namespace XamlR.Client.Rendering;

/// <summary>Runs work on the UI thread. Replace in DI for custom hosts or tests.</summary>
public interface IUiDispatcher
{
    /// <summary>Runs <paramref name="action"/> on the UI thread and completes when it has finished.</summary>
    /// <param name="action">Work to run.</param>
    Task InvokeAsync(Func<Task> action);
}

/// <summary>Uses the MAUI application dispatcher; runs inline when already on the UI thread or when there is no application (unit tests).</summary>
internal sealed class MauiUiDispatcher : IUiDispatcher
{
    public Task InvokeAsync(Func<Task> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || !dispatcher.IsDispatchRequired)
        {
            return action();
        }

        return dispatcher.DispatchAsync(action);
    }
}

/// <summary>A surface that displays server screens: <see cref="XamlRView"/> (and <see cref="XamlRPage"/>, which hosts one).</summary>
public interface IScreenSurface
{
    /// <summary>Screen the surface shows or wants to show.</summary>
    string? ScreenId { get; }

    /// <summary>Navigation parameter for <see cref="ScreenId"/>.</summary>
    string? Parameter { get; }

    /// <summary>The page containing the surface, used for navigation.</summary>
    Page? HostPage { get; }

    /// <summary>Shows loaded screen content. Called on the UI thread.</summary>
    /// <param name="screenId">Screen id of the content (the surface adopts it).</param>
    /// <param name="content">Root view; its <c>BindingContext</c> is the screen's <see cref="DynamicViewModel"/>.</param>
    /// <param name="title">Optional title.</param>
    void Present(string screenId, View content, string? title);

    /// <summary>Shows a safe error view. Called on the UI thread.</summary>
    /// <param name="message">Safe message.</param>
    /// <param name="retry">Optional retry callback.</param>
    void PresentError(string message, System.Action? retry);

    /// <summary>
    /// Shows why the screen could not be displayed. Called on the UI thread. The default calls
    /// <see cref="PresentError"/> with the problem's message.
    /// </summary>
    /// <param name="problem">The failure and an optional retry callback.</param>
    void PresentProblem(XamlRProblem problem) => PresentError(problem.Message, problem.Retry);

    /// <summary>Switches the surface to another screen and loads it (used by <c>nav.replace</c> and root navigation).</summary>
    /// <param name="screenId">Screen id.</param>
    /// <param name="parameter">Navigation parameter.</param>
    void Navigate(string screenId, string? parameter);

    /// <summary>
    /// Called on the UI thread when the surface's screen is being (re)loaded, e.g. after navigating back to it. Content from an
    /// earlier visit should stop accepting taps, which the server would reject anyway. The default does nothing.
    /// </summary>
    void PresentLoading()
    {
    }
}
