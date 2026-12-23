using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;

namespace XamlR.Client.Rendering;

/// <summary>
/// Where the time of showing a screen goes, for a developer measuring the client: each stage of a show (snapshot, hash, sanitize,
/// rewrite, resources, load, bind, save, rules, present), of a screen built ahead and of an update of values, and counters an app adds
/// with <see cref="Count"/> (its controls drawn, its templates made). Written to the host's log at Information level. Off by default:
/// while <see cref="On"/> is false nothing is measured, counted or allocated.
/// </summary>
public static class ScreenProbe
{
    /// <summary>Whether stages are measured. Turn on once, before the first screen (an app does under its own trace).</summary>
    public static bool On { get; set; }

    private static readonly Lock Gate = new();

    // What a measured operation is collecting now: a step of building ahead or an update on the UI thread, or the screen being shown,
    // until it is laid out.
    [ThreadStatic]
    private static Record? _step;
    private static Record? _shown;

    // Taken before a show begins (the saved copy is read before it is built; a push is asked before its page appears).
    private static long _snapshot;
    private static long _pushed;
    [ThreadStatic]
    private static int _navigating;

    /// <summary>Counts one <paramref name="what"/> for the operation measured now (a screen shown until it is laid out, or a step built ahead).</summary>
    /// <param name="what">Short name, e.g. <c>stack.build</c>.</param>
    public static void Count(string what)
    {
        if (!On)
        {
            return;
        }

        lock (Gate)
        {
            (_step ?? _shown)?.Add(what);
        }
    }

    /// <summary>Marks the start of a timed stage; 0 while off.</summary>
    internal static long Start() => On ? Stopwatch.GetTimestamp() : 0;

    /// <summary>Adds the time since <paramref name="started"/> to <paramref name="stage"/> of the operation measured now.</summary>
    internal static void Took(string stage, long started)
    {
        if (started == 0)
        {
            return;
        }

        var ticks = Stopwatch.GetTimestamp() - started;
        lock (Gate)
        {
            (_step ?? _shown)?.Time(stage, ticks);
        }
    }

    /// <summary>The saved copy of the screen about to be shown was read in this time (it is read before the show begins).</summary>
    internal static void Snapshot(long started)
    {
        if (started != 0)
        {
            _snapshot = Stopwatch.GetTimestamp() - started;
        }
    }

    /// <summary>A page is pushed (<c>nav.push</c>): the next screen shown reports the time since.</summary>
    internal static void Pushed()
    {
        if (On)
        {
            _pushed = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>A surface navigates: what is built while this is in the call stack is built in the same turn of the UI thread.</summary>
    internal static Navigating Navigate() => new(On);

    internal readonly struct Navigating : IDisposable
    {
        private readonly bool _on;

        public Navigating(bool on)
        {
            _on = on;
            if (on)
            {
                _navigating++;
            }
        }

        public void Dispose()
        {
            if (_on)
            {
                _navigating--;
            }
        }
    }

    /// <summary>Begins measuring the show of a screen; it collects until <see cref="Shown"/> reports it. Null while off.</summary>
    internal static Record? Show(string screenId, string from)
    {
        if (!On)
        {
            return null;
        }

        var record = new Record(screenId, from, _navigating > 0);
        lock (Gate)
        {
            _shown = record;
            if (_snapshot > 0)
            {
                record.Time("snapshot", _snapshot);
                _snapshot = 0;
            }

            if (_pushed > 0)
            {
                record.PushedAt = _pushed;
                _pushed = 0;
            }
        }

        return record;
    }

    /// <summary>Begins a step measured on its own (building ahead, an update of values) until disposed; it does not end the show measured meanwhile.</summary>
    internal static Step Begin(string screenId, string what) => On ? new Step(new Record(screenId, what, false)) : default;

    /// <summary>Goes on collecting into <paramref name="record"/> (a later step of the same operation) until disposed.</summary>
    internal static Step Resume(Record? record) => record is null ? default : new Step(record);

    internal readonly struct Step : IDisposable
    {
        private readonly Record? _previous;

        public Step(Record record)
        {
            Record = record;
            lock (Gate)
            {
                _previous = _step;
                _step = record;
            }
        }

        public Record? Record { get; }

        public void Dispose()
        {
            if (Record is not null)
            {
                lock (Gate)
                {
                    _step = _previous;
                }
            }
        }
    }

    /// <summary>The screen of <paramref name="record"/> is laid out: its stages and counters as one line; it stops collecting.</summary>
    internal static string? Shown(Record? record, View? root)
    {
        if (record is null)
        {
            return null;
        }

        lock (Gate)
        {
            if (ReferenceEquals(_shown, record))
            {
                _shown = null;
            }
        }

        if (root is not null)
        {
            record.Visual = Visual(root);
        }

        return record.Line();
    }

    /// <summary>Elements of a template as written: outside templates (made at once) and inside them (made per item or when shown).</summary>
    internal static void Elements(string xaml)
    {
        if (!On)
        {
            return;
        }

        int outside = 0, inside = 0, depth = 0;
        var templates = new Stack<int>();
        try
        {
            using var reader = XmlReader.Create(new StringReader(xaml));
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    var name = reader.LocalName;
                    var template = name is "DataTemplate" or "ControlTemplate";
                    if (template)
                    {
                        if (!reader.IsEmptyElement)
                        {
                            templates.Push(depth);
                        }
                    }
                    else if (!name.Contains('.', StringComparison.Ordinal))
                    {
                        if (templates.Count > 0)
                        {
                            inside++;
                        }
                        else
                        {
                            outside++;
                        }
                    }

                    if (!reader.IsEmptyElement)
                    {
                        depth++;
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    depth--;
                    if (templates.Count > 0 && templates.Peek() == depth)
                    {
                        templates.Pop();
                    }
                }
            }
        }
        catch (XmlException)
        {
            return;
        }

        lock (Gate)
        {
            if ((_step ?? _shown) is { } record)
            {
                record.Written = (outside, inside);
            }
        }
    }

    // Elements in the visual tree of the screen once laid out (a closed sheet's body is not there).
    private static int Visual(IVisualTreeElement root)
    {
        var count = 0;
        var stack = new Stack<IVisualTreeElement>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var element = stack.Pop();
            count++;
            foreach (var child in element.GetVisualChildren())
            {
                stack.Push(child);
            }
        }

        return count;
    }

