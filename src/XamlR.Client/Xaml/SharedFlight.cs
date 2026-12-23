using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace XamlR.Client.Xaml;

/// <summary>
/// Shared elements (ARCHITECTURE §29): an element marked with a key on two screens does not disappear and reappear when one
/// screen replaces the other; the new element flies from where the old one was. In server XAML:
/// <code>
/// &lt;Image Source="lamp.png" xr:Shared="dev_42" /&gt;
/// &lt;Label Text="{Binding [name]}" xr:Shared="{Binding [id], StringFormat='{0}:title'}" /&gt;   (a part of an object, in a row template)
/// </code>
/// <c>xr:Shared</c> is rewritten by the loader to the attached property <see cref="KeyProperty"/> (<c>SharedFlight.Key</c>), so it
/// accepts bindings like any attached property. <see cref="XamlRView"/> flies keyed elements whenever it replaces its screen
/// (<c>nav.replace</c>, tabs, kept screens, <c>nav.push</c>/<c>nav.back</c> performed by the engine). An app flies between its own
/// views with <see cref="Capture"/> before the change and <see cref="Fly"/> after it, or hands a capture to
/// <see cref="XamlRView.FlyFrom"/>.
/// </summary>
/// <remarks>
/// The flight is a FLIP: the new element is laid out at its final place, then starts with <c>TranslationX/Y</c> and
/// <c>ScaleX/Y</c> that put it exactly over the old element's bounds (around its <c>AnchorX/Y</c>), and returns to its resting
/// transform on <see cref="SpringCurve.Base"/> (response 0.4 s, damping 1). No snapshots are taken: the new element itself flies,
/// so it works the same on every platform. Bounds are in window coordinates: the MAUI layout tree is walked up to the page (or to
/// the item of a <c>CollectionView</c>/<c>CarouselView</c>, positioned natively), whose window position comes from the platform view.
/// </remarks>
public static class SharedFlight
{
    /// <summary>The shared-element key of an element (<c>xr:Shared</c> in server XAML), e.g. <c>dev_42</c> or <c>dev_42:title</c>.</summary>
    public static readonly BindableProperty KeyProperty =
        BindableProperty.CreateAttached("Key", typeof(string), typeof(SharedFlight), null);

    /// <summary>The <c>xr:</c> attribute name in server XAML.</summary>
    internal const string XamlAttribute = "Shared";

    /// <summary>The attached property the loader rewrites <see cref="XamlAttribute"/> to.</summary>
    internal const string ClrAttribute = "SharedFlight.Key";

    internal const string AnimationName = "XamlRSharedFlight";

    // Flights started on a root, so a new flight on it (or Complete on the view) finishes the running one first.
    private static readonly ConditionalWeakTable<VisualElement, SharedFlightRun> Running = [];

