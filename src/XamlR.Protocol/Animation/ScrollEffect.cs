using System.Globalization;
using System.Text;

namespace XamlR.Protocol.Animation;

/// <summary>A visual property a scroll effect drives (ARCHITECTURE §33).</summary>
public enum ScrollEffectProperty
{
    /// <summary><c>Opacity</c>, 0..1. Applied also when the person asked for less motion.</summary>
    Opacity,

    /// <summary><c>TranslateX</c>, device-independent units. Not applied when the person asked for less motion.</summary>
    TranslateX,

    /// <summary><c>TranslateY</c>, device-independent units. Not applied when the person asked for less motion.</summary>
    TranslateY,

    /// <summary><c>Scale</c>, around the element's anchor. Not applied when the person asked for less motion.</summary>
    Scale,
}

/// <summary>A key point of a <see cref="ScrollTrack"/>: the value at a fraction of the track's range.</summary>
public readonly struct ScrollStop
{
    /// <summary>Creates a key point.</summary>
    /// <param name="at">Position inside the range, 0..1.</param>
    /// <param name="value">The property's value there.</param>
    public ScrollStop(double at, double value)
    {
        At = at;
        Value = value;
    }

    /// <summary>Position inside the range, 0..1.</summary>
    public double At { get; }

    /// <summary>The property's value there.</summary>
    public double Value { get; }
}

/// <summary>
/// One property driven by the offset of a scroller: between <see cref="From"/> and <see cref="To"/> (units of the scroller's offset) it goes
/// through <see cref="Stops"/> linearly; before the range it keeps the value of the start, after it the value of the end.
/// </summary>
public sealed class ScrollTrack
{
    internal ScrollTrack(ScrollEffectProperty property, double from, double to, IReadOnlyList<ScrollStop> stops)
    {
        Property = property;
        From = from;
        To = to;
        Stops = stops;
    }

    /// <summary>The driven property.</summary>
    public ScrollEffectProperty Property { get; }

    /// <summary>Scroll offset where the range starts.</summary>
    public double From { get; }

    /// <summary>Scroll offset where the range ends (greater than <see cref="From"/>).</summary>
    public double To { get; }

    /// <summary>Key points as written, in increasing order of <see cref="ScrollStop.At"/>; the start and the end may be missing.</summary>
    public IReadOnlyList<ScrollStop> Stops { get; }

    /// <summary>
    /// The value at <paramref name="offset"/>. A missing stop at 0 % or 100 % takes <paramref name="resting"/>, the element's own value
    /// (as a missing first or last keyframe does in CSS).
    /// </summary>
    /// <param name="offset">The scroller's offset.</param>
    /// <param name="resting">The element's value without the effect.</param>
    public double ValueAt(double offset, double resting)
    {
        var t = double.IsNaN(offset) ? 0 : Math.Clamp((offset - From) / (To - From), 0, 1);
        var previous = new ScrollStop(0, Stops[0].At == 0 ? Stops[0].Value : resting);
        foreach (var stop in Stops)
        {
            if (t <= stop.At)
            {
                return stop.At <= previous.At ? stop.Value : previous.Value + ((stop.Value - previous.Value) * (t - previous.At) / (stop.At - previous.At));
            }

            previous = stop;
        }

        var end = Stops[^1].At == 1 ? Stops[^1].Value : resting;
        return previous.At >= 1 ? previous.Value : previous.Value + ((end - previous.Value) * (t - previous.At) / (1 - previous.At));
    }

    /// <inheritdoc />
    public override string ToString()
    {
        var text = new StringBuilder();
        text.Append(Property).Append('(').Append(Format(From)).Append("..").Append(Format(To)).Append(": ");
        text.Append(string.Join(", ", Stops.Select(s => Format(s.At * 100) + "% " + Format(s.Value))));
        return text.Append(')').ToString();
    }

