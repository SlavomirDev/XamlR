using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Client.Rendering;
using XamlR.Client.Xaml;

namespace XamlR.Client;

/// <summary>
/// A view that shows a server screen. Set <see cref="ScreenId"/>; when the view is loaded it becomes the active surface and
/// the screen is fetched from the server. Use it inside native pages, or use <see cref="XamlRPage"/> for whole pages.
/// One XamlR screen is active at a time (the server tracks one current screen per session).
/// </summary>
public class XamlRView : ContentView, IScreenSurface
{
    /// <summary>Bindable property for <see cref="ScreenId"/>.</summary>
    public static readonly BindableProperty ScreenIdProperty =
        BindableProperty.Create(nameof(ScreenId), typeof(string), typeof(XamlRView), null, propertyChanged: OnScreenChanged);

    /// <summary>Bindable property for <see cref="Parameter"/>.</summary>
    public static readonly BindableProperty ParameterProperty =
        BindableProperty.Create(nameof(Parameter), typeof(string), typeof(XamlRView), null, propertyChanged: OnScreenChanged);

    // How long the current screen stays undimmed while the next one loads; a slower response dims it.
    private static readonly TimeSpan SlowLoad = TimeSpan.FromMilliseconds(400);

    private UiHost? _host;
    private bool _active;
    private bool _adopting;
    private View? _screen;
    private View? _loading;
    private int _waits;
    private bool _awaiting;
    private SharedFlightCapture? _pending;
    private SharedFlightRun? _flight;

    // How screens change (ARCHITECTURE §32): the change running, the side the next screen comes from, the screen that grew out of an element of the one before it.
    private ScreenTransition? _transition;
    private (ScreenTransition.Kind Motion, View Coming, double Now)? _turned;
    private int _slide;
    private Grown? _grown;
    private (string? Screen, string? Parameter) _shown;

    private sealed record Grown(WeakReference<View> Screen, string? FromScreen, string? FromParameter, ScreenMotion.Origin Origin);

    /// <summary>Creates a view that resolves <see cref="UiHost"/> from the application's services when activated.</summary>
    public XamlRView()
    {
        Content = CreateLoadingView();
        Loaded += (_, _) =>
        {
            if (AutoActivate)
            {
                Activate();
            }
        };
        Unloaded += (_, _) =>
        {
            if (AutoActivate)
            {
                Deactivate();
            }
        };
    }