    /// <summary>A capture older than this is not flown from (the old screen left the display too long ago).</summary>
    internal static TimeSpan MaxCaptureAge { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long a flight waits for the new screen's first layout before it gives up.</summary>
    internal static TimeSpan LayoutTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Runs a flight's animation (root, animation, length in ms, finished); replaceable in tests. Default: <c>Animation.Commit</c>.</summary>
    internal static Action<VisualElement, Animation, uint, System.Action>? Committer { get; set; }

    /// <summary>Window position of an element's platform view; <see langword="null"/> without one (then the MAUI layout position is used).</summary>
    internal static Func<VisualElement, Point?> NativeOrigin { get; set; } = PlatformOrigin;

    /// <summary>Gets <see cref="KeyProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetKey(BindableObject view) => (string?)view.GetValue(KeyProperty);

    /// <summary>Sets <see cref="KeyProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Key (the object's id, or <c>id:part</c>); <see langword="null"/> or empty for none.</param>
    public static void SetKey(BindableObject view, string? value) => view.SetValue(KeyProperty, value);

    /// <summary>
    /// Records where the keyed elements of <paramref name="root"/> are on screen now, before it is replaced. For each key the first
    /// visible, laid-out element (in tree order) that overlaps <paramref name="root"/> is taken; its current transforms count, so an
    /// element caught mid-flight is recorded where it is seen.
    /// </summary>
    /// <param name="root">The outgoing screen (or any view containing it).</param>
    public static SharedFlightCapture Capture(VisualElement root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var bounds = new Dictionary<string, Rect>(StringComparer.Ordinal);
        if (WindowRect(root, includeSelf: true) is not { } area)
        {
            return new SharedFlightCapture(bounds);
        }

        foreach (var element in KeyedElements(root))
        {
            var key = KeyOf(element)!;
            if (!bounds.ContainsKey(key) && IsShown(element, root) && WindowRect(element, includeSelf: true) is { } rect && rect.IntersectsWith(area))
            {
                bounds[key] = rect;
            }
        }

        return new SharedFlightCapture(bounds);
    }

    /// <summary>
    /// Flies the keyed elements of <paramref name="to"/> from the bounds in <paramref name="from"/>. Call it right after
    /// <paramref name="to"/> is put on screen: the flight starts after its first layout (at once when it is already laid out), and
    /// elements whose key matches are hidden until then, so they never flash at their final place. With
    /// <paramref name="fadeOthers"/> the rest of <paramref name="to"/> fades in meanwhile (the flying elements and their ancestors do
    /// not fade). A flight already running on <paramref name="to"/> is completed first. Nothing flies when
    /// <see cref="XamlRClientOptions.ReduceMotion"/> is set (the whole of <paramref name="to"/> fades instead).
    /// </summary>
    /// <param name="from">Capture of the outgoing screen.</param>
    /// <param name="to">The incoming screen.</param>
    /// <param name="fadeOthers">Fade-in of everything that does not fly; zero for none.</param>
    /// <returns>The flight; <see cref="SharedFlightRun.Complete"/> ends it at once.</returns>
    public static SharedFlightRun Fly(SharedFlightCapture from, VisualElement to, TimeSpan fadeOthers = default)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (Running.TryGetValue(to, out var previous))
        {
            previous.Complete();
        }

        var run = new SharedFlightRun(to, from, fadeOthers > TimeSpan.Zero ? fadeOthers : TimeSpan.Zero);
        Running.AddOrUpdate(to, run);
        run.Begin(Animate.ReduceMotion);
        return run;
    }

    /// <summary>Completes the flight running on <paramref name="root"/>, if any (elements end at their resting transforms).</summary>
    /// <param name="root">A root passed to <see cref="Fly"/>.</param>
    public static void Complete(VisualElement root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (Running.TryGetValue(root, out var run))
        {
            run.Complete();
        }
    }

    internal static void Forget(VisualElement root, SharedFlightRun run)
    {
        if (Running.TryGetValue(root, out var current) && ReferenceEquals(current, run))
        {
            Running.Remove(root);
        }
    }

    /// <summary>The trimmed key of <paramref name="element"/>, or <see langword="null"/> when it has none.</summary>
    internal static string? KeyOf(BindableObject element) => GetKey(element)?.Trim() is { Length: > 0 } key ? key : null;

