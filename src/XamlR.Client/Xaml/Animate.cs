using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Protocol.Animation;

namespace XamlR.Client.Xaml;

/// <summary>
/// Declarative animations (ARCHITECTURE §16), used in server XAML with the <c>xr</c> prefix:
/// <code>
/// &lt;Border xr:Animate.Appear="FadeIn(ms=200) &amp; SlideIn(Up, 24, ms=300, ease=CubicOut)"
///         xr:Animate.OnChange="Shake x2" xr:Animate.When="{Binding Values[error]}" /&gt;
/// </code>
/// Specs are parsed by <see cref="AnimationSpec"/> (a closed set of steps; no code). Triggers: <see cref="AppearProperty"/>
/// (loaded, or made visible by a rule), <see cref="DisappearProperty"/> (before a <c>visible</c> rule hides the element; it is
/// hidden after the animation), <see cref="TapProperty"/> (pressed), <see cref="OnChangeProperty"/> (when <see cref="WhenProperty"/>
/// changes, not on the first assignment). A new run of a trigger cancels its previous run; <c>forever</c> loops stop when the
/// element unloads. Nothing runs when <see cref="XamlRClientOptions.ReduceMotion"/> is set (elements jump to their final state).
/// </summary>
public static class Animate
{
    /// <summary>Animation run when the element is loaded or becomes visible.</summary>
    public static readonly BindableProperty AppearProperty =
        BindableProperty.CreateAttached("Appear", typeof(string), typeof(Animate), null, propertyChanged: OnSpecChanged);

    /// <summary>Animation run before a rule hides the element; the element is hidden when it ends.</summary>
    public static readonly BindableProperty DisappearProperty =
        BindableProperty.CreateAttached("Disappear", typeof(string), typeof(Animate), null, propertyChanged: OnSpecChanged);

    /// <summary>Animation run when the element is pressed (Button/ImageButton <c>Pressed</c>, otherwise a tap).</summary>
    public static readonly BindableProperty TapProperty =
        BindableProperty.CreateAttached("Tap", typeof(string), typeof(Animate), null, propertyChanged: OnSpecChanged);

    /// <summary>Animation run when <see cref="WhenProperty"/> changes (not on its first assignment).</summary>
    public static readonly BindableProperty OnChangeProperty =
        BindableProperty.CreateAttached("OnChange", typeof(string), typeof(Animate), null, propertyChanged: OnSpecChanged);

    /// <summary>The watched value for <see cref="OnChangeProperty"/>, normally <c>{Binding Values[x]}</c>.</summary>
    public static readonly BindableProperty WhenProperty =
        BindableProperty.CreateAttached("When", typeof(object), typeof(Animate), null, propertyChanged: OnWhenChanged);

    /// <summary>Default easing for steps without <c>ease=</c> (e.g. <c>CubicOut</c>); default <c>Linear</c>.</summary>
    public static readonly BindableProperty EasingProperty =
        BindableProperty.CreateAttached("Easing", typeof(string), typeof(Animate), null);

    /// <summary>Delay in ms before each run (0–10000).</summary>
    public static readonly BindableProperty DelayProperty =
        BindableProperty.CreateAttached("Delay", typeof(int), typeof(Animate), 0, validateValue: (_, v) => v is int ms && ms is >= 0 and <= 10_000);

    private static readonly BindableProperty StateProperty =
        BindableProperty.CreateAttached("AnimationState", typeof(AnimationState), typeof(Animate), null);

    /// <summary>Logger; set by the host.</summary>
    internal static ILogger Logger { get; set; } = NullLogger.Instance;

    // Set in tests: wins over the options the host follows.
    private static bool? _reduceMotion;

    /// <summary>The options of the host animations follow; set by the host. Read at each use, so a change of <see cref="XamlRClientOptions.ReduceMotion"/> takes effect at once.</summary>
    internal static XamlRClientOptions? MotionOptions { get; private set; }

    /// <summary>When <see langword="true"/>, animations are skipped (see <see cref="XamlRClientOptions.ReduceMotion"/>).</summary>
    internal static bool ReduceMotion
    {
        get => _reduceMotion ?? MotionOptions?.ReduceMotion ?? false;
        set => _reduceMotion = value;
    }

