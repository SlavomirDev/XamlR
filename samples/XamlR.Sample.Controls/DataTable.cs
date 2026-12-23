using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using XamlR.Client;

namespace XamlR.Sample.Controls;

/// <summary>
/// Minimal read-only data grid (stand-in for a vendor grid such as SfDataGrid). Columns are declared with the property
/// element <c>&lt;c:datatable.Columns&gt;</c> containing <c>&lt;c:datatable-column Title="..." Field="..." /&gt;</c>; rows come from
/// <see cref="ItemsSource"/> (items are XamlR value bags or string-keyed dictionaries).
/// </summary>
[ContentProperty(nameof(Columns))]
[XamlRControl("datatable", Category = "Data", Description = "Read-only table; declare columns in <c:datatable.Columns>.", PropertyElements = [nameof(Columns)])]
public class DataTable : ContentView
{
    /// <summary>Bindable property for <see cref="ItemsSource"/>.</summary>
    public static readonly BindableProperty ItemsSourceProperty =
        BindableProperty.Create(nameof(ItemsSource), typeof(IEnumerable), typeof(DataTable), null, propertyChanged: (b, _, _) => ((DataTable)b).Render());

    private readonly Grid _grid = new() { ColumnSpacing = 12, RowSpacing = 6 };

    /// <summary>Creates the table.</summary>
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(DataTableColumnCollection))]
    public DataTable()
    {
        Columns = [];
        Columns.CollectionChanged += (_, _) => Render();
        Content = _grid;
    }

    /// <summary>The columns (XAML: <c>&lt;c:datatable.Columns&gt;</c>).</summary>
    public DataTableColumnCollection Columns { get; }

    /// <summary>Rows.</summary>
    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    private static string Format(object? value) => value switch
    {
        null => string.Empty,
        IFormattable formattable => formattable.ToString(null, CultureInfo.CurrentCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static object? Read(object? item, string? field) => (item, field) switch
    {
        (_, null or "") => null,
        (IReadOnlyDictionary<string, object?> map, _) => map.TryGetValue(field, out var v) ? v : null,
        (IDictionary legacy, _) => legacy.Contains(field) ? legacy[field] : null,
        _ => null,
    };

    private void Render()
    {
        _grid.Children.Clear();
        _grid.ColumnDefinitions.Clear();
        _grid.RowDefinitions.Clear();
        if (Columns.Count == 0)
        {
            return;
        }

        foreach (var column in Columns)
        {
            _grid.ColumnDefinitions.Add(new ColumnDefinition(column.Width));
        }

        _grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var c = 0; c < Columns.Count; c++)
        {
            _grid.Add(new Label { Text = Columns[c].Title, FontAttributes = FontAttributes.Bold }, c, 0);
        }

        var row = 1;
        foreach (var item in ItemsSource ?? Array.Empty<object>())
        {
            _grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < Columns.Count; c++)
            {
                _grid.Add(new Label { Text = Format(Read(item, Columns[c].Field)) }, c, row);
            }

            row++;
        }
    }
}

/// <summary>Columns of a <see cref="DataTable"/>.</summary>
public class DataTableColumnCollection : ObservableCollection<DataTableColumn>
{
}

/// <summary>A <see cref="DataTable"/> column (XAML alias <c>datatable-column</c>).</summary>
[XamlRControl("datatable-column", Category = "Data", Description = "A datatable column: Title, Field (value key), Width.")]
public class DataTableColumn : BindableObject
{
    /// <summary>Bindable property for <see cref="Title"/>.</summary>
    public static readonly BindableProperty TitleProperty =
        BindableProperty.Create(nameof(Title), typeof(string), typeof(DataTableColumn), string.Empty);

    /// <summary>Bindable property for <see cref="Field"/>.</summary>
    public static readonly BindableProperty FieldProperty =
        BindableProperty.Create(nameof(Field), typeof(string), typeof(DataTableColumn), string.Empty);

    /// <summary>Bindable property for <see cref="Width"/>.</summary>
    public static readonly BindableProperty WidthProperty =
        BindableProperty.Create(nameof(Width), typeof(GridLength), typeof(DataTableColumn), GridLength.Star);

    /// <summary>Header text.</summary>
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>Key of the value shown in this column (vendor-specific attribute, like SfDataGrid's MappingName).</summary>
    public string Field
    {
        get => (string)GetValue(FieldProperty);
        set => SetValue(FieldProperty, value);
    }

    /// <summary>Column width (<c>Auto</c>, <c>*</c>, <c>2*</c> or a number).</summary>
    public GridLength Width
    {
        get => (GridLength)GetValue(WidthProperty);
        set => SetValue(WidthProperty, value);
    }
}