    /// <summary>Elements with a key under <paramref name="root"/> (inclusive), in tree order (pre-order, visual children).</summary>
    internal static IEnumerable<VisualElement> KeyedElements(Element root)
    {
        var stack = new Stack<Element>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var element = stack.Pop();
            if (element is VisualElement visual && KeyOf(visual) is not null)
            {
                yield return visual;
            }

            var children = ((IVisualTreeElement)element).GetVisualChildren();
            for (var i = children.Count - 1; i >= 0; i--)
            {
                if (children[i] is Element child)
                {
                    stack.Push(child);
                }
            }
        }
    }

    /// <summary>Whether <paramref name="element"/> and every ancestor up to <paramref name="root"/> are visible.</summary>
    internal static bool IsShown(VisualElement element, Element root)
    {
        for (Element? e = element; e is not null; e = e.Parent)
        {
            if (e is VisualElement { IsVisible: false })
            {
                return false;
            }

            if (ReferenceEquals(e, root))
            {
                return true;
            }
        }

        return true;
    }

    /// <summary>
    /// Bounds of <paramref name="element"/> in window coordinates: its layout box, with its own transforms when
    /// <paramref name="includeSelf"/> and with every ancestor's transforms and scroll offsets. <see langword="null"/> when it is
    /// not laid out.
    /// </summary>
    internal static Rect? WindowRect(VisualElement element, bool includeSelf)
    {
        if (!(element.Width > 0) || !(element.Height > 0))
        {
            return null;
        }

        var rect = new Rect(0, 0, element.Width, element.Height);
        if (includeSelf)
        {
            rect = OwnTransform(element).Map(new Rect(0, 0, element.Width, element.Height), rect, element.AnchorX, element.AnchorY);
        }

        var node = element;
        while (true)
        {
            var parent = node.Parent;
            // The page, and an item of a natively laid out list (its position in the list is not in the MAUI tree), are placed by
            // their platform view.
            if (node is Page || parent is not VisualElement container || parent is ItemsView)
            {
                var origin = NativeOrigin(node) ?? new Point(node.X, node.Y);
                return rect.Offset(origin.X, origin.Y);
            }

            rect = rect.Offset(node.X, node.Y);
            if (container is ScrollView scroll)
            {
                rect = rect.Offset(-scroll.ScrollX, -scroll.ScrollY);
            }

            rect = OwnTransform(container).Map(new Rect(0, 0, container.Width, container.Height), rect, container.AnchorX, container.AnchorY);
            node = container;
        }
    }

    /// <summary>The transform an element is drawn with (rotation is not taken into account).</summary>
    internal static FlipTransform OwnTransform(VisualElement view) =>
        new(view.TranslationX, view.TranslationY, view.Scale * view.ScaleX, view.Scale * view.ScaleY);

    /// <summary>
    /// Plans the flight: for each key of <paramref name="from"/>, the first shown, laid-out element of <paramref name="to"/> with that
    /// key, and the transform that puts it over the old bounds. An element inside another flying element is planned relative to it,
    /// so the two do not add up.
    /// </summary>
    internal static List<FlightItem> Plan(SharedFlightCapture from, VisualElement to)
    {
        var items = new List<FlightItem>();
        if (from.Count == 0 || WindowRect(to, includeSelf: true) is not { } area)
        {
            return items;
        }

        var byElement = new Dictionary<VisualElement, FlightItem>(ReferenceEqualityComparer.Instance);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in KeyedElements(to))
        {
            var key = KeyOf(element)!;
            if (taken.Contains(key) || !from.Bounds.TryGetValue(key, out var old) || !CanFly(element) || !IsShown(element, to)
                || WindowRect(element, includeSelf: false) is not { } layout || !layout.IntersectsWith(area))
            {
                continue;
            }

            taken.Add(key);
            var chain = new List<FlightItem>();
            for (var parent = element.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is VisualElement ancestor && byElement.TryGetValue(ancestor, out var outer))
                {
                    chain.Add(outer);
                }

                if (ReferenceEquals(parent, to))
                {
                    break;
                }
            }

            // Ancestors that fly carry this element with them: undo their start transforms, outermost first.
            var target = old;
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                var outer = chain[i];
                target = outer.Start.Map(outer.Layout, target, outer.Element.AnchorX, outer.Element.AnchorY, inverse: true);
            }

            if (!(target.Width > 0) || !(target.Height > 0))
            {
                continue;
            }

            var start = FlipTransform.Between(target, layout, element.AnchorX, element.AnchorY);
            if (start.IsNearIdentity)
            {
                continue;
            }

            var rest = new FlipTransform(element.TranslationX, element.TranslationY, element.ScaleX, element.ScaleY);
            var item = new FlightItem(key, element, layout, start, rest);
            items.Add(item);
            byElement[element] = item;
        }

        return items;
    }

    /// <summary>
    /// What fades in when <paramref name="keep"/> fly: every subtree of <paramref name="root"/> off the paths from the root to the
    /// kept elements. Without kept elements, the root itself.
    /// </summary>
    internal static List<VisualElement> FadeTargets(VisualElement root, IReadOnlyCollection<VisualElement> keep)
    {
        if (keep.Count == 0)
        {
            return [root];
        }

        var kept = new HashSet<VisualElement>(keep, ReferenceEqualityComparer.Instance);
        if (kept.Contains(root))
        {
            return [];
        }

        var path = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        foreach (var element in keep)
        {
            // Stops at the root, or where an earlier walk already went up.
            var parent = element.Parent;
            while (parent is not null && path.Add(parent) && !ReferenceEquals(parent, root))
            {
                parent = parent.Parent;
            }
        }

        var result = new List<VisualElement>();
        Walk(root);
        return result;

        void Walk(Element node)
        {
            foreach (var child in ((IVisualTreeElement)node).GetVisualChildren())
            {
                if (child is VisualElement visual && kept.Contains(visual))
                {
                    continue;
                }

                if (child is Element element && path.Contains(element))
                {
                    Walk(element);
                }
                else if (child is VisualElement other)
                {
                    result.Add(other);
                }
            }
        }
    }

    /// <summary>Elements of <paramref name="to"/> that may fly from <paramref name="from"/>: hidden until the flight starts.</summary>
    internal static List<VisualElement> Candidates(SharedFlightCapture from, VisualElement to) =>
        from.Count == 0 ? [] : KeyedElements(to).Where(e => from.Bounds.ContainsKey(KeyOf(e)!) && CanFly(e) && IsShown(e, to)).ToList();

    internal static void Schedule(VisualElement view, System.Action action)
    {
        IDispatcher? dispatcher = null;
        try
        {
            dispatcher = view.Dispatcher;
        }
        catch (InvalidOperationException)
        {
            // No dispatcher for this thread.
        }

        if (dispatcher is null || !dispatcher.Dispatch(action))
        {
            action();
        }
    }

    internal static void ScheduleDelayed(VisualElement view, TimeSpan delay, System.Action action)
    {
        try
        {
            view.Dispatcher?.DispatchDelayed(delay, action);
        }
        catch (InvalidOperationException)
        {
            // No dispatcher: nothing waits.
        }
    }

    // An element with its own entrance animation keeps it; the two would drive the same transforms.
    private static bool CanFly(VisualElement element) => string.IsNullOrWhiteSpace(Animate.GetAppear(element));

    private static Point? PlatformOrigin(VisualElement view)
    {
        try
        {
#if ANDROID
            if (view.Handler?.PlatformView is Android.Views.View platform && platform.IsAttachedToWindow)
            {
                var location = new int[2];
                platform.GetLocationInWindow(location);
                var density = platform.Context?.Resources?.DisplayMetrics?.Density ?? 1f;
                return new Point(location[0] / density, location[1] / density);
            }
#elif IOS || MACCATALYST
            if (view.Handler?.PlatformView is UIKit.UIView platform && platform.Window is not null)
            {
                var point = platform.ConvertPointToView(CoreGraphics.CGPoint.Empty, null);
                return new Point(point.X, point.Y);
            }
#elif WINDOWS
            if (view.Handler?.PlatformView is Microsoft.UI.Xaml.UIElement platform && platform.XamlRoot is not null)
            {
                var point = platform.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
                return new Point(point.X, point.Y);
            }
#endif
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            // A platform view being torn down: fall back to the layout position.
        }

        return null;
    }
}

