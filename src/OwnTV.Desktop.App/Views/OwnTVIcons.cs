using System.Windows.Media;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// OwnTV's 24x24 glyph set. The reference app draws these on a Canvas; WPF renders the same
/// normalized paths through <see cref="Path"/>, keeping the icons independent of installed fonts.
/// </summary>
public static class OwnTVIcons
{
    private static Geometry G(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    public static Geometry Home { get; } = G("M3 11 L12 3 L21 11 M6 10 V21 H18 V10 M10 21 V14 H14 V21");
    public static Geometry Search { get; } = G("M10.5 3 A7.5 7.5 0 1 0 10.5 18 A7.5 7.5 0 1 0 10.5 3 M16 16 L22 22");
    public static Geometry LiveTv { get; } = G("M3 6 H21 V18 H3 Z M9 10 L16 12 L9 15 Z");
    public static Geometry Guide { get; } = G("M3 5 H21 V19 H3 Z M3 9 H21 M9 5 V19 M14 5 V19 M3 14 H21");
    public static Geometry Movies { get; } = G("M3 6 L12 2 L21 6 V18 L12 22 L3 18 Z M3 6 L12 10 L21 6 M12 10 V22");
    public static Geometry Series { get; } = G("M4 5 H20 V19 H4 Z M8 9 H16 M8 13 H16 M8 17 H12");
    public static Geometry Downloads { get; } = G("M12 3 V15 M7 11 L12 16 L17 11 M4 20 H20");
    public static Geometry Settings { get; } = G("M12 8 A4 4 0 1 0 12 16 A4 4 0 1 0 12 8 M19 13 L22 15 L20 18 L17 17 L15 19 L15 22 H9 L9 19 L7 17 L4 18 L2 15 L5 13 L5 11 L2 9 L4 6 L7 7 L9 5 V2 H15 V5 L17 7 L20 6 L22 9 L19 11 Z");
    public static Geometry More { get; } = G("M5 12 A1.5 1.5 0 1 0 5 12.01 M12 12 A1.5 1.5 0 1 0 12 12.01 M19 12 A1.5 1.5 0 1 0 19 12.01");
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
}
