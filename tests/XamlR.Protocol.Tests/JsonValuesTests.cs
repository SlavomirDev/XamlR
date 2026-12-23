using System.Collections;
using System.Text.Json;
using XamlR.Protocol.Serialization;

namespace XamlR.Protocol.Tests;

public class JsonValuesTests
{
    private enum Color
    {
        Red,
        Green,
    }

    private static JsonElement J(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void ToObject_Primitives()
    {
        Assert.Null(JsonValues.ToObject(J("null")));
        Assert.Null(JsonValues.ToObject(default));
        Assert.Equal(true, JsonValues.ToObject(J("true")));
        Assert.Equal(false, JsonValues.ToObject(J("false")));
        Assert.Equal("Résumé", JsonValues.ToObject(J("\"Résumé\"")));
        Assert.Equal(12.50m, JsonValues.ToObject(J("12.50")));
        Assert.Equal(-3m, JsonValues.ToObject(J("-3")));
        Assert.IsType<decimal>(JsonValues.ToObject(J("1")));
        Assert.Equal(1000m, JsonValues.ToObject(J("1e3")));
    }

    [Fact]
    public void ToObject_NumberPrecision_IsPreservedAsDecimal()
    {
        Assert.Equal(0.1m, JsonValues.ToObject(J("0.1")));
        Assert.Equal(79228162514264337593543950335m, JsonValues.ToObject(J("79228162514264337593543950335")));
    }

    [Fact]
    public void ToObject_BigNumbers_FallBackToDouble()
    {
        var value = JsonValues.ToObject(J("1e100"));
        Assert.Equal(1e100, Assert.IsType<double>(value));
        Assert.Equal(-1e100, Assert.IsType<double>(JsonValues.ToObject(J("-1e100"))));
    }

    [Theory]
    [InlineData("1e400")]
    [InlineData("-1e400")]
    public void ToObject_NumbersOutOfDoubleRange_DoNotThrow(string json)
    {
        // A hostile or buggy peer can send any JSON number; conversion must not crash the value bag.
        var value = JsonValues.ToObject(J(json));
        var d = Assert.IsType<double>(value);
        Assert.True(double.IsInfinity(d));
    }

    [Fact]
    public void ToObject_Nested()
    {
        var value = JsonValues.ToObject(J("{\"a\":[1,\"x\",null,{\"b\":true}],\"c\":{}}"));
        var map = Assert.IsType<Dictionary<string, object?>>(value);
        var list = Assert.IsType<List<object?>>(map["a"]);
        Assert.Equal(1m, list[0]);
        Assert.Equal("x", list[1]);
        Assert.Null(list[2]);
        Assert.Equal(true, Assert.IsType<Dictionary<string, object?>>(list[3])["b"]);
        Assert.Empty(Assert.IsType<Dictionary<string, object?>>(map["c"]));
    }

    [Fact]
    public void ToObject_DuplicateKeys_LastWins()
    {
        var map = Assert.IsType<Dictionary<string, object?>>(JsonValues.ToObject(J("{\"a\":1,\"a\":2}")));
        Assert.Equal(2m, map["a"]);
    }

    [Fact]
    public void FromObject_Primitives()
    {
        Assert.Equal(JsonValueKind.Null, JsonValues.FromObject(null).ValueKind);
        Assert.Equal("s", JsonValues.FromObject("s").GetString());
        Assert.Equal(JsonValueKind.True, JsonValues.FromObject(true).ValueKind);
        Assert.Equal(JsonValueKind.False, JsonValues.FromObject(false).ValueKind);
        Assert.Equal(1.5m, JsonValues.FromObject(1.5m).GetDecimal());
        Assert.Equal(2.5, JsonValues.FromObject(2.5d).GetDouble());
        Assert.Equal(0.25f, JsonValues.FromObject(0.25f).GetSingle());
        Assert.Equal(int.MinValue, JsonValues.FromObject(int.MinValue).GetInt32());
        Assert.Equal(long.MaxValue, JsonValues.FromObject(long.MaxValue).GetInt64());
        Assert.Equal(ulong.MaxValue, JsonValues.FromObject(ulong.MaxValue).GetUInt64());
        Assert.Equal((short)-5, JsonValues.FromObject((short)-5).GetInt16());
        Assert.Equal((ushort)5, JsonValues.FromObject((ushort)5).GetUInt16());
        Assert.Equal((byte)7, JsonValues.FromObject((byte)7).GetByte());
        Assert.Equal((sbyte)-7, JsonValues.FromObject((sbyte)-7).GetSByte());
        Assert.Equal(7u, JsonValues.FromObject(7u).GetUInt32());
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void FromObject_NonFiniteDouble_BecomesNull(double value)
    {
        Assert.Equal(JsonValueKind.Null, JsonValues.FromObject(value).ValueKind);
        Assert.Equal(JsonValueKind.Null, JsonValues.FromObject((float)value).ValueKind);
    }

    [Fact]
    public void FromObject_DatesGuidsEnums()
    {
        var dt = new DateTime(2026, 11, 28, 10, 30, 0, DateTimeKind.Utc);
        Assert.Equal("2026-11-28T10:30:00.0000000Z", JsonValues.FromObject(dt).GetString());
        var dto = new DateTimeOffset(2026, 11, 28, 10, 30, 0, TimeSpan.FromHours(3));
        Assert.Equal("2026-11-28T10:30:00.0000000+03:00", JsonValues.FromObject(dto).GetString());
        var g = Guid.Parse("8f1b7a3e-0c55-4c9a-a7a1-1d2f3e4b5c6d");
        Assert.Equal("8f1b7a3e-0c55-4c9a-a7a1-1d2f3e4b5c6d", JsonValues.FromObject(g).GetString());
        Assert.Equal("Green", JsonValues.FromObject(Color.Green).GetString());
    }

    [Fact]
    public void FromObject_JsonElement_IsCopied()
    {
        var element = J("{\"a\":[1,2]}");
        Assert.Equal(element.GetRawText(), JsonValues.FromObject(element).GetRawText());
    }

    [Fact]
    public void FromObject_Collections()
    {
        var value = JsonValues.FromObject(new Dictionary<string, object?>
        {
            ["list"] = new List<object?> { 1, "a", null, new[] { true } },
            ["map"] = new Hashtable { ["k"] = 2 },
            ["int"] = new Dictionary<int, string> { [5] = "five" },
        });
        Assert.Equal(1, value.GetProperty("list")[0].GetInt32());
        Assert.Equal("a", value.GetProperty("list")[1].GetString());
        Assert.Equal(JsonValueKind.Null, value.GetProperty("list")[2].ValueKind);
        Assert.Equal(JsonValueKind.True, value.GetProperty("list")[3][0].ValueKind);
        Assert.Equal(2, value.GetProperty("map").GetProperty("k").GetInt32());
        Assert.Equal("five", value.GetProperty("int").GetProperty("5").GetString());
    }

    [Fact]
    public void FromObject_KeyValuePairs_WriteObject()
    {
        IEnumerable<KeyValuePair<string, object?>> pairs = [new("a", 1), new("b", "x")];
        var value = JsonValues.FromObject(pairs);
        Assert.Equal(JsonValueKind.Object, value.ValueKind);
        Assert.Equal(1, value.GetProperty("a").GetInt32());
        Assert.Equal("x", value.GetProperty("b").GetString());
    }

    [Fact]
    public void FromObject_UnknownType_UsesInvariantToString()
    {
        Assert.Equal("1.02:03:04", JsonValues.FromObject(new TimeSpan(1, 2, 3, 4)).GetString());
        Assert.Equal("http://x/", JsonValues.FromObject(new Uri("http://x/")).GetString());
    }

    [Fact]
    public void FromObject_StringIsNotEnumeratedAsChars()
    {
        Assert.Equal(JsonValueKind.String, JsonValues.FromObject("abc").ValueKind);
    }

    [Fact]
    public void FromObject_DepthLimit()
    {
        object? nested = 1;
        for (var i = 0; i < 32; i++)
        {
            nested = new List<object?> { nested };
        }

        Assert.Equal(JsonValueKind.Array, JsonValues.FromObject(nested).ValueKind);
        Assert.Throws<InvalidOperationException>(() => JsonValues.FromObject(new List<object?> { nested }));
    }

    [Fact]
    public void FromObject_SelfReference_DoesNotOverflowTheStack()
    {
        var list = new List<object?>();
        list.Add(list);
        Assert.Throws<InvalidOperationException>(() => JsonValues.FromObject(list));
    }

    [Fact]
    public void FromDictionary_ConvertsEveryValue()
    {
        var result = JsonValues.FromDictionary(new Dictionary<string, object?> { ["a"] = 1, ["b"] = null, ["c"] = "x" });
        Assert.Equal(3, result.Count);
        Assert.Equal(1, result["a"].GetInt32());
        Assert.Equal(JsonValueKind.Null, result["b"].ValueKind);
        Assert.Equal("x", result["c"].GetString());
        Assert.Throws<ArgumentNullException>(() => JsonValues.FromDictionary(null!));
    }

    [Fact]
    public void RoundTrip_ObjectToJsonToObject()
    {
        var original = new Dictionary<string, object?>
        {
            ["n"] = 12.5m,
            ["s"] = "str",
            ["b"] = false,
            ["z"] = null,
            ["l"] = new List<object?> { 1m, "two", new Dictionary<string, object?> { ["x"] = true } },
        };
        var back = Assert.IsType<Dictionary<string, object?>>(JsonValues.ToObject(JsonValues.FromObject(original)));
        Assert.Equal(12.5m, back["n"]);
        Assert.Equal("str", back["s"]);
        Assert.Equal(false, back["b"]);
        Assert.Null(back["z"]);
        var list = Assert.IsType<List<object?>>(back["l"]);
        Assert.Equal(1m, list[0]);
        Assert.Equal("two", list[1]);
        Assert.Equal(true, Assert.IsType<Dictionary<string, object?>>(list[2])["x"]);
    }
}