    /// <summary>Creates a view bound to an explicit host.</summary>
    /// <param name="host">The XamlR host.</param>
    /// <param name="screenId">Screen to show.</param>
    /// <param name="parameter">Navigation parameter.</param>
    public XamlRView(UiHost host, string? screenId = null, string? parameter = null)
        : this()
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _adopting = true;
        Parameter = parameter;
        ScreenId = screenId;
        _adopting = false;
        // The host is known now, so the app's own LoadingView can be used.
        Content = CreateLoadingView();
    }

    /// <summary>Raised when presented content carries a title (used by <see cref="XamlRPage"/>).</summary>
    public event EventHandler<string?>? TitleChanged;

    /// <summary>
    /// Raised on the UI thread when the presented content changes: <see langword="true"/> when a server screen is presented,
    /// <see langword="false"/> when a problem view is shown. Lets the app update its own UI around the view (a tab bar, a title).
    /// </summary>
    public event EventHandler<bool>? Presented;

    /// <summary>Screen id (route) to show, e.g. <c>cart</c>.</summary>
    public string? ScreenId
    {
        get => (string?)GetValue(ScreenIdProperty);
        set => SetValue(ScreenIdProperty, value);
    }

    /// <summary>Navigation parameter passed to the screen (<c>?p=</c>).</summary>
    public string? Parameter
    {
        get => (string?)GetValue(ParameterProperty);
        set => SetValue(ParameterProperty, value);
    }

    /// <summary>
    /// When <see langword="true"/> (default) the view activates on <c>Loaded</c> and deactivates on <c>Unloaded</c>.
    /// <see cref="XamlRPage"/> turns this off and drives activation from page appearance instead.
    /// </summary>
    public bool AutoActivate { get; set; } = true;

    /// <summary>Whether this view is the active surface.</summary>
    public bool IsActive => _active;

    /// <inheritdoc />
    public Page? HostPage
    {
        get
        {
            for (Element? element = this; element is not null; element = element.Parent)
            {
                if (element is Page page)
                {
                    return page;
                }
            }

            return null;
        }
    }

    /// <summary>Makes this view the active surface and shows its screen.</summary>
    public void Activate()
    {
        var host = ResolveHost();
        if (host is null)
        {
            Content = new ErrorView("XamlR is not configured. Call UseXamlR() in MauiProgram.");
            return;
        }

        _active = true;
        AttachSoon(host);

        // Uncovered by going back with nothing to load: the screen on display flies from the page that covered it.
        if (_pending is { } capture && !_awaiting && _screen is { } screen && ReferenceEquals(Content, screen))
        {
            _pending = null;
            if (capture.Age <= SharedFlight.MaxCaptureAge)
            {
                _flight = SharedFlight.Fly(capture, screen);
            }
        }
    }

    /// <summary>Stops receiving screens (the view was hidden).</summary>
    public void Deactivate()
    {
        _active = false;
        CompleteFlight();
        _transition?.Complete();
        _host?.Detach(this);
    }

    /// <summary>
    /// Makes shared elements (<c>xr:Shared</c>, ARCHITECTURE §29) of the next screen this view presents fly from
    /// <paramref name="capture"/>, taken with <see cref="SharedFlight.Capture"/> from what was on display before (for example a page
    /// the app is about to push with this view, or the page it is about to pop to uncover it). When this view is active and shows
    /// its screen with nothing to load, they fly at once. A capture older than 1.5 s by then is ignored. Does nothing when
    /// <see cref="XamlRClientOptions.SharedFlights"/> is off or <see cref="XamlRClientOptions.ReduceMotion"/> is on.
    /// </summary>
    /// <param name="capture">Bounds of the keyed elements that were on display.</param>
    public void FlyFrom(SharedFlightCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        if (capture.Count == 0 || !FlightsAllowed)
        {
            return;
        }

        if (_active && !_awaiting && _screen is { } screen && ReferenceEquals(Content, screen))
        {
            CompleteFlight();
            _flight = SharedFlight.Fly(capture, screen);
            return;
        }

        _pending = capture;
    }

    /// <summary>
    /// This view is on a page about to be pushed in place, for the shared elements of the screen before it to fly to its own (<see cref="FlyFrom"/>). Which they are is known only once
    /// its screen has come: when none has its pair here, the screen comes from the side instead of simply standing where the last one was.
    /// </summary>
    internal void PushedFor(SharedFlightCapture capture)
    {
        _pushed = true;
        FlyFrom(capture);
    }

    /// <summary>Whether any shared element of <paramref name="capture"/> has its pair on the screen this view keeps.</summary>
    internal bool Pairs(SharedFlightCapture capture) => FlightsAllowed && _screen is { } screen && SharedFlight.Candidates(capture, screen).Count > 0;

    private bool _pushed;

    /// <summary>The keyed elements of the screen on display, or <see langword="null"/> when there is none or flights are off.</summary>
    internal SharedFlightCapture? CaptureForFlight() =>
        FlightsAllowed && _screen is { } screen && ReferenceEquals(Content, screen) ? SharedFlight.Capture(screen) : null;

    private bool FlightsAllowed => ResolveHost()?.Options is { SharedFlights: true, ReduceMotion: false };

    private void CompleteFlight()
    {
        _flight?.Complete();
        _flight = null;
    }

    /// <summary>
    /// The next screen this view shows comes from the side of a tab (ARCHITECTURE §32): <paramref name="direction"/> 1 — from the right (a tab further on), -1 — from the left;
    /// 0 — as usual. Ignored when <see cref="XamlRClientOptions.ReduceMotion"/> is on, when shared elements fly, or when the screen goes back into the element it grew out of.
    /// </summary>
    public void EnterNext(int direction) => _slide = Math.Sign(direction);

    private bool MotionAllowed => ResolveHost()?.Options is { ReduceMotion: false } && ScreenMotion.Length > TimeSpan.Zero;

    // The window bounds of an element as bounds in this view.
    private Rect? Local(Rect window) => SharedFlight.WindowRect(this, includeSelf: false) is { } me ? window.Offset(-me.X, -me.Y) : null;

    // Decides how the screen on display gives way to the coming one and starts it; false when it simply takes its place (or its shared elements fly).
    // Going back into the element it grew out of, and growing out of a touched element, come before flights; a tab's slide only when nothing flies.
    private bool Change(View? before, View content, bool flies)
    {
        var origin = before is not null ? ScreenMotion.Take(before) : null;
        var slide = _slide;
        _slide = 0;
        var grown = _grown;
        _grown = null;
        // A change cut short by this one: when this one goes the other way between the same screens, it starts where that one stood.
        var turned = _turned;
        _turned = null;
        var pushed = _pushed;
        _pushed = false;
        Xaml.Action.Logger.LogDebug("XamlR: screen {Screen} comes: before {Before}, origin {Origin}, grown {Grown}, slide {Slide}, flies {Flies}, motion {Motion}",
            ScreenId, before is not null, origin?.Key ?? (origin is null ? "-" : "(no key)"), grown?.FromScreen ?? "-", slide, flies, MotionAllowed);
        if (before is null && pushed && !flies && MotionAllowed)
        {
            Content = content;
            _transition = ScreenTransition.Slide(content, 1, Done);
            Settled();
            return true;
        }

        if (before is null || !MotionAllowed)
        {
            return false;
        }

        // Back to the screen it grew out of: it goes back into its element (found again where it is now, else where it was).
        if (grown is not null && grown.Screen.TryGetTarget(out var screen) && ReferenceEquals(screen, before)
            && grown.FromScreen == ScreenId && (grown.FromParameter ?? "") == (Parameter ?? ""))
        {
            ScreenMotion.Leaves(before, true);
            var stage = Stage(content, before);
            var into = grown.Origin.Key is { } key
                && SharedFlight.KeyedElements(content).FirstOrDefault(e => SharedFlight.KeyOf(e) == key && SharedFlight.IsShown(e, content)) is { } element
                && SharedFlight.WindowRect(element, includeSelf: true) is { } now ? now : grown.Origin.Rect;
            var growth = turned is { Motion: ScreenTransition.Kind.Grow } g && ReferenceEquals(g.Coming, before) ? g.Now : (double?)null;
            _transition = ScreenTransition.Shrink(stage, content, before, Local(into) ?? into, grown.Origin.Radius, new Size(Width, Height), Done,
                growth is { } t ? ScreenMotion.ReturnFrom(t) : 0, growth is { } shown ? ScreenMotion.ShownAt(shown) : 1);
            Settled();
            return true;
        }

        // Out of the element that was touched, when the coming screen has no element of its key (then that element flies instead, §29).
        if (origin is not null && (origin.Key is null || !SharedFlight.KeyedElements(content).Any(e => SharedFlight.KeyOf(e) == origin.Key)))
        {
            var (fromScreen, fromParameter) = _shown;
            // The screen under steps back as it is, not dimmed as while the next one loaded.
            before.AbortAnimation("FadeTo");
            before.Opacity = 1;
            ScreenMotion.Leaves(before, true);
            var stage = Stage(before, content);
            var at = turned is { Motion: ScreenTransition.Kind.Shrink } going && ReferenceEquals(going.Coming, before) ? ScreenMotion.GrowFrom(going.Now) : 0;
            _transition = ScreenTransition.Grow(stage, content, before, Local(origin.Rect) ?? origin.Rect, origin.Radius, new Size(Width, Height), Done, at);
            _grown = new Grown(new WeakReference<View>(content), fromScreen, fromParameter, origin);
            Settled();
            return true;
        }

        if (slide != 0 && !flies)
        {
            Content = content;
            _transition = ScreenTransition.Slide(content, slide, Done);
            Settled();
            return true;
        }

        return false;
    }

    // A change that ended as it started (nothing animates) is not running.
    private void Settled()
    {
        if (_transition is { IsOver: true })
        {
            _transition = null;
        }
    }

    // The two screens together while they change places: the first under the second.
    private Grid Stage(View under, View over)
    {
        var stage = new Grid();
        Content = stage;
        stage.Add(under);
        stage.Add(over);
        return stage;
    }

    // The change is over: the coming screen alone is the content again.
    private void Done(ScreenTransition transition)
    {
        // A change that ended as it started is not yet the view's: it is still the one being set up.
        if (_transition is not null && !ReferenceEquals(_transition, transition))
        {
            return;
        }

        _transition = null;
        // The stage holds the coming screen (the going one may already be taken off it: a kept screen asked for again while the change runs).
        if (Content is Grid stage && (stage.Contains(transition.Coming) || (transition.Going is { } going && stage.Contains(going))))
        {
            stage.Clear();
            Content = transition.Coming;
        }
    }

    /// <inheritdoc />
    public void Present(string screenId, View content, string? title)
    {
        _adopting = true;
        try
        {
            ScreenId = screenId;
        }
        finally
        {
            _adopting = false;
        }

        Interlocked.Increment(ref _waits);
        _awaiting = false;

        // Shared elements fly from a capture handed over for this presentation (a page pushed or popped), else from the screen
        // still on display (ARCHITECTURE §29). Taken before anything changes; a flight still running is caught where it is.
        // A change still running ends where it would end: its coming screen is the one on display. Where it stood is kept: a change back turns there.
        _turned = _transition is { IsOver: false } running ? (running.Motion, running.Coming, running.Now) : null;
        _transition?.Complete();
        var flyFrom = _pending is { } pending && pending.Age <= SharedFlight.MaxCaptureAge ? pending : null;
        _pending = null;
        if (flyFrom is null && FlightsAllowed && _screen is { } previous && ReferenceEquals(Content, previous) && !ReferenceEquals(previous, content))
        {
            flyFrom = SharedFlight.Capture(previous);
        }

        CompleteFlight();

        // A view can have only one parent: detach it from the XamlRView that showed it before (e.g. a section opened again in a new page).
        if (content.Parent is XamlRView other && !ReferenceEquals(other, this))
        {
            other.Content = other.CreateLoadingView();
        }

        // Only content never shown before fades in; a kept screen reappears as it was, without flicker.
        var fresh = !ReferenceEquals(Content, content) && !Seen.TryGetValue(content, out _);
        Seen.AddOrUpdate(content, content);
        // A kept screen may have been left non-interactive and dimmed while the next one loaded; restore it.
        content.AbortAnimation("FadeTo");
        content.IsEnabled = true;
        content.InputTransparent = false;
        var before = _screen is { } shown && ReferenceEquals(Content, shown) && !ReferenceEquals(shown, content) ? shown : null;
        _screen = content;
        // Shared elements that will fly decide the change; otherwise the screen grows out of its element, goes back into it, or comes from its tab's side.
        var flies = flyFrom is { Count: > 0 } && FlightsAllowed && SharedFlight.Candidates(flyFrom, content).Count > 0;
        var moved = Change(before, content, flies);
        if (!moved)
        {
            Content = content;
        }

        _shown = (ScreenId, Parameter);
        var fade = fresh && ResolveHost()?.Options.ScreenFadeIn is { TotalMilliseconds: > 0 } fadeIn ? fadeIn : TimeSpan.Zero;
        if (moved)
        {
            // The change shows the screen itself.
        }
        else if (flyFrom is { Count: > 0 } && FlightsAllowed)
        {
            // Everything but the flying elements fades in as before.
            content.Opacity = 1;
            _flight = SharedFlight.Fly(flyFrom, content, fade);
        }
        else if (fade > TimeSpan.Zero)
        {
            FadeIn(content, fade);
        }
        else
        {
            content.Opacity = 1;
        }

        TitleChanged?.Invoke(this, title);
        Presented?.Invoke(this, true);
    }

    // ScreenFadeIn starts when the screen is first on the display (ARCHITECTURE §30). Started at once, its first frames were spent
    // while the new screen was laid out (a frame of 100–300 ms) and it showed as a jump to almost opaque. On iOS the layer's own
    // animation is used: Core Animation begins it with the frame that first shows the screen and runs it outside the UI thread.
    private static void FadeIn(View content, TimeSpan fade)
    {
        fade = Pace.Of(fade);
#if IOS || MACCATALYST
        if (content.Handler is IViewHandler handler && (handler.ContainerView ?? handler.PlatformView) is UIKit.UIView platform)
        {
            content.Opacity = 1;
            var animation = CoreAnimation.CABasicAnimation.FromKeyPath("opacity");
            animation.From = Foundation.NSNumber.FromFloat(0);
            animation.To = Foundation.NSNumber.FromFloat(1);
            animation.Duration = fade.TotalSeconds;
            animation.TimingFunction = CoreAnimation.CAMediaTimingFunction.FromControlPoints(0.215f, 0.61f, 0.355f, 1f);
            platform.Layer.AddAnimation(animation, "xamlr.fadeIn");
            return;
        }
#endif
        content.Opacity = 0;
        var started = false;
        if (content.Width > 0 && content.Height > 0)
        {
            Start();
            return;
        }

        // Not laid out yet: from its first layout, or a little later at most (a view that gets no size still appears).
        content.SizeChanged += OnSized;
        (content.Dispatcher as IDispatcher)?.DispatchDelayed(TimeSpan.FromMilliseconds(400), () =>
        {
            content.SizeChanged -= OnSized;
            Start();
        });

        void OnSized(object? sender, EventArgs e)
        {
            content.SizeChanged -= OnSized;
            // The frame being laid out now is still to be drawn: begin with the next one.
            if (content.Dispatcher is IDispatcher dispatcher && dispatcher.Dispatch(Start))
            {
                return;
            }

            Start();
        }

        void Start()
        {
            if (started)
            {
                return;
            }

            started = true;
            if (content.Opacity < 1)
            {
                _ = content.FadeToAsync(1, (uint)fade.TotalMilliseconds, Easing.CubicOut);
            }
        }
    }

    /// <inheritdoc />
    public void PresentError(string message, System.Action? retry) => PresentProblem(new XamlRProblem(XamlRProblemKind.Failed, message, retry));

    /// <inheritdoc />
    public void PresentProblem(XamlRProblem problem)
    {
        _awaiting = false;
        _pending = null;
        CompleteFlight();
        Content = (ResolveHost()?.Options.ErrorView is { } draw ? draw(problem) : null) ?? new ErrorView(problem.Message, problem.Retry);
        Presented?.Invoke(this, false);
    }

    /// <inheritdoc />
    public void PresentLoading()
    {
        // Keep the old screen visible (no flash when going back) but disabled and dimmed until the fresh one arrives.
        _awaiting = true;
        if (_screen is { } view && ReferenceEquals(Content, view))
        {
            view.IsEnabled = false;
            view.Opacity = 0.6;
        }
        else if (_transition is { IsOver: false } && _screen is not null && Content is Grid)
        {
            // A change of screens still running keeps its stage until the next screen turns it (§32).
        }
        else if (!ReferenceEquals(Content, _loading))
        {
            Content = CreateLoadingView();
        }
    }

    /// <inheritdoc />
    public void Navigate(string screenId, string? parameter)
    {
        _adopting = true;
        try
        {
            Parameter = parameter;
            ScreenId = screenId;
        }
        finally
        {
            _adopting = false;
        }

        // A kept screen is presented immediately, so it needs no loading state.
        if (ResolveHost()?.IsKept(screenId, parameter) != true || !_active)
        {
            KeepWhileLoading();
        }

        if (_active)
        {
            // Under ScreenProbe: whether the screen is built while Navigate is still running (before the loading view gets a frame).
            using (Rendering.ScreenProbe.Navigate())
            {
                if (ResolveHost() is { } host)
                {
                    AttachSoon(host);
                }
            }
        }
    }

    // Views presented before (weak references); ScreenFadeIn applies only to the first presentation.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<View, object> Seen = [];

    // Navigating to another screen in the same view (nav.replace, switching tabs): the current screen, including any app UI inside
    // it, stays visible but ignores input until the next one is presented, and is dimmed only if the response is slow
    // (ARCHITECTURE §25). Shows the loading view when there is no screen to keep or KeepScreenWhileNavigating is off.
    private void KeepWhileLoading()
    {
        _awaiting = true;
        // A change of screens still running keeps its stage: the next screen, when it comes, turns it where it stands (§32).
        var changing = _transition is { IsOver: false } && _screen is not null && Content is Grid;
        if (_screen is not { } screen || (!changing && !ReferenceEquals(Content, screen)) || ResolveHost()?.Options.KeepScreenWhileNavigating == false)
        {
            // The screen leaves now: its shared elements fly from here when the next one is presented.
            _pending ??= CaptureForFlight();
            CompleteFlight();
            Content = CreateLoadingView();
            return;
        }

        screen.InputTransparent = true;
        if (screen is Layout layout)
        {
            layout.CascadeInputTransparent = true;
        }

        var waiting = Interlocked.Increment(ref _waits);
        (Dispatcher as IDispatcher)?.DispatchDelayed(SlowLoad, () =>
        {
            if (waiting == Volatile.Read(ref _waits) && ReferenceEquals(Content, screen))
            {
                _ = screen.FadeToAsync(0.85, (uint)Pace.Of(150));
            }
        });
    }

    private View CreateLoadingView()
    {
        _screen = null;
        return _loading = (ResolveHost()?.Options.LoadingView is { } draw ? draw() : null) ?? new ActivityIndicator
        {
            IsRunning = true,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            AutomationId = "XamlRLoading",
        };
    }

    private static void OnScreenChanged(BindableObject bindable, object? oldValue, object? newValue)
    {
        var view = (XamlRView)bindable;
        if (!view._adopting && view._active && !Equals(oldValue, newValue))
        {
            view.KeepWhileLoading();
            if (view.ResolveHost() is { } host)
            {
                view.AttachSoon(host);
            }
        }
    }

    // A screen that must be built waits one turn of the UI thread, so what stands meanwhile (the screen kept and dimmed, the loading view,
    // the touched tab of the app) is drawn first; a kept screen or the one on display is shown at once. A later request in between wins.
    private void AttachSoon(UiHost host)
    {
        var turn = ++_attachTurn;
        if (!host.ShowsAtOnce(this) && Dispatcher is { } dispatcher)
        {
            host.Asked();
            // Waiting for a screen from now, as when it was built in this call: a flight handed over meanwhile waits for the new screen
            // (the old one is dimmed with the build, as before, never for a frame of its own).
            if (!string.IsNullOrEmpty(ScreenId))
            {
                _awaiting = true;
            }

            if (dispatcher.Dispatch(() =>
            {
                if (turn == _attachTurn && _active)
                {
                    _ = host.AttachAsync(this);
                }
            }))
            {
                return;
            }
        }

        _ = host.AttachAsync(this);
    }

    private int _attachTurn;

    private UiHost? ResolveHost() => _host ??= IPlatformApplication.Current?.Services.GetService<UiHost>();
}
