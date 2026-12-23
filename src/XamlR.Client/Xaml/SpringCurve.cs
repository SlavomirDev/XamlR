namespace XamlR.Client.Xaml;

/// <summary>
/// A damped spring described the way Apple describes it: <see cref="Response"/> (seconds, the period of the undamped spring) and
/// <see cref="DampingRatio"/> (1 = critically damped, no overshoot; below 1 it bounces). It moves a value from 0 to 1 starting at
/// rest; <see cref="Progress"/> is the position at a time, <see cref="Duration"/> the time after which it stays within
/// <see cref="SettleThreshold"/> of 1, and <see cref="ToEasing"/> turns it into a MAUI <see cref="Easing"/> over that duration.
/// </summary>
public sealed class SpringCurve
{
    /// <summary>The distance from the end at which the spring counts as settled (0.2 %).</summary>
    public const double SettleThreshold = 0.002;

    private const double MaxSeconds = 10;
    private const double Step = 0.001;

    private readonly double _omega;
    private readonly double _zeta;

    /// <summary>Creates a spring.</summary>
    /// <param name="response">Seconds, greater than zero (e.g. 0.4).</param>
    /// <param name="dampingRatio">Greater than zero; 1 is critically damped.</param>
    public SpringCurve(double response, double dampingRatio)
    {
        if (!(response > 0) || double.IsInfinity(response))
        {
            throw new ArgumentOutOfRangeException(nameof(response), response, "The response must be a positive number of seconds.");
        }

        if (!(dampingRatio > 0) || double.IsInfinity(dampingRatio))
        {
            throw new ArgumentOutOfRangeException(nameof(dampingRatio), dampingRatio, "The damping ratio must be positive.");
        }

        Response = response;
        DampingRatio = dampingRatio;
        _omega = 2 * Math.PI / response;
        _zeta = dampingRatio;
        Duration = TimeSpan.FromSeconds(ComputeSettleSeconds());
    }

    /// <summary>The spring used for frames that move between screens: response 0.4 s, damping 1 (about 540 ms, no overshoot).</summary>
    public static SpringCurve Base { get; } = new(0.4, 1);

    /// <summary>Response in seconds.</summary>
    public double Response { get; }

    /// <summary>Damping ratio (1 = critically damped).</summary>
    public double DampingRatio { get; }

    /// <summary>Time after which the spring stays within <see cref="SettleThreshold"/> of its end.</summary>
    public TimeSpan Duration { get; }

    /// <summary>Position of the spring at <paramref name="seconds"/> after it starts: 0 at the start, 1 at rest.</summary>
    /// <param name="seconds">Time since the start.</param>
    public double Progress(double seconds) => seconds <= 0 ? 0 : 1 - Displacement(seconds);

    /// <summary>
    /// The spring over its <see cref="Duration"/>: <paramref name="fraction"/> 0..1 of the duration to the position. Ends exactly at 1
    /// (the last 0.2 % are skipped).
    /// </summary>
    /// <param name="fraction">Fraction of <see cref="Duration"/>.</param>
    public double Ease(double fraction) => fraction >= 1 ? 1 : Progress(fraction * Duration.TotalSeconds);

    /// <summary>A MAUI easing for an animation whose length is <see cref="Duration"/>.</summary>
    public Easing ToEasing() => new(Ease);

    // Distance from the end of a unit step started at rest (x(0) = 1, v(0) = 0).
    private double Displacement(double t)
    {
        var w = _omega;
        var z = _zeta;
        if (Math.Abs(z - 1) < 1e-9)
        {
            return (1 + (w * t)) * Math.Exp(-w * t);
        }

        if (z < 1)
        {
            var wd = w * Math.Sqrt(1 - (z * z));
            return Math.Exp(-z * w * t) * (Math.Cos(wd * t) + (z * w / wd * Math.Sin(wd * t)));
        }

        // Overdamped: the sum of two decaying exponentials.
        var root = w * Math.Sqrt((z * z) - 1);
        var r1 = (-z * w) + root;
        var r2 = (-z * w) - root;
        var c2 = r1 / (r1 - r2);
        var c1 = 1 - c2;
        return (c1 * Math.Exp(r1 * t)) + (c2 * Math.Exp(r2 * t));
    }

    private double ComputeSettleSeconds()
    {
        // The last moment the spring is still further than the threshold from its end (an underdamped spring crosses it repeatedly).
        var last = 0.0;
        for (var t = 0.0; t <= MaxSeconds; t += Step)
        {
            if (Math.Abs(Displacement(t)) >= SettleThreshold)
            {
                last = t;
            }
        }

        return Math.Min(MaxSeconds, last + Step);
    }
}
