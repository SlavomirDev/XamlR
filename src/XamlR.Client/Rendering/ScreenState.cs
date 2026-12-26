using XamlR.Client.Actions;
using XamlR.Client.Rules;
using XamlR.Protocol;

namespace XamlR.Client.Rendering;

/// <summary>The screen currently shown by the host: its view model, root view, rules and named-element lookup.</summary>
internal sealed class ScreenState : IActionScope, IDisposable
{
    private readonly UiHost _host;
    private readonly Dictionary<string, View> _replaced = new(StringComparer.Ordinal);
    private readonly List<View> _fragments = [];

    public ScreenState(UiHost host, string screenId, RenderMode renderMode, string? parameter, DynamicViewModel viewModel, ContentView root)
    {
        _host = host;
        ScreenId = screenId;
        RenderMode = renderMode;
        Parameter = parameter;
        ViewModel = viewModel;
        Root = root;
    }

    public string ScreenId { get; }

    public RenderMode RenderMode { get; }

    public string? Parameter { get; }

    /// <summary>Server actions this screen may queue while offline (ARCHITECTURE §23).</summary>
    public IReadOnlyList<string> OfflineActions { get; set; } = [];

    public DynamicViewModel ViewModel { get; }

    public ContentView Root { get; }

    public ValueBag Values => ViewModel.Values;

    public IScreenSurface? Surface { get; set; }

    public RulesEngine? Rules { get; set; }

    public IReadOnlyList<Protocol.Messages.DataSourceRef> DataSources { get; set; } = [];

    /// <summary>The hash of the template this screen was built from; a fresh response with the same hash updates the values in place.</summary>
    public string? TemplateHash { get; init; }

    /// <summary>
    /// The values as the server last sent them, by key. A fresh response sets a key only where the screen still shows the server's value,
    /// so changes the user made meanwhile (an opened sheet, a typed field) are kept.
    /// </summary>
    public Dictionary<string, System.Text.Json.JsonElement> ServerValues { get; } = new(StringComparer.Ordinal);

    /// <summary>The values from the last <c>ShowScreen</c>: the screen's initial state according to the server.</summary>
    public Dictionary<string, System.Text.Json.JsonElement> ShownValues { get; } = new(StringComparer.Ordinal);

    /// <summary>Values applied from a stored response, until the server's actual response arrives.</summary>
    public Dictionary<string, System.Text.Json.JsonElement> Recalled { get; } = new(StringComparer.Ordinal);

    /// <summary>A response arrived and a save of the screen's snapshot is scheduled.</summary>
    public bool AnswerPending { get; set; }

    /// <summary>Non-shared data sources changed by responses since the last <c>ShowScreen</c> (excluding <c>data.load</c> results).</summary>
    public HashSet<string> Answered { get; } = new(StringComparer.Ordinal);

    /// <summary>The server's tag for the screen as last shown.</summary>
    public string? Tag { get; set; }

    /// <summary>The screen shows changes queued on this device; the server's next values replace them even where the server value is unchanged.</summary>
    public bool Optimistic { get; set; }

    /// <summary>Queueable actions of this screen the server has not answered yet (ARCHITECTURE §31).</summary>
    public int Unsettled { get; set; }

    /// <summary>
    /// Keys the server spoke about while an action was on its way and the screen showed the person's own change: the screen keeps
    /// the change, <see cref="ServerValues"/> has the server's word, and the key takes it when nothing is on its way any more.
    /// </summary>
    public HashSet<string> Held { get; } = new(StringComparer.Ordinal);

    /// <summary>Sources the screen shows with parameters other than declared (via <c>data.load</c>) or with appended pages; their values are not shared.</summary>
    public HashSet<string> Elsewhere { get; } = new(StringComparer.Ordinal);

    /// <summary>The shared source behind a value key, when the screen shows it with its declared parameters.</summary>
    public Protocol.Messages.DataSourceRef? SharedSource(string key) =>
        Elsewhere.Contains(key) ? null : DataSources.FirstOrDefault(d => d.Shared && d.Key == key);

    /// <summary>
    /// The values sent with an event, excluding data sources marked <c>NotSent</c> because the server already has them, and with
    /// them the lists and objects <c>calc</c> rules make: those are copies of the same data, often larger than everything the user entered.
    /// </summary>
    public Dictionary<string, System.Text.Json.JsonElement> EventValues()
    {
        var own = DataSources.Where(static d => d.NotSent).Select(static d => d.Key).ToHashSet(StringComparer.Ordinal);
        if (own.Count == 0)
        {
            return Values.ToJson();
        }

        foreach (var key in Rules?.Computed ?? [])
        {
            if (Values.TryGetValue(key, out var value) && value is ValueBag or ValueList)
            {
                own.Add(key);
            }
        }

        return Values.ToJson(own);
    }

    /// <summary>Records a <c>ShowScreen</c>.</summary>
    public void Shown(IReadOnlyDictionary<string, System.Text.Json.JsonElement> values)
    {
        ShownValues.Clear();
        Answered.Clear();
        Elsewhere.Clear();
        Optimistic = false;
        foreach (var pair in values)
        {
            ShownValues[pair.Key] = pair.Value.Clone();
        }

        Heard(values);
    }

    /// <summary>Records <paramref name="values"/> as the server's current values.</summary>
    public void Heard(IReadOnlyDictionary<string, System.Text.Json.JsonElement> values)
    {
        foreach (var pair in values)
        {
            ServerValues[pair.Key] = pair.Value.Clone();
        }
    }