    /// <summary>Animations follow these options from now on (the host that was created last).</summary>
    internal static void Follow(XamlRClientOptions options)
    {
        MotionOptions = options;
        _reduceMotion = null;
    }

    /// <summary>Executes primitive animations; replaceable in tests.</summary>
    internal static IElementAnimator Animator { get; set; } = new MauiElementAnimator();

    /// <summary>Gets <see cref="AppearProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetAppear(BindableObject view) => (string?)view.GetValue(AppearProperty);

    /// <summary>Sets <see cref="AppearProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Animation spec.</param>
    public static void SetAppear(BindableObject view, string? value) => view.SetValue(AppearProperty, value);

    /// <summary>Gets <see cref="DisappearProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetDisappear(BindableObject view) => (string?)view.GetValue(DisappearProperty);

    /// <summary>Sets <see cref="DisappearProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Animation spec.</param>
    public static void SetDisappear(BindableObject view, string? value) => view.SetValue(DisappearProperty, value);

    /// <summary>Gets <see cref="TapProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetTap(BindableObject view) => (string?)view.GetValue(TapProperty);

    /// <summary>Sets <see cref="TapProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Animation spec.</param>
    public static void SetTap(BindableObject view, string? value) => view.SetValue(TapProperty, value);

    /// <summary>Gets <see cref="OnChangeProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetOnChange(BindableObject view) => (string?)view.GetValue(OnChangeProperty);

    /// <summary>Sets <see cref="OnChangeProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Animation spec.</param>
    public static void SetOnChange(BindableObject view, string? value) => view.SetValue(OnChangeProperty, value);

    /// <summary>Gets <see cref="WhenProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static object? GetWhen(BindableObject view) => view.GetValue(WhenProperty);

    /// <summary>Sets <see cref="WhenProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Watched value.</param>
    public static void SetWhen(BindableObject view, object? value) => view.SetValue(WhenProperty, value);

    /// <summary>Gets <see cref="EasingProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetEasing(BindableObject view) => (string?)view.GetValue(EasingProperty);

    /// <summary>Sets <see cref="EasingProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Easing name.</param>
    public static void SetEasing(BindableObject view, string? value) => view.SetValue(EasingProperty, value);

    /// <summary>Gets <see cref="DelayProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static int GetDelay(BindableObject view) => (int)view.GetValue(DelayProperty);

    /// <summary>Sets <see cref="DelayProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Milliseconds.</param>
    public static void SetDelay(BindableObject view, int value) => view.SetValue(DelayProperty, value);

    /// <summary>
    /// Hides <paramref name="view"/> as a <c>visible</c> rule does: runs its <see cref="DisappearProperty"/> animation first (when
    /// set and motion is allowed), then sets <c>IsVisible = false</c> and restores its resting visual state.
    /// </summary>
    /// <param name="view">Element to hide.</param>
    internal static void Hide(VisualElement view)
    {
        var state = view.GetValue(StateProperty) as AnimationState;
        var spec = state?.Spec(AnimationTrigger.Disappear);
        if (spec is null || ReduceMotion || !view.IsVisible)
        {
            state?.CancelAll();
            view.IsVisible = false;
            return;
        }

        if (state!.Hiding)
        {
            return;
        }

        state.Hiding = true;
        _ = HideAfterAsync(view, state, spec);
    }

    /// <summary>Shows <paramref name="view"/> as a <c>visible</c> rule does, cancelling a running disappear animation.</summary>
    /// <param name="view">Element to show.</param>
    internal static void Show(VisualElement view)
    {
        if (view.GetValue(StateProperty) is AnimationState { Hiding: true } state)
        {
            state.Cancel(AnimationTrigger.Disappear);
            state.Hiding = false;
            ResetVisualState(view);
        }

        view.IsVisible = true;
    }

