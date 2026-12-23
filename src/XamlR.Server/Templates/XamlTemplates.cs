using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Scriban;
using Scriban.Parsing;
using Scriban.Runtime;
using XamlR.Server.Internal;

namespace XamlR.Server;

/// <summary>
/// Produces XAML from templates. The default implementation first looks for a stored screen with id <c>{name}</c> in the XAML
/// store (<c>IXamlStore</c>); if it compiles and the current client satisfies its <c>xr:Meta</c>, the compiled XAML is returned
/// and the model is ignored. Otherwise it reads <c>{name}.xaml</c> from <see cref="XamlROptions.TemplatesPath"/> under the
/// content root or from embedded resources of the screen assemblies, and substitutes values with Scriban (<c>{{ name }}</c>).
/// Every substituted value is XML-escaped, and the result is sanitized before it is sent.
/// </summary>
public interface IXamlTemplateEngine
{
    /// <summary>Renders the template <c>{templateName}.xaml</c>.</summary>
    /// <param name="templateName">Template name without extension; <c>/</c> separates folders.</param>
    /// <param name="model">
    /// Values for substitution: an object (its public members become variables, names unchanged), a dictionary
    /// with string keys, or <see langword="null"/>. The object is also available as <c>model</c>.
    /// </param>
    string Render(string templateName, object? model = null);

    /// <summary>Renders template text directly.</summary>
    /// <param name="template">Scriban template text.</param>
    /// <param name="model">Values for substitution (see <see cref="Render"/>).</param>
    string RenderText(string template, object? model = null);
}

/// <summary>Trusted XAML that a template writes without escaping (<c>{{ fragment | raw }}</c> or a value of this type).</summary>
/// <param name="xaml">XAML text; it is still sanitized as part of the final document.</param>
public sealed class RawXaml(string xaml)
{
    /// <summary>XAML text.</summary>
    public string Xaml { get; } = xaml ?? string.Empty;

    /// <inheritdoc />
    public override string ToString() => Xaml;
}

/// <summary>Escaping helpers for putting untrusted text into XAML.</summary>
public static class XamlText
{
    /// <summary>Fullwidth left curly bracket used in place of a <c>{</c> that would look like a markup extension.</summary>
    public const char NeutralizedBrace = '｛';

    /// <summary>
    /// Makes untrusted text safe as a XAML literal (before XML escaping). Every <c>{</c> followed by a name, optionally after
    /// whitespace, is what XAML and the sanitizer treat as a markup extension; it is replaced with <see cref="NeutralizedBrace"/>.
    /// A value that still starts with <c>{</c> gets the XAML escape prefix <c>{}</c>. A value therefore can neither inject a
    /// binding nor cause the sanitizer to reject the whole screen.
    /// For text that must stay byte-exact, bind it instead: <c>{Binding Values[key]}</c>.
    /// </summary>
    /// <param name="value">Untrusted text.</param>
    public static string Literal(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.IndexOf('{') < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length + 2);
        for (var i = 0; i < value.Length; i++)
        {
            builder.Append(value[i] == '{' && StartsName(value, i + 1) ? NeutralizedBrace : value[i]);
        }