    private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>
/// What an element does as a scroller moves (<c>xr:Scroll.Effect</c>, ARCHITECTURE §33): one track per property, joined by <c>&amp;</c>.
/// <code>
/// effect := track ('&amp;' track)*
/// track  := PROPERTY '(' FROM '..' TO ':' stop (',' stop)* ')'      PROPERTY: Opacity | TranslateX | TranslateY | Scale
/// stop   := PERCENT '%' VALUE
/// </code>
/// For example <c>Scale(0..216: 0% 1.14, 45% 1) &amp; TranslateY(0..216: 45% -34, 100% -120) &amp; Opacity(0..216: 62% 0.9, 100% 0)</c>.
/// <c>FROM</c> and <c>TO</c> are offsets of the scroller in device-independent units, the stops are places inside that range. The
/// client computes the values on every frame the scroller moves; nothing goes to the server. Immutable and safe to share.
/// </summary>
public sealed class ScrollEffect
{
    /// <summary>Maximum length of the text.</summary>
    public const int MaxLength = 512;

    /// <summary>Maximum key points of one track.</summary>
    public const int MaxStops = 8;

    /// <summary>Largest offset a range may name.</summary>
    public const double MaxOffset = 100_000;

    /// <summary>Largest distance a translation may move.</summary>
    public const double MaxTranslation = 10_000;

    /// <summary>Largest scale.</summary>
    public const double MaxScale = 10;

    private ScrollEffect(string text, IReadOnlyList<ScrollTrack> tracks)
    {
        Text = text;
        Tracks = tracks;
    }

    /// <summary>The <c>xr:</c> attributes of scroll effects (without the prefix).</summary>
    public static IReadOnlyList<string> Attributes { get; } = ["Scroll.Source", "Scroll.Effect", "Scroll.Snap", "Scroll.Pull"];

    /// <summary>Property names, as written in a track.</summary>
    public static IReadOnlyList<string> PropertyNames { get; } = Enum.GetNames(typeof(ScrollEffectProperty));

    /// <summary>The source text.</summary>
    public string Text { get; }

    /// <summary>The tracks, at most one per property.</summary>
    public IReadOnlyList<ScrollTrack> Tracks { get; }

    /// <summary>The track of <paramref name="property"/>, or <see langword="null"/>.</summary>
    /// <param name="property">Property.</param>
    public ScrollTrack? Track(ScrollEffectProperty property) => Tracks.FirstOrDefault(t => t.Property == property);

    /// <summary>Parses an effect.</summary>
    /// <param name="text">Effect text.</param>
    /// <exception cref="AnimationSpecException">Syntax error or a value out of its bounds.</exception>
    public static ScrollEffect Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new AnimationSpecException("Scroll effect is empty.");
        }

        if (text.Length > MaxLength)
        {
            throw new AnimationSpecException($"Scroll effect is longer than {MaxLength} characters.");
        }

        var reader = new Reader(text);
        var tracks = new List<ScrollTrack>();
        do
        {
            var track = reader.Track();
            if (tracks.Any(t => t.Property == track.Property))
            {
                throw new AnimationSpecException($"{track.Property} is driven twice; one track per property.");
            }

            tracks.Add(track);
        }
        while (reader.Take('&'));