/// <summary>Where the keyed elements of a screen were on screen (window coordinates), from <see cref="SharedFlight.Capture"/>.</summary>
public sealed class SharedFlightCapture
{
    private readonly long _timestamp = Stopwatch.GetTimestamp();

    internal SharedFlightCapture(IReadOnlyDictionary<string, Rect> bounds) => Bounds = bounds;

    /// <summary>Bounds by key.</summary>
    public IReadOnlyDictionary<string, Rect> Bounds { get; }

    /// <summary>Number of captured keys.</summary>
    public int Count => Bounds.Count;

    /// <summary>Time since the capture.</summary>
    public TimeSpan Age => Stopwatch.GetElapsedTime(_timestamp);
}

/// <summary>A running shared-element flight, from <see cref="SharedFlight.Fly"/>.</summary>
public sealed class SharedFlightRun
{
    private readonly VisualElement _root;
    private readonly SharedFlightCapture _from;
    private readonly TimeSpan _fade;
    private readonly List<(VisualElement View, double Opacity)> _hidden = [];
    private readonly List<(VisualElement View, double Opacity)> _fading = [];
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private List<FlightItem> _items = [];
    private bool _started;
    private bool _plan;

    internal SharedFlightRun(VisualElement root, SharedFlightCapture from, TimeSpan fade)
    {
        _root = root;
        _from = from;
        _fade = fade;
    }

