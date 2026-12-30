using System.IO;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Fail-closed isolation guard and per-instance graph roots. Sentinel paths only: no test here
/// opens, copies or writes the real user database.
/// </summary>
public sealed class AppDataIsolationTests
{
    [Theory]
    [InlineData("1", null, true)]
    [InlineData(" 1 ", null, true)]
    [InlineData("0", "--capture-screenshot", true)]
    [InlineData(null, "--seed-synthetic", true)]
    [InlineData(null, "--protocol-probe", true)]
    [InlineData(null, "--real-home-integration", true)]
    [InlineData(null, "--adaptive-shell-preview", true)]
    [InlineData(null, "--query-bench", true)]
    [InlineData("0", null, false)]
    [InlineData(null, "--adaptive-shell-integration", false)]
    public void HasTestIndicatorsDetectsTestAndCaptureModes(string? env, string? arg, bool expected)
    {
        var args = arg is null ? Array.Empty<string>() : new[] { arg };
        Assert.Equal(expected, AppPaths.HasTestIndicators(env, args));
    }

    [Fact]
    public void EnsureIsolatedRefusesRealProfileInTestMode()
    {
        using var temp = new TempDirectory();
        var realSentinel = temp.Subdirectory("OwnTV");

        Assert.Throws<InvalidOperationException>(() => AppPaths.EnsureIsolatedForTestMode(
            "1", Array.Empty<string>(), realSentinel, realSentinel));
    }

    [Fact]
    public void EnsureIsolatedRefusesChildAndParentOfRealProfile()
    {
        using var temp = new TempDirectory();
        var realSentinel = temp.Subdirectory("OwnTV");

        Assert.Throws<InvalidOperationException>(() => AppPaths.EnsureIsolatedForTestMode(
            null, new[] { "--capture-screenshot", "out.png" },
            Path.Combine(realSentinel, "data"), realSentinel));
        Assert.Throws<InvalidOperationException>(() => AppPaths.EnsureIsolatedForTestMode(
            "1", Array.Empty<string>(), temp.Root, realSentinel));
    }

    [Fact]
    public void EnsureIsolatedAllowsTemporaryRootAndNormalLaunch()
    {
        using var temp = new TempDirectory();
        var realSentinel = temp.Subdirectory("OwnTV");
        var isolated = temp.Subdirectory("isolated");

        // Test mode with a disjoint temporary root: allowed.
        AppPaths.EnsureIsolatedForTestMode("1", Array.Empty<string>(), isolated, realSentinel);
        // Normal launch (no indicators) may resolve to the real profile: allowed.
        AppPaths.EnsureIsolatedForTestMode(null, Array.Empty<string>(), realSentinel, realSentinel);
    }

    [Fact]
    public void EnsureIsolatedRefusesRealProfileForAdaptiveShellPreview()
    {
        // The preview is an isolated-prototype harness mode: without an isolated root it
        // must fail closed instead of running against (and logging into) the real profile.
        using var temp = new TempDirectory();
        var realSentinel = temp.Subdirectory("OwnTV");

        Assert.Throws<InvalidOperationException>(() => AppPaths.EnsureIsolatedForTestMode(
            null, new[] { "--adaptive-shell-preview" }, realSentinel, realSentinel));
    }

    [Fact]
    public async Task AppServicesFromTemporaryDatabaseKeepsWholeGraphUnderThatRoot()
    {
        using var temp = new TempDirectory();
        var databasePath = temp.Subdirectory("owntv-core.db");

        await using var services = await AppServices.CreateAsync(databasePath, TestContext.Current.CancellationToken);

        var expectedRoot = AppDataPaths.NormalizePath(temp.Root);
        Assert.Equal(expectedRoot, services.DataRoot);
        Assert.True(AppDataPaths.IsSameOrChildPath(services.DownloadsDirectory, temp.Root));
        Assert.True(AppDataPaths.IsSameOrChildPath(services.RecordingsDirectory, temp.Root));
        Assert.False(AppDataPaths.IsSameOrChildPath(services.DataRoot, SentinelRealRoot()));
    }

    private static string SentinelRealRoot() =>
        Path.Combine(Path.GetTempPath(), "owntv-sentinel-real-profile", "OwnTV");

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "owntv-isolation-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Subdirectory(params string[] parts) =>
            Path.Combine(new[] { Root }.Concat(parts).ToArray());

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }
}
