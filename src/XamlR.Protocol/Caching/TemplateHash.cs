using System.Security.Cryptography;
using System.Text;
using XamlR.Protocol.Messages;

namespace XamlR.Protocol.Caching;

/// <summary>
/// Content addressing for screen templates. A template (XAML + rules) is identified by the SHA-256 of a canonical
/// encoding, written as <c>sha256-</c> + base64url without padding. Server and client compute it identically, so the
/// client can verify content before caching it (a server or proxy cannot poison the cache with mismatched content).
/// </summary>
public static class TemplateHash
{
    /// <summary>Prefix of every hash.</summary>
    public const string Prefix = "sha256-";

    /// <summary>Maximum number of hashes a client announces in <see cref="ClientHello.CachedTemplateHashes"/>.</summary>
    public const int MaxAnnouncedHashes = 256;

    /// <summary>Computes the hash of a template.</summary>
    /// <param name="xaml">Template XAML exactly as sent.</param>
    /// <param name="rules">Rules sent with it (order matters); <see langword="null"/> equals no rules.</param>
    /// <exception cref="ArgumentException">A rule, target or expression is null, or the text is not valid UTF-16 (lone surrogate).</exception>
    public static string Compute(string xaml, IEnumerable<ScreenRule>? rules)
    {
        if (xaml is null)
        {
            throw new ArgumentNullException(nameof(xaml));
        }

        var sb = new StringBuilder(xaml.Length + 64);
        sb.Append("xamlr-template-v1\n").Append(xaml.Length).Append('\n').Append(xaml);
        if (rules is not null)
        {
            foreach (var rule in rules)
            {
                if (rule is null || rule.Target is null || rule.Expression is null)
                {
                    throw new ArgumentException("Rules must not contain null rules, targets or expressions.", nameof(rules));
                }

                sb.Append('\u001e')
                    .Append((int)rule.Kind).Append('\u001f')
                    .Append(rule.Target.Length).Append(':').Append(rule.Target).Append('\u001f')
                    .Append(rule.Expression.Length).Append(':').Append(rule.Expression).Append('\u001f')
                    .Append(rule.Message is null ? -1 : rule.Message.Length).Append(':').Append(rule.Message);
            }
        }

        using var sha = SHA256.Create();
        var digest = sha.ComputeHash(StrictUtf8.GetBytes(sb.ToString()));
        return Prefix + Base64Url(digest);
    }

    /// <summary>Computes the hash of arbitrary content (e.g. a resource pack), same format.</summary>
    /// <param name="content">Content.</param>
    public static string ComputeContent(string content)
    {
        if (content is null)
        {
            throw new ArgumentNullException(nameof(content));
        }

        using var sha = SHA256.Create();
        return Prefix + Base64Url(sha.ComputeHash(StrictUtf8.GetBytes(content)));
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="hash"/> is syntactically a template hash (safe to use in paths and file names).</summary>
    /// <param name="hash">Candidate.</param>
    public static bool IsValid(string? hash)
    {
        if (hash is null || hash.Length != Prefix.Length + 43 || !hash.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = Prefix.Length; i < hash.Length; i++)
        {
            var c = hash[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns <see langword="true"/> when the hash of <paramref name="content"/> matches its <see cref="TemplateContent.Hash"/>.</summary>
    /// <param name="content">Content to verify.</param>
    public static bool Verify(TemplateContent content)
    {
        if (content is null)
        {
            throw new ArgumentNullException(nameof(content));
        }

        if (!IsValid(content.Hash) || content.Xaml is null)
        {
            return false;
        }

        try
        {
            return string.Equals(Compute(content.Xaml, content.Rules), content.Hash, StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            // Untrusted content with null rules (JSON "rules":[null]) or invalid UTF-16 never verifies.
            return false;
        }
    }

    // Lenient UTF-8 maps every lone surrogate to U+FFFD, which would make "a\uD800" and "a�" collide.
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Immutable template content returned by <c>GET {prefix}/template/{hash}</c>
/// (<see cref="XamlRConstants.TemplatePath"/>), served with <c>ETag: "{hash}"</c> and
/// <c>Cache-Control: public, max-age=31536000, immutable</c> so HTTP caches and CDNs can keep it.
/// </summary>
public sealed class TemplateContent
{
    /// <summary>The template hash.</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>Template XAML.</summary>
    public string Xaml { get; set; } = string.Empty;

    /// <summary>Template rules.</summary>
    public List<ScreenRule> Rules { get; set; } = [];
}
