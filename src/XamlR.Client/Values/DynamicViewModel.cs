using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using XamlR.Client.Actions;
using XamlR.Protocol;

namespace XamlR.Client;

/// <summary>
/// The <c>BindingContext</c> of every server-driven screen. XAML binds <c>{Binding Values[key]}</c> and
/// <c>{Binding Actions[name]}</c>; nothing else is exposed to markup.
/// </summary>
public sealed class DynamicViewModel : INotifyPropertyChanged
{
    private readonly Func<string, string?, ActionOrigin, ItemContext?, Task> _invokeAction;
    private string? _title;

    /// <summary>Creates a view model.</summary>
    /// <param name="screenId">Screen this model belongs to.</param>
    /// <param name="renderMode">Render mode chosen by the server.</param>
    /// <param name="invokeAction">Runs an action (name with <c>.</c>, parameter, origin) through the client's action router.</param>
    public DynamicViewModel(string screenId, RenderMode renderMode, Func<string, string?, ActionOrigin, Task> invokeAction)
        : this(screenId, renderMode, Wrap(invokeAction))
    {
    }

    /// <summary>Creates a view model whose actions also receive the item context of item templates (ARCHITECTURE §18).</summary>
    /// <param name="screenId">Screen this model belongs to.</param>
    /// <param name="renderMode">Render mode chosen by the server.</param>
    /// <param name="invokeAction">Runs an action (name, parameter, origin, item context) through the client's action router.</param>
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods, typeof(ValueBag))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods, typeof(ValueList))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods, typeof(ActionBag))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DynamicViewModel))]
    public DynamicViewModel(string screenId, RenderMode renderMode, Func<string, string?, ActionOrigin, ItemContext?, Task> invokeAction)
    {
        ArgumentNullException.ThrowIfNull(invokeAction);
        _invokeAction = invokeAction;
        ScreenId = screenId ?? string.Empty;
        RenderMode = renderMode;
        Values = new ValueBag();
        Actions = new ActionBag((name, parameter) => invokeAction(name, parameter, ActionOrigin.User, null));
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Screen identifier.</summary>
    public string ScreenId { get; }

    /// <summary>Render mode chosen by the server for this screen.</summary>
    public RenderMode RenderMode { get; }

    /// <summary>Screen values (<c>{Binding Values[key]}</c>).</summary>
    public ValueBag Values { get; }

    /// <summary>Screen actions (<c>{Binding Actions[name]}</c>).</summary>
    public ActionBag Actions { get; }

    /// <summary>Optional page title from <c>ShowScreen.Title</c>.</summary>
    public string? Title
    {
        get => _title;
        set
        {
            if (_title != value)
            {
                _title = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
            }
        }
    }

    /// <summary>Whether the screen sends the action in order, one after another, so a repeated tap is another action and not a double tap.</summary>
    internal Func<string, bool>? KeepsOrder { get; set; }

    /// <summary>Runs an action through the client's action router (used by <c>xr:Action</c> triggers).</summary>
    /// <param name="name">Action name.</param>
    /// <param name="parameter">Action parameter.</param>
    /// <param name="origin">Where the action came from.</param>
    /// <param name="item">Item context when triggered inside an item template.</param>
    public Task InvokeAsync(string name, string? parameter, ActionOrigin origin = ActionOrigin.User, ItemContext? item = null) => _invokeAction(name, parameter, origin, item);

    private static Func<string, string?, ActionOrigin, ItemContext?, Task> Wrap(Func<string, string?, ActionOrigin, Task> invokeAction)
    {
        ArgumentNullException.ThrowIfNull(invokeAction);
        return (name, parameter, origin, _) => invokeAction(name, parameter, origin);
    }
}
