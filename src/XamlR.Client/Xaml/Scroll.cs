using Microsoft.Extensions.Logging;
using XamlR.Protocol.Animation;

namespace XamlR.Client.Xaml;

/// <summary>
/// Scroll effects (ARCHITECTURE §33), used in server XAML with the <c>xr</c> prefix: an element's opacity, translation and scale follow
/// how far a scroller of the screen has moved, and a scroller stops at given offsets.
/// <code>
/// &lt;Grid xr:Scroll.Source="page" xr:Scroll.Effect="Scale(0..216: 0% 1.14, 45% 1) &amp; Opacity(0..216: 62% 0.9, 100% 0)" AnchorY="0" /&gt;
/// &lt;ScrollView x:Name="page" xr:Scroll.Snap="0, 100, 216"&gt; … &lt;/ScrollView&gt;
/// </code>
/// <see cref="SourceProperty"/> names a <see cref="ScrollView"/> or <see cref="ItemsView"/> of the same screen (the element may stand
/// outside it, under or over it); <see cref="EffectProperty"/> is a <see cref="ScrollEffect"/>. The client applies the values on every
/// frame the scroller moves; the server is not asked and the markup is not built again. <see cref="SnapProperty"/> on a
/// <see cref="ScrollView"/>: released near one of its points it comes to rest there (<see cref="ScrollSnap.Target"/>); beyond the last
/// one it scrolls freely. <see cref="PullProperty"/> on a <see cref="ScrollView"/>: pulled down by the finger past its top it runs its
/// <c>xr:Action</c> (<see cref="ScrollPull"/>). With <see cref="XamlRClientOptions.ReduceMotion"/> translation and scale stay at rest; opacity still follows.
/// </summary>
public static class Scroll
{
    /// <summary>The <c>x:Name</c> of the scroller the element follows.</summary>
    public static readonly BindableProperty SourceProperty =
        BindableProperty.CreateAttached("Source", typeof(string), typeof(Scroll), null, propertyChanged: OnLinkChanged);

    /// <summary>What the element does as the scroller moves (<see cref="ScrollEffect"/>).</summary>
    public static readonly BindableProperty EffectProperty =
        BindableProperty.CreateAttached("Effect", typeof(string), typeof(Scroll), null, propertyChanged: OnLinkChanged);

    /// <summary>Offsets a <see cref="ScrollView"/> stops at (<see cref="ScrollSnap"/>).</summary>
    public static readonly BindableProperty SnapProperty =
        BindableProperty.CreateAttached("Snap", typeof(string), typeof(Scroll), null, propertyChanged: OnSnapChanged);

    /// <summary>How far a finger pulls a <see cref="ScrollView"/> down past its top before its <c>xr:Action</c> runs (<see cref="ScrollPull"/>).</summary>
    public static readonly BindableProperty PullProperty =
        BindableProperty.CreateAttached("Pull", typeof(string), typeof(Scroll), null, propertyChanged: OnPullChanged);

    private static readonly BindableProperty LinkProperty =
        BindableProperty.CreateAttached("ScrollLink", typeof(Link), typeof(Scroll), null);

    private static readonly BindableProperty HubProperty =
        BindableProperty.CreateAttached("ScrollHub", typeof(Hub), typeof(Scroll), null);

    /// <summary>Gets <see cref="SourceProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetSource(BindableObject view) => (string?)view.GetValue(SourceProperty);

    /// <summary>Sets <see cref="SourceProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">The scroller's <c>x:Name</c>.</param>
    public static void SetSource(BindableObject view, string? value) => view.SetValue(SourceProperty, value);

    /// <summary>Gets <see cref="EffectProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetEffect(BindableObject view) => (string?)view.GetValue(EffectProperty);

    /// <summary>Sets <see cref="EffectProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Effect text.</param>
    public static void SetEffect(BindableObject view, string? value) => view.SetValue(EffectProperty, value);

    /// <summary>Gets <see cref="SnapProperty"/>.</summary>
    /// <param name="view">Scroller.</param>
    public static string? GetSnap(BindableObject view) => (string?)view.GetValue(SnapProperty);

