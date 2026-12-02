using System.Windows.Media;

using Color = System.Windows.Media.Color;

namespace OwnTV.Desktop.App.Theming;

/// <summary>
/// Stage palette shared with OwnTV_Mobile (`StagePalette.Dark` / `StagePalette.Light`).
/// WPF consumes these as DynamicResource brushes; Compose consumes the same values in OwnTV_Core.
/// </summary>
public sealed record StagePalette(
    bool IsLight,
    Color Text,
    Color Muted,
    Color Dim,
    Color Body,
    Color Item,
    Color TagText,
    Color NavText,
    Color Ink,
    Color Page,
    Color CardSolid,
    Color GlassTint,
    Color GlassOff,
    Color Scrim,
    Color Wash,
    Color WordmarkOwn,
    Color Ok,
    Color Warn,
    Color Danger,
    Color Shadow)
{
    /// The one idle control fill: tools, search fields, segmented, setting icons (`ink` at 6%).
    public Color ControlFill => Color.FromArgb(15, Ink.R, Ink.G, Ink.B);

    public static StagePalette Dark { get; } = new(
        IsLight: false,
        Text: Rgb(0xF1, 0xF5, 0xF3),
        Muted: Rgb(0xA7, 0xB3, 0xAE),
        Dim: Rgb(0x6D, 0x7A, 0x75),
        Body: Rgb(0xC9, 0xD3, 0xCF),
        Item: Rgb(0xDB, 0xE4, 0xE0),
        TagText: Rgb(0xC8, 0xD3, 0xCE),
        NavText: Rgb(0xC4, 0xCF, 0xCA),
        Ink: Colors.White,
        Page: Rgb(0x05, 0x08, 0x0A),
        CardSolid: Rgb(0x11, 0x1A, 0x1E),
        GlassTint: Rgb(18, 26, 30),
        GlassOff: Rgb(0x12, 0x1A, 0x1C),
        Scrim: Argb(140, 2, 5, 6), // 0xFF020506 at 55%
        Wash: Rgb(5, 8, 10),
        WordmarkOwn: Rgb(0xFF, 0xF6, 0xEE),
        Ok: Rgb(0x7B, 0xE3, 0xA4),
        Warn: Rgb(0xFF, 0xB8, 0x6B),
        Danger: Rgb(0xFF, 0x8A, 0x7A),
        Shadow: Colors.Black);

    public static StagePalette Light { get; } = new(
        IsLight: true,
        Text: Rgb(0x0F, 0x1A, 0x16),
        Muted: Rgb(0x4C, 0x5A, 0x54),
        Dim: Rgb(0x7B, 0x88, 0x83),
        Body: Rgb(0x2D, 0x3A, 0x35),
        Item: Rgb(0x1C, 0x28, 0x24),
        TagText: Rgb(0x3D, 0x4B, 0x45),
        NavText: Rgb(0x55, 0x63, 0x5D),
        Ink: Rgb(12, 24, 20),
        Page: Rgb(0xF4, 0xF7, 0xF5),
        CardSolid: Rgb(0xE4, 0xEA, 0xE7),
        GlassTint: Colors.White,
        GlassOff: Colors.White,
        Scrim: Argb(71, 20, 32, 28), // 0xFF14201C at 28%
        Wash: Rgb(244, 247, 245),
        WordmarkOwn: Rgb(0x13, 0x20, 0x1B),
        Ok: Rgb(0x2B, 0x8A, 0x3E),
        Warn: Rgb(0xB8, 0x64, 0x0A),
        Danger: Rgb(0xD2, 0x3B, 0x2E),
        Shadow: Rgb(20, 40, 32));

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private static Color Argb(byte a, byte r, byte g, byte b) => Color.FromArgb(a, r, g, b);
}

/// <summary>Stage corner radii (dp in Compose; logical px in OwnTVWindows).</summary>
public static class StageRadii
{
    public const double BottomBar = 26;
    public const double Sheet = 28;
    public const double Video = 20;
    public const double Row = 16;
    public const double Button = 16;
    public const double Search = 14;
    public const double MenuItem = 13;
    public const double Pill = 13;
    public const double Tool = 12;
    public const double Poster = 12;
    public const double Still = 12;
    public const double SettingIcon = 11;
    public const double Plate = 9;
    public const double Tag = 5;
}

/// <summary>Stage spacing (dp in Compose; logical px in OwnTVWindows).</summary>
public static class StageSpacing
{
    public const double GapTiny = 4;
    public const double GapSmall = 8;
    public const double GapMedium = 16;
    public const double GapLarge = 24;
    public const double ScreenPaddingH = 16;
    public const double ListRowPaddingH = 12;
    public const double SheetGap = 9;
}