    /// <summary>Keys of the elements that fly (known once the flight starts after the first layout).</summary>
    public IReadOnlyList<string> Keys => _items.Select(i => i.Key).ToList();

    /// <summary>Whether the flight has ended (finished, completed early, or nothing to fly).</summary>
    public bool IsCompleted { get; private set; }

    /// <summary>Completes when the flight has ended.</summary>
    public Task Completion => _done.Task;

    internal IReadOnlyList<FlightItem> Items => _items;

    /// <summary>Ends the flight at once: every element at its resting transform and opacity.</summary>
    public void Complete()
    {
        if (IsCompleted)
        {
            return;
        }

        try
        {
            _root.AbortAnimation(SharedFlight.AnimationName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // No animation manager: nothing is running.
        }

        Finish();
    }

    internal void Begin(bool reduceMotion)
    {
        var candidates = reduceMotion ? [] : SharedFlight.Candidates(_from, _root);
        _plan = candidates.Count > 0;
        foreach (var view in candidates)
        {
            _hidden.Add((view, view.Opacity));
            view.Opacity = 0;
        }

        if (_fade > TimeSpan.Zero)
        {
            foreach (var view in SharedFlight.FadeTargets(_root, candidates))
            {
                _fading.Add((view, view.Opacity));
                view.Opacity = 0;
            }
        }

        if (!_plan)
        {
            Start();
        }
        else if (_root.Width > 0 && _root.Height > 0)
        {
            SharedFlight.Schedule(_root, Start);
        }
        else
        {
            _root.SizeChanged += OnSizeChanged;
            SharedFlight.ScheduleDelayed(_root, SharedFlight.LayoutTimeout, () =>
            {
                if (!_started)
                {
                    Complete();
                }
            });
        }
    }

    private void OnSizeChanged(object? sender, EventArgs e)
    {
        if (_root.Width > 0 && _root.Height > 0)
        {
            _root.SizeChanged -= OnSizeChanged;
            SharedFlight.Schedule(_root, Start);
        }
    }

    private void Start()
    {
        if (IsCompleted || _started)
        {
            return;
        }

        _started = true;
        _root.SizeChanged -= OnSizeChanged;
        RestoreHidden();
        _items = _plan ? SharedFlight.Plan(_from, _root) : [];
        foreach (var item in _items)
        {
            item.Apply(item.StartValue);
        }

        if (_items.Count == 0 && _fading.Count == 0)
        {
            Finish();
            return;
        }

        var spring = SpringCurve.Base;
        var flight = _items.Count > 0 ? Pace.Of(spring.Duration.TotalMilliseconds) : 0;
        var fade = _fading.Count > 0 ? Pace.Of(_fade.TotalMilliseconds) : 0;
        var total = Math.Max(flight, fade);
        var animation = new Animation();
        if (flight > 0)
        {
            var easing = spring.ToEasing();
            animation.Add(0, flight / total, new Animation(Step, 0, 1, easing));
        }

        if (fade > 0)
        {
            animation.Add(0, fade / total, new Animation(Fade, 0, 1, Easing.CubicOut));
        }

        var length = (uint)Math.Ceiling(total);
        if (SharedFlight.Committer is { } commit)
        {
            commit(_root, animation, length, Finish);
            return;
        }

        try
        {
            animation.Commit(_root, SharedFlight.AnimationName, 16, length, Easing.Linear, (_, _) => Finish());
        }
        catch (ArgumentException)
        {
            // "Unable to find IAnimationManager" (no handler yet): jump to the end.
            Finish();
        }
    }

    private void Step(double progress)
    {
        foreach (var item in _items)
        {
            item.Apply(FlipTransform.Lerp(item.StartValue, item.Rest, progress));
        }
    }

    private void Fade(double progress)
    {
        foreach (var (view, opacity) in _fading)
        {
            view.Opacity = opacity * progress;
        }
    }

    private void RestoreHidden()
    {
        foreach (var (view, opacity) in _hidden)
        {
            view.Opacity = opacity;
        }

        _hidden.Clear();
    }

    private void Finish()
    {
        if (IsCompleted)
        {
            return;
        }

        IsCompleted = true;
        _root.SizeChanged -= OnSizeChanged;
        RestoreHidden();
        foreach (var item in _items)
        {
            item.Apply(item.Rest);
        }

        foreach (var (view, opacity) in _fading)
        {
            view.Opacity = opacity;
        }

        SharedFlight.Forget(_root, this);
        _done.TrySetResult();
    }
}

/// <summary>One flying element: its layout bounds (window), the FLIP start transform and its resting transform.</summary>
internal sealed record FlightItem(string Key, VisualElement Element, Rect Layout, FlipTransform Start, FlipTransform Rest)
{
    /// <summary>The element's transform values at the start: the FLIP transform on top of its resting one.</summary>
    public FlipTransform StartValue => new(Rest.TranslationX + Start.TranslationX, Rest.TranslationY + Start.TranslationY, Rest.ScaleX * Start.ScaleX, Rest.ScaleY * Start.ScaleY);