    /// <summary>Sets <see cref="SnapProperty"/>.</summary>
    /// <param name="view">Scroller.</param>
    /// <param name="value">Comma-separated offsets.</param>
    public static void SetSnap(BindableObject view, string? value) => view.SetValue(SnapProperty, value);

    /// <summary>Gets <see cref="PullProperty"/>.</summary>
    /// <param name="view">Scroller.</param>
    public static string? GetPull(BindableObject view) => (string?)view.GetValue(PullProperty);

    /// <summary>Sets <see cref="PullProperty"/>.</summary>
    /// <param name="view">Scroller.</param>
    /// <param name="value">Distance of the finger.</param>
    public static void SetPull(BindableObject view, string? value) => view.SetValue(PullProperty, value);

    /// <summary>
    /// How far <paramref name="scroller"/> has moved from its resting top, in device-independent units. On iOS the scroller's own inset (the
    /// safe area it keeps clear) is not counted: at rest the offset is 0 on every platform.
    /// </summary>
    /// <param name="scroller">A <see cref="ScrollView"/> or <see cref="ItemsView"/>.</param>
    public static double OffsetOf(VisualElement scroller) => scroller.GetValue(HubProperty) is Hub hub ? hub.Offset() : Hub.Read(scroller, null);

    /// <summary>Connects the element to its scroller again (after the tree around it changed); used by the triggers and by tests.</summary>
    /// <param name="view">Element with <see cref="SourceProperty"/> and <see cref="EffectProperty"/>.</param>
    internal static void Refresh(VisualElement view)
    {
        if (view.GetValue(LinkProperty) is Link link)
        {
            link.Connect();
        }
    }

    /// <summary>Applies what a scroller's offset means to every element following it (the per-frame step; also for tests).</summary>
    /// <param name="scroller">Scroller.</param>
    /// <param name="offset">Offset from its resting top.</param>
    internal static void Moved(VisualElement scroller, double offset)
    {
        if (scroller.GetValue(HubProperty) is Hub hub)
        {
            hub.Apply(offset);
        }
    }

    /// <summary>Where a scroller released at <paramref name="rest"/> stops (its <see cref="SnapProperty"/>), or <see langword="null"/>.</summary>
    /// <param name="scroller">Scroller.</param>
    /// <param name="rest">Offset it would come to rest at.</param>
    internal static double? SnapTarget(VisualElement scroller, double rest) =>
        scroller.GetValue(HubProperty) is Hub { Snap: { } snap } ? snap.Target(rest) : null;

    /// <summary>Calls <paramref name="run"/> at every pull of <paramref name="scroller"/> (its <see cref="PullProperty"/>); the returned action ends it.</summary>
    /// <param name="scroller">Scroller.</param>
    /// <param name="run">What a pull does.</param>
    internal static System.Action WhenPulled(ScrollView scroller, System.Action run)
    {
        var hub = Hub.Of(scroller);
        hub.Pulled += run;
        return () => hub.Pulled -= run;
    }

    /// <summary>A finger on a scroller, as the platform tells it (also for tests): down, moved, up.</summary>
    /// <param name="scroller">Scroller.</param>
    /// <param name="offset">Where the scroller stood when the finger came down.</param>
    /// <param name="way">Where the finger went from there, growing downwards.</param>
    internal static void Pull(VisualElement scroller, double offset, params double[] way)
    {
        if (scroller.GetValue(HubProperty) is Hub hub)
        {
            hub.Finger(offset, 0);
            foreach (var at in way)
            {
                hub.Finger(null, at);
            }

            hub.Lifted();
        }
    }