        var result = builder.ToString();
        return result.StartsWith('{') ? "{}" + result : result;
    }

    /// <summary>
    /// Escapes untrusted text for an XML attribute or element content: applies <see cref="Literal"/>, then
    /// <c>&amp; &lt; &gt; " '</c> become entities, line breaks and tabs become character references and characters
    /// invalid in XML are dropped.
    /// </summary>
    /// <param name="value">Untrusted text.</param>
    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        value = Literal(value);
        var builder = new StringBuilder(value.Length + 16);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            switch (ch)
            {
                case '&': builder.Append("&amp;"); break;
                case '<': builder.Append("&lt;"); break;
                case '>': builder.Append("&gt;"); break;
                case '"': builder.Append("&quot;"); break;
                case '\'': builder.Append("&apos;"); break;
                case '\n': builder.Append("&#10;"); break;
                case '\r': builder.Append("&#13;"); break;
                case '\t': builder.Append("&#9;"); break;
                default:
                    if (char.IsHighSurrogate(ch) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        builder.Append(ch).Append(value[++i]);
                    }
                    else if (XmlConvert.IsXmlChar(ch))
                    {
                        builder.Append(ch);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    private static bool StartsName(string value, int index)
    {
        while (index < value.Length && char.IsWhiteSpace(value[index]))
        {
            index++;
        }

        if (index >= value.Length)
        {
            return false;
        }

        var ch = value[index];
        return ch is not ('{' or '}') && (ch >= 0x80 || ch == ':' || ch == '_' || char.IsLetter(ch));
    }

    /// <summary>Returns <c>{Binding Values[key]}</c> after validating the key (letters, digits, <c>_</c>, <c>:</c>, <c>$</c>).</summary>
    /// <param name="key">Value key.</param>
    /// <param name="twoWay">Adds <c>Mode=TwoWay</c>.</param>
    /// <exception cref="ArgumentException">The key is invalid.</exception>
    public static string Binding(string key, bool twoWay = false)
    {
        if (!ViewCompiler.IsValidKey(key))
        {
            throw new ArgumentException($"Value key '{key}' is invalid: use letters, digits, '_', ':' or '$' (no dots).", nameof(key));
        }

        return twoWay ? $"{{Binding Values[{key}], Mode=TwoWay}}" : $"{{Binding Values[{key}]}}";
    }
}

/// <summary>Scriban-based <see cref="IXamlTemplateEngine"/> with automatic XML escaping of substituted values.</summary>
internal sealed partial class ScribanXamlTemplateEngine(IOptions<XamlROptions> options, ScreenRegistry registry, StoredScreenCache stored, IServiceProvider services) : IXamlTemplateEngine
{
    private const int MaxCachedTexts = 256;
    private readonly ConcurrentDictionary<string, Template> _byName = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Template> _byText = new(StringComparer.Ordinal);

    public string Render(string templateName, object? model = null)
    {
        ArgumentNullException.ThrowIfNull(templateName);
        if (!NameRegex().IsMatch(templateName))
        {
            throw new ArgumentException($"Template name '{templateName}' is invalid (letters, digits, '_', '-', '/').", nameof(templateName));
        }

        // A stored screen with this id (ARCHITECTURE §11) takes precedence over files when it compiles and the current client
        // satisfies its xr:Meta requirements. Its authoring XAML is compiled to plain XAML and not run through Scriban.
        // xr:Values, xr:Rules and xr:Data are not applied here; they apply only when a stored screen is served by id.
        if (TemplateRenderContext.Client is { } client
            && templateName != Protocol.Authoring.ScreenIds.ResourcePackKey
            && stored.Find(templateName) is { } record
            && stored.Compile(record) is { Success: true } compiled
            && StoredScreenCache.Satisfies(compiled.Meta, client))
        {
            return compiled.Xaml!;
        }

        var template = _byName.GetOrAdd(templateName, name => Parse(Load(name), name + ".xaml"));
        return RenderTemplate(template, model);
    }

    /// <summary>Renders the file or embedded template <c>{name}.xaml</c> without a model, or returns <see langword="null"/> when there is none.</summary>
    public string? TryRenderFile(string templateName)
    {
        if (!NameRegex().IsMatch(templateName))
        {
            return null;
        }

        try
        {
            var template = _byName.GetOrAdd(templateName, name => Parse(Load(name), name + ".xaml"));
            return RenderTemplate(template, null);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public string RenderText(string template, object? model = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!_byText.TryGetValue(template, out var parsed))
        {
            parsed = Parse(template, "inline");
            if (_byText.Count < MaxCachedTexts)
            {
                _byText.TryAdd(template, parsed);
            }
        }

        return RenderTemplate(parsed, model);
    }

    private static Template Parse(string text, string name)
    {
        var template = Template.Parse(text, name);
        if (template.HasErrors)
        {
            throw new InvalidOperationException($"XAML template '{name}' has errors: {string.Join("; ", template.Messages.Select(m => m.ToString()))}");
        }

        return template;
    }

    private static string RenderTemplate(Template template, object? model)
    {
        var globals = new ScriptObject(StringComparer.Ordinal);
        globals.Import("raw", new Func<object?, RawXaml>(v => v as RawXaml ?? new RawXaml(Convert.ToString(v, CultureInfo.InvariantCulture) ?? string.Empty)));
        switch (model)
        {
            case null:
                break;
            case IDictionary<string, object?> dictionary:
                foreach (var pair in dictionary)
                {
                    globals[pair.Key] = pair.Value;
                }

                break;
            case IDictionary dictionary:
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (entry.Key is string key)
                    {
                        globals[key] = entry.Value;
                    }
                }

                break;
            default:
                globals.Import(model, filter: null, renamer: member => member.Name);
                break;
        }

        globals["model"] = model;
        var context = new XamlTemplateContext
        {
            StrictVariables = true,
            MemberRenamer = member => member.Name,
            LoopLimit = 10_000,
            RecursiveLimit = 64,
        };
        context.PushCulture(CultureInfo.InvariantCulture);
        context.PushGlobal(globals);
        return template.Render(context);
    }

    private string Load(string name)
    {
        var relative = name.Replace('/', Path.DirectorySeparatorChar) + ".xaml";
        var environment = services.GetService<IHostEnvironment>();
        if (environment is not null)
        {
            var file = environment.ContentRootFileProvider.GetFileInfo(Path.Combine(options.Value.TemplatesPath, relative));
            if (file is { Exists: true, IsDirectory: false })
            {
                using var stream = file.CreateReadStream();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
        }

        var suffix = "." + name.Replace('/', '.') + ".xaml";
        foreach (var assembly in registry.Assemblies.Where(a => !a.IsDynamic))
        {
            var resource = assembly.GetManifestResourceNames().FirstOrDefault(r => r.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (resource is not null)
            {
                using var stream = assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
        }

        throw new FileNotFoundException(
            $"XAML template '{name}' was not found in '{options.Value.TemplatesPath}' under the content root or as an embedded resource '*{suffix}' of a screen assembly.");
    }

    [GeneratedRegex("^[A-Za-z0-9_\\-]+(/[A-Za-z0-9_\\-]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();

    /// <summary>Escapes every expression output unless it is <see cref="RawXaml"/>.</summary>
    private sealed class XamlTemplateContext : TemplateContext
    {
        public override TemplateContext Write(SourceSpan span, object? textAsObject)
        {
            switch (textAsObject)
            {
                case null:
                    return this;
                case RawXaml raw:
                    Write(raw.Xaml);
                    return this;
                case bool b:
                    Write(b ? "True" : "False");
                    return this;
                default:
                    Write(XamlText.Escape(ObjectToString(textAsObject)));
                    return this;
            }
        }
    }
}
