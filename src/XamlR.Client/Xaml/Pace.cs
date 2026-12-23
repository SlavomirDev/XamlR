namespace XamlR.Client.Xaml;

/// <summary>
/// The one place every length of a motion XamlR runs passes through (<c>xr:Animate</c> steps and their delays, a change of screens, a
/// flight of shared elements, the fade of a new screen): <see cref="XamlRClientOptions.MotionSpeed"/> divides it. Read at each use, so a
/// change of the option takes effect with the next motion. What follows the finger (scroll effects) and what the platform moves by
/// itself (a scroller coming to rest, the platform's own page push) has no length here.
/// </summary>
internal static class Pace
{
    /// <summary>The slowest motion: ten times as long.</summary>
    public const double Slowest = 0.1;

    /// <summary>The fastest motion: a quarter as long.</summary>
    public const double Fastest = 4;

    /// <summary>The speed motions run at now: <see cref="XamlRClientOptions.MotionSpeed"/> of the options the host follows, kept within <see cref="Slowest"/>…<see cref="Fastest"/>.</summary>
    public static double Speed => Animate.MotionOptions?.MotionSpeed is { } speed && !double.IsNaN(speed) ? Math.Clamp(speed, Slowest, Fastest) : 1;

    /// <summary>A length at the speed of now.</summary>
    /// <param name="length">The length at speed 1.</param>
    public static TimeSpan Of(TimeSpan length) => TimeSpan.FromMilliseconds(Of(length.TotalMilliseconds));

    /// <summary>Milliseconds at the speed of now.</summary>
    /// <param name="milliseconds">The length at speed 1.</param>
    public static double Of(double milliseconds) => Speed is var speed && speed == 1 ? milliseconds : milliseconds / speed;

    /// <summary>Whole milliseconds at the speed of now (a length of 0 stays 0).</summary>
    /// <param name="milliseconds">The length at speed 1.</param>
    public static int Of(int milliseconds) => (int)Math.Round(Of((double)milliseconds));
}
