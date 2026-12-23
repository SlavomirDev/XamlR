using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace XamlR.Protocol.Serialization;

/// <summary>
/// Reflection-free conversion between <see cref="JsonElement"/> values on the wire and plain CLR values
/// (<see langword="null"/>, <see cref="string"/>, <see cref="bool"/>, <see cref="decimal"/>,
/// <see cref="List{T}"/> of values, <see cref="Dictionary{TKey, TValue}"/> of values). Trimming and AOT safe.
/// </summary>
public static class JsonValues
{
    /// <summary>
    /// Converts a JSON value to a plain CLR value. Numbers become <see cref="decimal"/> (or <see cref="double"/>
    /// when out of decimal range), arrays become <c>List&lt;object?&gt;</c>, objects become
    /// <c>Dictionary&lt;string, object?&gt;</c>.
    /// </summary>
    /// <param name="element">JSON value.</param>
    public static object? ToObject(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                if (element.TryGetDecimal(out var d))
                {
                    return d;
                }

                if (element.TryGetDouble(out var dbl))
                {
                    return dbl;
                }

                // Valid JSON numbers beyond double range (e.g. 1e400) must not throw from untrusted payloads.
                return element.GetRawText()[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
            case JsonValueKind.Array:
                var list = new List<object?>(element.GetArrayLength());
                foreach (var item in element.EnumerateArray())
                {
                    list.Add(ToObject(item));
                }

                return list;
            case JsonValueKind.Object:
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    map[property.Name] = ToObject(property.Value);
                }

                return map;
            default:
                return null;
        }
    }

    /// <summary>
    /// Converts a plain CLR value to a detached <see cref="JsonElement"/>. Supported: <see langword="null"/>,
    /// <see cref="string"/>, <see cref="bool"/>, all primitive numbers and <see cref="decimal"/>,
    /// <see cref="DateTime"/>/<see cref="DateTimeOffset"/> (ISO 8601), <see cref="Guid"/>, enums (as names),
    /// <see cref="JsonElement"/>, <see cref="IDictionary"/> with string keys and <see cref="IEnumerable"/>.
    /// Anything else is written with <see cref="object.ToString"/>.
    /// </summary>
    /// <param name="value">CLR value.</param>
    public static JsonElement FromObject(object? value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, value, 0);
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>Converts a dictionary of CLR values to wire values (see <see cref="FromObject(object)"/>).</summary>
    /// <param name="values">Values to convert.</param>
    public static Dictionary<string, JsonElement> FromDictionary(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullExceptionShim.ThrowIfNull(values, nameof(values));
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in values)
        {
            result[pair.Key] = FromObject(pair.Value);
        }

        return result;
    }

    private static void Write(Utf8JsonWriter writer, object? value, int depth)
    {
        if (depth > 32)
        {
            throw new InvalidOperationException("Value nesting is too deep (max 32).");
        }

        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case double dbl:
                if (double.IsNaN(dbl) || double.IsInfinity(dbl))
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteNumberValue(dbl);
                }

                break;
            case float f:
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteNumberValue(f);
                }

                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case short sh:
                writer.WriteNumberValue(sh);
                break;
            case byte by:
                writer.WriteNumberValue(by);
                break;
            case uint ui:
                writer.WriteNumberValue(ui);
                break;
            case ulong ul:
                writer.WriteNumberValue(ul);
                break;
            case ushort us:
                writer.WriteNumberValue(us);
                break;
            case sbyte sb:
                writer.WriteNumberValue(sb);
                break;
            case DateTime dt:
                writer.WriteStringValue(dt.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto.ToString("O", CultureInfo.InvariantCulture));
                break;
            case Guid g:
                writer.WriteStringValue(g.ToString("D"));
                break;
            case Enum e:
                writer.WriteStringValue(e.ToString());
                break;
            case IDictionary dictionary:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in dictionary)
                {
                    writer.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty);
                    Write(writer, entry.Value, depth + 1);
                }

                writer.WriteEndObject();
                break;
            case IEnumerable<KeyValuePair<string, object?>> pairs:
                writer.WriteStartObject();
                foreach (var pair in pairs)
                {
                    writer.WritePropertyName(pair.Key);
                    Write(writer, pair.Value, depth + 1);
                }

                writer.WriteEndObject();
                break;
            case IEnumerable enumerable:
                writer.WriteStartArray();
                foreach (var item in enumerable)
                {
                    Write(writer, item, depth + 1);
                }

                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }
}
