using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Actions;

namespace XamlR.Client.Xaml;

/// <summary>
/// XamlR attached properties, used in server XAML with the <c>xr</c> prefix
/// (<c>xmlns:xr="http://schemas.xamlr.dev/xaml/2026"</c>):
/// <code>
/// &lt;Button Text="+" xr:Action.Name="cart.setQty" xr:Action.Parameter="qty1" xr:Action.Debounce="300"
///         xr:Action.Optimistic="local.inc" xr:Action.OptimisticParameter="qty1,1" /&gt;
/// </code>
/// The action runs when the element's trigger fires: Button/ImageButton <c>Clicked</c>, SwipeItem <c>Invoked</c>,
/// TapGestureRecognizer <c>Tapped</c>, Entry <c>Completed</c>, SearchBar <c>SearchButtonPressed</c>, Switch <c>Toggled</c>,
/// CheckBox <c>CheckedChanged</c>, Stepper/Slider <c>ValueChanged</c>, Picker <c>SelectedIndexChanged</c>, DatePicker
/// <c>DateSelected</c>, RadioButton <c>CheckedChanged</c> (only when checked), CollectionView <c>ReorderCompleted</c>, ScrollView pulled down past its top (<c>xr:Scroll.Pull</c>). Other elements are ignored (logged).
/// Value-change triggers are suppressed while the client itself changes values (server updates, rules, local actions).
/// </summary>
public static class Action
{
    /// <summary>Action name to run when the element's trigger fires (e.g. <c>cart.setQty</c>).</summary>
    public static readonly BindableProperty NameProperty =
        BindableProperty.CreateAttached("Name", typeof(string), typeof(Action), null, propertyChanged: OnNameChanged);

    /// <summary>Action parameter (may be a binding). Read when the action actually runs (after the debounce).</summary>
    public static readonly BindableProperty ParameterProperty =
        BindableProperty.CreateAttached("Parameter", typeof(object), typeof(Action), null);

    /// <summary>Debounce in milliseconds: repeated triggers within this window are coalesced and only the last one is sent. 0 disables debouncing.</summary>
    public static readonly BindableProperty DebounceProperty =
        BindableProperty.CreateAttached("Debounce", typeof(int), typeof(Action), 0, validateValue: (_, value) => value is int ms && ms is >= 0 and <= 60_000);

    /// <summary>A client action (normally <c>local.*</c>) run immediately on every trigger, before the possibly debounced real action.</summary>
    public static readonly BindableProperty OptimisticProperty =
        BindableProperty.CreateAttached("Optimistic", typeof(string), typeof(Action), null);

    /// <summary>Parameter of <see cref="OptimisticProperty"/> (may be a binding).</summary>
    public static readonly BindableProperty OptimisticParameterProperty =
        BindableProperty.CreateAttached("OptimisticParameter", typeof(object), typeof(Action), null);

    private static readonly BindableProperty TriggerProperty =
        BindableProperty.CreateAttached("Trigger", typeof(ActionTrigger), typeof(Action), null);

    [ThreadStatic]
    private static int t_suppression;

    /// <summary>Logger for trigger diagnostics; set by the host.</summary>
    internal static ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>Whether value-change triggers are currently suppressed on this thread.</summary>
    internal static bool IsSuppressed => t_suppression > 0;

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

    /// <summary>Gets <see cref="DebounceProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static int GetDebounce(BindableObject view) => (int)view.GetValue(DebounceProperty);

    /// <summary>Sets <see cref="DebounceProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Milliseconds (0–60000).</param>
    public static void SetDebounce(BindableObject view, int value) => view.SetValue(DebounceProperty, value);

    /// <summary>Gets <see cref="OptimisticProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static string? GetOptimistic(BindableObject view) => (string?)view.GetValue(OptimisticProperty);

    /// <summary>Sets <see cref="OptimisticProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Client action name.</param>
    public static void SetOptimistic(BindableObject view, string? value) => view.SetValue(OptimisticProperty, value);