    /// <summary>What one measured operation collected.</summary>
    internal sealed class Record(string screenId, string what, bool inNavigate)
    {
        private readonly List<(string Stage, long Ticks)> _stages = [];
        private readonly SortedDictionary<string, int> _counts = new(StringComparer.Ordinal);

        public long PushedAt { get; set; }

        public (int Outside, int Inside)? Written { get; set; }

        public int? Visual { get; set; }

        public int Keys { get; set; } = -1;

        public void Time(string stage, long ticks)
        {
            for (var i = 0; i < _stages.Count; i++)
            {
                if (_stages[i].Stage == stage)
                {
                    _stages[i] = (stage, _stages[i].Ticks + ticks);
                    return;
                }
            }

            _stages.Add((stage, ticks));
        }

        public void Add(string what) => _counts[what] = _counts.GetValueOrDefault(what) + 1;

        public string Line()
        {
            var line = new StringBuilder();
            line.Append(CultureInfo.InvariantCulture, $"XamlR: probe '{screenId}' {what}");
            if (what is "fresh" or "saved" or "kept")
            {
                line.Append(inNavigate ? ", built in the turn of Navigate" : ", built in a later turn");
            }

            if (PushedAt > 0)
            {
                line.Append(CultureInfo.InvariantCulture, $", since push {Ms(Stopwatch.GetTimestamp() - PushedAt)} ms");
            }

            if (Keys >= 0)
            {
                line.Append(CultureInfo.InvariantCulture, $", {Keys} keys");
            }

            line.Append(": ");
            line.AppendJoin(", ", _stages.Select(static s => $"{s.Stage} {Ms(s.Ticks)}"));
            line.Append(" ms");
            if (Written is { } written)
            {
                line.Append(CultureInfo.InvariantCulture, $"; elements {written.Outside} (+{written.Inside} in templates)");
            }

            if (Visual is { } visual)
            {
                line.Append(CultureInfo.InvariantCulture, $"; visual {visual}");
            }

            if (_counts.Count > 0)
            {
                line.Append("; ");
                line.AppendJoin(", ", _counts.Select(static c => $"{c.Key} {c.Value}"));
            }

            return line.ToString();
        }

        private static string Ms(long ticks) => (ticks * 1000.0 / Stopwatch.Frequency).ToString("0.0", CultureInfo.InvariantCulture);
    }
}
