using System.Collections;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using XamlR.Protocol.Serialization;

namespace XamlR.Client;

/// <summary>
/// Observable string-keyed value store bound from server XAML as <c>{Binding Values[key]}</c>.
/// Raises <see cref="INotifyPropertyChanged.PropertyChanged"/> for <c>Item[key]</c> and <c>Item[]</c> on every change,
/// so indexer bindings refresh. Nested JSON objects become nested bags and arrays become lists, so item templates
/// can bind with <c>{Binding [title]}</c>. Reading a missing key returns <see langword="null"/>.
/// </summary>
/// <remarks>Not thread-safe: the client mutates bags on the UI thread only.</remarks>

public sealed class ValueBag : INotifyPropertyChanged, IReadOnlyDictionary<string, object?>
{
    /// <summary>Property name raised when any indexer value changes (WPF/MAUI convention).</summary>
    public const string IndexerAllName = "Item[]";

    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ValueList List, System.Collections.Specialized.NotifyCollectionChangedEventHandler Handler)> _lists = new(StringComparer.Ordinal);

    /// <summary>Raised after a value changes; <see cref="PropertyChangedEventArgs.PropertyName"/> is <c>Item[key]</c> or <c>Item[]</c>.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised once per changed key after the change, with the key name (no <c>Item[...]</c> wrapping).</summary>
    public event EventHandler<ValueKeyChangedEventArgs>? ValueChanged;

    /// <summary>Gets or sets a value. Getting a missing key returns <see langword="null"/>.</summary>
    /// <param name="key">Value key (must not contain <c>.</c>; see the XAML dialect).</param>
    [IndexerName("Item")]
    public object? this[string key]
    {
        get => key is not null && _values.TryGetValue(key, out var value) ? value : null;
        set => Set(key, value);
    }

    /// <summary>Number of keys.</summary>
    public int Count => _values.Count;

    /// <summary>All keys.</summary>
    public IEnumerable<string> Keys => _values.Keys;

    /// <summary>All values.</summary>
    public IEnumerable<object?> Values => _values.Values;

    /// <summary>Returns <see langword="true"/> when <paramref name="key"/> is present.</summary>
    /// <param name="key">Value key.</param>
    public bool ContainsKey(string key) => _values.ContainsKey(key);

    /// <summary>Tries to read a value.</summary>
    /// <param name="key">Value key.</param>
    /// <param name="value">The value when present.</param>
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out object? value) => _values.TryGetValue(key, out value);

    /// <summary>
    /// Sets a value and raises change notifications when it actually changed. Values are normalized with
    /// <see cref="Normalize(object)"/>.
    /// </summary>
    /// <param name="key">Value key.</param>
    /// <param name="value">New value.</param>
    /// <returns><see langword="true"/> when the stored value changed.</returns>
    public bool Set(string key, object? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var normalized = Normalize(value);
        if (_values.TryGetValue(key, out var existing) && ValuesEqual(existing, normalized))
        {
            return false;
        }

        _values[key] = normalized;
        Track(key, normalized);
        OnChanged(key);
        return true;
    }

    /// <summary>Removes a key.</summary>
    /// <param name="key">Value key.</param>
    /// <returns><see langword="true"/> when the key existed.</returns>
    public bool Remove(string key)
    {
        if (!_values.Remove(key))
        {
            return false;
        }

        Track(key, null);
        OnChanged(key);
        return true;
    }

    /// <summary>
    /// Returns the list stored under <paramref name="key"/>, creating an empty one when the key is absent or null.
    /// </summary>
    /// <param name="key">Value key.</param>
    /// <returns>The list, or <see langword="null"/> when the key holds a non-list value.</returns>
    public ValueList? GetOrCreateList(string key)
    {
        switch (this[key])
        {
            case ValueList list:
                return list;
            case null:
                var created = new ValueList();
                Set(key, created);
                return created;
            default:
                return null;
        }
    }

    // A list mutated in place keeps its identity, so bindings need no Item[key] notification (CollectionView observes the list
    // itself). Rules and the host still need to know, so list changes raise ValueChanged for the owning key.
    private void Track(string key, object? value)
    {
        if (_lists.Remove(key, out var old))
        {
            old.List.CollectionChanged -= old.Handler;
        }

        if (value is ValueList list)
        {
            System.Collections.Specialized.NotifyCollectionChangedEventHandler handler = (_, _) => ValueChanged?.Invoke(this, new ValueKeyChangedEventArgs(key));
            list.CollectionChanged += handler;
            _lists[key] = (list, handler);
        }
    }

    /// <summary>Removes every key, raising notifications for each.</summary>
    public void Clear()
    {
        if (_values.Count == 0)
        {
            return;
        }

        var keys = _values.Keys.ToList();
        _values.Clear();
        foreach (var key in keys)
        {
            Track(key, null);
            OnChanged(key);
        }
    }

    /// <summary>
    /// Merges wire values: each JSON value is converted (objects → bags, arrays → lists); a JSON <c>null</c> removes
    /// the key when <paramref name="nullRemoves"/> is set, as specified for <c>UpdateValues</c>.
    /// </summary>
    /// <param name="values">Wire values.</param>
    /// <param name="nullRemoves">When <see langword="true"/> (default), JSON <c>null</c> removes the key; otherwise it stores <see langword="null"/>.</param>
    public void Merge(IReadOnlyDictionary<string, JsonElement> values, bool nullRemoves = true)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var pair in values)
        {
            if (string.IsNullOrEmpty(pair.Key))
            {
                continue;
            }

            if (nullRemoves && pair.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                Remove(pair.Key);
            }
            else
            {
                Set(pair.Key, pair.Value);
            }
        }
    }

    /// <summary>Converts the bag to wire values for <c>ClientEvent.Values</c>.</summary>
    public Dictionary<string, JsonElement> ToJson() => ToJson(null);

    internal Dictionary<string, JsonElement> ToJson(HashSet<string>? without)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in _values)
        {
            if (without?.Contains(pair.Key) != true)
            {
                result[pair.Key] = JsonValues.FromObject(pair.Value);
            }
        }

        return result;
    }

    /// <summary>Returns a shallow copy of the current values.</summary>
    public Dictionary<string, object?> Snapshot() => new(_values, StringComparer.Ordinal);

    /// <inheritdoc />
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _values.GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// Converts a value to the bag's value domain: <see cref="JsonElement"/> → CLR value, string-keyed dictionaries →
    /// new <see cref="ValueBag"/>, other enumerables (except strings, bags and <see cref="ValueList"/>s) → new <see cref="ValueList"/> of
    /// normalized items. Scalars are returned unchanged.
    /// </summary>
    /// <param name="value">Any value.</param>
    public static object? Normalize(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case JsonElement element:
                return Normalize(JsonValues.ToObject(element));
            case string or ValueBag:
                return value;
            case IEnumerable<KeyValuePair<string, object?>> map:
                var bag = new ValueBag();
                foreach (var pair in map)
                {
                    bag._values[pair.Key] = Normalize(pair.Value);
                }

                return bag;
            case IDictionary legacy:
                var legacyBag = new ValueBag();
                foreach (DictionaryEntry entry in legacy)
                {
                    if (entry.Key is string key)
                    {
                        legacyBag._values[key] = Normalize(entry.Value);
                    }
                }

                return legacyBag;
            case ValueList:
                return value;
            case IEnumerable sequence:
                var list = new ValueList();
                foreach (var item in sequence)
                {
                    list.Add(Normalize(item));
                }

                return list;
            default:
                return value;
        }
    }

    private static bool ValuesEqual(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        // Containers are compared by reference: a new list/bag always notifies.
        if (a is ValueBag || a is IList || b is ValueBag || b is IList)
        {
            return false;
        }

        return a.GetType() == b.GetType() && a.Equals(b);
    }

    /// <summary>How many times objects and lists held by other values changed in place: their own bag does not hear of it.</summary>
    internal static long InnerChanges { get; set; }

    private void OnChanged(string key)
    {
        if (ValueChanged is null)
        {
            InnerChanges++;
        }

        Rendering.ScreenProbe.Count("value.changed");
        var handler = PropertyChanged;
        if (handler is not null)
        {
            handler(this, new PropertyChangedEventArgs("Item[" + key + "]"));
            handler(this, new PropertyChangedEventArgs(IndexerAllName));
        }

        ValueChanged?.Invoke(this, new ValueKeyChangedEventArgs(key));
    }
}

/// <summary>Arguments of <see cref="ValueBag.ValueChanged"/>.</summary>
/// <param name="key">The changed key.</param>
public sealed class ValueKeyChangedEventArgs(string key) : EventArgs
{
    /// <summary>The changed key.</summary>
    public string Key { get; } = key;
}