        reader.End();
        return new ScrollEffect(text, tracks);
    }

    /// <summary>Parses an effect without throwing.</summary>
    /// <param name="text">Effect text.</param>
    /// <param name="effect">The effect on success.</param>
    /// <param name="error">The error on failure.</param>
    public static bool TryParse(string? text, out ScrollEffect? effect, out string? error)
    {
        try
        {
            effect = Parse(text!);
            error = null;
            return true;
        }
        catch (AnimationSpecException ex)
        {
            effect = null;
            error = ex.Message;
            return false;
        }
    }

    /// <inheritdoc />
    public override string ToString() => Text;

    private sealed class Reader(string text)
    {
        private int _at;

        public ScrollTrack Track()
        {
            var name = Name();
            if (!PropertyNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw Fail($"'{name}' is not a property of a scroll effect; use {string.Join(", ", PropertyNames)}.");
            }

            var property = Enum.Parse<ScrollEffectProperty>(name, ignoreCase: true);
            Expect('(');
            var from = Number();
            Expect('.');
            Expect('.');
            var to = Number();
            if (from < 0 || to > MaxOffset || to <= from)
            {
                throw Fail($"The range {Format(from)}..{Format(to)} of {property} must go up, from 0 to at most {Format(MaxOffset)}.");
            }

            Expect(':');
            var stops = new List<ScrollStop>();
            do
            {
                var percent = Number();
                Expect('%');
                var value = Number();
                if (percent < 0 || percent > 100)
                {
                    throw Fail($"A stop of {property} at {Format(percent)}% is outside 0%..100%.");
                }

                if (stops.Count > 0 && percent / 100 <= stops[^1].At)
                {
                    throw Fail($"The stops of {property} must go up.");
                }

                Check(property, value);
                stops.Add(new ScrollStop(percent / 100, value));
            }
            while (Take(','));

            if (stops.Count > MaxStops)
            {
                throw Fail($"{property} has {stops.Count} stops; the limit is {MaxStops}.");
            }

            Expect(')');
            return new ScrollTrack(property, from, to, stops);
        }

        public bool Take(char c)
        {
            Skip();
            if (_at < text.Length && text[_at] == c)
            {
                _at++;
                return true;
            }

            return false;
        }

        public void End()
        {
            Skip();
            if (_at < text.Length)
            {
                throw Fail($"Unexpected '{text[_at]}'.");
            }
        }

        private static string Format(double value) => value.ToString(CultureInfo.InvariantCulture);

        private static void Check(ScrollEffectProperty property, double value)
        {
            var (ok, bounds) = property switch
            {
                ScrollEffectProperty.Opacity => (value is >= 0 and <= 1, "0..1"),
                ScrollEffectProperty.Scale => (value is >= 0 and <= MaxScale, $"0..{Format(MaxScale)}"),
                _ => (Math.Abs(value) <= MaxTranslation, $"-{Format(MaxTranslation)}..{Format(MaxTranslation)}"),
            };
            if (!ok)
            {
                throw new AnimationSpecException($"{property} {Format(value)} is outside {bounds}.");
            }
        }

        private void Expect(char c)
        {
            if (!Take(c))
            {
                throw Fail(_at < text.Length ? $"Expected '{c}' but found '{text[_at]}'." : $"Expected '{c}' at the end.");
            }
        }

        private string Name()
        {
            Skip();
            var start = _at;
            while (_at < text.Length && text[_at] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                _at++;
            }

            return start == _at ? throw Fail("Expected a property name.") : text[start.._at];
        }

        private double Number()
        {
            Skip();
            var start = _at;
            if (_at < text.Length && text[_at] is '-' or '+')
            {
                _at++;
            }

            // A '.' followed by another '.' is the range, not a decimal point.
            while (_at < text.Length && (text[_at] is >= '0' and <= '9' || (text[_at] == '.' && !(_at + 1 < text.Length && text[_at + 1] == '.'))))
            {
                _at++;
            }

            if (!double.TryParse(text.AsSpan(start, _at - start), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            {
                throw Fail("Expected a number.");
            }

            return value;
        }

        private void Skip()
        {
            while (_at < text.Length && char.IsWhiteSpace(text[_at]))
            {
                _at++;
            }
        }

        private AnimationSpecException Fail(string message) => new($"Scroll effect, at {_at + 1}: {message}");
    }
}

/// <summary>
/// How far a finger pulls a scroller down past its top before the scroller's action runs (<c>xr:Scroll.Pull</c>, ARCHITECTURE §33), e.g. <c>60</c>: device-independent units of the
/// finger's way. One pull is one action, and only a finger that came down while the scroller stood at its top pulls: a page flung to its top and beyond does nothing.
/// </summary>
public sealed class ScrollPull
{
    /// <summary>Shortest pull: less is a trembling finger.</summary>
    public const double Shortest = 20;

    /// <summary>Longest pull: more does not fit a phone.</summary>
    public const double Longest = 400;

    private double? _from;

    private ScrollPull(double distance) => Distance = distance;

    /// <summary>The finger's way.</summary>
    public double Distance { get; }

    /// <summary>Reads the distance.</summary>
    /// <param name="text">A number of units from <see cref="Shortest"/> to <see cref="Longest"/>.</param>
    /// <param name="pull">The pull on success.</param>
    /// <param name="error">The error on failure.</param>
    public static bool TryParse(string? text, out ScrollPull? pull, out string? error)
    {
        pull = null;
        error = null;
        if (!double.TryParse(text?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var distance) || !(distance is >= Shortest and <= Longest))
        {
            error = $"'{text}' is not a distance from {Shortest.ToString(CultureInfo.InvariantCulture)} to {Longest.ToString(CultureInfo.InvariantCulture)}.";
            return false;
        }

        pull = new ScrollPull(distance);
        return true;
    }

    /// <summary>A finger came down.</summary>
    /// <param name="offset">Where the scroller stands, from its resting top.</param>
    /// <param name="finger">Where the finger is, growing downwards.</param>
    public void Begin(double offset, double finger) => _from = offset <= 1 ? finger : null;

    /// <summary>The finger moved.</summary>
    /// <param name="finger">Where the finger is, growing downwards.</param>
    /// <returns><see langword="true"/> once in a pull: the finger has gone the distance.</returns>
    public bool Move(double finger)
    {
        if (_from is not { } from || finger - from < Distance)
        {
            return false;
        }

        _from = null;
        return true;
    }

    /// <summary>The finger is up.</summary>
    public void End() => _from = null;
}

/// <summary>
/// Places a scroller stops at (<c>xr:Scroll.Snap</c>, ARCHITECTURE §33), e.g. <c>0, 100, 216</c>: offsets in device-independent units, going up.
/// Released near one of them, the scroller comes to rest on it; beyond the last one it scrolls freely.
/// </summary>
public sealed class ScrollSnap
{
    /// <summary>Maximum number of points.</summary>
    public const int MaxPoints = 16;

    /// <summary>How far past a single point it still catches the scroller.</summary>
    public const double SingleReach = 64;

    private ScrollSnap(string text, IReadOnlyList<double> points)
    {
        Text = text;
        Points = points;
    }

    /// <summary>The source text.</summary>
    public string Text { get; }

    /// <summary>The points, going up.</summary>
    public IReadOnlyList<double> Points { get; }

    /// <summary>Parses the points.</summary>
    /// <param name="text">Comma-separated offsets.</param>
    /// <exception cref="AnimationSpecException">Not numbers, not going up, negative or too many.</exception>
    public static ScrollSnap Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new AnimationSpecException("Snap points are empty.");
        }

        var points = new List<double>();
        foreach (var part in text.Split(','))
        {
            if (!double.TryParse(part.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var point) || !double.IsFinite(point) || point > ScrollEffect.MaxOffset)
            {
                throw new AnimationSpecException($"Snap point '{part.Trim()}' is not an offset from 0 to {ScrollEffect.MaxOffset.ToString(CultureInfo.InvariantCulture)}.");
            }

            if (points.Count > 0 && point <= points[^1])
            {
                throw new AnimationSpecException("Snap points must go up.");
            }

            points.Add(point);
        }

        return points.Count > MaxPoints
            ? throw new AnimationSpecException($"{points.Count} snap points; the limit is {MaxPoints}.")
            : new ScrollSnap(text, points);
    }

    /// <summary>Parses the points without throwing.</summary>
    /// <param name="text">Comma-separated offsets.</param>
    /// <param name="snap">The points on success.</param>
    /// <param name="error">The error on failure.</param>
    public static bool TryParse(string? text, out ScrollSnap? snap, out string? error)
    {
        try
        {
            snap = Parse(text!);
            error = null;
            return true;
        }
        catch (AnimationSpecException ex)
        {
            snap = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Where a scroller that would come to rest at <paramref name="rest"/> stops instead: the nearest point when <paramref name="rest"/> is
    /// not beyond the last point by more than half the gap before it (<see cref="SingleReach"/> for a single point); otherwise
    /// <see langword="null"/>, and the scroller goes on freely.
    /// </summary>
    /// <param name="rest">The offset the scroller would come to rest at.</param>
    public double? Target(double rest)
    {
        if (double.IsNaN(rest))
        {
            return null;
        }

        var last = Points[^1];
        var reach = Points.Count > 1 ? (last - Points[^2]) / 2 : SingleReach;
        if (rest > last + reach)
        {
            return null;
        }

        var nearest = Points[0];
        foreach (var point in Points)
        {
            if (Math.Abs(point - rest) < Math.Abs(nearest - rest))
            {
                nearest = point;
            }
        }

        return nearest;
    }

    /// <inheritdoc />
    public override string ToString() => Text;
}
