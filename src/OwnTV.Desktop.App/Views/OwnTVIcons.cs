using System.Windows.Media;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// OwnTV's 24x24 glyph set. Navigation glyphs are the canonical <see cref="StageGlyph"/> paths
/// shared with OwnTV Mobile; WPF renders them through <see cref="Path"/>, so no font is required.
/// </summary>
public static class OwnTVIcons
{
    private static Geometry G(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    public static Geometry Home { get; } = G(StageGlyph.Home);
    public static Geometry Search { get; } = G(StageGlyph.Search);
    public static Geometry LiveTv { get; } = G(StageGlyph.LiveTv);
    public static Geometry Sports { get; } = G(StageGlyph.Sports);
    public static Geometry Guide { get; } = G(StageGlyph.Epg);
    public static Geometry Movies { get; } = G(StageGlyph.Movies);
    public static Geometry Series { get; } = G(StageGlyph.Series);
    public static Geometry Downloads { get; } = G(StageGlyph.Downloads);
    public static Geometry Settings { get; } = G(StageGlyph.Settings);
    public static Geometry More { get; } = G(StageGlyph.More);
    public static Geometry Tiles { get; } = G(StageGlyph.Tiles);
    public static Geometry Person { get; } = G(StageGlyph.Person);
    public static Geometry Profile { get; } = G("M12 12 A4 4 0 1 0 12 4 A4 4 0 1 0 12 12 M4 21 C4 16 8 14 12 14 C16 14 20 16 20 21");

    public static Geometry Play { get; } = G("M8 5 L19 12 L8 19 Z");
    public static Geometry Pause { get; } = G("M7 5 H10 V19 H7 Z M14 5 H17 V19 H14 Z");
    public static Geometry Previous { get; } = G("M6 5 V19 M19 5 L9 12 L19 19 Z");
    public static Geometry Next { get; } = G("M18 5 V19 M5 5 L15 12 L5 19 Z");
    public static Geometry Rewind { get; } = G("M11 6 L4 12 L11 18 Z M20 6 L13 12 L20 18 Z");
    public static Geometry Forward { get; } = G("M13 6 L20 12 L13 18 Z M4 6 L11 12 L4 18 Z");

    public static Geometry VolumeHigh { get; } = G("M4 9 H8 L13 5 V19 L8 15 H4 Z M16 9 A4 4 0 0 1 16 15 M18.5 6.5 A7.5 7.5 0 0 1 18.5 17.5");
    public static Geometry VolumeLow { get; } = G("M4 9 H8 L13 5 V19 L8 15 H4 Z M16 9 A4 4 0 0 1 16 15");
    public static Geometry VolumeMute { get; } = G("M4 9 H8 L13 5 V19 L8 15 H4 Z M17 9 L22 15 M22 9 L17 15");
    public static Geometry Subtitles { get; } = G("M3 6 H21 V18 H3 Z M6 11 H10 M13 11 H18 M6 15 H15");
    public static Geometry Audio { get; } = G("M15 5 V14.5 A3 3 0 1 1 12 11.5 V7.5 L9 8.2 V17.5 A3 3 0 1 1 6 14.5 V6 Z");
    public static Geometry FavoriteOutline { get; } = G("M12 20.5 C10 18.5 3 13.5 3 8.8 C3 5.8 5.4 4 8 4 C10 4 11.4 5.5 12 6.6 C12.6 5.5 14 4 16 4 C18.6 4 21 5.8 21 8.8 C21 13.5 14 18.5 12 20.5 Z");
    public static Geometry FavoriteFilled { get; } = G("M12 21 C10 19 3 14 3 8.8 C3 5.8 5.4 4 8 4 C10 4 11.4 5.5 12 6.6 C12.6 5.5 14 4 16 4 C18.6 4 21 5.8 21 8.8 C21 14 14 19 12 21 Z");
    public static Geometry Aspect { get; } = G("M3 5 H21 V19 H3 Z M8 5 V19 M3 9 H21");
    public static Geometry Info { get; } = G("M12 22 A10 10 0 1 0 12 2 A10 10 0 1 0 12 22 M12 11 V17 M12 7 V8");
    public static Geometry Pip { get; } = G("M3 5 H21 V19 H3 Z M12 11 H20 V18 H12 Z");
    public static Geometry Back { get; } = G("M20 12 H4 M11 5 L4 12 L11 19");
    public static Geometry ChevronLeft { get; } = G("M15 4 L7 12 L15 20");
    public static Geometry Catchup { get; } = G("M3 6 H21 V18 H3 Z M10 10 A3 3 0 1 1 10 16 M13 10 L10 13 L13 16");
    public static Geometry Playlist { get; } = G("M4 6 H20 M4 12 H20 M4 18 H14 M17 16 L20 18 L17 20");
    public static Geometry Rec { get; } = G("M12 20 A8 8 0 1 0 12 4 A8 8 0 1 0 12 20");
    public static Geometry LiveDot { get; } = G("M12 18 A6 6 0 1 0 12 6 A6 6 0 1 0 12 18");
    public static Geometry Clock { get; } = G("M12 22 A10 10 0 1 0 12 2 A10 10 0 1 0 12 22 M12 7 V12 L16 14");

    public static Geometry Fullscreen { get; } = G("M4 9 V4 H9 M15 4 H20 V9 M20 15 V20 H15 M9 20 H4 V15");
    public static Geometry WindowRestore { get; } = G("M8 4 H20 V16 M4 8 H16 V20 H4 Z");
    public static Geometry WindowMaximize { get; } = G("M5 5 H19 V19 H5 Z");
    public static Geometry WindowMinimize { get; } = G("M4 12 H20");
    public static Geometry WindowClose { get; } = G("M5 5 L19 19 M19 5 L5 19");
    public static Geometry BrandPlay { get; } = G("M8 4 L20 12 L8 20 Z");
    public static Geometry Star { get; } = G("M12 3 L14.8 8.8 L21 9.6 L16.4 14 L17.7 20.2 L12 17 L6.3 20.2 L7.6 14 L3 9.6 L9.2 8.8 Z");
    public static Geometry Trend { get; } = G("M3 17 L9 11 L13 15 L20 8 M14 8 H20 V14");

    // Settings' Stage glyphs. The mobile app uses Material icons; these are the same shapes at 24px.
    public static Geometry Palette { get; } = G("M12 3 A9 9 0 1 0 12 21 A2 2 0 0 0 14 19 A2 2 0 0 0 12 17 H10 A2 2 0 0 1 10 13 H12 A6 6 0 0 0 12 1 M7 11 A1.5 1.5 0 1 0 7 8 A1.5 1.5 0 0 0 7 11 M10 8 A1.5 1.5 0 1 0 10 5 A1.5 1.5 0 0 0 10 8 M15 8 A1.5 1.5 0 1 0 15 5 A1.5 1.5 0 0 0 15 8");
    public static Geometry Grid { get; } = G("M3 3 H10 V10 H3 Z M14 3 H21 V10 H14 Z M3 14 H10 V21 H3 Z M14 14 H21 V21 H14 Z");
    public static Geometry Folder { get; } = G("M3 6 H9 L11 8 H21 V19 H3 Z");

    public static Geometry Server { get; } = G("M4 4 H20 V10 H4 Z M4 14 H20 V20 H4 Z");
    public static Geometry PlayCircle { get; } = G("M12 22 A10 10 0 1 0 12 2 A10 10 0 1 0 12 22 M10 8 L16 12 L10 16 Z");
    public static Geometry Expand { get; } = G("M4 9 V4 H9 M15 4 H20 V9 M20 15 V20 H15 M9 20 H4 V15");
    public static Geometry Headphones { get; } = G("M4 14 V12 A8 8 0 0 1 20 12 V14 M4 14 H7 V20 H5 A1 1 0 0 1 4 19 Z M20 14 H17 V20 H19 A1 1 0 0 0 20 19 Z");
    public static Geometry Bell { get; } = G("M12 3 A5 5 0 0 0 7 8 V14 L4 19 H20 L17 14 V8 A5 5 0 0 0 12 3 M10 22 H14");
    public static Geometry Calendar { get; } = G("M4 6 H20 V20 H4 Z M4 10 H20 M8 3 V7 M16 3 V7");
    public static Geometry Lock { get; } = G("M6 11 H18 V21 H6 Z M9 11 V8 A3 3 0 0 1 15 8 V11");
    public static Geometry Refresh { get; } = G("M20 11 A8 8 0 0 0 6 6 L3 9 M3 4 V9 H8 M4 13 A8 8 0 0 0 18 18 L21 15 M21 20 V15 H16");
    public static Geometry Edit { get; } = G("M4 20 H8 L20 8 L16 4 L4 16 Z M14 6 L18 10");
    public static Geometry Translate { get; } = G("M4 5 H12 M8 3 V5 M6 9 C6 13 9 16 13 17 M10 13 L13 17 L16 13 M14 20 L18 11 L22 20 M15.5 17 H20.5");
    public static Geometry Tune { get; } = G("M4 7 H10 M14 7 H20 M4 17 H16 M18 17 H20 M10 4 V10 M16 14 V20");
    public static Geometry Add { get; } = G("M12 4 V20 M4 12 H20");
    public static Geometry Close { get; } = G("M5 5 L19 19 M19 5 L5 19");
    public static Geometry ArrowUp { get; } = G("M12 19 V5 M6 11 L12 5 L18 11");
    public static Geometry ArrowDown { get; } = G("M12 5 V19 M6 13 L12 19 L18 13");
    public static Geometry ChevronRight { get; } = G("M9 4 L17 12 L9 20");
    public static Geometry ChevronDown { get; } = G("M4 9 L12 17 L20 9");
    public static Geometry ChevronUp { get; } = G("M4 15 L12 7 L20 15");
    public static Geometry Check { get; } = G("M4 12 L9 17 L20 6");
    public static Geometry Layers { get; } = G("M12 3 L22 9 L12 15 L2 9 Z M2 14 L12 20 L22 14");
    public static Geometry History { get; } = G("M12 22 A10 10 0 1 0 12 2 A10 10 0 1 0 12 22 M12 7 V12 L16 14");
    public static Geometry HistoryRestore { get; } = G("M12 8 V12 L15 14 M3 12 A9 9 0 1 0 5.5 5.5 M3 3 V7 H7");

    public static Geometry Backup { get; } = G("M12 3 V15 M7 10 L12 15 L17 10 M4 18 H20 M4 20 H20");
    public static Geometry Smartphone { get; } = G("M7 2 H17 A2 2 0 0 1 19 4 V20 A2 2 0 0 1 17 22 H7 A2 2 0 0 1 5 20 V4 A2 2 0 0 1 7 2 Z M10 5 H14 M11 18 H13");
    public static Geometry Warning { get; } = G("M12 3 L22 21 H2 Z M12 9 V14 M12 18 V19");

    // Action-sheet glyphs: 24x24, stroke-compatible, matching the SVG specification.
    public static Geometry RefreshRemove { get; } = G("M5 11 A7 7 0 1 1 8.5 17.2 M5 5 V11 H11 M9 18 H19");
    public static Geometry Clean { get; } = G("M14 3 L9 12 M6 12 H17 M9 12 L6 20 H15 L12 12 M17 20 H21");
    public static Geometry Delete { get; } = G("M5 7 H19 M9 7 V4 H15 V7 M7 7 L8 20 H16 L17 7 M10.5 11 V16 M13.5 11 V16");
}
