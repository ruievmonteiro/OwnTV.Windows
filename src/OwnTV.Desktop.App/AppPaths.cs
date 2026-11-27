using System.IO;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Desktop.App;

/// <summary>Data locations resolved once for the current process.</summary>
public static class AppPaths
{
    private static readonly string AppDirectory = AppContext.BaseDirectory;

    public static bool IsPortable => AppDataPaths.IsPortable(AppDirectory);

    public static string DataRoot { get; } = AppDataPaths.DataRoot(
        AppDirectory,
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OwnTV"));

    public static string DatabasePath => Path.Combine(DataRoot, "owntv.db");
    public static string AssetsRoot => Path.Combine(DataRoot, "assets");
    public static string LogosRoot => Path.Combine(DataRoot, "logos");
    public static string ArtworkRoot => Path.Combine(DataRoot, "artwork");
    public static string UpdatesRoot => Path.Combine(DataRoot, "updates");
    public static string LogPath => Path.Combine(DataRoot, "erros.log");
}
