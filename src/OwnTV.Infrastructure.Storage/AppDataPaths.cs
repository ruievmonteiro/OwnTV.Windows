namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Decides where app data lives. A marker file next to the executable selects a
/// self-contained portable folder; otherwise the per-user location is used.
/// </summary>
public static class AppDataPaths
{
    public const string PortableMarker = "portable.txt";
    public const string DataFolder = "data";

    public static bool IsPortable(string appDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDirectory);
        return File.Exists(Path.Combine(appDirectory, PortableMarker));
    }

    public static string DataRoot(string appDirectory, string localAppDataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppDataRoot);
        return IsPortable(appDirectory)
            ? Path.Combine(appDirectory, DataFolder)
            : localAppDataRoot;
    }
}