    /// <summary>Runs a trigger now (used by the triggers and by tests). Completes when the animation ends or is cancelled.</summary>
    /// <param name="view">Element.</param>
    /// <param name="trigger">Trigger to run.</param>
    internal static Task RunAsync(VisualElement view, AnimationTrigger trigger)
    {
        if (view.GetValue(StateProperty) is not AnimationState state || state.Spec(trigger) is not { } spec)
        {
            return Task.CompletedTask;
        }

        if (ReduceMotion)
        {
            ResetVisualState(view);
            return Task.CompletedTask;
        }

        var token = state.Restart(trigger);
        return RunSpecAsync(view, spec, token);
    }

    /// <summary>Executes a parsed spec on <paramref name="view"/> until it ends or <paramref name="token"/> is cancelled.</summary>
    /// <param name="view">Element.</param>
    /// <param name="spec">Parsed spec.</param>
    /// <param name="token">Cancellation (a restart of the trigger or unload).</param>
    internal static async Task RunSpecAsync(VisualElement view, AnimationSpec spec, CancellationToken token)
    {
        var defaultEasing = AnimationSpec.TryParseEasing(GetEasing(view), out var e) ? e : AnimationEasing.Linear;
        try
        {
            PrepareInitialState(view, spec.Root);
            var delay = Pace.Of(GetDelay(view));
            if (delay > 0)
            {
                await Task.Delay(delay, token).ConfigureAwait(true);
            }

            await RunSequenceAsync(view, spec.Root, defaultEasing, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            Animator.Cancel(view);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "XamlR: animation '{Spec}' failed.", spec.Text);
        }
    }

    /// <summary>Restores the resting visual state (opacity 1, no translation, scale 1, rotation 0).</summary>
    /// <param name="view">Element.</param>
    internal static void ResetVisualState(VisualElement view)
    {
        view.Opacity = 1;
        view.TranslationX = 0;
        view.TranslationY = 0;
        view.Scale = 1;
        view.Rotation = 0;
    }

    private static async Task HideAfterAsync(VisualElement view, AnimationState state, AnimationSpec spec)
    {
        var token = state.Restart(AnimationTrigger.Disappear);
        await RunSpecAsync(view, spec, token).ConfigureAwait(true);
        if (!token.IsCancellationRequested && state.Hiding)
        {
            view.IsVisible = false;
            ResetVisualState(view);
        }

        state.Hiding = false;
    }

    // Avoids a flash before an entrance: the first steps' start values are applied immediately (before Delay).
    private static void PrepareInitialState(VisualElement view, AnimationSequence root)
    {
        if (root.Groups.Count == 0)
        {
            return;
        }

        foreach (var item in root.Groups[0].Items)
        {
            if (item.Body is AnimationStep step)
            {
                switch (step.Kind)
                {
                    case AnimationStepKind.FadeIn:
                        view.Opacity = 0;
                        break;
                    case AnimationStepKind.SlideIn:
                        var (x, y) = SlideOffset(step);
                        view.TranslationX = -x;
                        view.TranslationY = -y;
                        break;
                    case AnimationStepKind.Scale:
                        view.Scale = step.Values.Count > 0 ? step.Values[0] : 1;
                        break;
                }
            }
        }
    }

    private static async Task RunSequenceAsync(VisualElement view, AnimationSequence sequence, AnimationEasing easing, CancellationToken token)
    {
        foreach (var group in sequence.Groups)
        {
            token.ThrowIfCancellationRequested();
            if (group.Items.Count == 1)
            {
                await RunRepeatAsync(view, group.Items[0], easing, token).ConfigureAwait(true);
            }
            else
            {
                await Task.WhenAll(group.Items.Select(item => RunRepeatAsync(view, item, easing, token))).ConfigureAwait(true);
            }
        }
    }

    private static async Task RunRepeatAsync(VisualElement view, AnimationRepeat repeat, AnimationEasing easing, CancellationToken token)
    {
        for (var i = 0; repeat.Forever || i < repeat.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            await RunNodeAsync(view, repeat.Body, easing, token).ConfigureAwait(true);
        }
    }

    private static Task RunNodeAsync(VisualElement view, AnimationNode node, AnimationEasing easing, CancellationToken token) => node switch
    {
        AnimationStep step => RunStepAsync(view, step, easing, token),
        AnimationSequence nested => RunSequenceAsync(view, nested, easing, token),
        _ => Task.CompletedTask,
    };

