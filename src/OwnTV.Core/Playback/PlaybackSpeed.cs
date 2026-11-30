using System.Globalization;

namespace OwnTV.Core.Playback;

/// <summary>Clamped playback rate shared by mpv, settings and the player transport.</summary>
public static class PlaybackSpeed
{
    public const double Min = 0.25;
    public const double Max = 4.0;
    public const double Default = 1.0;

    public static IReadOnlyList<double> Steps { get; } =
    [
        0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0, 4.0,
    ];

    public static double Clamp(double rate) =>
        double.IsFinite(rate) ? Math.Clamp(rate, Min, Max) : Default;

    /// <summary>Next step in the given direction, wrapping never past the clamp.</summary>
    public static double Step(double current, int direction)
    {
        var value = Clamp(current);
        if (direction > 0)
        {
            return Steps.FirstOrDefault(step => step > value + 0.001, Steps[^1]);
        }

        for (var i = Steps.Count - 1; i >= 0; i--)
        {
            if (Steps[i] < value - 0.001)
            {
                return Steps[i];
            }
        }

        return Steps[0];
    }

    public static string Format(double rate) =>
        Clamp(rate).ToString("0.##", CultureInfo.InvariantCulture) + "×";

    public static double Parse(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate)
            ? Clamp(rate)
            : Default;
}
