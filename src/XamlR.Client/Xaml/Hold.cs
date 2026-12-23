using Microsoft.Extensions.Logging;
using XamlR.Client.Actions;

namespace XamlR.Client.Xaml;

/// <summary>
/// An action run by holding an element (ARCHITECTURE §35), in server XAML with the <c>xr</c> prefix:
/// <code>
/// &lt;Border xr:Hold.Name="nav.push" xr:Hold.Parameter="device.menu?id=7"&gt; … &lt;/Border&gt;
/// </code>
/// A finger that stays on the element for <see cref="Milliseconds"/> without going further than <see cref="Slop"/> runs the action: once
/// a press, while the finger is still down. The touch that held does not also tap: an <c>xr:Action</c> of the element, or of anything
/// inside it, does not run for it. A finger that moves on scrolls the page as before. The element is any visual element; inside an item
/// template the action gets the item, as <c>xr:Action</c> does. iOS and Mac Catalyst: a long-press recognizer on the element's native
/// view; Android: the native view's touches; elsewhere nothing happens.
/// </summary>
public static class Hold
{
    /// <summary>How long a finger stays before the action runs, in milliseconds.</summary>
    public const int Milliseconds = 450;

    /// <summary>How far a finger may go and still hold, in device-independent units.</summary>
    public const double Slop = 10;

    /// <summary>Action name to run when the element is held (e.g. <c>nav.push</c>).</summary>
    public static readonly BindableProperty NameProperty =
        BindableProperty.CreateAttached("Name", typeof(string), typeof(Hold), null, propertyChanged: OnNameChanged);

    /// <summary>Action parameter (may be a binding). Read when the action runs.</summary>
    public static readonly BindableProperty ParameterProperty =
        BindableProperty.CreateAttached("Parameter", typeof(object), typeof(Hold), null);

    private static readonly BindableProperty PressProperty =
        BindableProperty.CreateAttached("HoldPress", typeof(Press), typeof(Hold), null);

    // How long after the finger lifts its touch still counts as the hold (the platform tells of a tap with the lift, or just after it).
    private const int AfterLift = 300;

    // The element the last hold ran on, and until when its touch is not a tap (no end while the finger is down).
    private static WeakReference<VisualElement>? _taken;
    private static long _until;

    /// <summary>Gets <see cref="NameProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetName(BindableObject view) => (string?)view.GetValue(NameProperty);

    /// <summary>Sets <see cref="NameProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Action name.</param>
    public static void SetName(BindableObject view, string? value) => view.SetValue(NameProperty, value);

    /// <summary>Gets <see cref="ParameterProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static object? GetParameter(BindableObject view) => view.GetValue(ParameterProperty);

    /// <summary>Sets <see cref="ParameterProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Parameter.</param>
    public static void SetParameter(BindableObject view, object? value) => view.SetValue(ParameterProperty, value);

