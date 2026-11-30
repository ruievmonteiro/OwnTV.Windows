using System.Globalization;

namespace OwnTV.Core.Playback;

/// <summary>
/// Shared subtitle styling contract. Every option has a Default meaning "leave the renderer alone";
/// only choices the viewer actually makes are pushed to mpv.
/// </summary>
public static class SubtitleStyle
{
    public const int ScaleDefault = 100;
    public const int ScaleMin = 50;
    public const int ScaleMax = 250;
    public const int OpacityDefault = -1;
    public const int OpacityMin = 0;
    public const int OpacityMax = 100;
    public const string AnchorDefault = "default";

    public static readonly IReadOnlyList<string> Anchors =
    [
        AnchorDefault,
        "top_left", "top_center", "top_right",
        "bottom_left", "bottom_center", "bottom_right",
    ];

    public static string NormaliseAnchor(string? value) =>
        Anchors.FirstOrDefault(anchor => string.Equals(anchor, value, StringComparison.OrdinalIgnoreCase))
        ?? AnchorDefault;

    public static int ClampScale(int percent) => Math.Clamp(percent, ScaleMin, ScaleMax);

    public static int ClampOpacity(int percent) => percent < OpacityMin ? OpacityDefault : Math.Clamp(percent, OpacityMin, OpacityMax);

    public static double MpvScale(int percent) => ClampScale(percent) / 100d;

    /// <summary>mpv counts sub-pos from the bottom; canonical anchors use screen fractions.</summary>
    public static int MpvSubPos(string anchor) => NormaliseAnchor(anchor).StartsWith("top_", StringComparison.Ordinal) ? 5 : 100;

    public static string MpvAlignX(string anchor) => NormaliseAnchor(anchor) switch
    {
        "top_left" or "bottom_left" => "left",
        "top_right" or "bottom_right" => "right",
        _ => "center",
    };

    /// <summary>Parses #RRGGBB/#AARRGGBB into the #AARRGGBB string mpv expects.</summary>
    public static string MpvColor(string? hex)
    {
        var text = (hex ?? string.Empty).Trim().TrimStart('#');
        if (text.Length != 6 && text.Length != 8)
        {
            return "#FFFFFFFF";
        }

        if (text.Length == 6)
        {
            text = "FF" + text;
        }

        return uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb)
            ? "#" + argb.ToString("X8", CultureInfo.InvariantCulture)
            : "#FFFFFFFF";
    }

    /// <summary>Black box at the chosen opacity; -1 means untouched.</summary>
    public static string MpvBackColor(int opacityPct)
    {
        var alpha = (uint)ClampOpacity(opacityPct) * 255u / 100u;
        return "#" + alpha.ToString("X2", CultureInfo.InvariantCulture) + "000000";
    }
}
