using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Protocol.Tests;

public class TemplateHashTests
{
    private static ScreenRule R(RuleKind kind, string target, string expression, string? message = null) =>
        new() { Kind = kind, Target = target, Expression = expression, Message = message };

    private static string Sha(string canonical)
    {
        using var sha = SHA256.Create();
        return "sha256-" + Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    [Fact]
    public void WireFormat_IsPinned()
    {
        // Server and client must agree byte for byte; these vectors pin the canonical encoding.
        Assert.Equal(Sha("xamlr-template-v1\n0\n"), TemplateHash.Compute(string.Empty, null));
        Assert.Equal(Sha("xamlr-template-v1\n5\nhello"), TemplateHash.Compute("hello", []));
        Assert.Equal(
            Sha("xamlr-template-v1\n1\nx\u001e3\u001f1:t\u001f4:true\u001f-1:\u001e0\u001f0:\u001f1:1\u001f0:"),
            TemplateHash.Compute("x", [R(RuleKind.Validate, "t", "true"), R(RuleKind.Visible, string.Empty, "1", string.Empty)]));
        Assert.Equal(Sha("é"), TemplateHash.ComputeContent("é"));
    }

    [Fact]
    public void Compute_IsDeterministicAndValid()
    {
        var rules = new List<ScreenRule> { R(RuleKind.Calc, "total", "Values.a * 2") };
        var a = TemplateHash.Compute("<ContentView />", rules);
        Assert.Equal(a, TemplateHash.Compute("<ContentView />", [R(RuleKind.Calc, "total", "Values.a * 2")]));
        Assert.True(TemplateHash.IsValid(a));
        Assert.StartsWith(TemplateHash.Prefix, a, StringComparison.Ordinal);
        Assert.Equal(50, a.Length);
        Assert.Equal(TemplateHash.Compute("x", null), TemplateHash.Compute("x", []));
    }

    public static TheoryData<string, ScreenRule[], string, ScreenRule[]> DistinctPairs => new()
    {
        // xaml vs rules split: rule bytes moved into the xaml.
        { "x", [R(RuleKind.Visible, "t", "e")], "x\u001e0\u001f1:t\u001f1:e\u001f-1:", [] },
        { "x\u001e", [], "x", [] },
        { "ab", [], "a", [R(RuleKind.Visible, "b", "c")] },
        { "5\nhello", [], "hello", [] },
        { "", [R(RuleKind.Visible, "", "")], "", [] },

        // Field boundaries inside a rule.
        { "", [R(RuleKind.Visible, "ab", "c")], "", [R(RuleKind.Visible, "a", "bc")] },
        { "", [R(RuleKind.Visible, "a", "b", "c")], "", [R(RuleKind.Visible, "a", "bc")] },
        { "", [R(RuleKind.Visible, "a:1", "b")], "", [R(RuleKind.Visible, "a", "1:b")] },
        { "", [R(RuleKind.Visible, "t\u001f1:e", "x")], "", [R(RuleKind.Visible, "t", "e\u001fx")] },

        // Null vs empty message, kinds, order, count.
        { "", [R(RuleKind.Validate, "t", "e", null)], "", [R(RuleKind.Validate, "t", "e", string.Empty)] },
        { "", [R(RuleKind.Validate, "t", "e", "-1:")], "", [R(RuleKind.Validate, "t", "e", null)] },
        { "", [R(RuleKind.Visible, "t", "e")], "", [R(RuleKind.Enabled, "t", "e")] },
        { "", [R(RuleKind.Visible, "a", "1"), R(RuleKind.Visible, "b", "2")], "", [R(RuleKind.Visible, "b", "2"), R(RuleKind.Visible, "a", "1")] },
        { "", [R(RuleKind.Visible, "a", "1")], "", [R(RuleKind.Visible, "a", "1"), R(RuleKind.Visible, "a", "1")] },
        { "", [R(RuleKind.Visible, "a", "1", "m\u001ex")], "", [R(RuleKind.Visible, "a", "1", "m"), R(RuleKind.Visible, "x", "")] },

        // Unicode: lengths are UTF-16 units, content is UTF-8; U+FFFD is not a stand-in for anything else.
        { "é", [], "é", [] },
        { "�", [], "?", [] },
    };

    [Theory]
    [MemberData(nameof(DistinctPairs))]
    public void DifferentTemplates_NeverShareAHash(string xamlA, ScreenRule[] rulesA, string xamlB, ScreenRule[] rulesB)
    {
        Assert.NotEqual(TemplateHash.Compute(xamlA, rulesA), TemplateHash.Compute(xamlB, rulesB));
    }

    [Fact]
    public void LoneSurrogates_DoNotCollideWithReplacementCharacter()
    {
        // Lenient UTF-8 would encode "\uD800" as U+FFFD and collide with "�" (same UTF-16 length).
        Assert.ThrowsAny<ArgumentException>(() => TemplateHash.Compute("a\ud800", null));
        Assert.ThrowsAny<ArgumentException>(() => TemplateHash.Compute("a", [R(RuleKind.Visible, "t", "'\udc00'")]));
        Assert.ThrowsAny<ArgumentException>(() => TemplateHash.ComputeContent("\ud800"));
        Assert.True(TemplateHash.IsValid(TemplateHash.Compute("a�", null)));
        Assert.True(TemplateHash.IsValid(TemplateHash.Compute("😀", null)));
    }

    [Fact]
    public void ComputeContent_HashesRawText()
    {
        Assert.NotEqual(TemplateHash.Compute("x", null), TemplateHash.ComputeContent("x"));

        // Not domain-separated: raw content equal to a template's canonical encoding shares its hash.
        Assert.Equal(TemplateHash.Compute("x", null), TemplateHash.ComputeContent("xamlr-template-v1\n1\nx"));
        Assert.True(TemplateHash.IsValid(TemplateHash.ComputeContent(string.Empty)));
        Assert.Throws<ArgumentNullException>(() => TemplateHash.ComputeContent(null!));
    }

    [Fact]
    public void Compute_RejectsNulls()
    {
        Assert.Throws<ArgumentNullException>(() => TemplateHash.Compute(null!, null));
        Assert.Throws<ArgumentException>(() => TemplateHash.Compute("x", [null!]));
        Assert.Throws<ArgumentException>(() => TemplateHash.Compute("x", [new ScreenRule { Target = null!, Expression = "1" }]));
        Assert.Throws<ArgumentException>(() => TemplateHash.Compute("x", [new ScreenRule { Target = "t", Expression = null! }]));
    }

    public static TheoryData<string?> InvalidHashes
    {
        get
        {
            var good = TemplateHash.Compute("x", null);
            var body = good.Substring(TemplateHash.Prefix.Length);
            return new TheoryData<string?>
            {
                null,
                string.Empty,
                "sha256-",
                "SHA256-" + body,
                "sha1-" + body,
                "sha256:" + body,
                "sha256-" + body.Substring(1),
                good + "A",
                good + "=",
                "sha256-" + body.Substring(0, 42) + "=",
                "sha256-" + body.Substring(0, 42) + "+",
                "sha256-" + body.Substring(0, 42) + "/",
                "sha256-" + body.Substring(0, 42) + ".",
                "sha256-" + body.Substring(0, 40) + "/..",
                "sha256-" + body.Substring(0, 40) + "\\..",
                "sha256-" + body.Substring(0, 40) + "%2e",
                "sha256-" + body.Substring(0, 42) + " ",
                "sha256-" + body.Substring(0, 42) + "\n",
                "sha256-" + body.Substring(0, 42) + "\0",
                "sha256-" + body.Substring(0, 42) + "é",
                " " + good.Substring(1),
                "../../../../etc/passwd/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            };
        }
    }

    [Theory]
    [MemberData(nameof(InvalidHashes))]
    public void IsValid_RejectsAnythingThatIsNotAPathSafeHash(string? hash)
    {
        Assert.False(TemplateHash.IsValid(hash));
    }

    [Fact]
    public void IsValid_AcceptsOnlyUrlSafeAlphabet()
    {
        Assert.True(TemplateHash.IsValid("sha256-" + new string('A', 21) + "-_" + new string('z', 20)));
        for (var i = 0; i < 200; i++)
        {
            var hash = TemplateHash.Compute("template " + i, null);
            Assert.True(TemplateHash.IsValid(hash));
            Assert.DoesNotContain('+', hash);
            Assert.DoesNotContain('/', hash);
            Assert.DoesNotContain('=', hash);
        }
    }

    [Fact]
    public void Verify()
    {
        var rules = new List<ScreenRule> { R(RuleKind.Visible, "a", "true"), R(RuleKind.Validate, "b", "false", "msg") };
        var content = new TemplateContent { Xaml = "<ContentView />", Rules = rules, Hash = TemplateHash.Compute("<ContentView />", rules) };
        Assert.True(TemplateHash.Verify(content));

        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = "<ContentView/>", Rules = rules, Hash = content.Hash }));
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = content.Xaml, Rules = [rules[1], rules[0]], Hash = content.Hash }));
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = content.Xaml, Rules = [rules[0]], Hash = content.Hash }));
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = content.Xaml, Rules = [R(RuleKind.Visible, "a", "true"), R(RuleKind.Validate, "b", "false")], Hash = content.Hash }));
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = content.Xaml, Rules = rules, Hash = content.Hash.ToUpperInvariant() }));
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = content.Xaml, Rules = rules, Hash = "../" + content.Hash }));
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = content.Xaml, Rules = rules, Hash = string.Empty }));
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = content.Xaml, Rules = rules, Hash = TemplateHash.ComputeContent(content.Xaml) }));

        // Hostile payloads never throw out of Verify.
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = content.Xaml, Rules = [null!], Hash = content.Hash }));
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = null!, Rules = rules, Hash = content.Hash }));
        Assert.False(TemplateHash.Verify(new TemplateContent { Xaml = "\ud800", Rules = [], Hash = content.Hash }));
        Assert.Throws<ArgumentNullException>(() => TemplateHash.Verify(null!));
    }

    [Fact]
    public void TemplateContent_JsonRoundTrip_AndHostileJson()
    {
        var rules = new List<ScreenRule> { R(RuleKind.Calc, "t", "1 + 1") };
        var content = new TemplateContent { Xaml = "<ContentView />", Rules = rules, Hash = TemplateHash.Compute("<ContentView />", rules) };
        var json = JsonSerializer.Serialize(content, XamlRJsonContext.Default.TemplateContent);
        Assert.Contains("\"hash\":", json, StringComparison.Ordinal);
        var back = JsonSerializer.Deserialize(json, XamlRJsonContext.Default.TemplateContent)!;
        Assert.True(TemplateHash.Verify(back));

        var nullRule = JsonSerializer.Deserialize("{\"hash\":\"" + content.Hash + "\",\"xaml\":\"<ContentView />\",\"rules\":[null]}", XamlRJsonContext.Default.TemplateContent)!;
        Assert.False(TemplateHash.Verify(nullRule));

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("{\"hash\":null}", XamlRJsonContext.Default.TemplateContent));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("{\"xaml\":null}", XamlRJsonContext.Default.TemplateContent));
    }

    [Fact]
    public void CachingFields_RoundTrip()
    {
        var hash = TemplateHash.Compute("x", null);
        var show = Assert.IsType<ShowScreen>(Assert.Single(ProtocolSerializer.DeserializeBatch(ProtocolSerializer.Serialize(new ShowScreen { ScreenId = "s", XamlHash = hash }))));
        Assert.Equal(hash, show.XamlHash);
        Assert.Equal(string.Empty, show.Xaml);

        var replace = Assert.IsType<ReplaceNode>(Assert.Single(ProtocolSerializer.DeserializeBatch(ProtocolSerializer.Serialize(new ReplaceNode { NodeName = "n", XamlHash = hash }))));
        Assert.Equal(hash, replace.XamlHash);

        Assert.DoesNotContain("xamlHash", ProtocolSerializer.Serialize(new ShowScreen()), StringComparison.Ordinal);

        Assert.True(ProtocolSerializer.TryDeserializeClientMessage(ProtocolSerializer.Serialize(new ClientHello { CachedTemplateHashes = [hash, TemplateHash.ComputeContent("y")] }), out var m, out _));
        Assert.Equal([hash, TemplateHash.ComputeContent("y")], Assert.IsType<ClientHello>(m).CachedTemplateHashes);
        Assert.Empty(new ClientHello().CachedTemplateHashes);
        Assert.Equal(256, TemplateHash.MaxAnnouncedHashes);
    }

    [Fact]
    public void CachingConstants()
    {
        Assert.Equal("template", XamlRConstants.TemplatePath);
        Assert.Equal("XamlR-Template-Cache", XamlRConstants.TemplateCacheHeader);
    }
}