    public void Apply(FlipTransform value)
    {
        Element.TranslationX = value.TranslationX;
        Element.TranslationY = value.TranslationY;
        Element.ScaleX = value.ScaleX;
        Element.ScaleY = value.ScaleY;
    }
}

/// <summary>An axis-aligned element transform as MAUI applies it: scale around the anchor point, then translation.</summary>
/// <param name="TranslationX">Horizontal translation.</param>
/// <param name="TranslationY">Vertical translation.</param>
/// <param name="ScaleX">Horizontal scale.</param>
/// <param name="ScaleY">Vertical scale.</param>
internal readonly record struct FlipTransform(double TranslationX, double TranslationY, double ScaleX, double ScaleY)
{
    public static FlipTransform Identity => new(0, 0, 1, 1);

    public bool IsIdentity => TranslationX == 0 && TranslationY == 0 && ScaleX == 1 && ScaleY == 1;

    /// <summary>Less than half a unit of movement and 0.5 % of scale: nothing worth animating.</summary>
    public bool IsNearIdentity => Math.Abs(TranslationX) < 0.5 && Math.Abs(TranslationY) < 0.5 && Math.Abs(ScaleX - 1) < 0.005 && Math.Abs(ScaleY - 1) < 0.005;

    /// <summary>The transform that makes an element laid out at <paramref name="layout"/> appear exactly at <paramref name="target"/>.</summary>
    /// <param name="target">Where the element must appear.</param>
    /// <param name="layout">Where it is laid out (same coordinate space).</param>
    /// <param name="anchorX">Its <c>AnchorX</c> (0..1).</param>
    /// <param name="anchorY">Its <c>AnchorY</c> (0..1).</param>
    public static FlipTransform Between(Rect target, Rect layout, double anchorX, double anchorY) => new(
        target.X - layout.X + (anchorX * (target.Width - layout.Width)),
        target.Y - layout.Y + (anchorY * (target.Height - layout.Height)),
        target.Width / layout.Width,
        target.Height / layout.Height);

    public static FlipTransform Lerp(FlipTransform from, FlipTransform to, double t) => new(
        from.TranslationX + ((to.TranslationX - from.TranslationX) * t),
        from.TranslationY + ((to.TranslationY - from.TranslationY) * t),
        from.ScaleX + ((to.ScaleX - from.ScaleX) * t),
        from.ScaleY + ((to.ScaleY - from.ScaleY) * t));

    /// <summary>
    /// Where <paramref name="rect"/> appears when an element laid out at <paramref name="layout"/> (same coordinate space) has this
    /// transform; with <paramref name="inverse"/>, where it must be so that it appears at <paramref name="rect"/>.
    /// </summary>
    public Rect Map(Rect layout, Rect rect, double anchorX, double anchorY, bool inverse = false)
    {
        if (IsIdentity)
        {
            return rect;
        }

        var ax = layout.X + (anchorX * layout.Width);
        var ay = layout.Y + (anchorY * layout.Height);
        return inverse
            ? new Rect(ax + ((rect.X - ax - TranslationX) / ScaleX), ay + ((rect.Y - ay - TranslationY) / ScaleY), rect.Width / ScaleX, rect.Height / ScaleY)
            : new Rect(ax + (ScaleX * (rect.X - ax)) + TranslationX, ay + (ScaleY * (rect.Y - ay)) + TranslationY, rect.Width * ScaleX, rect.Height * ScaleY);
    }
}
