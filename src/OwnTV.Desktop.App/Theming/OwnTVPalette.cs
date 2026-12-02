using System.Windows.Media;

using Color = System.Windows.Media.Color;

namespace OwnTV.Desktop.App.Theming;

/// <summary>
/// Material 3 palette values copied from OwnTV_Core `OwnTVPalette` (shared by OwnTV_Mobile and TV).
/// OwnTVWindows keeps its historical resource names, but applies these values as aliases so a theme
/// change lands in the same tone. Surfaces that are Stage-specific live in <see cref="StagePalette"/>.
/// </summary>
public static class OwnTVPalette
{
    public static Color AccentCyan { get; } = Rgb(0x52, 0xDB, 0xC8);

    // DARK (M3 dark over near-black #040e0b)
    public static Color DarkBackground { get; } = Rgb(0x04, 0x0E, 0x0B);
    public static Color DarkSurface { get; } = Rgb(0x0E, 0x15, 0x13);
    public static Color DarkSurfaceContainerLowest { get; } = Rgb(0x09, 0x0F, 0x0E);
    public static Color DarkSurfaceContainerLow { get; } = Rgb(0x16, 0x1D, 0x1B);
    public static Color DarkSurfaceContainer { get; } = Rgb(0x1B, 0x21, 0x1F);
    public static Color DarkSurfaceContainerHigh { get; } = Rgb(0x25, 0x2B, 0x29);
    public static Color DarkSurfaceContainerHighest { get; } = Rgb(0x30, 0x36, 0x34);
    public static Color DarkContentPanel { get; } = Rgb(0x0A, 0x15, 0x12);
    public static Color DarkPreviewPanel { get; } = Rgb(0x15, 0x20, 0x1D);
    public static Color DarkOnSurface { get; } = Rgb(0xDE, 0xE4, 0xE1);
    public static Color DarkOnSurfaceVariant { get; } = Rgb(0xBF, 0xC9, 0xC4);
    public static Color DarkOutline { get; } = Rgb(0x89, 0x93, 0x8F);
    public static Color DarkOutlineVariant { get; } = Rgb(0x3F, 0x49, 0x45);
    public static Color DarkSecondary { get; } = Rgb(0xB1, 0xCC, 0xC3);
    public static Color DarkOnSecondary { get; } = Rgb(0x1C, 0x35, 0x2E);
    public static Color DarkSecondaryContainer { get; } = Rgb(0x33, 0x4B, 0x44);
    public static Color DarkOnSecondaryContainer { get; } = Rgb(0xCD, 0xE8, 0xDF);
    public static Color DarkTertiary { get; } = Rgb(0xA9, 0xCB, 0xE4);
    public static Color DarkOnTertiary { get; } = Rgb(0x0B, 0x34, 0x45);
    public static Color DarkTertiaryContainer { get; } = Rgb(0x29, 0x4B, 0x5D);
    public static Color DarkOnTertiaryContainer { get; } = Rgb(0xC5, 0xE7, 0xFF);
    public static Color DarkError { get; } = Rgb(0xFF, 0xB4, 0xAB);

    // LIGHT (M3 light)
    public static Color LightBackground { get; } = Rgb(0xF5, 0xFB, 0xF8);
    public static Color LightSurface { get; } = Rgb(0xF5, 0xFB, 0xF8);
    public static Color LightSurfaceContainerLowest { get; } = Rgb(0xFF, 0xFF, 0xFF);
    public static Color LightSurfaceContainerLow { get; } = Rgb(0xEF, 0xF5, 0xF2);
    public static Color LightSurfaceContainer { get; } = Rgb(0xE9, 0xEF, 0xEC);
    public static Color LightSurfaceContainerHigh { get; } = Rgb(0xE3, 0xEA, 0xE6);
    public static Color LightSurfaceContainerHighest { get; } = Rgb(0xDE, 0xE4, 0xE1);
    public static Color LightContentPanel { get; } = Rgb(0xF2, 0xF7, 0xF4);
    public static Color LightPreviewPanel { get; } = Rgb(0xDE, 0xE9, 0xE3);
    public static Color LightOnSurface { get; } = Rgb(0x17, 0x1D, 0x1B);
    public static Color LightOnSurfaceVariant { get; } = Rgb(0x3F, 0x49, 0x45);
    public static Color LightOutline { get; } = Rgb(0x6F, 0x79, 0x75);
    public static Color LightOutlineVariant { get; } = Rgb(0xBF, 0xC9, 0xC4);
    public static Color LightSecondary { get; } = Rgb(0x4B, 0x63, 0x5C);
    public static Color LightOnSecondary { get; } = Rgb(0xFF, 0xFF, 0xFF);
    public static Color LightSecondaryContainer { get; } = Rgb(0xCD, 0xE8, 0xDF);
    public static Color LightOnSecondaryContainer { get; } = Rgb(0x07, 0x20, 0x1A);
    public static Color LightTertiary { get; } = Rgb(0x41, 0x62, 0x78);
    public static Color LightOnTertiary { get; } = Rgb(0xFF, 0xFF, 0xFF);
    public static Color LightTertiaryContainer { get; } = Rgb(0xC5, 0xE7, 0xFF);
    public static Color LightOnTertiaryContainer { get; } = Rgb(0x00, 0x1E, 0x2F);
    public static Color LightError { get; } = Rgb(0xBA, 0x1A, 0x1A);

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
}
