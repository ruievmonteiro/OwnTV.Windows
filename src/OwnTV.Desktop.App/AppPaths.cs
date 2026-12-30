using System.IO;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Desktop.App;

/// <summary>
/// Data locations resolved once for the current process. Precedence: the
/// <see cref="AppDataPaths.DataRootEnvironmentVariable"/> override, then a portable marker next
/// to the executable, then the per-user <c>%LOCALAPPDATA%\OwnTV</c> location. A one-time
/// isolated override can be configured by in-process test hosts (see
/// <see cref="ConfigureIsolatedRoot"/>); it is set at most once and never widens back to the
/// real profile.
/// </summary>
public static class AppPaths
{
    private static readonly string AppDirectory = AppContext.BaseDirectory;

    /// <summary>The per-user profile location a normal (non-isolated) launch uses.</summary>
    public static string DefaultRealRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OwnTV");

    private static readonly string ResolvedDataRoot = AppDataPaths.ResolveDataRoot(
        AppDirectory,
        DefaultRealRoot,
        Environment.GetEnvironmentVariable(AppDataPaths.DataRootEnvironmentVariable));

    private static string? _isolatedOverride;

    public static bool IsPortable => AppDataPaths.IsPortable(AppDirectory);

    public static string DataRoot => _isolatedOverride ?? ResolvedDataRoot;

    public static string AssetsRoot => Path.Combine(DataRoot, "assets");
    public static string LogosRoot => Path.Combine(DataRoot, "logos");
    public static string ArtworkRoot => Path.Combine(DataRoot, "artwork");
    public static string UpdatesRoot => Path.Combine(DataRoot, "updates");
    public static string LogPath => Path.Combine(DataRoot, "erros.log");

    /// <summary>True when the resolved root is disjoint from the real per-user profile.</summary>
    public static bool IsIsolatedFromRealProfile =>
        AppDataPaths.AreDisjointPaths(DataRoot, DefaultRealRoot);

    /// <summary>
    /// Configures the process-wide isolated root used by statics that read <see cref="DataRoot"/>
    /// (artwork/logos/log caches) when services are created from an explicit temporary database.
    /// First call wins; later calls with a different root keep the first (still isolated) root so
    /// parallel tests cannot flip each other's caches back to another location. The root must be
    /// disjoint from the real profile.
    /// </summary>
    internal static string ConfigureIsolatedRoot(string root)
    {
        var normalized = AppDataPaths.NormalizePath(root);
        if (!AppDataPaths.AreDisjointPaths(normalized, DefaultRealRoot))
        {
            throw new ArgumentException(
                "Isolated data root must be outside the real user profile.", nameof(root));
        }

        var existing = Interlocked.CompareExchange(ref _isolatedOverride, normalized, null);
        return existing ?? normalized;
    }

    /// <summary>Detects harness/test intent from the environment marker or capture-like arguments.</summary>
    internal static bool HasTestIndicators(string? testModeEnvironmentValue, IEnumerable<string> args)
    {
        if (string.Equals(testModeEnvironmentValue?.Trim(), "1", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var arg in args)
        {
            if (arg.StartsWith("--capture", StringComparison.Ordinal)
                || arg.StartsWith("--real-home", StringComparison.Ordinal)
                || arg.StartsWith("--adaptive-shell-capture", StringComparison.Ordinal)
                || string.Equals(arg, "--adaptive-shell-preview", StringComparison.Ordinal)
                || arg.StartsWith("--protocol-probe", StringComparison.Ordinal)
                || arg.StartsWith("--seed-synthetic", StringComparison.Ordinal)
                || arg.StartsWith("--query-bench", StringComparison.Ordinal)
                || string.Equals(arg, "--stats", StringComparison.Ordinal)
                || string.Equals(arg, "--reimport-stalker", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasTestIndicators() =>
        HasTestIndicators(
            Environment.GetEnvironmentVariable(AppDataPaths.TestModeEnvironmentVariable),
            Environment.GetCommandLineArgs().Skip(1));

    /// <summary>
    /// Fail-closed guard: in test/capture mode the resolved root must be disjoint from the real
    /// profile (neither equal, a child, nor a parent of it). Throws before anything is created.
    /// </summary>
    internal static void EnsureIsolatedForTestMode(
        string? testModeEnvironmentValue, IEnumerable<string> args, string dataRoot, string defaultRealRoot)
    {
        if (!HasTestIndicators(testModeEnvironmentValue, args))
        {
            return;
        }

        if (!AppDataPaths.AreDisjointPaths(dataRoot, defaultRealRoot))
        {
            throw new InvalidOperationException(
                "Refusing to start in test/capture mode without an isolated data root. " +
                $"Set {AppDataPaths.DataRootEnvironmentVariable} to a temporary directory or " +
                $"place a {AppDataPaths.PortableMarker} file next to the executable.");
        }
    }

    internal static void EnsureIsolatedForTestMode(IEnumerable<string>? args = null) =>
        EnsureIsolatedForTestMode(
            Environment.GetEnvironmentVariable(AppDataPaths.TestModeEnvironmentVariable),
            args ?? Environment.GetCommandLineArgs().Skip(1),
            DataRoot,
            DefaultRealRoot);
}