    private static async Task RunStepAsync(VisualElement view, AnimationStep step, AnimationEasing defaultEasing, CancellationToken token)
    {
        if (step.DelayMs > 0)
        {
            await Task.Delay(Pace.Of(step.DelayMs), token).ConfigureAwait(true);
        }

        var ms = (uint)Math.Max(0, Pace.Of(step.StepDurationMs));
        var easing = ToEasing(step.Easing ?? defaultEasing);
        var a = Animator;
        double V(int index, double fallback) => step.Values.Count > index ? step.Values[index] : fallback;
        switch (step.Kind)
        {
            case AnimationStepKind.FadeIn:
                await a.FadeAsync(view, 1, ms, easing).ConfigureAwait(true);
                break;
            case AnimationStepKind.FadeOut:
                await a.FadeAsync(view, 0, ms, easing).ConfigureAwait(true);
                break;
            case AnimationStepKind.FadeTo:
                await a.FadeAsync(view, Math.Clamp(V(0, 1), 0, 1), ms, easing).ConfigureAwait(true);
                break;
            case AnimationStepKind.SlideIn:
            {
                var (x, y) = SlideOffset(step);
                view.TranslationX = -x;
                view.TranslationY = -y;
                await a.TranslateAsync(view, 0, 0, ms, easing).ConfigureAwait(true);
                break;
            }

            case AnimationStepKind.SlideOut:
            {
                var (x, y) = SlideOffset(step);
                await a.TranslateAsync(view, view.TranslationX + x, view.TranslationY + y, ms, easing).ConfigureAwait(true);
                break;
            }

            case AnimationStepKind.TranslateTo:
                await a.TranslateAsync(view, V(0, 0), V(1, 0), ms, easing).ConfigureAwait(true);
                break;
            case AnimationStepKind.ScaleTo:
                await a.ScaleAsync(view, V(0, 1), ms, easing).ConfigureAwait(true);
                break;
            case AnimationStepKind.Scale:
                view.Scale = V(0, 1);
                await a.ScaleAsync(view, V(1, 1), ms, easing).ConfigureAwait(true);
                break;
            case AnimationStepKind.RotateTo:
                await a.RotateAsync(view, V(0, 0), ms, easing).ConfigureAwait(true);
                break;
            case AnimationStepKind.Rotate:
                await a.RotateAsync(view, view.Rotation + V(0, 0), ms, easing).ConfigureAwait(true);
                break;
            case AnimationStepKind.Pulse:
            {
                var half = ms / 2;
                var baseScale = view.Scale;
                await a.ScaleAsync(view, baseScale * 1.08, half, Easing.SinOut).ConfigureAwait(true);
                token.ThrowIfCancellationRequested();
                await a.ScaleAsync(view, baseScale, ms - half, Easing.SinIn).ConfigureAwait(true);
                break;
            }

            case AnimationStepKind.Shake:
            {
                var baseX = view.TranslationX;
                double[] offsets = [12, -12, 8, -8, 4, 0];
                var segment = (uint)Math.Max(1, ms / offsets.Length);
                foreach (var offset in offsets)
                {
                    token.ThrowIfCancellationRequested();
                    await a.TranslateAsync(view, baseX + offset, view.TranslationY, segment, Easing.Linear).ConfigureAwait(true);
                }

                break;
            }

            case AnimationStepKind.Bounce:
            {
                var baseY = view.TranslationY;
                var up = ms / 3;
                await a.TranslateAsync(view, view.TranslationX, baseY - 16, up, Easing.CubicOut).ConfigureAwait(true);
                token.ThrowIfCancellationRequested();
                await a.TranslateAsync(view, view.TranslationX, baseY, ms - up, Easing.BounceOut).ConfigureAwait(true);
                break;
            }

            case AnimationStepKind.Wait:
                await Task.Delay((int)ms, token).ConfigureAwait(true);
                break;
        }

        token.ThrowIfCancellationRequested();
    }

