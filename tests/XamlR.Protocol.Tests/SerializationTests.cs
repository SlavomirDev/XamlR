using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Protocol.Tests;

public class SerializationTests
{
    private static JsonElement J(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static Dictionary<string, JsonElement> SampleValues() => new(StringComparer.Ordinal)
    {
        ["name"] = J("\"Zoë\""),
        ["qty"] = J("3"),
        ["price"] = J("12.50"),
        ["flag"] = J("true"),
        ["none"] = J("null"),
        ["list"] = J("[1,\"a\",[true,null],{\"x\":1}]"),
        ["obj"] = J("{\"nested\":{\"deep\":[1,2,{\"k\":\"v\"}]},\"empty\":{}}"),
        ["k:error"] = J("\"Required\""),
    };

    private static void AssertSameJson(JsonElement expected, JsonElement actual)
    {
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.GetRawText()), JsonNode.Parse(actual.GetRawText())), $"{expected.GetRawText()} != {actual.GetRawText()}");
    }

    private static void AssertSameValues(Dictionary<string, JsonElement> expected, Dictionary<string, JsonElement> actual)
    {
        Assert.Equal(expected.Keys.OrderBy(k => k, StringComparer.Ordinal), actual.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var pair in expected)
        {
            AssertSameJson(pair.Value, actual[pair.Key]);
        }
    }

    private static T RoundTripServer<T>(T message, string discriminator)
        where T : ServerMessage
    {
        var json = ProtocolSerializer.Serialize(message);
        using (var doc = JsonDocument.Parse(json))
        {
            var first = doc.RootElement.EnumerateObject().First();
            Assert.Equal("t", first.Name);
            Assert.Equal(discriminator, first.Value.GetString());
        }

        var batch = ProtocolSerializer.DeserializeBatch(json);
        return Assert.IsType<T>(Assert.Single(batch));
    }

    private static T RoundTripClient<T>(T message, string discriminator)
        where T : ClientMessage
    {
        var json = ProtocolSerializer.Serialize(message);
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.Equal(discriminator, doc.RootElement.GetProperty("t").GetString());
        }

        Assert.True(ProtocolSerializer.TryDeserializeClientMessage(json, out var parsed, out var error), error);
        Assert.Null(error);
        var fromBytes = ProtocolSerializer.TryDeserializeClientMessage(Encoding.UTF8.GetBytes(json), out var parsedBytes, out _);
        Assert.True(fromBytes);
        Assert.IsType<T>(parsedBytes);
        return Assert.IsType<T>(parsed);
    }

    [Fact]
    public void ShowScreen_RoundTrips()
    {
        var original = new ShowScreen
        {
            ScreenId = "cart",
            Rev = 42,
            RenderMode = RenderMode.InteractiveClient,
            Title = "Cart",
            Parameter = "id=7",
            Xaml = "<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\"><Label Text=\"&quot;hi&quot;\" /></ContentView>",
            Values = SampleValues(),
            Rules =
            [
                new ScreenRule { Kind = RuleKind.Visible, Target = "btn", Expression = "Values.qty > 0" },
                new ScreenRule { Kind = RuleKind.Validate, Target = "email", Expression = "len(Values.email) > 3", Message = "Too short" },
                new ScreenRule { Kind = RuleKind.Calc, Target = "total", Expression = "Values.qty * Values.price" },
                new ScreenRule { Kind = RuleKind.Enabled, Target = "send", Expression = "Values['$valid']" },
            ],
        };

        var copy = RoundTripServer(original, "show");
        Assert.Equal(original.ScreenId, copy.ScreenId);
        Assert.Equal(original.Rev, copy.Rev);
        Assert.Equal(original.RenderMode, copy.RenderMode);
        Assert.Equal(original.Title, copy.Title);
        Assert.Equal(original.Parameter, copy.Parameter);
        Assert.Equal(original.Xaml, copy.Xaml);
        AssertSameValues(original.Values, copy.Values);
        Assert.Equal(4, copy.Rules.Count);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(original.Rules[i].Kind, copy.Rules[i].Kind);
            Assert.Equal(original.Rules[i].Target, copy.Rules[i].Target);
            Assert.Equal(original.Rules[i].Expression, copy.Rules[i].Expression);
            Assert.Equal(original.Rules[i].Message, copy.Rules[i].Message);
        }
    }

    [Fact]
    public void ShowScreen_UsesCamelCaseStringEnumsAndOmitsNulls()
    {
        var json = ProtocolSerializer.Serialize(new ShowScreen { ScreenId = "a", RenderMode = RenderMode.InteractiveServer });
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("a", root.GetProperty("screenId").GetString());
        Assert.Equal(JsonValueKind.String, root.GetProperty("renderMode").ValueKind);
        Assert.Equal("InteractiveServer", root.GetProperty("renderMode").GetString());
        Assert.False(root.TryGetProperty("title", out _));
        Assert.False(root.TryGetProperty("parameter", out _));
        Assert.False(root.TryGetProperty("ScreenId", out _));
        Assert.Equal(JsonValueKind.Object, root.GetProperty("values").ValueKind);
        Assert.Equal(JsonValueKind.Array, root.GetProperty("rules").ValueKind);
    }

    [Fact]
    public void UpdateValues_RoundTrips_IncludingNullRemovalMarker()
    {
        var original = new UpdateValues { ScreenId = "s", Rev = long.MaxValue, Values = SampleValues() };
        var copy = RoundTripServer(original, "update");
        Assert.Equal("s", copy.ScreenId);
        Assert.Equal(long.MaxValue, copy.Rev);
        AssertSameValues(original.Values, copy.Values);
        Assert.Equal(JsonValueKind.Null, copy.Values["none"].ValueKind);

        // A null value in the bag is a removal marker and must be written, not omitted.
        Assert.Contains("\"none\":null", ProtocolSerializer.Serialize(original), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(NavigateMode.Push)]
    [InlineData(NavigateMode.Replace)]
    [InlineData(NavigateMode.Root)]
    public void Navigate_RoundTrips(NavigateMode mode)
    {
        var copy = RoundTripServer(new Navigate { ScreenId = "orders/42", Parameter = "x?y=1&z", Mode = mode }, "navigate");
        Assert.Equal("orders/42", copy.ScreenId);
        Assert.Equal("x?y=1&z", copy.Parameter);
        Assert.Equal(mode, copy.Mode);
        Assert.Contains($"\"mode\":\"{mode}\"", ProtocolSerializer.Serialize(copy), StringComparison.Ordinal);
    }

    [Fact]
    public void Back_RoundTrips()
    {
        Assert.Equal(3, RoundTripServer(new Back { Count = 3 }, "back").Count);
        Assert.Equal(1, new Back().Count);
    }

    [Fact]
    public void DeviceCall_RoundTrips()
    {
        var copy = RoundTripServer(new DeviceCall { Action = "device.openUrl", Parameter = "https://example.com" }, "device");
        Assert.Equal("device.openUrl", copy.Action);
        Assert.Equal("https://example.com", copy.Parameter);
    }

    [Fact]
    public void ReplaceNode_RoundTrips()
    {
        var copy = RoundTripServer(new ReplaceNode { ScreenId = "s", Rev = 5, NodeName = "total", Xaml = "<ContentView/>" }, "replace");
        Assert.Equal("s", copy.ScreenId);
        Assert.Equal(5, copy.Rev);
        Assert.Equal("total", copy.NodeName);
        Assert.Equal("<ContentView/>", copy.Xaml);
    }

    [Fact]
    public void ErrorMessage_RoundTrips()
    {
        var copy = RoundTripServer(new ErrorMessage { Code = ErrorCodes.StaleRevision, Message = "old", EventId = "e1", ScreenId = "s" }, "error");
        Assert.Equal("stale_rev", copy.Code);
        Assert.Equal("old", copy.Message);
        Assert.Equal("e1", copy.EventId);
        Assert.Equal("s", copy.ScreenId);
        Assert.Equal(ErrorCodes.Internal, new ErrorMessage().Code);
    }

    [Fact]
    public void ResumeAck_And_HelloAck_RoundTrip()
    {
        var resume = RoundTripServer(new ResumeAck { SessionId = "sid", Rev = 9, Resumed = true }, "resumeAck");
        Assert.Equal("sid", resume.SessionId);
        Assert.Equal(9, resume.Rev);
        Assert.True(resume.Resumed);

        var hello = RoundTripServer(new HelloAck { SessionId = "sid", SessionTimeoutSeconds = 1200 }, "helloAck");
        Assert.Equal("sid", hello.SessionId);
        Assert.Equal(ProtocolVersion.Current, hello.ProtocolVersion);
        Assert.Equal(1200, hello.SessionTimeoutSeconds);
    }

    [Fact]
    public void ClientHello_RoundTrips()
    {
        var copy = RoundTripClient(
            new ClientHello
            {
                AppVersion = "2.3.4",
                SupportedActions = ["device.camera", "device.geo"],
                SupportedControls = ["card"],
                SupportedRenderModes = [RenderMode.InteractiveServer, RenderMode.InteractiveClient],
                Platform = "Android",
                Locale = "ru-RU",
                SessionId = "sid",
            },
            "hello");
        Assert.Equal("2.3.4", copy.AppVersion);
        Assert.Equal(ProtocolVersion.Current, copy.ProtocolVersion);
        Assert.Equal(["device.camera", "device.geo"], copy.SupportedActions);
        Assert.Equal(["card"], copy.SupportedControls);
        Assert.Equal([RenderMode.InteractiveServer, RenderMode.InteractiveClient], copy.SupportedRenderModes);
        Assert.Equal("Android", copy.Platform);
        Assert.Equal("ru-RU", copy.Locale);
        Assert.Equal("sid", copy.SessionId);
        Assert.Contains("\"supportedRenderModes\":[\"InteractiveServer\",\"InteractiveClient\"]", ProtocolSerializer.Serialize(copy), StringComparison.Ordinal);
    }

    [Fact]
    public void ClientHello_OmitsNullSessionId()
    {
        var json = ProtocolSerializer.Serialize(new ClientHello());
        Assert.DoesNotContain("sessionId", json, StringComparison.Ordinal);
        Assert.StartsWith("{\"t\":\"hello\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ClientEvent_RoundTrips()
    {
        var copy = RoundTripClient(
            new ClientEvent { SessionId = "sid", ScreenId = "cart", Rev = 3, Action = "cart.setQty", Parameter = "7", Values = SampleValues(), EventId = "ev-1" },
            "event");
        Assert.Equal("sid", copy.SessionId);
        Assert.Equal("cart", copy.ScreenId);
        Assert.Equal(3, copy.Rev);
        Assert.Equal("cart.setQty", copy.Action);
        Assert.Equal("7", copy.Parameter);
        Assert.Equal("ev-1", copy.EventId);
        AssertSameValues(SampleValues(), copy.Values);
    }

    [Fact]
    public void Resume_RoundTrips()
    {
        var copy = RoundTripClient(new Resume { SessionId = "sid", LastRev = 77, ScreenId = "home" }, "resume");
        Assert.Equal("sid", copy.SessionId);
        Assert.Equal(77, copy.LastRev);
        Assert.Equal("home", copy.ScreenId);
    }

    [Fact]
    public void Batch_RoundTrips_InOrder_StringAndUtf8()
    {
        ServerMessage[] messages =
        [
            new HelloAck { SessionId = "s" },
            new ShowScreen { ScreenId = "home", Values = SampleValues() },
            new UpdateValues { ScreenId = "home", Rev = 1 },
            new Back(),
        ];

        var json = ProtocolSerializer.SerializeBatch(messages);
        var bytes = ProtocolSerializer.SerializeBatchToUtf8Bytes(messages);
        Assert.Equal(json, Encoding.UTF8.GetString(bytes));

        var fromString = ProtocolSerializer.DeserializeBatch(json);
        var fromBytes = ProtocolSerializer.DeserializeBatch(bytes);
        Assert.Equal(messages.Select(m => m.GetType()), fromString.Select(m => m.GetType()));
        Assert.Equal(messages.Select(m => m.GetType()), fromBytes.Select(m => m.GetType()));
    }

    [Fact]
    public void Batch_Empty()
    {
        Assert.Equal("[]", ProtocolSerializer.SerializeBatch([]));
        Assert.Empty(ProtocolSerializer.DeserializeBatch("[]"));
    }

    [Fact]
    public void Batch_SingleObjectRoot_IsAccepted()
    {
        var single = ProtocolSerializer.DeserializeBatch("{\"t\":\"back\",\"count\":2}");
        Assert.Equal(2, Assert.IsType<Back>(Assert.Single(single)).Count);
    }

    [Fact]
    public void Batch_SingleObjectRoot_Unknown_IsSkipped()
    {
        var skipped = new List<string>();
        Assert.Empty(ProtocolSerializer.DeserializeBatch("{\"t\":\"teleport\"}", (raw, _) => skipped.Add(raw)));
        Assert.Single(skipped);
    }

    [Fact]
    public void Batch_SkipsBadElements_KeepsTheRest_AndReportsEach()
    {
        const string json = """
            [
              {"t":"helloAck","sessionId":"s1"},
              {"t":"hologram","payload":{"x":1}},
              {"sessionId":"no-discriminator"},
              42,
              "text",
              null,
              [ {"t":"back"} ],
              {"t":"back","count":"two"},
              {"t":"show","rev":"NaN"},
              {"t":"show","values":[1,2]},
              {"t":"navigate","mode":"Sideways"},
              {"t":7},
              {"t":"back","count":2}
            ]
            """;
        var skipped = new List<(string Raw, Exception Error)>();
        var result = ProtocolSerializer.DeserializeBatch(json, (raw, ex) => skipped.Add((raw, ex)));

        Assert.Equal(2, result.Count);
        Assert.Equal("s1", Assert.IsType<HelloAck>(result[0]).SessionId);
        Assert.Equal(2, Assert.IsType<Back>(result[1]).Count);
        Assert.Equal(11, skipped.Count);
        Assert.Contains(skipped, s => s.Raw.Contains("hologram", StringComparison.Ordinal));
        Assert.Contains(skipped, s => s.Raw == "42");
        Assert.Contains(skipped, s => s.Raw == "null");
        Assert.All(skipped, s => Assert.NotNull(s.Error));
    }

    [Fact]
    public void Batch_SkipsWithoutCallback()
    {
        var result = ProtocolSerializer.DeserializeBatch("[{\"t\":\"nope\"},{\"t\":\"back\"}]");
        Assert.IsType<Back>(Assert.Single(result));
    }

    [Fact]
    public void Batch_UnknownPropertiesAreIgnored()
    {
        var result = ProtocolSerializer.DeserializeBatch("[{\"t\":\"back\",\"count\":4,\"futureField\":{\"a\":[1]}}]");
        Assert.Equal(4, Assert.IsType<Back>(Assert.Single(result)).Count);
    }

    [Fact]
    public void Batch_DiscriminatorNotFirst_IsAccepted()
    {
        // Peers written in other languages do not guarantee property order.
        var result = ProtocolSerializer.DeserializeBatch("[{\"count\":3,\"t\":\"back\"}]");
        Assert.Equal(3, Assert.IsType<Back>(Assert.Single(result)).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[")]
    [InlineData("[{\"t\":\"back\"},]")]
    [InlineData("[/*c*/{\"t\":\"back\"}]")]
    [InlineData("{\"t\":\"back\"} trailing")]
    [InlineData("<xml/>")]
    public void Batch_InvalidJson_Throws(string json)
    {
        var ex = Assert.Throws<ProtocolException>(() => ProtocolSerializer.DeserializeBatch(json));
        Assert.NotNull(ex.InnerException);
    }

    [Theory]
    [InlineData("42")]
    [InlineData("\"show\"")]
    [InlineData("null")]
    [InlineData("true")]
    public void Batch_NonContainerRoot_Throws(string json)
    {
        Assert.Throws<ProtocolException>(() => ProtocolSerializer.DeserializeBatch(json));
    }

    [Fact]
    public void Batch_Oversize_Throws()
    {
        var big = new byte[ProtocolSerializer.DefaultMaxPayloadBytes + 1];
        Assert.Throws<ProtocolException>(() => ProtocolSerializer.DeserializeBatch(big));
        Assert.Throws<ProtocolException>(() => ProtocolSerializer.DeserializeBatch(new string(' ', ProtocolSerializer.DefaultMaxPayloadBytes + 1)));

        // Multi-byte characters count in UTF-8 bytes, not chars.
        Assert.Throws<ProtocolException>(() => ProtocolSerializer.DeserializeBatch(new string('é', (ProtocolSerializer.DefaultMaxPayloadBytes / 2) + 1)));
    }

    [Fact]
    public void Batch_TooDeep_Throws()
    {
        var json = new string('[', 100) + new string(']', 100);
        Assert.Throws<ProtocolException>(() => ProtocolSerializer.DeserializeBatch(json));
    }

    [Fact]
    public void Batch_DeeplyNestedValueInsideLimit_IsKept()
    {
        var nested = new string('[', 50) + new string(']', 50);
        var result = ProtocolSerializer.DeserializeBatch("[{\"t\":\"update\",\"values\":{\"deep\":" + nested + "}}]");
        Assert.IsType<UpdateValues>(Assert.Single(result));
    }

    [Fact]
    public void Batch_LoneSurrogateString_DoesNotThrowUnexpectedly()
    {
        var result = ProtocolSerializer.DeserializeBatch("[{\"t\":\"device\",\"action\":\"x\ud800\"}]");
        Assert.IsType<DeviceCall>(Assert.Single(result));
    }

    [Fact]
    public void Serialize_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ProtocolSerializer.Serialize((ServerMessage)null!));
        Assert.Throws<ArgumentNullException>(() => ProtocolSerializer.Serialize((ClientMessage)null!));
        Assert.Throws<ArgumentNullException>(() => ProtocolSerializer.SerializeBatch(null!));
        Assert.Throws<ArgumentNullException>(() => ProtocolSerializer.SerializeBatchToUtf8Bytes(null!));
        Assert.Throws<ArgumentNullException>(() => ProtocolSerializer.DeserializeBatch((string)null!));
    }

    [Fact]
    public void Options_ExposeContextSettings()
    {
        var options = ProtocolSerializer.Options;
        Assert.Same(JsonNamingPolicy.CamelCase, options.PropertyNamingPolicy);
        Assert.Same(XamlRJsonContext.Default.Options, options);
    }

    public static TheoryData<string> GarbageClientBodies => new()
    {
        string.Empty,
        " ",
        "null",
        "[]",
        "42",
        "\"hello\"",
        "{",
        "{}",
        "{\"t\":null}",
        "{\"t\":5}",
        "{\"t\":\"show\"}",
        "{\"t\":\"hack\",\"x\":1}",
        "{\"t\":\"event\",\"rev\":\"abc\"}",
        "{\"t\":\"event\",\"rev\":1e400}",
        "{\"t\":\"event\",\"rev\":9223372036854775808}",
        "{\"t\":\"event\",\"values\":[1,2,3]}",
        "{\"t\":\"event\",\"values\":\"str\"}",
        "{\"t\":\"hello\",\"supportedRenderModes\":[\"Warp\"]}",
        "{\"t\":\"hello\",\"supportedActions\":\"device.camera\"}",
        "{\"t\":\"hello\"}{\"t\":\"hello\"}",
        "{\"t\":\"hello\",}",
        "{\"t\":\"hello\" /* c */}",
        "{\"t\":\"resume\",\"lastRev\":true}",
        "\ud800",
        "{\"t\":\"hello\",\"locale\":\"\ud800\"}",
        new string('[', 5000) + new string(']', 5000),
        new string('{', 5000),
    };

    [Theory]
    [MemberData(nameof(GarbageClientBodies))]
    public void TryDeserializeClientMessage_NeverThrowsOnGarbage(string body)
    {
        var ok = ProtocolSerializer.TryDeserializeClientMessage(body, out var message, out var error);
        if (!ok)
        {
            Assert.Null(message);
            Assert.False(string.IsNullOrEmpty(error));
        }

        var bytes = Encoding.UTF8.GetBytes(body);
        var okBytes = ProtocolSerializer.TryDeserializeClientMessage(bytes, out var messageBytes, out var errorBytes);
        if (!okBytes)
        {
            Assert.Null(messageBytes);
            Assert.False(string.IsNullOrEmpty(errorBytes));
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"t\":\"show\"}")]
    [InlineData("{\"t\":\"hack\"}")]
    [InlineData("null")]
    [InlineData("{\"t\":\"event\",\"rev\":\"abc\"}")]
    public void TryDeserializeClientMessage_RejectsInvalid(string body)
    {
        Assert.False(ProtocolSerializer.TryDeserializeClientMessage(body, out var message, out var error));
        Assert.Null(message);
        Assert.NotNull(error);
        Assert.False(ProtocolSerializer.TryDeserializeClientMessage(Encoding.UTF8.GetBytes(body), out _, out _));
    }

    [Fact]
    public void TryDeserializeClientMessage_InvalidUtf8_ReturnsFalse()
    {
        byte[] bytes = [(byte)'{', (byte)'"', (byte)'t', (byte)'"', (byte)':', (byte)'"', 0xFF, 0xFE, (byte)'"', (byte)'}'];
        Assert.False(ProtocolSerializer.TryDeserializeClientMessage(bytes, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void TryDeserializeClientMessage_NullAndOversize()
    {
        Assert.False(ProtocolSerializer.TryDeserializeClientMessage((string)null!, out _, out var error));
        Assert.NotNull(error);

        var big = new string('a', ProtocolSerializer.DefaultMaxPayloadBytes + 1);
        Assert.False(ProtocolSerializer.TryDeserializeClientMessage(big, out _, out error));
        Assert.Contains("large", error, StringComparison.Ordinal);

        Assert.False(ProtocolSerializer.TryDeserializeClientMessage(new byte[ProtocolSerializer.DefaultMaxPayloadBytes + 1], out _, out error));
        Assert.Contains("large", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"t\":\"event\",\"values\":null}")]
    [InlineData("{\"t\":\"event\",\"action\":null}")]
    [InlineData("{\"t\":\"hello\",\"supportedActions\":null}")]
    [InlineData("{\"t\":\"resume\",\"sessionId\":null}")]
    public void TryDeserializeClientMessage_NullForNonNullableProperty_IsRejected(string body)
    {
        // Untrusted input must not smuggle null into non-nullable properties (server code would NRE).
        Assert.False(ProtocolSerializer.TryDeserializeClientMessage(body, out var message, out var error));
        Assert.Null(message);
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("[{\"t\":\"show\",\"values\":null}]")]
    [InlineData("[{\"t\":\"show\",\"rules\":null}]")]
    [InlineData("[{\"t\":\"show\",\"xaml\":null}]")]
    [InlineData("[{\"t\":\"update\",\"values\":null}]")]
    public void Batch_NullForNonNullableProperty_IsSkipped(string json)
    {
        var skipped = 0;
        Assert.Empty(ProtocolSerializer.DeserializeBatch(json, (_, _) => skipped++));
        Assert.Equal(1, skipped);
    }

    [Fact]
    public void TryDeserializeClientMessage_NullableProperties_AcceptNull()
    {
        Assert.True(ProtocolSerializer.TryDeserializeClientMessage("{\"t\":\"event\",\"parameter\":null}", out var m, out _));
        Assert.Null(Assert.IsType<ClientEvent>(m).Parameter);
        Assert.True(ProtocolSerializer.TryDeserializeClientMessage("{\"t\":\"hello\",\"sessionId\":null}", out m, out _));
        Assert.Null(Assert.IsType<ClientHello>(m).SessionId);
    }

    [Fact]
    public void ClientEvent_Defaults_WhenFieldsMissing()
    {
        Assert.True(ProtocolSerializer.TryDeserializeClientMessage("{\"t\":\"event\"}", out var m, out _));
        var e = Assert.IsType<ClientEvent>(m);
        Assert.Equal(string.Empty, e.Action);
        Assert.NotNull(e.Values);
        Assert.Empty(e.Values);
    }

    [Fact]
    public void ProtocolException_Constructors()
    {
        var inner = new InvalidOperationException("x");
        var ex = new ProtocolException("m", inner);
        Assert.Equal("m", ex.Message);
        Assert.Same(inner, ex.InnerException);
        Assert.Null(new ProtocolException("m").InnerException);
    }
}
