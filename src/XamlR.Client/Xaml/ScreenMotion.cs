using Microsoft.Maui.Controls.Shapes;

namespace XamlR.Client.Xaml;

/// <summary>
/// How a view's next screen comes (ARCHITECTURE §32): out of the element that opened it, back into it, or from the side of a tab.
/// Only translation, scale, opacity and a clip move; the motion starts from where things are seen and a new change of screen completes it.
/// </summary>
public static class ScreenMotion
{
    /// <summary>The length of a screen's growth out of its element and of a slide (the curve settles quickly and lands softly).</summary>
    public static TimeSpan Length { get; set; } = TimeSpan.FromMilliseconds(350);

    /// <summary><see cref="Length"/> at the speed motions run at now (<see cref="XamlRClientOptions.MotionSpeed"/>).</summary>
    internal static TimeSpan Paced => Pace.Of(Length);

    /// <summary>How far a screen of a neighbouring tab comes from, in points.</summary>
    public const double SlideDistance = 56;

    /// <summary>How much the screen under a growing one steps back.</summary>
    public const double Under = 0.93;

    // Screens in a change (the one that goes, and the one that comes until a moment after it lands), for what they hold to ask.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<View, object> LeavingScreens = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<View, object> LandedScreens = [];

    internal static void Leaves(View screen, bool on)
    {
        if (on)
        {
            LeavingScreens.AddOrUpdate(screen, DateTime.UtcNow);
        }
        else
        {
            LeavingScreens.Remove(screen);
        }
    }

    internal static void Landed(View screen) => LandedScreens.AddOrUpdate(screen, DateTime.UtcNow);