    /// <summary>
    /// Whether a trigger of <paramref name="touched"/> belongs to a touch that has already run a hold: the held element itself or something
    /// inside it, while that finger is down and a moment after it lifts.
    /// </summary>
    /// <param name="touched">The element whose trigger fired (a gesture recognizer counts as its element).</param>
    internal static bool Took(BindableObject touched)
    {
        if (_taken is null || !_taken.TryGetTarget(out var held))
        {
            return false;
        }

        if (Environment.TickCount64 > _until)
        {
            _taken = null;
            return false;
        }

        for (var e = touched as Element; e is not null; e = e.Parent)
        {
            if (ReferenceEquals(e, held))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A finger came down on <paramref name="view"/>, as the platform tells it (also for tests).</summary>
    /// <param name="view">Element with <see cref="NameProperty"/> set.</param>
    /// <param name="x">Where the finger is, in device-independent units.</param>
    /// <param name="y">Where the finger is, in device-independent units.</param>
    internal static void Down(VisualElement view, double x, double y) => (view.GetValue(PressProperty) as Press)?.Down(x, y);

    /// <summary>The finger moved.</summary>
    /// <param name="view">Element.</param>
    /// <param name="x">Where the finger is.</param>
    /// <param name="y">Where the finger is.</param>
    internal static void Move(VisualElement view, double x, double y) => (view.GetValue(PressProperty) as Press)?.Move(x, y);

    /// <summary>The finger is up, or the touch was taken away (a scroll began).</summary>
    /// <param name="view">Element.</param>
    internal static void Up(VisualElement view) => (view.GetValue(PressProperty) as Press)?.Up();

    /// <summary><see cref="Milliseconds"/> have passed since the finger came down (tests; the element's own timer otherwise).</summary>
    /// <param name="view">Element.</param>
    internal static void Elapsed(VisualElement view) => (view.GetValue(PressProperty) as Press)?.Elapsed();

    private static void OnNameChanged(BindableObject bindable, object? oldValue, object? newValue)
    {
        var existing = bindable.GetValue(PressProperty) as Press;
        if (newValue is string { Length: > 0 })
        {
            if (existing is not null)
            {
                return;
            }

            if (bindable is not VisualElement view)
            {
                Action.Logger.LogWarning("XamlR: xr:Hold on <{Element}> is not supported (not a visual element); ignored.", bindable.GetType().Name);
                return;
            }

            bindable.SetValue(PressProperty, new Press(view));
        }
        else if (existing is not null)
        {
            existing.Detach();
            bindable.ClearValue(PressProperty);
        }
    }

    private static void Take(VisualElement view)
    {
        _taken = new WeakReference<VisualElement>(view);
        _until = long.MaxValue;
    }

    private static void Lifted(VisualElement view)
    {
        if (_taken is not null && _taken.TryGetTarget(out var held) && ReferenceEquals(held, view))
        {
            _until = Environment.TickCount64 + AfterLift;
        }
    }

    private static void Run(VisualElement view)
    {
        var name = GetName(view);
        if (string.IsNullOrEmpty(name) || !view.IsEnabled)
        {
            return;
        }

        // From here the touch is a hold, whatever comes of the action.
        Take(view);
        if (Action.FindViewModel(view) is not { } vm)
        {
            Action.Logger.LogWarning("XamlR: xr:Hold '{Action}' held outside a XamlR screen; ignored.", name);
            return;
        }

        ScreenMotion.Ran(view);
        // A screen opened by this hold may grow out of the held element (ARCHITECTURE §32).
        if (name is XamlR.Protocol.XamlRConstants.Actions.NavReplace or XamlR.Protocol.XamlRConstants.Actions.NavPush)
        {
            ScreenMotion.Touched(view);
        }

        _ = RunAsync(vm, view, name);
    }

    private static async Task RunAsync(DynamicViewModel vm, VisualElement view, string name)
    {
        try
        {
            await vm.InvokeAsync(name, ActionBag.ParameterToString(GetParameter(view)), ActionOrigin.User, Action.FindItemContext(view)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Action.Logger.LogError(ex, "XamlR: xr:Hold '{Action}' failed.", name);
        }
    }

    // One element's presses: the platform tells where the finger is, a timer tells when it has stayed long enough.
    private sealed class Press
    {
        private readonly VisualElement _view;
        private System.Action? _unhook;
        private int _press;
        private bool _down;
        private bool _held;
        private double _x;
        private double _y;

        public Press(VisualElement view)
        {
            _view = view;
            view.HandlerChanged += OnHandlerChanged;
            Hook();
        }

        public void Detach()
        {
            _view.HandlerChanged -= OnHandlerChanged;
            Unhook();
            _down = false;
        }

        public void Down(double x, double y)
        {
            // A new touch: the hold before it is over.
            _taken = null;
            (_x, _y, _down, _held) = (x, y, true, false);
            var press = ++_press;
            SharedFlight.ScheduleDelayed(_view, TimeSpan.FromMilliseconds(Milliseconds), () =>
            {
                if (press == _press)
                {
                    Elapsed();
                }
            });
        }

        public void Move(double x, double y)
        {
            if (_down && !_held && (Math.Abs(x - _x) > Slop || Math.Abs(y - _y) > Slop))
            {
                _down = false;
            }
        }

        public void Up()
        {
            _down = false;
            if (_held)
            {
                _held = false;
                Lifted(_view);
            }
        }

        public void Elapsed()
        {
            if (_down && !_held)
            {
                Held();
            }
        }

        // The finger has stayed: the platform's own recognizer says so, or the timer.
        public void Held()
        {
            _held = true;
            Run(_view);
        }

        private void OnHandlerChanged(object? sender, EventArgs e) => Hook();

        private void Unhook()
        {
            var unhook = _unhook;
            _unhook = null;
            try
            {
                unhook?.Invoke();
            }
            catch (ObjectDisposedException)
            {
                // The native view is gone, and what was on it with it.
            }
        }

        private void Hook()
        {
            Unhook();
#if IOS || MACCATALYST
            if (_view.Handler?.PlatformView is UIKit.UIView native)
            {
                // UIKit's own long press: it fails when the finger moves on (a scroll takes the touch), and once it has begun neither a tap of this
                // view nor a touch of a control inside it (cancelled) comes of the same finger. Only a weak reference goes to the native side.
                var weak = new WeakReference<Press>(this);
                var recognizer = new UIKit.UILongPressGestureRecognizer(r =>
                {
                    if (!weak.TryGetTarget(out var press))
                    {
                        return;
                    }

                    switch (r.State)
                    {
                        case UIKit.UIGestureRecognizerState.Began:
                            press.Held();
                            break;
                        case UIKit.UIGestureRecognizerState.Ended or UIKit.UIGestureRecognizerState.Cancelled or UIKit.UIGestureRecognizerState.Failed:
                            press.Up();
                            break;
                    }
                })
                {
                    MinimumPressDuration = Milliseconds / 1000.0,
                    AllowableMovement = (System.Runtime.InteropServices.NFloat)Slop,
                };
                // A label or a picture takes no touches until something asks it to.
                native.UserInteractionEnabled = true;
                native.AddGestureRecognizer(recognizer);
                _unhook = () => native.RemoveGestureRecognizer(recognizer);
            }
#elif ANDROID
            if (_view.Handler?.PlatformView is Android.Views.View native)
            {
                var weak = new WeakReference<Press>(this);
                var density = native.Resources?.DisplayMetrics?.Density ?? 1f;
                EventHandler<Android.Views.View.TouchEventArgs> touched = (sender, e) =>
                {
                    // A view that takes its own touches (a button) goes on taking them, and tells of every one; any other view must take the
                    // finger's coming down to hear where it goes (a scroller around it still takes the touch away when the finger moves on).
                    if (sender is Android.Views.View { Clickable: true })
                    {
                        e.Handled = false;
                    }

                    if (e.Event is not { } touch || !weak.TryGetTarget(out var press))
                    {
                        return;
                    }

                    switch (touch.ActionMasked)
                    {
                        case Android.Views.MotionEventActions.Down:
                            press.Down(touch.RawX / density, touch.RawY / density);
                            break;
                        case Android.Views.MotionEventActions.Move:
                            press.Move(touch.RawX / density, touch.RawY / density);
                            break;
                        case Android.Views.MotionEventActions.Up or Android.Views.MotionEventActions.Cancel or Android.Views.MotionEventActions.PointerDown:
                            press.Up();
                            break;
                    }
                };
                native.Touch += touched;
                _unhook = () => native.Touch -= touched;
            }
#endif
        }
    }
}