    /// <summary>Gets <see cref="OptimisticParameterProperty"/>.</summary>
    /// <param name="view">Element.</param>
    public static object? GetOptimisticParameter(BindableObject view) => view.GetValue(OptimisticParameterProperty);

    /// <summary>Sets <see cref="OptimisticParameterProperty"/>.</summary>
    /// <param name="view">Element.</param>
    /// <param name="value">Parameter.</param>
    public static void SetOptimisticParameter(BindableObject view, object? value) => view.SetValue(OptimisticParameterProperty, value);

    /// <summary>Suppresses value-change triggers on this thread until the returned scope is disposed.</summary>
    internal static SuppressionScope Suppress()
    {
        t_suppression++;
        return default;
    }

    /// <summary>Simulates the element's trigger (tests and custom controls).</summary>
    /// <param name="view">Element with <see cref="NameProperty"/> set.</param>
    /// <returns>A task completing when the immediate part (optimistic action and, without debounce, the action) is dispatched.</returns>
    internal static Task FireAsync(BindableObject view) =>
        view.GetValue(TriggerProperty) is ActionTrigger trigger ? trigger.FireAsync() : Task.CompletedTask;

    /// <summary>Finds the screen's view model by walking up the element tree.</summary>
    /// <param name="view">Starting element.</param>
    internal static DynamicViewModel? FindViewModel(BindableObject view)
    {
        if (view.BindingContext is DynamicViewModel own)
        {
            return own;
        }

        for (var element = (view as Element)?.Parent; element is not null; element = element.Parent)
        {
            if (element.BindingContext is DynamicViewModel vm)
            {
                return vm;
            }
        }

        return null;
    }

    /// <summary>
    /// The implicit <c>item</c>/<c>index</c> context of an element inside a <c>DataTemplate</c> (ARCHITECTURE §18): the element's
    /// <c>BindingContext</c> (the list item) and its position in the <c>ItemsSource</c> of the nearest <see cref="ItemsView"/>.
    /// <see langword="null"/> outside item templates.
    /// </summary>
    /// <param name="view">The element that fired.</param>
    internal static ItemContext? FindItemContext(BindableObject view)
    {
        var item = view.BindingContext;
        if (item is null or DynamicViewModel)
        {
            return null;
        }

        for (var element = (view as Element)?.Parent; element is not null; element = element.Parent)
        {
            if (element is ItemsView itemsView)
            {
                var source = itemsView.ItemsSource;
                return new ItemContext(item, IndexOf(source as System.Collections.IList, item), source as ValueList);
            }
        }

        return new ItemContext(item, -1, null);
    }

