using XamlR.Client.Rendering;

namespace XamlR.Client.Xaml;

/// <summary>
/// Stands for the content of a deferred property element (ARCHITECTURE §34), e.g. the body of a closed sheet: the loader cuts that
/// content out of the screen and puts this in its place, and the content is built the first time the control puts this on the page,
/// or when something of the screen asks for an element named inside it. It is never written by a server: the loader adds it after
/// the sanitizer, and the sanitizer does not allow it.
/// A layout, not a ContentView: a layout can let through the touches that meet nothing inside it (<see cref="UntilShown"/>).
/// </summary>
public sealed class Deferred : Grid
{
    /// <summary>The key of the cut content among the parts of its screen (set by the loader).</summary>
    public static readonly BindableProperty PartProperty = BindableProperty.Create(nameof(Part), typeof(string), typeof(Deferred), null,
        propertyChanged: static (bindable, _, value) => XamlLoader.Claim((Deferred)bindable, value as string));

    /// <summary>Built only once it is shown too: it stands for an element a <c>visible</c> rule hides (set by the loader, with <c>IsVisible="False"</c> until the rule runs).</summary>
    public static readonly BindableProperty UntilShownProperty = BindableProperty.Create(nameof(UntilShown), typeof(bool), typeof(Deferred), false,
        propertyChanged: static (bindable, _, value) => ((Deferred)bindable).LetThrough((bool)value));

    /// <summary>The name of the element it stands for (with <see cref="UntilShown"/>; set by the loader).</summary>
    public static readonly BindableProperty ForProperty = BindableProperty.Create(nameof(For), typeof(string), typeof(Deferred), null);

    /// <summary>Creates the stand-in: it adds nothing of its own around the content (no safe-area insets).</summary>
    public Deferred() => SafeAreaEdges = SafeAreaEdges.None;

    // An element may place itself in its own code (a panel at the bottom of the page), and the stand-in, which knows only what the XAML says,
    // is then larger than it: it takes no touch of its own, only what stands inside it does.
    private void LetThrough(bool on)
    {
        CascadeInputTransparent = !on;
        InputTransparent = on;
    }

    private Func<(View Content, IReadOnlyList<Deferred> Inner)>? _make;
    private bool _wanted;

    /// <summary>The key of the cut content among the parts of its screen.</summary>
    public string? Part
    {
        get => (string?)GetValue(PartProperty);
        set => SetValue(PartProperty, value);
    }

    /// <summary>Built only once it is shown too (see <see cref="UntilShownProperty"/>).</summary>
    public bool UntilShown
    {
        get => (bool)GetValue(UntilShownProperty);
        set => SetValue(UntilShownProperty, value);
    }

    /// <summary>The name of the element it stands for.</summary>
    public string? For
    {
        get => (string?)GetValue(ForProperty);
        set => SetValue(ForProperty, value);
    }

    // While a screen is built ahead, parts that become wanted wait in this list and are built one a turn (UiHost.PrepareAsync).
    [ThreadStatic]
    private static List<Deferred>? _held;

    /// <summary>Until disposed, a part that becomes wanted on this thread joins <paramref name="queue"/> instead of being built at once.</summary>
    internal static Holding Hold(List<Deferred> queue) => new(queue);

    internal readonly struct Holding : IDisposable
    {
        private readonly List<Deferred>? _outer;

        public Holding(List<Deferred> queue)
        {
            _outer = _held;
            _held = queue;
        }

        public void Dispose() => _held = _outer;
    }

    // On the page, and shown when that is asked for too.
    internal bool Wanted => Parent is not null && (!UntilShown || IsVisible);

    /// <summary>What was built, in the wrapper it was loaded into; <see langword="null"/> until then.</summary>
    internal View? Content => Count > 0 ? (View)this[0] : null;

    /// <summary>Whether the content has been built.</summary>
    internal bool IsRealized { get; private set; }

    /// <summary>The <c>x:Name</c>s inside the content, those of deferred parts within it included.</summary>
    internal IReadOnlySet<string> Names { get; set; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Deferred parts inside the content, known once it is built.</summary>
    internal IReadOnlyList<Deferred> Inner { get; private set; } = [];

    /// <summary>Raised once the content is built.</summary>
    internal event Action<Deferred>? Realized;

    /// <summary>The loader tells how to build the content; built at once when it was asked for meanwhile.</summary>
    internal void Ready(Func<(View Content, IReadOnlyList<Deferred> Inner)> make)
    {
        _make = make;
        if (_wanted && Wanted)
        {
            Realize();
        }
    }

    /// <summary>Builds the content now (once).</summary>
    internal void Realize()
    {
        if (IsRealized)
        {
            return;
        }

        if (_make is not { } make)
        {
            // Put on the page while the screen itself is still loading: built as soon as the loader is done.
            _wanted = true;
            return;
        }

        IsRealized = true;
        _make = null;
        var (content, inner) = make();
        Inner = inner;
        Tell(content);
        Add(content);
        Realized?.Invoke(this);
    }

    // The rule shows and hides the stand-in; the element it stands for is told too, as if the rule spoke to it (a control may act on its IsVisible).
    private void Tell(View content)
    {
        if (UntilShown && content is Layout { Count: > 0 } wrapper && wrapper[0] is VisualElement element)
        {
            element.IsVisible = IsVisible;
        }
    }

    // Built now, or queued while a screen is built ahead (Hold).
    private void Want()
    {
        if (_held is { } held && _make is not null && !IsRealized)
        {
            if (!held.Contains(this))
            {
                held.Add(this);
            }

            return;
        }

        Realize();
    }

    /// <inheritdoc />
    protected override void OnParentSet()
    {
        base.OnParentSet();
        if (Wanted)
        {
            Want();
        }
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        if (propertyName != IsVisibleProperty.PropertyName || !UntilShown)
        {
            return;
        }

        if (Content is { } content)
        {
            Tell(content);
        }
        else if (Wanted)
        {
            Want();
        }
    }
}
