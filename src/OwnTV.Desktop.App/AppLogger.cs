using System.Globalization;
using System.IO;

namespace OwnTV.Desktop.App;

/// <summary>Appends actionable diagnostics to a bounded file under the app data directory.</summary>
public static class AppLogger
{
    private const long MaxLength = 512 * 1024;
    private static readonly object Gate = new();
    private static string? _path;

    public static string LogPath => _path ??= AppPaths.LogPath;

    public static bool Detailed { get; set; }

    public static void Verbose(string message)
    {
        if (Detailed)
        {
            Log(message);
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            try
            {
                File.Delete(LogPath);
            }
            catch (Exception)
            {
                // Diagnostics must never break the app.
            }
        }
    }

    public static void Log(string message, Exception? exception = null)
    {
        try
        {
            var line = string.Concat(
                DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                " | ", message,
                exception is null ? string.Empty : " | " + exception,
                Environment.NewLine);

            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var file = new FileInfo(LogPath);
                if (file.Exists && file.Length > MaxLength)
                {
                    File.Copy(LogPath, Path.ChangeExtension(LogPath, ".old.log"), true);
                    File.WriteAllText(LogPath, string.Empty);
                }

                File.AppendAllText(LogPath, line);
            }
        }
        catch (Exception)
        {
            // Diagnostics must never break the app.
        }
    }
}
