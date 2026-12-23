using Microsoft.Extensions.Logging;
using XamlR.Client.Rendering;
using XamlR.Client.Xaml;

namespace XamlR.Client.Actions;

/// <summary>Navigation between server screens and native routes. Replace in DI to customize.</summary>
public interface INavigator
{
    /// <summary>Pushes a new host page showing <paramref name="screenId"/>.</summary>
    /// <param name="screenId">Screen id.</param>
    /// <param name="parameter">Navigation parameter.</param>
    Task PushAsync(string screenId, string? parameter);

    /// <summary>Shows <paramref name="screenId"/> in place of the current screen (same page).</summary>
    /// <param name="screenId">Screen id.</param>
    /// <param name="parameter">Navigation parameter.</param>
    Task ReplaceAsync(string screenId, string? parameter);

    /// <summary>Clears the navigation stack and shows <paramref name="screenId"/> as the root.</summary>
    /// <param name="screenId">Screen id.</param>
    /// <param name="parameter">Navigation parameter.</param>
    Task SetRootAsync(string screenId, string? parameter);

    /// <summary>Goes back <paramref name="count"/> pages (at least 1; stops at the root).</summary>
    /// <param name="count">Number of pages to pop.</param>
    Task BackAsync(int count);

    /// <summary>Navigates to a native Shell route. The caller has already checked the allow-list.</summary>
    /// <param name="route">Shell route (e.g. <c>settings</c> or <c>//main/settings</c>).</param>
    Task NavigateNativeAsync(string route);
}

/// <summary>
/// Default <see cref="INavigator"/> on top of MAUI navigation: works with a <see cref="NavigationPage"/> or a
/// <see cref="Shell"/>. Push/back use the navigation stack of the page that hosts the active screen.
/// </summary>
internal sealed class MauiNavigator(Func<UiHost> host, ILogger<MauiNavigator> logger) : INavigator
{
    public MauiNavigator(IServiceProvider services, ILogger<MauiNavigator> logger)
        : this(() => (UiHost)services.GetService(typeof(UiHost))!, logger)
    {
    }

    private UiHost Host => host();

    public async Task PushAsync(string screenId, string? parameter)
    {
        Rendering.ScreenProbe.Pushed();
        var navigation = CurrentNavigation();
        var page = new XamlRPage(Host, screenId, parameter);
        var capture = CaptureActive();
        if (capture is { Count: > 0 })
        {
            page.View.PushedFor(capture);
        }

        if (navigation is null)
        {
            SetWindowPage(new NavigationPage(page));
            return;
        }

        await navigation.PushAsync(page, Slides(capture)).ConfigureAwait(true);
    }

    public Task ReplaceAsync(string screenId, string? parameter)
    {
        var surface = Host.ActiveSurface;
        if (surface is null)
        {
            return SetRootAsync(screenId, parameter);
        }

        surface.Navigate(screenId, parameter);
        return Task.CompletedTask;
    }

    public async Task SetRootAsync(string screenId, string? parameter)
    {
        var navigation = CurrentNavigation();
        var capture = CaptureActive();
        if (navigation is not null && navigation.NavigationStack.Count > 1)
        {
            await navigation.PopToRootAsync(false).ConfigureAwait(true);
        }

        // Shell keeps null at NavigationStack[0]; its root is the current content page once the stack is popped.
        var root = navigation?.NavigationStack.FirstOrDefault(p => p is not null) ?? Shell.Current?.CurrentPage;
        if (root is XamlRPage xamlrPage)
        {
            HandOver(capture, xamlrPage);
            xamlrPage.Navigate(screenId, parameter);
            return;
        }

        if (Shell.Current is null)
        {
            var page = new XamlRPage(Host, screenId, parameter);
            HandOver(capture, page);
            SetWindowPage(new NavigationPage(page));
            return;
        }

        // A Shell whose root is native: push the screen and drop everything between.
        await PushAsync(screenId, parameter).ConfigureAwait(true);
        var stack = Shell.Current.Navigation.NavigationStack;
        for (var i = stack.Count - 2; i >= 1; i--)
        {
            if (stack[i] is { } page)
            {
                Shell.Current.Navigation.RemovePage(page);
            }
        }
    }

    public async Task BackAsync(int count)
    {
        var navigation = CurrentNavigation();
        if (navigation is null)
        {
            logger.LogWarning("XamlR: back requested but there is no navigation stack.");
            return;
        }

        count = Math.Max(1, count);
        var poppable = navigation.NavigationStack.Count - 1;
        if (poppable <= 0)
        {
            logger.LogInformation("XamlR: back requested on the root page; ignored.");
            return;
        }

        // The page that will be uncovered gets the shared elements of the page on display before anything moves; without a pair for any of them there it is uncovered as the platform does it.
        var uncovered = navigation.NavigationStack[poppable - Math.Min(count, poppable)];
        var capture = CaptureActive();
        if (capture is not null && uncovered is XamlRPage { View: var view } && !view.Pairs(capture))
        {
            capture = null;
        }

        HandOver(capture, uncovered);
        if (count >= poppable)
        {
            await navigation.PopToRootAsync(Slides(capture)).ConfigureAwait(true);
            return;
        }

        for (var i = 0; i < count - 1; i++)
        {
            var stack = navigation.NavigationStack;
            navigation.RemovePage(stack[stack.Count - 2]);
        }

        await navigation.PopAsync(Slides(capture)).ConfigureAwait(true);
    }

    public Task NavigateNativeAsync(string route)
    {
        if (Shell.Current is { } shell)
        {
            return shell.GoToAsync(route);
        }

        logger.LogError("XamlR: nav.native needs a Shell; route '{Route}' ignored.", route);
        return Task.CompletedTask;
    }

    private INavigation? CurrentNavigation()
    {
        if (Shell.Current is { } shell)
        {
            return shell.Navigation;
        }

        var page = Host.ActiveSurface?.HostPage ?? Application.Current?.Windows.FirstOrDefault()?.Page;
        for (var current = page as Element; current is not null; current = current.Parent)
        {
            if (current is NavigationPage navigationPage)
            {
                return navigationPage.Navigation;
            }
        }

        return null;
    }

    // Shared elements (ARCHITECTURE §29) of the screen on display, taken before the engine pushes or pops a page.
    private SharedFlightCapture? CaptureActive() => (Host.ActiveSurface as XamlRView)?.CaptureForFlight();

    /// <summary>
    /// Whether a push or pop slides the page in natively. When the screen on display has shared elements, the page changes in place
    /// instead: the frame stays, the shared elements fly, the rest fades in (ScreenFadeIn) — a sliding page would carry the flying
    /// elements sideways with it.
    /// </summary>
    internal static bool Slides(SharedFlightCapture? capture) => capture is not { Count: > 0 };

    // The page that comes to the front flies its shared elements from the capture when it shows its screen.
    private static void HandOver(SharedFlightCapture? capture, Page? page)
    {
        if (capture is not null && page is XamlRPage xamlrPage)
        {
            xamlrPage.View.FlyFrom(capture);
        }
    }

    private static void SetWindowPage(Page page)
    {
        var window = Application.Current?.Windows.FirstOrDefault();
        if (window is not null)
        {
            window.Page = page;
        }
    }
}
