using System.Globalization;
using System.IO;

namespace OwnTV.Desktop.App;

/// <summary>Severity written into every log line so the in-app viewer can colour and filter rows.</summary>
public enum LogLevel
{
    Verbose,
    Info,
    Warning,
    Error
}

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
            Write(LogLevel.Verbose, message, null);
        }
    }

    public static void Info(string message) => Write(LogLevel.Info, message, null);

    public static void Warning(string message) => Write(LogLevel.Warning, message, null);

    public static void Error(string message, Exception? exception = null) =>
        Write(LogLevel.Error, message, exception);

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

    public static void Log(string message, Exception? exception = null) =>
        Write(exception is null ? LogLevel.Info : LogLevel.Error, message, exception);

    private static void Write(LogLevel level, string message, Exception? exception)
    {
        try
        {
            var line = string.Concat(
                DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                " | ", level,
                " | ", message,
                exception is null ? " | " : " | " + exception,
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