    // SlideIn(dir) moves into place in that direction (SlideIn(Up) rises from below); SlideOut(dir) moves away in that direction.
    private static (double X, double Y) SlideOffset(AnimationStep step)
    {
        var distance = step.Values.Count > 0 ? step.Values[0] : AnimationSpec.DefaultSlideDistance;
        return step.Direction switch
        {
            SlideDirection.Up => (0, -distance),
            SlideDirection.Down => (0, distance),
            SlideDirection.Left => (-distance, 0),
            SlideDirection.Right => (distance, 0),
            _ => (0, 0),
        };
    }

    private static Easing ToEasing(AnimationEasing easing) => easing switch
    {
        AnimationEasing.SinIn => Easing.SinIn,
        AnimationEasing.SinOut => Easing.SinOut,
        AnimationEasing.SinInOut => Easing.SinInOut,
        AnimationEasing.CubicIn => Easing.CubicIn,
        AnimationEasing.CubicOut => Easing.CubicOut,
        AnimationEasing.CubicInOut => Easing.CubicInOut,
        AnimationEasing.BounceIn => Easing.BounceIn,
        AnimationEasing.BounceOut => Easing.BounceOut,
        AnimationEasing.SpringIn => Easing.SpringIn,
        AnimationEasing.SpringOut => Easing.SpringOut,
        _ => Easing.Linear,
    };

    private static void OnSpecChanged(BindableObject bindable, object? oldValue, object? newValue)
    {
        if (bindable is not VisualElement view)
        {
            Logger.LogWarning("XamlR: xr:Animate on <{Element}> is not supported (not a visual element); ignored.", bindable.GetType().Name);
            return;
        }

        var state = view.GetValue(StateProperty) as AnimationState;
        if (state is null)
        {
            state = new AnimationState(view);
            view.SetValue(StateProperty, state);
        }

        state.Update();
    }

    private static void OnWhenChanged(BindableObject bindable, object? oldValue, object? newValue)
    {
        if (bindable is not VisualElement view || view.GetValue(StateProperty) is not AnimationState state)
        {
            return;
        }

        // The first assignment does not animate: bindings are applied while the BindingContext propagates, before
        // BindingContextChanged is raised, so a change seen before that is the initial value. Later changes animate.
        if (state.ContextApplied && !Equals(oldValue, newValue))
        {
            _ = RunAsync(view, AnimationTrigger.OnChange);
        }
    }

    /// <summary>Animation triggers.</summary>
    internal enum AnimationTrigger
    {
        Appear,
        Disappear,
        Tap,
        OnChange,
    }

    /// <summary>Per-element parsed specs, subscriptions and per-trigger cancellation.</summary>
    private sealed class AnimationState
    {
        private readonly VisualElement _view;
        private readonly Dictionary<AnimationTrigger, AnimationSpec> _specs = [];
        private readonly Dictionary<AnimationTrigger, CancellationTokenSource> _running = [];
        private bool _subscribed;
        private TapGestureRecognizer? _tap;

        public AnimationState(VisualElement view)
        {
            _view = view;
            ContextApplied = view.BindingContext is not null;
        }

        public bool Hiding { get; set; }

        /// <summary>Whether the element's BindingContext has finished propagating (initial binding values applied).</summary>
        public bool ContextApplied { get; private set; }

        public AnimationSpec? Spec(AnimationTrigger trigger) => _specs.GetValueOrDefault(trigger);

        public void Update()
        {
            Parse(AnimationTrigger.Appear, GetAppear(_view));
            Parse(AnimationTrigger.Disappear, GetDisappear(_view));
            Parse(AnimationTrigger.Tap, GetTap(_view));
            Parse(AnimationTrigger.OnChange, GetOnChange(_view));
            if (!_subscribed)
            {
                _subscribed = true;
                _view.Loaded += OnLoaded;
                _view.Unloaded += OnUnloaded;
                _view.PropertyChanged += OnPropertyChanged;
                _view.BindingContextChanged += (_, _) => ContextApplied = _view.BindingContext is not null;
            }

            if (_specs.ContainsKey(AnimationTrigger.Tap))
            {
                SubscribeTap();
            }
        }

