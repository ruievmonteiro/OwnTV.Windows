using System.Windows.Media;

using Color = System.Windows.Media.Color;

namespace OwnTV.Desktop.App.Theming;

/// <summary>Glass settings shared with OwnTV_Mobile `GlassConfig`. </summary>
public sealed record GlassConfig(
    bool Enabled = true,
    int OpacityPercent = 85,
    string Look = "soft",
    int Blur = 8,
    string Background = "plain",
    string Picture = "",
    int DarkenPercent = 0,
    int DimPercent = 0,
    int BlurPercent = 0,
    bool AmbientGlow = false);

/// <summary>
/// Blur ladder matching OwnTV_Mobile `MobileGlass`.
/// WPF does not have Android RenderEffect backdrop sampling; use the ladder for surface opacity/frost,
/// and disable on systems where blur is unsupported. No per-frame software blur.
/// </summary>
public static class MobileGlass
{
    public const double MaxBlurRadiusDp = 44;
    public const double MinBlurRadiusDp = 2;
    public const int FrostLevels = 10;
    public const int LowRamFrostLevels = 5;

    public sealed record FrostSelection(double LowerRadius, double UpperRadius, double UpperWeight);

    public static double[] BuildRadiiPx(int levelCount, double minPx, double maxPx)
    {
        if (levelCount <= 1)
        {
            return [maxPx];
        }

        var ratio = Math.Pow(maxPx / minPx, 1.0 / (levelCount - 1));
        var radii = new double[levelCount];
        for (var i = 0; i < levelCount; i++)
        {
            radii[i] = minPx * Math.Pow(ratio, i);
        }

        return radii;
    }

    public static FrostSelection? FrostFor(double strength, double[] radiiPx)
    {
        if (radiiPx.Length == 0 || strength <= 0)
        {
            return null;
        }

        var target = radiiPx[^1] * Math.Clamp(strength, 0, 1);
        if (target <= radiiPx[0])
        {
            return new FrostSelection(radiiPx[0], radiiPx[0], 0);
        }

        var upper = Array.FindIndex(radiiPx, r => r >= target);
        if (upper <= 0)
        {
            return new FrostSelection(radiiPx[0], radiiPx[0], 0);
        }

        var weight = Math.Log(target / radiiPx[upper - 1]) / Math.Log(radiiPx[upper] / radiiPx[upper - 1]);
        return new FrostSelection(radiiPx[upper - 1], radiiPx[upper], Math.Clamp(weight, 0, 1));
    }

    /// Glass tint color (Stage `glassTint`), independent of theme page.
    public static Color GlassTint => Color.FromRgb(18, 26, 30);
}