    public Task SendToServerAsync(string action, string? parameter, CancellationToken cancellationToken) =>
        _host.SendEventAsync(this, action, parameter, cancellationToken);

    /// <summary>Finds an element by <c>x:Name</c>, including inside fragments inserted by <c>ReplaceNode</c>; one inside a deferred part not built yet builds that part.</summary>
    public object? FindByName(string name)
    {
        if (FindBuilt(name) is { } built)
        {
            return built;
        }

        // Named inside a deferred part not built yet (ARCHITECTURE §34): asking for it builds the part (and the parts around it).
        foreach (var deferred in _deferred)
        {
            if (!deferred.IsRealized && deferred.Names.Contains(name))
            {
                // The part holding it, then the part inside it that holds it (a sheet in a closed tab), until it is found.
                deferred.Realize();
                return FindByName(name);
            }
        }

        return null;
    }

    /// <summary>Whether <paramref name="name"/> is inside a deferred part not built yet: a rule on it waits until the part is built.</summary>
    public bool Waiting(string name) => _deferred.Exists(d => !d.IsRealized && d.Names.Contains(name));

    /// <summary>Finds an element by <c>x:Name</c> among what is built, never building a deferred part.</summary>
    public object? FindBuilt(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        if (_replaced.TryGetValue(name, out var replaced))
        {
            return replaced;
        }

        for (var i = _fragments.Count - 1; i >= 0; i--)
        {
            if (_fragments[i].FindByName(name) is { } inFragment)
            {
                return inFragment;
            }
        }

        return Root.FindByName(name);
    }

    /// <summary>Parts that became wanted while the screen was built ahead: built one a turn, or all at once when the screen is shown (ARCHITECTURE §34).</summary>
    public List<Xaml.Deferred> Queued { get; } = [];

    /// <summary>Builds the queued parts still wanted now (the screen is about to be shown).</summary>
    public void BuildQueued()
    {
        foreach (var part in Queued.ToList())
        {
            if (part.Wanted)
            {
                part.Realize();
            }
        }

        Queued.Clear();
    }

    // Deferred parts of the screen (ARCHITECTURE §34): their content, once built, is searched like a fragment.
    private readonly List<Xaml.Deferred> _deferred = [];

    /// <summary>Takes the deferred parts of the screen or of a part just built; a part built already is taken in at once.</summary>
    public void Adopt(IReadOnlyList<Xaml.Deferred> parts)
    {
        foreach (var deferred in parts)
        {
            _deferred.Add(deferred);
            if (deferred.IsRealized)
            {
                Built(deferred);
            }
            else
            {
                deferred.Realized += Built;
            }
        }
    }

    /// <summary>Shows the stand-ins of hidden elements no compiled <c>visible</c> rule governs (ARCHITECTURE §34).</summary>
    public void ShowUngoverned(Func<string, bool> governs)
    {
        foreach (var deferred in _deferred)
        {
            if (deferred.UntilShown && deferred.For is { } name && !governs(name))
            {
                deferred.IsVisible = true;
            }
        }
    }

    // A part is built: its names are found from now on, the parts inside it are taken in, and rules on elements named in it apply.
    private void Built(Xaml.Deferred deferred)
    {
        deferred.Realized -= Built;
        if (deferred.Content is { } content)
        {
            _fragments.Add(content);
        }

        Adopt(deferred.Inner);
        if (deferred.Names.Count > 0)
        {
            Rules?.ApplyElements();
        }
    }

    /// <summary>Replaces the element named <paramref name="name"/> with <paramref name="replacement"/> in its parent.</summary>
    /// <returns><see langword="false"/> when the element is missing or its parent cannot hold a replacement.</returns>
    public bool Replace(string name, View replacement)
    {
        if (FindByName(name) is not View target)
        {
            return false;
        }

        switch (target.Parent)
        {
            case Layout layout:
                var index = layout.Children.IndexOf(target);
                if (index < 0)
                {
                    return false;
                }

                CopyLayoutProperties(target, replacement);
                layout.Children[index] = replacement;
                break;
            case ContentView contentView when ReferenceEquals(contentView.Content, target):
                contentView.Content = replacement;
                break;
            case Border border when ReferenceEquals(border.Content, target):
                border.Content = replacement;
                break;
            case ScrollView scrollView when ReferenceEquals(scrollView.Content, target):
                scrollView.Content = replacement;
                break;
            default:
                return false;
        }

        _replaced[name] = replacement;
        _fragments.Add(replacement);
        return true;
    }

    public void Dispose() => Rules?.Dispose();

    private static void CopyLayoutProperties(View from, View to)
    {
        Copy(Grid.RowProperty);
        Copy(Grid.ColumnProperty);
        Copy(Grid.RowSpanProperty);
        Copy(Grid.ColumnSpanProperty);
        Copy(AbsoluteLayout.LayoutBoundsProperty);
        Copy(AbsoluteLayout.LayoutFlagsProperty);
        Copy(FlexLayout.GrowProperty);
        Copy(FlexLayout.ShrinkProperty);
        Copy(FlexLayout.BasisProperty);
        Copy(FlexLayout.AlignSelfProperty);
        Copy(FlexLayout.OrderProperty);

        void Copy(BindableProperty property)
        {
            if (from.IsSet(property) && !to.IsSet(property))
            {
                to.SetValue(property, from.GetValue(property));
            }
        }
    }
}