        public CancellationToken Restart(AnimationTrigger trigger)
        {
            Cancel(trigger);
            var cts = new CancellationTokenSource();
            _running[trigger] = cts;
            return cts.Token;
        }

        public void Cancel(AnimationTrigger trigger)
        {
            if (_running.Remove(trigger, out var cts))
            {
                cts.Cancel();
            }
        }

        public void CancelAll()
        {
            foreach (var trigger in _running.Keys.ToList())
            {
                Cancel(trigger);
            }
        }

        private void Parse(AnimationTrigger trigger, string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                _specs.Remove(trigger);
                return;
            }

            if (AnimationSpec.TryParse(text, out var spec, out var error))
            {
                _specs[trigger] = spec!;
            }
            else
            {
                _specs.Remove(trigger);
                Logger.LogWarning("XamlR: invalid xr:Animate.{Trigger} spec '{Spec}': {Error}", trigger, text, error);
            }
        }

        private void SubscribeTap()
        {
            switch (_view)
            {
                case Button button when _tap is null:
                    button.Pressed -= OnPressed;
                    button.Pressed += OnPressed;
                    break;
                case ImageButton imageButton when _tap is null:
                    imageButton.Pressed -= OnPressed;
                    imageButton.Pressed += OnPressed;
                    break;
                case View view when _tap is null && view is not Button and not ImageButton:
                    _tap = new TapGestureRecognizer();
                    _tap.Tapped += OnPressed;
                    view.GestureRecognizers.Add(_tap);
                    break;
            }
        }

        private void OnPressed(object? sender, EventArgs e) => _ = RunAsync(_view, AnimationTrigger.Tap);

        private void OnLoaded(object? sender, EventArgs e)
        {
            if (_view.IsVisible)
            {
                _ = RunAsync(_view, AnimationTrigger.Appear);
            }
        }

        private void OnUnloaded(object? sender, EventArgs e) => CancelAll();

        private void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == VisualElement.IsVisibleProperty.PropertyName && _view.IsVisible && !Hiding && _view.IsLoaded)
            {
                _ = RunAsync(_view, AnimationTrigger.Appear);
            }
        }
    }
}

/// <summary>Executes primitive animations on an element. The default uses MAUI view animations.</summary>
internal interface IElementAnimator
{
    Task FadeAsync(VisualElement view, double opacity, uint length, Easing easing);

    Task TranslateAsync(VisualElement view, double x, double y, uint length, Easing easing);

    Task ScaleAsync(VisualElement view, double scale, uint length, Easing easing);

    Task RotateAsync(VisualElement view, double degrees, uint length, Easing easing);

    void Cancel(VisualElement view);
}

/// <summary>MAUI view animations; without an animation manager (no handler yet) the target values are applied directly.</summary>
internal sealed class MauiElementAnimator : IElementAnimator
{
    public Task FadeAsync(VisualElement view, double opacity, uint length, Easing easing) =>
        Run(view, () => view.FadeToAsync(opacity, length, easing), () => view.Opacity = opacity);

    public Task TranslateAsync(VisualElement view, double x, double y, uint length, Easing easing) =>
        Run(view, () => view.TranslateToAsync(x, y, length, easing), () =>
        {
            view.TranslationX = x;
            view.TranslationY = y;
        });

    public Task ScaleAsync(VisualElement view, double scale, uint length, Easing easing) =>
        Run(view, () => view.ScaleToAsync(scale, length, easing), () => view.Scale = scale);

    public Task RotateAsync(VisualElement view, double degrees, uint length, Easing easing) =>
        Run(view, () => view.RotateToAsync(degrees, length, easing), () => view.Rotation = degrees);

    public void Cancel(VisualElement view)
    {
        try
        {
            view.CancelAnimations();
        }
        catch (Exception)
        {
            // No animation manager: nothing is running.
        }
    }

    private static async Task Run(VisualElement view, Func<Task<bool>> animate, System.Action apply)
    {
        if (view.Handler is null)
        {
            apply();
            return;
        }

        try
        {
            await animate().ConfigureAwait(true);
        }
        catch (ArgumentException)
        {
            // "Unable to find IAnimationManager": jump to the end state.
            apply();
        }
    }
}
