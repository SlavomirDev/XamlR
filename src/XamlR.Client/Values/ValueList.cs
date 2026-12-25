using System.Collections.ObjectModel;

namespace XamlR.Client;

/// <summary>
/// An observable list in a <see cref="ValueBag"/> (every JSON array becomes one). Bound as <c>ItemsSource</c>, it updates
/// <c>CollectionView</c> incrementally when local list actions (<c>local.add</c>, <c>local.remove</c>, ...) or reordering change it;
/// the owning bag raises <see cref="ValueBag.ValueChanged"/> for its key on every change, so rules re-run.
/// </summary>
public sealed class ValueList : ObservableCollection<object?>
{
    /// <summary>Creates an empty list.</summary>
    public ValueList()
    {
    }

    /// <summary>Creates a list with normalized copies of <paramref name="items"/>.</summary>
    /// <param name="items">Items (normalized with <see cref="ValueBag.Normalize(object)"/>).</param>
    public ValueList(IEnumerable<object?> items)
        : base(items.Select(ValueBag.Normalize))
    {
    }

    /// <inheritdoc />
    protected override void OnCollectionChanged(System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        ValueBag.InnerChanges++;
        base.OnCollectionChanged(e);
    }

    /// <summary>Appends normalized copies of <paramref name="items"/>, one change notification per item.</summary>
    /// <param name="items">Items to append.</param>
    public void AddRange(IEnumerable<object?> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        foreach (var item in items.ToList())
        {
            Add(ValueBag.Normalize(item));
        }
    }
}