    private static int IndexOf(System.Collections.IList? list, object item)
    {
        if (list is null)
        {
            return -1;
        }

        // By reference first: value-equal items (two identical strings) must not be confused.
        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], item))
            {
                return i;
            }
        }

        return list.IndexOf(item);
    }

    private static void OnNameChanged(BindableObject bindable, object? oldValue, object? newValue)
    {
        var existing = bindable.GetValue(TriggerProperty) as ActionTrigger;
        if (newValue is string { Length: > 0 })
        {
            if (existing is null)
            {
                var trigger = ActionTrigger.TryAttach(bindable);
                if (trigger is null)
                {
                    Logger.LogWarning("XamlR: xr:Action on <{Element}> is not supported (no trigger for this element); ignored.", bindable.GetType().Name);
                    return;
                }

                bindable.SetValue(TriggerProperty, trigger);
            }
        }
        else if (existing is not null)
        {
            existing.Detach();
            bindable.ClearValue(TriggerProperty);
        }
    }

    /// <summary>Ends a suppression started with <see cref="Suppress"/>.</summary>
    internal readonly struct SuppressionScope : IDisposable
    {
        public void Dispose() => t_suppression--;
    }

    private sealed class ActionTrigger
    {
        private readonly BindableObject _view;
        private readonly System.Action _detach;
        private CancellationTokenSource? _debounce;
        private bool _commandInFlight;

        private ActionTrigger(BindableObject view, Func<ActionTrigger, System.Action> subscribe)
        {
            _view = view;
            _detach = subscribe(this);
        }

        public static ActionTrigger? TryAttach(BindableObject view) => view switch
        {
            Button b => new ActionTrigger(b, t => Subscribe(h => b.Clicked += h, h => b.Clicked -= h, t, isValueChange: false)),
            ImageButton ib => new ActionTrigger(ib, t => Subscribe(h => ib.Clicked += h, h => ib.Clicked -= h, t, isValueChange: false)),
            SwipeItem si => new ActionTrigger(si, t => Subscribe<EventArgs>(h => si.Invoked += h, h => si.Invoked -= h, t, isValueChange: false)),
            TapGestureRecognizer tap => new ActionTrigger(tap, t => Subscribe<TappedEventArgs>(h => tap.Tapped += h, h => tap.Tapped -= h, t, isValueChange: false)),
            Entry e => new ActionTrigger(e, t => Subscribe(h => e.Completed += h, h => e.Completed -= h, t, isValueChange: false)),
            SearchBar sb => new ActionTrigger(sb, t => Subscribe(h => sb.SearchButtonPressed += h, h => sb.SearchButtonPressed -= h, t, isValueChange: false)),
            Switch sw => new ActionTrigger(sw, t => Subscribe<ToggledEventArgs>(h => sw.Toggled += h, h => sw.Toggled -= h, t, isValueChange: true)),
            CheckBox cb => new ActionTrigger(cb, t => Subscribe<CheckedChangedEventArgs>(h => cb.CheckedChanged += h, h => cb.CheckedChanged -= h, t, isValueChange: true)),
            Stepper st => new ActionTrigger(st, t => Subscribe<ValueChangedEventArgs>(h => st.ValueChanged += h, h => st.ValueChanged -= h, t, isValueChange: true)),
            Slider sl => new ActionTrigger(sl, t => Subscribe<ValueChangedEventArgs>(h => sl.ValueChanged += h, h => sl.ValueChanged -= h, t, isValueChange: true)),
            Picker p => new ActionTrigger(p, t => Subscribe(h => p.SelectedIndexChanged += h, h => p.SelectedIndexChanged -= h, t, isValueChange: true)),
            DatePicker dp => new ActionTrigger(dp, t => Subscribe<DateChangedEventArgs>(h => dp.DateSelected += h, h => dp.DateSelected -= h, t, isValueChange: true)),
            RadioButton rb => new ActionTrigger(rb, t => SubscribeRadio(rb, t)),
            CollectionView cv => new ActionTrigger(cv, t => Subscribe(h => cv.ReorderCompleted += h, h => cv.ReorderCompleted -= h, t, isValueChange: false)),
            ScrollView sv => new ActionTrigger(sv, t => Scroll.WhenPulled(sv, () => t.OnTriggered(isValueChange: false))),
            _ => null,
        };

        public void Detach()
        {
            _debounce?.Cancel();
            _detach();
        }

        public Task FireAsync()
        {
            var vm = FindViewModel(_view);
            var name = GetName(_view);
            if (vm is null || string.IsNullOrEmpty(name))
            {
                Logger.LogWarning("XamlR: xr:Action '{Action}' fired outside a XamlR screen; ignored.", name);
                return Task.CompletedTask;
            }

            var tasks = new List<Task>(2);
            var optimistic = GetOptimistic(_view);
            if (!string.IsNullOrEmpty(optimistic))
            {
                using (Suppress())
                {
                    tasks.Add(vm.InvokeAsync(optimistic, ActionBag.ParameterToString(GetOptimisticParameter(_view)), ActionOrigin.Optimistic, FindItemContext(_view)));
                }
            }

            var debounce = GetDebounce(_view);
            _debounce?.Cancel();
            if (debounce <= 0)
            {
                _debounce = null;
                tasks.Add(Run(vm));
            }
            else
            {
                var cts = new CancellationTokenSource();
                _debounce = cts;
                _ = DelayThenRunAsync(vm, debounce, cts);
            }

            return Task.WhenAll(tasks);
        }

        private static System.Action Subscribe(Action<EventHandler> add, Action<EventHandler> remove, ActionTrigger trigger, bool isValueChange)
        {
            EventHandler handler = (_, _) => trigger.OnTriggered(isValueChange);
            add(handler);
            return () => remove(handler);
        }

        private static System.Action Subscribe<TArgs>(Action<EventHandler<TArgs>> add, Action<EventHandler<TArgs>> remove, ActionTrigger trigger, bool isValueChange)
        {
            EventHandler<TArgs> handler = (_, _) => trigger.OnTriggered(isValueChange);
            add(handler);
            return () => remove(handler);
        }

        private static System.Action SubscribeRadio(RadioButton radio, ActionTrigger trigger)
        {
            EventHandler<CheckedChangedEventArgs> handler = (_, e) =>
            {
                if (e.Value)
                {
                    trigger.OnTriggered(isValueChange: true);
                }
            };
            radio.CheckedChanged += handler;
            return () => radio.CheckedChanged -= handler;
        }

        private void OnTriggered(bool isValueChange)
        {
            if (isValueChange && IsSuppressed)
            {
                return;
            }

            // The touch that held the element (xr:Hold) has done its work: it is not a tap as well.
            if (!isValueChange && Hold.Took(_view))
            {
                Logger.LogDebug("XamlR: xr:Action '{Action}' not run: the touch was a hold.", GetName(_view));
                return;
            }

            if (isValueChange || GetDebounce(_view) > 0)
            {
                _ = FireAsync();
                return;
            }

            // A command trigger (button, tap, swipe) fired while its previous run is still in flight is a double tap: running it again
            // would send a second event (e.g. a second checkout) or push the same page twice. Value changes are not gated because the
            // last value must arrive. An action the screen sends in order (a queueable one) is not gated either: every tap is taken at
            // once and reaches the server after the previous one, so the second "+1" is a second "+1".
            if (_commandInFlight && !KeepsOrder())
            {
                Logger.LogDebug("XamlR: xr:Action '{Action}' is still running; repeated tap ignored.", GetName(_view));
                return;
            }

            _commandInFlight = true;
            _ = RunCommandAsync();
        }

        private bool KeepsOrder() =>
            GetDebounce(_view) <= 0 && GetName(_view) is { Length: > 0 } name && FindViewModel(_view)?.KeepsOrder?.Invoke(name) == true;

        private async Task RunCommandAsync()
        {
            try
            {
                await FireAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "XamlR: xr:Action '{Action}' failed.", GetName(_view));
            }
            finally
            {
                _commandInFlight = false;
            }
        }

        private async Task DelayThenRunAsync(DynamicViewModel vm, int milliseconds, CancellationTokenSource cts)
        {
            try
            {
                await Task.Delay(milliseconds, cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                // Not disposed: a concurrent trigger may still call Cancel() on it; it holds no timer after the delay.
                if (ReferenceEquals(_debounce, cts))
                {
                    _debounce = null;
                }
            }

            try
            {
                if (TryGetDispatcher() is { IsDispatchRequired: true } dispatcher)
                {
                    await dispatcher.DispatchAsync(() => Run(vm)).ConfigureAwait(false);
                }
                else
                {
                    await Run(vm).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "XamlR: debounced xr:Action '{Action}' failed.", GetName(_view));
            }
        }

        private IDispatcher? TryGetDispatcher()
        {
            try
            {
                return (_view as Element)?.Dispatcher;
            }
            catch (InvalidOperationException)
            {
                // No dispatcher for this element (unit tests or a detached element): run inline.
                return null;
            }
        }

        private Task Run(DynamicViewModel vm)
        {
            var name = GetName(_view);
            ScreenMotion.Ran(_view);
            // A screen opened by this touch may grow out of the touched element (ARCHITECTURE §32).
            if (name is XamlR.Protocol.XamlRConstants.Actions.NavReplace or XamlR.Protocol.XamlRConstants.Actions.NavPush)
            {
                ScreenMotion.Touched(_view);
            }

            return string.IsNullOrEmpty(name)
                ? Task.CompletedTask
                : vm.InvokeAsync(name, ActionBag.ParameterToString(GetParameter(_view)), ActionOrigin.User, FindItemContext(_view));
        }
    }
}