    private static void OnPullChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is not ScrollView scroller)
        {
            return;
        }

        var hub = Hub.Of(scroller);
        hub.PullBy = null;
        if (newValue is string text && !string.IsNullOrWhiteSpace(text))
        {
            if (ScrollPull.TryParse(text, out var pull, out var error))
            {
                hub.PullBy = pull;
            }
            else
            {
                Animate.Logger.LogWarning("XamlR: xr:Scroll.Pull '{Pull}' ignored: {Error}", text, error);
            }
        }

        hub.Give();
    }

    private static void OnLinkChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is not VisualElement view)
        {
            return;
        }

        if (view.GetValue(LinkProperty) is not Link link)
        {
            link = new Link(view);
            view.SetValue(LinkProperty, link);
        }

        link.Changed();
    }

    private static void OnSnapChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is not ScrollView scroller)
        {
            return;
        }

        var hub = Hub.Of(scroller);
        hub.Snap = null;
        if (newValue is string text && !string.IsNullOrWhiteSpace(text))
        {
            if (ScrollSnap.TryParse(text, out var snap, out var error))
            {
                hub.Snap = snap;
            }
            else
            {
                Animate.Logger.LogWarning("XamlR: xr:Scroll.Snap '{Snap}' ignored: {Error}", text, error);
            }
        }
    }

    // An element following a scroller: its effect, its values at rest and the scroller it found.
    private sealed class Link
    {
        private readonly WeakReference<VisualElement> _view;
        private ScrollEffect? _effect;
        private Hub? _hub;
        private bool _hooked;
        private (double Opacity, double X, double Y, double Scale)? _rest;

        public Link(VisualElement view) => _view = new WeakReference<VisualElement>(view);

        public bool Alive => _view.TryGetTarget(out _);

        public void Changed()
        {
            if (!_view.TryGetTarget(out var view))
            {
                return;
            }

            var text = GetEffect(view);
            var had = _effect;
            _effect = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                if (ScrollEffect.TryParse(text, out var effect, out var error))
                {
                    _effect = effect;
                    // The element's own values are those it has when the effect is given (as the markup sets them), not those of the moment it finds
                    // its scroller: by then the showing of the screen may be fading or moving it.
                    _rest ??= (view.Opacity, view.TranslationX, view.TranslationY, view.Scale);
                }
                else
                {
                    Animate.Logger.LogWarning("XamlR: xr:Scroll.Effect '{Effect}' ignored: {Error}", text, error);
                }
            }

            // An effect taken away (an empty binding): the element stands as its own values say again.
            if (had is not null && _effect is null && _rest is { } rest)
            {
                (view.Opacity, view.TranslationX, view.TranslationY, view.Scale) = rest;
            }

            if (!_hooked)
            {
                _hooked = true;
                view.ParentChanged += (_, _) => Connect();
                view.Loaded += (_, _) => Connect();
                view.Unloaded += (_, _) => Disconnect();
            }

            Disconnect();
            Connect();
        }

        public void Connect()
        {
            if (!_view.TryGetTarget(out var view) || _effect is null || GetSource(view) is not { Length: > 0 } name)
            {
                return;
            }

            var scroller = Find(view, name);
            if (scroller is null)
            {
                // Off the screen, or the scroller is not there yet: it follows nothing until it finds it.
                Disconnect();
                return;
            }

            if (ReferenceEquals(_hub?.Scroller, scroller))
            {
                return;
            }

            Disconnect();
            _hub = Hub.Of(scroller);
            _hub.Add(this);
            Apply(_hub.Offset());
        }

        public void Disconnect()
        {
            _hub?.Remove(this);
            _hub = null;
        }

        public void Apply(double offset)
        {
            if (!_view.TryGetTarget(out var view) || _effect is not { } effect || _rest is not { } rest)
            {
                return;
            }

            var still = Animate.ReduceMotion;
            foreach (var track in effect.Tracks)
            {
                switch (track.Property)
                {
                    case ScrollEffectProperty.Opacity:
                        Set(view, VisualElement.OpacityProperty, view.Opacity, track.ValueAt(offset, rest.Opacity));
                        break;
                    case ScrollEffectProperty.TranslateX:
                        Set(view, VisualElement.TranslationXProperty, view.TranslationX, still ? rest.X : track.ValueAt(offset, rest.X));
                        break;
                    case ScrollEffectProperty.TranslateY:
                        Set(view, VisualElement.TranslationYProperty, view.TranslationY, still ? rest.Y : track.ValueAt(offset, rest.Y));
                        break;
                    case ScrollEffectProperty.Scale:
                        Set(view, VisualElement.ScaleProperty, view.Scale, still ? rest.Scale : track.ValueAt(offset, rest.Scale));
                        break;
                }
            }
        }

        private static void Set(VisualElement view, BindableProperty property, double now, double value)
        {
            if (Math.Abs(now - value) > 0.0005)
            {
                view.SetValue(property, value);
            }
        }

        // The outermost element around: a scroller is followed only while both are in the same tree.
        private static Element Top(Element element)
        {
            while (element.Parent is { } parent)
            {
                element = parent;
            }

            return element;
        }

        // The scroller by its x:Name: in the name scope of the element, else of an element around it (an element inside a template).
        private static VisualElement? Find(Element view, string name)
        {
            for (Element? at = view; at is not null; at = at.Parent)
            {
                try
                {
                    if (at.FindByName(name) is VisualElement found and (ScrollView or ItemsView) && ReferenceEquals(Top(found), Top(view)))
                    {
                        return found;
                    }
                }
                catch (InvalidOperationException)
                {
                    // Not in a name scope yet.
                }
            }

            return null;
        }
    }

    // A scroller with the elements following it and the points it stops at.
    private sealed class Hub
    {
        private readonly WeakReference<VisualElement> _scroller;
        private readonly List<Link> _links = [];
        private double _itemsOffset;
        private IDispatcherTimer? _settle;
        private bool _released = true;
        private bool _platformSnap = false;
        private object? _hooked;

        private Hub(VisualElement scroller)
        {
            _scroller = new WeakReference<VisualElement>(scroller);
            switch (scroller)
            {
                case ScrollView view:
                    view.Scrolled += (_, _) => Moved();
                    break;
                case ItemsView items:
                    items.Scrolled += (_, e) =>
                    {
                        _itemsOffset = e.VerticalOffset;
                        Moved();
                    };
                    break;
            }

            scroller.HandlerChanged += (_, _) => Hook();
            Hook();
        }

        public ScrollSnap? Snap { get; set; }

        public ScrollPull? PullBy { get; set; }

        public event System.Action? Pulled;

        // A finger is down (the offset the scroller stands at) or moved.
        public void Finger(double? offset, double at)
        {
            if (PullBy is not { } pull)
            {
                return;
            }

            if (offset is { } down)
            {
                pull.Begin(down, at);
            }

            if (pull.Move(at))
            {
                Pulled?.Invoke();
            }
        }

        public void Lifted() => PullBy?.End();

        // A page shorter than the screen gives way under the finger too, or there is nothing to feel the pull by.
        public void Give()
        {
#if IOS || MACCATALYST
            if (PullBy is not null && Scroller?.Handler?.PlatformView is UIKit.UIScrollView native)
            {
                native.AlwaysBounceVertical = true;
            }
#endif
        }

        public VisualElement? Scroller => _scroller.TryGetTarget(out var s) ? s : null;

        public static Hub Of(VisualElement scroller)
        {
            if (scroller.GetValue(HubProperty) is not Hub hub)
            {
                hub = new Hub(scroller);
                scroller.SetValue(HubProperty, hub);
            }

            return hub;
        }

        public static double Read(VisualElement scroller, Hub? hub)
        {
#if IOS || MACCATALYST
            if (scroller is ScrollView && scroller.Handler?.PlatformView is UIKit.UIScrollView native)
            {
                return (double)(native.ContentOffset.Y + native.AdjustedContentInset.Top);
            }
#endif
            return scroller switch
            {
                ScrollView view => view.ScrollY,
                ItemsView => hub?._itemsOffset ?? 0,
                _ => 0,
            };
        }

        public double Offset() => Scroller is { } scroller ? Read(scroller, this) : 0;

        public void Add(Link link)
        {
            if (!_links.Contains(link))
            {
                _links.Add(link);
            }
        }

        public void Remove(Link link) => _links.Remove(link);

        public void Apply(double offset)
        {
            _links.RemoveAll(l => !l.Alive);
            foreach (var link in _links.ToArray())
            {
                link.Apply(offset);
            }
        }

        private void Moved()
        {
            Apply(Offset());
            if (Snap is not null && !_platformSnap && _released)
            {
                Settle();
            }
        }

        // Without the platform's own target (iOS), the scroller is taken to the point once it has stopped and the finger is up.
        private void Settle()
        {
            if (Scroller is not ScrollView { Dispatcher: { } dispatcher })
            {
                return;
            }

            if (_settle is null)
            {
                try
                {
                    _settle = dispatcher.CreateTimer();
                }
                catch (NotSupportedException)
                {
                    // A dispatcher without timers (tests): the scroller is not taken to a point after the motion.
                    Snap = null;
                    return;
                }

                _settle.Interval = TimeSpan.FromMilliseconds(120);
                _settle.IsRepeating = false;
                _settle.Tick += OnSettle;
            }

            _settle.Stop();
            _settle.Start();
        }

        private void OnSettle(object? sender, EventArgs e)
        {
            if (Scroller is not ScrollView view || !_released || Snap is not { } snap)
            {
                return;
            }

            var at = Offset();
            if (snap.Target(at) is { } target && Math.Abs(target - at) > 0.5)
            {
                _ = view.ScrollToAsync(view.ScrollX, view.ScrollY + (target - at), animated: true);
            }
        }

        // The platform's own way to stop at a point, where there is one.
        private void Hook()
        {
            var scroller = Scroller;
            if (scroller?.Handler?.PlatformView is not { } platform || ReferenceEquals(platform, _hooked))
            {
                return;
            }

            _hooked = platform;
            Give();
#if IOS || MACCATALYST
            if (scroller is ScrollView && scroller.Handler?.PlatformView is UIKit.UIScrollView native)
            {
                // The scroller's own drag, watched beside it: the finger's way, not the scroller's, which gives less the further it is pulled.
                native.PanGestureRecognizer.AddTarget(() =>
                {
                    if (PullBy is null)
                    {
                        return;
                    }

                    var pan = native.PanGestureRecognizer;
                    var finger = (double)pan.TranslationInView(native).Y;
                    switch (pan.State)
                    {
                        case UIKit.UIGestureRecognizerState.Began:
                            Finger(Offset(), finger);
                            break;
                        case UIKit.UIGestureRecognizerState.Changed:
                            Finger(null, finger);
                            break;
                        default:
                            Lifted();
                            break;
                    }
                });
                try
                {
                    native.WillEndDragging += (_, e) =>
                    {
                        if (Snap is not { } snap)
                        {
                            return;
                        }

                        var inset = native.AdjustedContentInset;
                        var rest = (double)(e.TargetContentOffset.Y + inset.Top);
                        if (snap.Target(rest) is not { } target)
                        {
                            return;
                        }

                        var top = (double)-inset.Top;
                        var bottom = Math.Max(top, (double)(native.ContentSize.Height + inset.Bottom - native.Bounds.Height));
                        var y = Math.Clamp(target - (double)inset.Top, top, bottom);
                        e.TargetContentOffset = new CoreGraphics.CGPoint(e.TargetContentOffset.X, y);
                    };
                    _platformSnap = true;
                }
                catch (InvalidOperationException ex)
                {
                    // The scroller has a delegate of its own: it is taken to the point after the motion instead.
                    Animate.Logger.LogDebug(ex, "XamlR: xr:Scroll.Snap settles after the motion on this scroller.");
                }
            }
#elif ANDROID
            if (scroller is ScrollView && scroller.Handler?.PlatformView is Android.Views.View native)
            {
                var density = native.Resources?.DisplayMetrics?.Density ?? 1f;
                var fingerDown = false;
                native.Touch += (_, e) =>
                {
                    e.Handled = false;
                    var action = e.Event?.ActionMasked;
                    // What the page holds may have taken the finger first: the scroller gets it from the first move it takes over.
                    if (PullBy is not null && e.Event is { } touch)
                    {
                        if (action is Android.Views.MotionEventActions.Down or Android.Views.MotionEventActions.Move)
                        {
                            Finger(fingerDown ? null : Offset(), touch.RawY / density);
                            fingerDown = true;
                        }
                        else if (action is Android.Views.MotionEventActions.Up or Android.Views.MotionEventActions.Cancel)
                        {
                            fingerDown = false;
                            Lifted();
                        }
                    }

                    _released = action is Android.Views.MotionEventActions.Up or Android.Views.MotionEventActions.Cancel;
                    if (_released && Snap is not null)
                    {
                        Settle();
                    }
                };
            }
#else
            _ = scroller;
#endif
        }
    }
}
