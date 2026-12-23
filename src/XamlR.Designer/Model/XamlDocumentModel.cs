using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Model;

/// <summary>
/// In-memory XML model of a XAML document that keeps the raw text and the element tree in sync.
/// The text is the source of truth: tree edits mutate the parsed tree, re-serialize it (indented) and re-parse it, so
/// element line numbers always match <see cref="Text"/>, which is what <c>XamlLinter</c> reports against. A text edit
/// that does not parse keeps the last good tree, sets <see cref="ParseError"/> and disables tree edits until the text
/// is fixed.
/// </summary>
public sealed class XamlDocumentModel
{
    /// <summary>Starter document for a new screen (authoring format: <c>xr:Values</c> block + one layout).</summary>
    public const string StarterXaml =
        "<ContentView xmlns=\"" + XamlNamespaces.Maui + "\"\n" +
        "             xmlns:x=\"" + XamlNamespaces.Xaml2009 + "\"\n" +
        "             xmlns:xr=\"" + XamlNamespaces.XamlR + "\"\n" +
        "             xmlns:c=\"" + XamlNamespaces.Controls + "\">\n" +
        "    <xr:Values>\n" +
        "        <xr:Value Key=\"heading\" Value=\"Hello\" />\n" +
        "    </xr:Values>\n" +
        "    <VerticalStackLayout Padding=\"16\" Spacing=\"12\">\n" +
        "        <Label Text=\"{Binding Values[heading]}\" FontSize=\"24\" FontAttributes=\"Bold\" />\n" +
        "        <Button Text=\"Continue\" xr:Action.Name=\"screen.next\" />\n" +
        "    </VerticalStackLayout>\n" +
        "</ContentView>\n";

