namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Decides where app data lives. Precedence (deterministic): an explicit
/// <see cref="DataRootEnvironmentVariable"/> override, then a portable marker file next to the
/// executable (<see cref="PortableMarker"/>), then the per-user location supplied by the caller.
/// </summary>
public static class AppDataPaths
{
    public const string PortableMarker = "portable.txt";
    public const string DataFolder = "data";

    /// <summary>Environment variable that explicitly overrides the data root (tests/harnesses).</summary>
    public const string DataRootEnvironmentVariable = "OWNTV_DATA_ROOT";

    /// <summary>Environment variable that marks a process as a test/capture run ("1").</summary>
    public const string TestModeEnvironmentVariable = "OWNTV_TEST_MODE";

    public static bool IsPortable(string appDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDirectory);
        return File.Exists(Path.Combine(appDirectory, PortableMarker));
    }

    public static string DataRoot(string appDirectory, string localAppDataRoot) =>
        ResolveDataRoot(appDirectory, localAppDataRoot, environmentOverride: null);

    public static string ResolveDataRoot(string appDirectory, string localAppDataRoot, string? environmentOverride)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppDataRoot);

        if (!string.IsNullOrWhiteSpace(environmentOverride))
        {
            return Path.GetFullPath(environmentOverride.Trim());
        }

        return IsPortable(appDirectory)
            ? Path.Combine(appDirectory, DataFolder)
            : localAppDataRoot;
    }

    /// <summary>Normalizes a path for comparison: full path, no trailing separator (except the root).</summary>
    public static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    /// <summary>True when <paramref name="candidate"/> equals <paramref name="basePath"/> or lies inside it.</summary>
    public static bool IsSameOrChildPath(string candidate, string basePath)
    {
        var normalizedCandidate = NormalizePath(candidate);
        var normalizedBase = NormalizePath(basePath);
        if (string.Equals(normalizedCandidate, normalizedBase, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = normalizedBase.Length == (Path.GetPathRoot(normalizedBase)?.Length ?? 0)
            ? normalizedBase
            : normalizedBase + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when neither path contains the other (no overlap in either direction).</summary>
    public static bool AreDisjointPaths(string first, string second) =>
        !IsSameOrChildPath(first, second) && !IsSameOrChildPath(second, first);
}
