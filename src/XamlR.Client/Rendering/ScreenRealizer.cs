using System.Diagnostics;

namespace XamlR.Client.Rendering;

/// <summary>
/// Makes the platform views of a built screen before it is shown (ARCHITECTURE §30). A view of MAUI gets its handler, and with it its
/// UIView, Android View or WinUI element, only when it is put into a window; for a screen of some hundred elements that took most of the
/// frame it appeared in (iOS simulator, a page of a section: 150–300 ms of a 580 ms frame). Made ahead with the same
/// <see cref="IMauiContext"/> the view will be shown with, the handlers are taken as they are when the screen is attached.
/// </summary>
internal static class ScreenRealizer
{
    /// <summary>The context the screens of <paramref name="surface"/> are shown with: its own, else the first window's; null without a window (unit tests).</summary>
    public static IMauiContext? ContextFor(IScreenSurface? surface)
    {
#if IOS || ANDROID || MACCATALYST || WINDOWS
        if (surface is IElement { Handler.MauiContext: { } own })
        {
            return own;
        }

        return Application.Current?.Windows.Select(static w => w.Handler?.MauiContext).FirstOrDefault(static c => c is not null);
#else
        _ = surface;
        return null;
#endif
    }

    /// <summary>Makes every platform view of <paramref name="root"/> now.</summary>
    public static void Realize(View root, IMauiContext context)
    {
        foreach (var view in Order(root))
        {
            Make(view, context);
        }
    }

    /// <summary>
    /// Makes the platform views of <paramref name="root"/> a few at a time: children before their parent, so a parent only takes views
    /// already made; after <paramref name="slice"/> on the UI thread it waits for <paramref name="turn"/>. Stops when
    /// <paramref name="wanted"/> says the screen is no longer worth it (shown meanwhile — then the window made the rest — or let go).
    /// </summary>
    /// <returns>Whether every view was made.</returns>
    public static async Task<bool> RealizeAsync(View root, IMauiContext context, TimeSpan slice, Func<Task> turn, Func<bool> wanted)
    {
        var order = Order(root);
        var watch = Stopwatch.StartNew();
        foreach (var view in order)
        {
            if (watch.Elapsed >= slice)
            {
                await turn().ConfigureAwait(true);
                watch.Restart();
            }

            if (!wanted())
            {
                return false;
            }

            Make(view, context);
        }

        return true;
    }

    // Post-order over what a handler puts into its own platform view: the children of a layout and the content of a content view (a
    // ContentView, a Border, a ScrollView). Anything else a control holds (a stroke shape, the items of its own templates) is its handler's.
    private static List<IView> Order(IView root)
    {
        var order = new List<IView>();
        var stack = new Stack<(IView View, bool Open)>();
        stack.Push((root, false));
        while (stack.Count > 0)
        {
            var (view, open) = stack.Pop();
            if (open)
            {
                order.Add(view);
                continue;
            }

            stack.Push((view, true));
            switch (view)
            {
                case Microsoft.Maui.ILayout layout:
                    for (var i = layout.Count - 1; i >= 0; i--)
                    {
                        stack.Push((layout[i], false));
                    }

                    break;
                case IContentView { PresentedContent: IView content }:
                    stack.Push((content, false));
                    break;
            }
        }

        return order;
    }

    private static void Make(IView view, IMauiContext context)
    {
#if IOS || ANDROID || MACCATALYST || WINDOWS
        if (view.Handler is { MauiContext: var made } && ReferenceEquals(made, context))
        {
            return;
        }

        try
        {
            Microsoft.Maui.Platform.ElementExtensions.ToHandler(view, context);
        }
        catch (Exception)
        {
            // A view that cannot be made outside a window (no handler for it, a handler that needs one) is made when the screen is shown,
            // as without this; a real fault shows there.
        }
#else
        _ = view;
        _ = context;
#endif
    }
}