    /// <summary>
    /// Whether <paramref name="element"/> is on a screen that a change of screens is moving off, or on one that has just been moved from the change's
    /// stage back into its view (it was taken off the page and put back for a moment): an entrance of its own would play at the wrong time.
    /// </summary>
    public static bool Moving(Element element)
    {
        for (Element? e = element; e is not null; e = e.Parent)
        {
            if (e is View view && (LeavingScreens.TryGetValue(view, out _)
                || (LandedScreens.TryGetValue(view, out var at) && DateTime.UtcNow - (DateTime)at < TimeSpan.FromMilliseconds(600))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="element"/> is on a screen that a change of screens is moving off (it may be put on the change's stage again after
    /// the coming one and so be loaded last): what it asks of the app around it is no longer the screen's.
    /// </summary>
    public static bool Leaving(Element element)
    {
        for (Element? e = element; e is not null; e = e.Parent)
        {
            if (e is View view && LeavingScreens.TryGetValue(view, out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Tests hold the animation of a change instead of running it: the driver, the length left to run, how to end it and how to draw it at a point.</summary>
    internal static Action<VisualElement, uint, System.Action, Action<double>>? Committer { get; set; }

    /// <summary>A touch older than this does not decide how the next screen comes.</summary>
    internal static TimeSpan MaxOriginAge { get; set; } = TimeSpan.FromMilliseconds(1500);

    // The element the last navigating touch started from.
    private static WeakReference<VisualElement>? _origin;
    private static DateTime _originAt;

    /// <summary>
    /// The next screen a view shows grows out of <paramref name="element"/> (for a navigation the app starts itself, e.g. from a widget it draws);
    /// a touch on an element with an <c>xr:Shared</c> key does this by itself.
    /// </summary>
    public static void From(VisualElement element)
    {
        _origin = new WeakReference<VisualElement>(element);
        _originAt = DateTime.UtcNow;
        _touch = _origin;
        _touchAt = _originAt;
    }

    // The element with a shared key the last touch that ran an action started from, whatever the action.
    private static WeakReference<VisualElement>? _touch;
    private static DateTime _touchAt;

    /// <summary>A touch on <paramref name="touched"/> ran an action: the nearest element with a shared key, itself or around it, is remembered for <see cref="LastTouch"/>.</summary>
    internal static void Ran(BindableObject touched)
    {
        for (var e = touched as Element; e is not null && e is not Page; e = e.Parent)
        {
            if (e is VisualElement visual && SharedFlight.KeyOf(visual) is not null)
            {
                _touch = new WeakReference<VisualElement>(visual);
                _touchAt = DateTime.UtcNow;
                return;
            }
        }

        _touch = null;
    }

    /// <summary>
    /// The element the person just touched to run an action (the nearest one with an <c>xr:Shared</c> key, or the one given to <see cref="From"/>): where it stands in the window,
    /// its corner and its key. For an app that answers an action by changing what its window shows itself (a screen of another server, a page of its own), so that what comes can
    /// grow out of what was touched as a screen does inside a view. Null when the touch is older than a moment, the element is gone or not on screen. Reading it does not use it up.
    /// </summary>
    public static TouchOrigin? LastTouch()
    {
        if (_touch is not { } reference || !reference.TryGetTarget(out var element) || DateTime.UtcNow - _touchAt > MaxOriginAge)
        {
            return null;
        }

        return SharedFlight.WindowRect(element, includeSelf: true) is { } rect ? new TouchOrigin(element, rect, CornerOf(element), SharedFlight.KeyOf(element)) : null;
    }

    /// <summary>A navigation was started by a touch on <paramref name="touched"/>: the nearest element with a shared key, itself or around it, is the origin.</summary>
    internal static void Touched(BindableObject touched)
    {
        for (var e = touched as Element; e is not null; e = e.Parent)
        {
            if (e is VisualElement visual && SharedFlight.KeyOf(visual) is not null)
            {
                From(visual);
                return;
            }

            if (e is Page)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The origin of the coming screen inside <paramref name="screen"/>, taken once by the view whose screen holds it (another view changing
    /// its screen meanwhile, a list or a page prepared ahead, leaves it): its window bounds, its corner and its key.
    /// </summary>
    internal static Origin? Take(VisualElement screen)
    {
        if (_origin is not { } reference || !reference.TryGetTarget(out var element) || DateTime.UtcNow - _originAt > MaxOriginAge)
        {
            _origin = null;
            return null;
        }

        if (!Inside(element, screen))
        {
            return null;
        }

        _origin = null;
        if (!SharedFlight.IsShown(element, screen) || SharedFlight.WindowRect(element, includeSelf: true) is not { } rect)
        {
            return null;
        }

        return new Origin(rect, CornerOf(element), SharedFlight.KeyOf(element));
    }

    /// <summary>What was touched: the element, its bounds in the window, its corner radius and its shared key (null when it was named by <see cref="From"/> without one).</summary>
    public sealed record TouchOrigin(VisualElement Element, Rect Rect, double Radius, string? Key);

    /// <summary>Where a screen grew from: window bounds, corner radius and the key of the element (to find it again when going back).</summary>
    internal sealed record Origin(Rect Rect, double Radius, string? Key);

    private static bool Inside(Element element, Element root)
    {
        for (Element? e = element; e is not null; e = e.Parent)
        {
            if (ReferenceEquals(e, root))
            {
                return true;
            }
        }

        return false;
    }

    // The corner of a rounded card: its stroke shape, or that of the first child that fills it.
    private static double CornerOf(VisualElement element)
    {
        for (var e = element; e is not null;)
        {
            if (e is Border { StrokeShape: RoundRectangle round })
            {
                return round.CornerRadius.TopLeft;
            }

            e = e is ContentView { Content: VisualElement content } ? content
                : e is Layout { Count: > 0 } layout && layout[0] is VisualElement first && Math.Abs(first.Width - element.Width) < 1 ? first
                : null;
        }

        return 0;
    }

    /// <summary>The curve of the motion: CSS cubic-bezier(x1, y1, x2, y2) at progress <paramref name="t"/>.</summary>
    public static double Bezier(double x1, double y1, double x2, double y2, double t)
    {
        if (t <= 0)
        {
            return 0;
        }

        if (t >= 1)
        {
            return 1;
        }

        static double At(double a, double b, double u) => (3 * a * u * (1 - u) * (1 - u)) + (3 * b * u * u * (1 - u)) + (u * u * u);
        var u = t;
        for (var i = 0; i < 8; i++)
        {
            var x = At(x1, x2, u) - t;
            var d = (3 * x1 * (1 - u) * (1 - u)) + (6 * (x2 - x1) * u * (1 - u)) + (3 * (1 - x2) * u * u);
            if (Math.Abs(d) < 1e-6)
            {
                break;
            }

            u = Math.Clamp(u - (x / d), 0, 1);
        }

        return At(y1, y2, u);
    }

    /// <summary>The curve of a screen coming: quick out, a long soft landing (cubic-bezier .22, 1, .3, 1).</summary>
    public static double Settle(double t) => Bezier(0.22, 1, 0.3, 1, t);

    /// <summary>The curve of a screen going back into its element: slow start, firm end (cubic-bezier .3, 0, .2, 1).</summary>
    public static double Return(double t) => Bezier(0.3, 0, 0.2, 1, t);

    /// <summary>
    /// Where a screen going back into its element starts when it turns back a growth that stood at <paramref name="growth"/> (0…1 of its time):
    /// the point of its own time at which it is as open as the growth was, so the screen turns where it is instead of first growing to the end.
    /// </summary>
    public static double ReturnFrom(double growth) => Inverse(Return, 1 - Settle(growth));

    /// <summary>The opacity a growing screen is drawn at, at <paramref name="t"/> of its time (it shows within the first 45 %).</summary>
    public static double ShownAt(double t) => Math.Clamp(t / 0.45, 0, 1);

    /// <summary>Where a growth starts when it turns back a screen going into its element that stood at <paramref name="going"/> (0…1 of its time).</summary>
    public static double GrowFrom(double going) => Inverse(Settle, 1 - Return(going));

    // The time at which a rising curve reaches y.
    private static double Inverse(Func<double, double> curve, double y)
    {
        double low = 0, high = 1;
        for (var i = 0; i < 30; i++)
        {
            var mid = (low + high) / 2;
            if (curve(mid) < y)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        return Math.Clamp((low + high) / 2, 0, 1);
    }

    /// <summary>The clip of a growing screen at <paramref name="t"/>: from the element's box (in the view's coordinates) to the whole view; the corner goes to 0.</summary>
    public static (Rect Rect, double Radius) ClipAt(Rect from, double radius, Size whole, double t) => (
        new Rect(from.X * (1 - t), from.Y * (1 - t), from.Width + ((whole.Width - from.Width) * t), from.Height + ((whole.Height - from.Height) * t)),
        radius * (1 - t));
}

/// <summary>
/// A change of screen in motion inside a view: the screen that comes and the one that goes stand on a stage together while it runs.
/// <see cref="Complete"/> ends it where it would end (a new change of screen, the view deactivated).
/// </summary>
internal sealed class ScreenTransition
{
    private readonly Action<ScreenTransition> _done;
    private readonly Grid? _stage;
    private readonly View _coming;
    private readonly View? _going;
    private readonly Kind _kind;
    private readonly Rect _from;
    private readonly double _radius;
    private readonly int _direction;
    private readonly Size _view;
    private readonly double _at;
    private double _shown = 1;
    private DateTime? _clock;
    private bool _over;

    internal enum Kind
    {
        Grow,
        Shrink,
        Slide,
    }

    private ScreenTransition(Kind kind, Grid? stage, View coming, View? going, Rect from, double radius, int direction, Size view, Action<ScreenTransition> done, double at = 0)
    {
        (_kind, _stage, _coming, _going, _from, _radius, _direction, _view, _done) = (kind, stage, coming, going, from, radius, direction, view, done);
        _at = Math.Clamp(at, 0, 0.98);
        Progress = _at;
    }

    /// <summary>The point of its time it started from (0 unless it turned back another change where that one stood).</summary>
    internal double At => _at;

    /// <summary>Where it stands now, from 0 to 1: as last drawn, or by the clock while Core Animation draws it.</summary>
    internal double Now => _over ? 1 : _clock is { } started ? Math.Clamp((DateTime.UtcNow - started).TotalMilliseconds / ScreenMotion.Paced.TotalMilliseconds, _at, 1) : Progress;

    /// <summary>The kind of change.</summary>
    public Kind Motion => _kind;

    /// <summary>The element's box the change starts from or ends in (view coordinates), its corner, the side of a slide.</summary>
    internal Rect From => _from;

    internal double Radius => _radius;

    internal int Direction => _direction;

    /// <summary>The screen that comes.</summary>
    public View Coming => _coming;

    /// <summary>The screen that goes (under or over the coming one); null for a slide.</summary>
    public View? Going => _going;

    /// <summary>Whether it is over (it may end as it starts, when nothing can animate).</summary>
    public bool IsOver => _over;

    /// <summary>Where it stands now, from 0 to 1.</summary>
    public double Progress { get; private set; }

    /// <summary>The clip of the moving screen as last drawn (in the view's coordinates); null when it is not clipped.</summary>
    public Rect? Clip { get; private set; }

    /// <summary>
    /// The coming screen grows out of <paramref name="from"/> (view coordinates) over <paramref name="going"/>, which steps back; <paramref name="view"/> is the size of the view they share;
    /// <paramref name="at"/> is the point of its time it starts from (a growth that turns back a screen going into the element where it stood).
    /// </summary>
    public static ScreenTransition Grow(Grid stage, View coming, View going, Rect from, double radius, Size view, Action<ScreenTransition> done, double at = 0) =>
        Start(new ScreenTransition(Kind.Grow, stage, coming, going, from, radius, 0, view, done, at));

    /// <summary>The going screen shrinks into <paramref name="into"/> (view coordinates) and fades; the coming one, under it, comes forward; <paramref name="at"/> as for <see cref="Grow"/>.</summary>
    /// <remarks><paramref name="shown"/>: how opaque the going screen is at its start (a growth turned back before it was fully shown); it stays so until it fades.</remarks>
    public static ScreenTransition Shrink(Grid stage, View coming, View going, Rect into, double radius, Size view, Action<ScreenTransition> done, double at = 0, double shown = 1) =>
        Start(new ScreenTransition(Kind.Shrink, stage, coming, going, into, radius, 0, view, done, at) { _shown = Math.Clamp(shown, 0, 1) });

    /// <summary>How opaque the going screen is at its start.</summary>
    internal double Shown => _shown;

    /// <summary>The coming screen slides in from the side of its tab (<paramref name="direction"/> 1: from the right, -1: from the left) and fades in.</summary>
    public static ScreenTransition Slide(View coming, int direction, Action<ScreenTransition> done) =>
        Start(new ScreenTransition(Kind.Slide, null, coming, null, default, 0, Math.Sign(direction), default, done));

    private static ScreenTransition Start(ScreenTransition t)
    {
        if (t._going is { } going)
        {
            ScreenMotion.Leaves(going, true);
        }

        // A change that starts further on (it turns back another) runs only the time left of it.
        var length = (uint)Math.Max(1, ScreenMotion.Paced.TotalMilliseconds * (1 - t._at));
        var driver = (VisualElement?)t._stage ?? t._coming;
        if (ScreenMotion.Committer is { } hold)
        {
            t.Draw(t._at);
            hold(driver, length, t.Complete, t.Draw);
            return t;
        }

#if IOS || MACCATALYST
        // On iOS the change is a Core Animation of the screens' layers: it begins with the first frame that shows them and runs outside the UI thread,
        // so the layout of a new screen (or anything else holding the UI thread) does not eat it (as the fade of §30). No MAUI clip is set: a clip
        // makes MAUI wrap the view in a container layer that it drops again when the clip goes, and the animations would go with it.
        if (Native.Run(t, length))
        {
            t.Clock();
            return t;
        }
#endif

        t.Draw(t._at);
        // The clock starts with the frame after the coming screen's first layout (a new screen's first layout can take a few hundred ms of the UI
        // thread; a clock started before it would show the change already over). A screen laid out before (a kept one) starts at once; 400 ms at most.
        var started = false;
        void Run()
        {
            if (started || t._over)
            {
                return;
            }

            started = true;
            try
            {
                new Animation(t.Draw, t._at, 1, Easing.Linear).Commit(driver, "xamlr.screen", 16, length, finished: (_, cancelled) =>
                {
                    if (!cancelled)
                    {
                        t.Complete();
                    }
                });
            }
            catch (InvalidOperationException)
            {
                // No animation manager (no platform): the change is simply done.
                t.Complete();
            }
        }

        if (t._coming.Width > 0 && t._coming.Height > 0)
        {
            SharedFlight.Schedule(t._coming, Run);
            return t;
        }

        void OnSized(object? sender, EventArgs e)
        {
            t._coming.SizeChanged -= OnSized;
            SharedFlight.Schedule(t._coming, Run);
        }

        t._coming.SizeChanged += OnSized;
        SharedFlight.ScheduleDelayed(t._coming, TimeSpan.FromMilliseconds(400), () =>
        {
            t._coming.SizeChanged -= OnSized;
            Run();
        });
        return t;
    }

    // Core Animation draws it from now on: where it stands is told by the clock.
    private void Clock() => _clock = DateTime.UtcNow - (ScreenMotion.Paced * _at);

    /// <summary>Draws the change at <paramref name="t"/> (0…1).</summary>
    internal void Draw(double t)
    {
        if (_over)
        {
            return;
        }


        Progress = t;
        switch (_kind)
        {
            case Kind.Grow:
            {
                var s = ScreenMotion.Settle(t);
                ClipTo(_coming, ScreenMotion.ClipAt(_from, _radius, Whole, s));
                // The new page shows within the first part of its growth.
                _coming.Opacity = ScreenMotion.ShownAt(t);
                Back(_going!, s);
                break;
            }

            case Kind.Shrink:
            {
                var s = ScreenMotion.Return(t);
                ClipTo(_going!, ScreenMotion.ClipAt(_from, _radius, Whole, 1 - s));
                // It fades in the last third, already near the size of its element.
                _going!.Opacity = _shown * (1 - Math.Clamp((t - 0.65) / 0.35, 0, 1));
                Back(_coming, 1 - ScreenMotion.Settle(t));
                break;
            }

            case Kind.Slide:
            {
                var s = ScreenMotion.Settle(t);
                _coming.TranslationX = ScreenMotion.SlideDistance * _direction * (1 - s);
                _coming.Opacity = Math.Clamp(t / 0.7, 0, 1);
                break;
            }
        }
    }

    // The whole of the view: the stage once laid out, the view's own size before that.
    internal Size Whole => _stage is { Width: > 0, Height: > 0 } stage ? new Size(stage.Width, stage.Height) : _view;

    private void ClipTo(View view, (Rect Rect, double Radius) clip)
    {
        if (clip.Rect.Width <= 0 || clip.Rect.Height <= 0)
        {
            return;
        }

        Clip = clip.Rect;
        view.Clip = new RoundRectangleGeometry(new CornerRadius(clip.Radius), clip.Rect);
    }

    // The screen under steps back as the other grows (amount 1: fully back).
    private static void Back(View view, double amount)
    {
        view.AnchorY = 0.3;
        view.Scale = 1 - ((1 - ScreenMotion.Under) * amount);
    }

    /// <summary>Ends the change where it would end: the coming screen whole, the going one gone and as it was.</summary>
    public void Complete()
    {
        if (_over)
        {
            return;
        }

        _over = true;
        ((VisualElement?)_stage ?? _coming).AbortAnimation("xamlr.screen");
#if IOS || MACCATALYST
        Native.Clear(_coming, _going);
#endif
        if (_going is not null)
        {
            ScreenMotion.Leaves(_going, false);
        }

        ScreenMotion.Landed(_coming);
        _coming.Clip = null;
        _coming.Opacity = 1;
        _coming.Scale = 1;
        _coming.TranslationX = 0;
        if (_going is not null)
        {
            _going.Clip = null;
            _going.Opacity = 1;
            _going.Scale = 1;
        }

        Clip = null;
        Progress = 1;
        _done(this);
    }
}

#if IOS || MACCATALYST
/// <summary>The change of screens as Core Animation on their layers (iOS): a mask that opens or closes, a scale, a slide, an opacity; the model values are the end ones.</summary>
internal static class Native
{
    private static UIKit.UIView? LayerOf(View view) =>
        view.Handler is IViewHandler handler ? (handler.ContainerView ?? handler.PlatformView) as UIKit.UIView : null;

    // What a mask may stand on: MAUI's iOS ContentView sets its own layer's mask at every layout (the clip of its shape), so a screen that is a
    // ContentView is masked on its content's layer, which fills it.
    private static UIKit.UIView? MaskOf(View view) =>
        view is ContentView { Content: View content } && LayerOf(content) is { } inner ? inner : LayerOf(view);

    // How far into their time the layers' animations begin (a change that turns back another starts where that one stood): their start is put that far in the past.
    private static double _ahead;

    /// <summary>Runs the change on the layers; <paramref name="length"/> is the time left of it (all of it, but for a change that turns back another).</summary>
    public static bool Run(ScreenTransition t, uint length)
    {
        if (LayerOf(t.Coming) is not { } coming || (t.Going is { } g && LayerOf(g) is null))
        {
            return false;
        }

        var going = t.Going is { } gv ? LayerOf(gv) : null;
        var seconds = ScreenMotion.Paced.TotalSeconds;
        _ahead = t.At * seconds;
        var settle = CoreAnimation.CAMediaTimingFunction.FromControlPoints(0.22f, 1f, 0.3f, 1f);
        var back = CoreAnimation.CAMediaTimingFunction.FromControlPoints(0.3f, 0f, 0.2f, 1f);
        switch (t.Motion)
        {
            case ScreenTransition.Kind.Grow:
                Mask(MaskOf(t.Coming)!, t.From, t.Radius, new CoreGraphics.CGRect(0, 0, t.Whole.Width, t.Whole.Height), 0, seconds, settle);
                Fade(coming, 0, 1, seconds * 0.45, null);
                Scale(going!, t.Whole.Height, 1, ScreenMotion.Under, seconds, settle);
                break;
            case ScreenTransition.Kind.Shrink:
                Mask(MaskOf(t.Going!)!, new Rect(0, 0, t.Whole.Width, t.Whole.Height), 0, ToRect(t.From), t.Radius, seconds, back);
                Fade(going!, t.Shown, 0, seconds * 0.35, seconds * 0.65);
                Scale(coming, t.Whole.Height, ScreenMotion.Under, 1, seconds, settle);
                break;
            case ScreenTransition.Kind.Slide:
                var slide = CoreAnimation.CABasicAnimation.FromKeyPath("transform.translation.x");
                slide.From = Foundation.NSNumber.FromDouble(ScreenMotion.SlideDistance * t.Direction);
                slide.To = Foundation.NSNumber.FromDouble(0);
                slide.Duration = seconds;
                slide.TimingFunction = settle;
                Begin(coming, slide, 0);
                coming.Layer.AddAnimation(slide, "xamlr.screen.slide");
                Fade(coming, 0, 1, seconds * 0.7, null);
                break;
        }

        // MAUI hears of the end a little after the layers are done (later when the UI thread is busy: the layers already show the end).
        SharedFlight.ScheduleDelayed(t.Coming, TimeSpan.FromMilliseconds(length + 40), t.Complete);
        return true;
    }

    private static CoreGraphics.CGRect ToRect(Rect r) => new(r.X, r.Y, r.Width, r.Height);

    private static void Mask(UIKit.UIView view, Rect from, double fromRadius, CoreGraphics.CGRect to, double toRadius, double seconds, CoreAnimation.CAMediaTimingFunction curve)
    {
        // Both ends as the same figure (four sides, four corner curves): a corner of 0 drawn as none, or UIKit's continuous corners, give paths
        // of other elements, and Core Animation morphs between such paths through blobs instead of a rounded box.
        var start = Rounded(ToRect(from), fromRadius);
        var end = Rounded(to, toRadius);
        var mask = new CoreAnimation.CAShapeLayer { Path = end, FillColor = UIKit.UIColor.Black.CGColor };
        view.Layer.Mask = mask;
        var path = CoreAnimation.CABasicAnimation.FromKeyPath("path");
        path.SetFrom(start);
        path.SetTo(end);
        path.Duration = seconds;
        path.TimingFunction = curve;
        Begin(view, path, 0);
        mask.AddAnimation(path, "xamlr.screen.mask");
    }

    private static CoreGraphics.CGPath Rounded(CoreGraphics.CGRect rect, double radius)
    {
        var r = (System.Runtime.InteropServices.NFloat)Math.Clamp(radius, 0.01, Math.Max(0.01, (Math.Min(rect.Width, rect.Height) / 2) - 0.01));
        return CoreGraphics.CGPath.FromRoundedRect(rect, r, r);
    }

    private static void Fade(UIKit.UIView view, double from, double to, double seconds, double? delay)
    {
        var fade = CoreAnimation.CABasicAnimation.FromKeyPath("opacity");
        fade.From = Foundation.NSNumber.FromDouble(from);
        fade.To = Foundation.NSNumber.FromDouble(to);
        fade.Duration = seconds;
        fade.FillMode = CoreAnimation.CAFillMode.Both;
        Begin(view, fade, delay ?? 0);

        view.Layer.Opacity = (float)to;
        view.Layer.AddAnimation(fade, "xamlr.screen.fade");
    }

    // A scale about 30 % of the height (the anchor of the step back), as a transform about the layer's centre.
    private static void Scale(UIKit.UIView view, double height, double from, double to, double seconds, CoreAnimation.CAMediaTimingFunction curve)
    {
        CoreAnimation.CATransform3D At(double s) =>
            CoreAnimation.CATransform3D.MakeTranslation(0, (System.Runtime.InteropServices.NFloat)(-0.2 * height * (1 - s)), 0).Concat(CoreAnimation.CATransform3D.MakeScale((System.Runtime.InteropServices.NFloat)s, (System.Runtime.InteropServices.NFloat)s, 1));
        var scale = CoreAnimation.CABasicAnimation.FromKeyPath("transform");
        scale.From = Foundation.NSValue.FromCATransform3D(At(from));
        scale.To = Foundation.NSValue.FromCATransform3D(At(to));
        scale.Duration = seconds;
        scale.TimingFunction = curve;
        scale.FillMode = CoreAnimation.CAFillMode.Forwards;
        scale.RemovedOnCompletion = false;
        Begin(view, scale, 0);
        view.Layer.AddAnimation(scale, "xamlr.screen.scale");
    }

    // An animation begins after its delay, less the part of the change already behind (a turned back change); nothing to set for one that begins now.
    private static void Begin(UIKit.UIView view, CoreAnimation.CAAnimation animation, double delay)
    {
        if (delay - _ahead is var offset && Math.Abs(offset) > 1e-6)
        {
            animation.BeginTime = view.Layer.ConvertTimeFromLayer(CoreAnimation.CAAnimation.CurrentMediaTime(), null) + offset;
        }
    }

    public static void Clear(View coming, View? going)
    {
        foreach (var view in new[] { coming, going })
        {
            if (view is not null && MaskOf(view) is { } masked)
            {
                masked.Layer.Mask = null;
            }

            if (view is not null && LayerOf(view) is { } platform)
            {
                platform.Layer.RemoveAnimation("xamlr.screen.slide");
                platform.Layer.RemoveAnimation("xamlr.screen.fade");
                platform.Layer.RemoveAnimation("xamlr.screen.scale");
                platform.Layer.Opacity = 1;
            }
        }
    }
}
#endif