    private const int MaxUndo = 200;
    private static readonly Regex BagIndexRegex = new(@"\b(?<bag>Values|Actions)\[(?<key>[^\]]*)\]", RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> PreferredPrefixes = new(StringComparer.Ordinal)
    {
        [XamlNamespaces.Xaml2009] = "x",
        [XamlNamespaces.XamlR] = "xr",
        [XamlNamespaces.Controls] = "c",
    };

    private readonly List<string> _undo = [];
    private readonly List<string> _redo = [];

    /// <summary>Creates a model from text (the starter document when <see langword="null"/>).</summary>
    /// <param name="text">XAML text.</param>
    public XamlDocumentModel(string? text = null)
    {
        Text = string.Empty;
        Load(text ?? StarterXaml);
    }

    /// <summary>Current XAML text (what the raw editor shows and what is validated and saved).</summary>
    public string Text { get; private set; }

    /// <summary>Last successfully parsed tree (with line info matching <see cref="Text"/> when <see cref="IsInSync"/>).</summary>
    public XDocument? Document { get; private set; }

    /// <summary>Root element of <see cref="Document"/>.</summary>
    public XElement? Root => Document?.Root;

    /// <summary>XML parse error of <see cref="Text"/>, or <see langword="null"/>.</summary>
    public string? ParseError { get; private set; }

    /// <summary>1-based line of <see cref="ParseError"/>.</summary>
    public int ParseErrorLine { get; private set; }

    /// <summary>1-based column of <see cref="ParseError"/>.</summary>
    public int ParseErrorPosition { get; private set; }

    /// <summary><see langword="true"/> when <see cref="Document"/> was parsed from the current <see cref="Text"/>; tree edits require it.</summary>
    public bool IsInSync => ParseError is null && Document?.Root is not null;

    /// <summary>Incremented on every change of <see cref="Text"/>.</summary>
    public int Revision { get; private set; }

    /// <summary>Whether <see cref="Undo"/> can run.</summary>
    public bool CanUndo => _undo.Count > 0;

    /// <summary>Whether <see cref="Redo"/> can run.</summary>
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Replaces the text (from the raw editor or a loaded document).</summary>
    /// <param name="text">New text.</param>
    /// <param name="recordUndo">Whether the previous text becomes an undo step.</param>
    /// <returns><see langword="true"/> when the text parsed and the tree was updated.</returns>
    public bool SetText(string text, bool recordUndo = true)
    {
        text ??= string.Empty;
        if (text == Text)
        {
            return IsInSync;
        }

        if (recordUndo)
        {
            PushUndo();
        }

        return Load(text);
    }

    /// <summary>Restores the previous text.</summary>
    public void Undo()
    {
        if (_undo.Count == 0)
        {
            return;
        }

        _redo.Add(Text);
        var text = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Load(text);
    }

    /// <summary>Re-applies an undone change.</summary>
    public void Redo()
    {
        if (_redo.Count == 0)
        {
            return;
        }

        _undo.Add(Text);
        var text = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        Load(text);
    }

    /// <summary>Appends (or inserts at <paramref name="index"/>) a new empty element under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent element of the current tree.</param>
    /// <param name="name">Element name (MAUI or controls namespace).</param>
    /// <param name="index">Child index among element children; append when <see langword="null"/>.</param>
    /// <returns>The new element in the re-parsed tree.</returns>
    public XElement AddChild(XElement parent, XName name, int? index = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(name);
        return Edit(parent, () =>
        {
            EnsureNamespace(name.Namespace);
            var element = new XElement(name);
            var children = parent.Elements().ToList();
            if (index is { } i && i >= 0 && i < children.Count)
            {
                children[i].AddBeforeSelf(element);
            }
            else
            {
                parent.Add(element);
            }

            return element;
        });
    }

    /// <summary>
    /// Applies an arbitrary mutation to the current tree (e.g. replacing an authoring block), then re-serializes and
    /// re-parses like every tree edit.
    /// </summary>
    /// <param name="mutate">Receives the root; returns the element whose new counterpart is returned.</param>
    /// <returns>The returned element in the re-parsed tree.</returns>
    public XElement Apply(Func<XElement, XElement> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        if (Root is null)
        {
            throw new InvalidOperationException("The document has no root element.");
        }

        var root = Root;
        return Edit(root, () => mutate(root));
    }

    /// <summary>Moves an element before its previous element sibling.</summary>
    /// <param name="element">Element to move.</param>
    /// <returns>The moved element in the re-parsed tree (unchanged position when it is already first).</returns>
    public XElement MoveUp(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return Edit(element, () =>
        {
            if (element.ElementsBeforeSelf().LastOrDefault() is { } previous)
            {
                element.Remove();
                previous.AddBeforeSelf(element);
            }

            return element;
        });
    }

    /// <summary>Moves an element after its next element sibling.</summary>
    /// <param name="element">Element to move.</param>
    /// <returns>The moved element in the re-parsed tree.</returns>
    public XElement MoveDown(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return Edit(element, () =>
        {
            if (element.ElementsAfterSelf().FirstOrDefault() is { } next)
            {
                element.Remove();
                next.AddAfterSelf(element);
            }

            return element;
        });
    }

    /// <summary>Removes an element (the root cannot be removed).</summary>
    /// <param name="element">Element to remove.</param>
    /// <returns>The parent in the re-parsed tree.</returns>
    public XElement Delete(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var parent = element.Parent ?? throw new InvalidOperationException("The root element cannot be deleted.");
        return Edit(element, () =>
        {
            element.Remove();
            return parent;
        });
    }

    /// <summary>Copies an element (without <c>x:Name</c>, which must stay unique) right after itself.</summary>
    /// <param name="element">Element to copy.</param>
    /// <returns>The copy in the re-parsed tree.</returns>
    public XElement Duplicate(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.Parent is null)
        {
            throw new InvalidOperationException("The root element cannot be duplicated.");
        }

        return Edit(element, () =>
        {
            var copy = new XElement(element);
            foreach (var named in copy.DescendantsAndSelf())
            {
                named.Attribute(XName.Get("Name", XamlNamespaces.Xaml2009))?.Remove();
            }

            element.AddAfterSelf(copy);
            return copy;
        });
    }

    /// <summary>Wraps an element into a new container (e.g. a <c>Label</c> into a <c>Border</c>).</summary>
    /// <param name="element">Element to wrap (not the root).</param>
    /// <param name="container">Container element name.</param>
    /// <returns>The new container in the re-parsed tree.</returns>
    public XElement Wrap(XElement element, XName container)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(container);
        if (element.Parent is null)
        {
            throw new InvalidOperationException("The root element cannot be wrapped.");
        }

        return Edit(element, () =>
        {
            EnsureNamespace(container.Namespace);
            var wrapper = new XElement(container);
            element.AddBeforeSelf(wrapper);
            element.Remove();
            wrapper.Add(element);
            return wrapper;
        });
    }

    /// <summary>Replaces an element by its element children (inverse of <see cref="Wrap"/>).</summary>
    /// <param name="element">Element to remove while keeping its children (not the root).</param>
    /// <returns>The parent in the re-parsed tree.</returns>
    public XElement Unwrap(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var parent = element.Parent ?? throw new InvalidOperationException("The root element cannot be unwrapped.");
        return Edit(element, () =>
        {
            element.AddBeforeSelf(element.Nodes().ToList());
            element.Remove();
            return parent;
        });
    }

    /// <summary>Sets an attribute; <see langword="null"/> or empty removes it.</summary>
    /// <param name="element">Element of the current tree.</param>
    /// <param name="name">Attribute name (unprefixed, <c>x:</c> or <c>xr:</c>).</param>
    /// <param name="value">Value.</param>
    /// <returns>The element in the re-parsed tree.</returns>
    public XElement SetAttribute(XElement element, XName name, string? value)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(name);
        return Edit(element, () =>
        {
            if (!string.IsNullOrEmpty(value))
            {
                EnsureNamespace(name.Namespace);
            }

            element.SetAttributeValue(name, string.IsNullOrEmpty(value) ? null : value);
            return element;
        });
    }

    /// <summary>Replaces the direct text content of an element (keeps its element children).</summary>
    /// <param name="element">Element of the current tree.</param>
    /// <param name="text">Text; <see langword="null"/> or empty removes the text.</param>
    /// <returns>The element in the re-parsed tree.</returns>
    public XElement SetTextContent(XElement element, string? text)
    {
        ArgumentNullException.ThrowIfNull(element);
        return Edit(element, () =>
        {
            foreach (var node in element.Nodes().OfType<XText>().ToList())
            {
                node.Remove();
            }

            if (!string.IsNullOrEmpty(text))
            {
                element.AddFirst(new XText(text));
            }

            return element;
        });
    }

    /// <summary>Direct text content of an element (concatenated, trimmed).</summary>
    /// <param name="element">Element.</param>
    public static string GetTextContent(XElement element)
        => string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value)).Trim();

    /// <summary>Index path of an element from the root (element children only; the root is the empty path).</summary>
    /// <param name="element">Element.</param>
    public static IReadOnlyList<int> PathOf(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var path = new List<int>();
        for (var e = element; e.Parent is not null; e = e.Parent)
        {
            path.Add(e.ElementsBeforeSelf().Count());
        }

        path.Reverse();
        return path;
    }

    /// <summary>Stable key of an element's position (for UI keys and selection).</summary>
    /// <param name="element">Element.</param>
    public static string KeyOf(XElement element) => "/" + string.Join('/', PathOf(element));

    /// <summary>Resolves an index path in the current tree.</summary>
    /// <param name="path">Path from <see cref="PathOf"/>.</param>
    /// <returns>The element, or <see langword="null"/> when the path no longer exists.</returns>
    public XElement? Resolve(IReadOnlyList<int>? path)
    {
        if (path is null || Root is null)
        {
            return null;
        }

        var current = Root;
        foreach (var index in path)
        {
            current = current.Elements().ElementAtOrDefault(index);
            if (current is null)
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>Finds the element a diagnostic at <paramref name="line"/>/<paramref name="position"/> refers to.</summary>
    /// <param name="line">1-based line.</param>
    /// <param name="position">1-based column, or 0 when unknown.</param>
    /// <returns>The innermost element whose start tag begins at or before the location, or <see langword="null"/>.</returns>
    public XElement? ElementAt(int line, int position)
    {
        if (!IsInSync || line <= 0)
        {
            return null;
        }

        XElement? best = null;
        foreach (var element in Root!.DescendantsAndSelf())
        {
            var info = (IXmlLineInfo)element;
            if (!info.HasLineInfo())
            {
                continue;
            }

            if (position <= 0)
            {
                if (info.LineNumber == line)
                {
                    return element;
                }

                if (info.LineNumber < line)
                {
                    best = element;
                }

                continue;
            }

            if (info.LineNumber < line || (info.LineNumber == line && info.LinePosition <= position))
            {
                best = element;
            }
        }

        // A location before the root's name (e.g. column 1 of line 1) still belongs to the document.
        return best ?? Root;
    }

    /// <summary>1-based line of an element's start tag, or 0.</summary>
    /// <param name="element">Element.</param>
    public static int LineOf(XObject element) => element is IXmlLineInfo info && info.HasLineInfo() ? info.LineNumber : 0;

    /// <summary>Display name of an element as written in XAML (<c>Label</c>, <c>c:rating</c>, <c>Grid.RowDefinitions</c>).</summary>
    /// <param name="element">Element.</param>
    public static string DisplayName(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var prefix = element.GetPrefixOfNamespace(element.Name.Namespace);
        return string.IsNullOrEmpty(prefix) ? element.Name.LocalName : prefix + ":" + element.Name.LocalName;
    }

    /// <summary>Display name of an attribute as written in XAML (<c>Text</c>, <c>x:Name</c>, <c>xr:Action.Name</c>).</summary>
    /// <param name="name">Attribute name.</param>
    public static string DisplayName(XName name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return PreferredPrefixes.TryGetValue(name.NamespaceName, out var prefix) ? prefix + ":" + name.LocalName : name.LocalName;
    }

    /// <summary><see langword="true"/> for property elements (<c>Owner.Property</c>).</summary>
    /// <param name="element">Element.</param>
    public static bool IsPropertyElement(XElement element) => element.Name.LocalName.Contains('.', StringComparison.Ordinal);

    /// <summary>All <c>x:Name</c> values in document order.</summary>
    public IReadOnlyList<string> ElementNames()
        => Root?.DescendantsAndSelf()
            .Select(e => e.Attribute(XName.Get("Name", XamlNamespaces.Xaml2009))?.Value)
            .Where(v => !string.IsNullOrEmpty(v))
            .Select(v => v!)
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? [];

    /// <summary>Value keys referenced by <c>Values[key]</c> bindings.</summary>
    public IReadOnlyList<string> BindingKeys() => BagKeys("Values");

    /// <summary>Custom control aliases used (elements in the controls namespace that are not property elements).</summary>
    public IReadOnlyList<string> UsedControlAliases()
        => Root?.DescendantsAndSelf()
            .Where(e => e.Name.NamespaceName == XamlNamespaces.Controls && !IsPropertyElement(e))
            .Select(e => e.Name.LocalName)
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? [];

    /// <summary>Action names used through <c>xr:Action.Name</c>/<c>xr:Action.Optimistic</c> and <c>Actions[key]</c> bindings (<c>:</c> read as <c>.</c>).</summary>
    public IReadOnlyList<string> UsedActions()
    {
        if (Root is null)
        {
            return [];
        }

        var names = new List<string>();
        foreach (var element in Root.DescendantsAndSelf())
        {
            foreach (var local in new[] { "Action.Name", "Action.Optimistic" })
            {
                var value = element.Attribute(XName.Get(local, XamlNamespaces.XamlR))?.Value.Trim();
                if (!string.IsNullOrEmpty(value) && !value.StartsWith('{'))
                {
                    names.Add(value);
                }
            }
        }

        names.AddRange(BagKeys("Actions").Select(k => k.Replace(':', '.')));
        return names.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Serializes a tree the way the model formats documents (indented, no XML declaration).</summary>
    /// <param name="root">Root element.</param>
    public static string Format(XElement root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            Indent = true,
            IndentChars = "    ",
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Replace,
            NamespaceHandling = NamespaceHandling.OmitDuplicates,
        };
        var sb = new StringBuilder();
        using (var writer = XmlWriter.Create(sb, settings))
        {
            root.WriteTo(writer);
        }

        return sb.Append('\n').ToString();
    }

    /// <summary>Parses XAML safely (no DTD, no external resolution) with line info.</summary>
    /// <param name="text">XAML text.</param>
    /// <exception cref="XmlException">The text is not well-formed.</exception>
    public static XDocument Parse(string text)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreProcessingInstructions = false,
        };
        using var reader = XmlReader.Create(new StringReader(text), settings);
        return XDocument.Load(reader, LoadOptions.SetLineInfo);
    }

    private IReadOnlyList<string> BagKeys(string bag)
    {
        if (Root is null)
        {
            return [];
        }

        return Root.DescendantsAndSelf()
            .SelectMany(e => e.Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => a.Value).Concat(e.Nodes().OfType<XText>().Select(t => t.Value)))
            .SelectMany(v => BagIndexRegex.Matches(v).Where(m => m.Groups["bag"].Value == bag).Select(m => m.Groups["key"].Value.Trim()))
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private bool Load(string text)
    {
        Text = text;
        Revision++;
        try
        {
            var document = Parse(text);
            if (document.Root is null)
            {
                throw new XmlException("The document has no root element.");
            }

            Document = document;
            ParseError = null;
            ParseErrorLine = 0;
            ParseErrorPosition = 0;
            return true;
        }
        catch (XmlException ex)
        {
            ParseError = ex.Message;
            ParseErrorLine = ex.LineNumber;
            ParseErrorPosition = ex.LinePosition;
            return false;
        }
    }

    private XElement Edit(XElement target, Func<XElement> mutate)
    {
        if (!IsInSync)
        {
            throw new InvalidOperationException("The XAML text does not parse; fix it in the text editor before editing the tree. " + ParseError);
        }

        if (target.Document != Document)
        {
            throw new InvalidOperationException("The element does not belong to the current tree (it was re-parsed); resolve it again by path.");
        }

        var before = Text;
        var result = mutate();
        var path = result.Document == Document ? PathOf(result) : [];
        var formatted = Format(Document!.Root!);
        if (formatted != before)
        {
            PushUndo(before);
        }

        Load(formatted);
        return Resolve(path) ?? Root!;
    }

    /// <summary>
    /// Declares <paramref name="ns"/> on the root with its preferred prefix (<c>x</c>, <c>xr</c>, <c>c</c>) when it is not
    /// declared yet. Call it inside <see cref="Apply"/> before adding names in that namespace.
    /// </summary>
    /// <param name="ns">Namespace.</param>
    public void EnsureNamespace(XNamespace ns)
    {
        if (ns == XNamespace.None || Root is null || ns.NamespaceName == XamlNamespaces.Maui)
        {
            return;
        }

        if (Root.GetPrefixOfNamespace(ns) is null && PreferredPrefixes.TryGetValue(ns.NamespaceName, out var prefix))
        {
            Root.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
        }
    }

    private void PushUndo(string? text = null)
    {
        _undo.Add(text ?? Text);
        if (_undo.Count > MaxUndo)
        {
            _undo.RemoveAt(0);
        }

        _redo.Clear();
    }
}
