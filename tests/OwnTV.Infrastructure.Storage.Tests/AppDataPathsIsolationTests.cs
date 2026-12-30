using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Fail-closed data-root resolution: environment override beats the portable marker, which
/// beats the per-user default. All paths here are temporary sentinels; the real profile is
/// never read or written.
/// </summary>
public sealed class AppDataPathsIsolationTests
{
    [Fact]
    public void EnvironmentOverrideWinsOverPortableMarker()
    {
        using var temp = new TempDirectory();
        var appDirectory = temp.Subdirectory("app");
        var environmentRoot = temp.Subdirectory("env-root");
        File.WriteAllText(Path.Combine(appDirectory, AppDataPaths.PortableMarker), "portable");

        var resolved = AppDataPaths.ResolveDataRoot(
            appDirectory, temp.Subdirectory("real"), environmentRoot);

        Assert.Equal(Path.GetFullPath(environmentRoot), resolved);
    }

    [Fact]
    public void PortableMarkerWinsOverDefaultWhenNoOverride()
    {
        using var temp = new TempDirectory();
        var appDirectory = temp.Subdirectory("app");
        File.WriteAllText(Path.Combine(appDirectory, AppDataPaths.PortableMarker), "portable");

        var resolved = AppDataPaths.ResolveDataRoot(
            appDirectory, temp.Subdirectory("real"), environmentOverride: "  ");

        Assert.Equal(Path.Combine(appDirectory, AppDataPaths.DataFolder), resolved);
    }

    [Fact]
    public void DefaultWhenNoOverrideAndNoMarker()
    {
        using var temp = new TempDirectory();
        var appDirectory = temp.Subdirectory("app");
        var realRoot = temp.Subdirectory("real");

        var resolved = AppDataPaths.ResolveDataRoot(appDirectory, realRoot, environmentOverride: null);

        Assert.Equal(realRoot, resolved);
    }

    [Fact]
    public void RelativeEnvironmentOverrideIsResolvedToFullPath()
    {
        using var temp = new TempDirectory();

        var resolved = AppDataPaths.ResolveDataRoot(
            temp.Subdirectory("app"), temp.Subdirectory("real"), "relative-isolated-root");

        Assert.Equal(Path.GetFullPath("relative-isolated-root"), resolved);
        Assert.True(Path.IsPathFullyQualified(resolved));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("child")]
    [InlineData("trailing-slash")]
    [InlineData("different-case")]
    public void EquivalentPathsAreSameOrChild(string variant)
    {
        using var temp = new TempDirectory();
        var realRoot = temp.Subdirectory("OwnTV");
        var candidate = variant switch
        {
            "child" => Path.Combine(realRoot, "downloads"),
            "trailing-slash" => realRoot + Path.DirectorySeparatorChar,
            "different-case" => realRoot.ToUpperInvariant(),
            _ => realRoot,
        };

        Assert.True(AppDataPaths.IsSameOrChildPath(candidate, realRoot));
        Assert.False(AppDataPaths.AreDisjointPaths(candidate, realRoot));
    }

    [Fact]
    public void ParentOfRealProfileIsNotDisjoint()
    {
        using var temp = new TempDirectory();
        var realRoot = temp.Subdirectory("OwnTV");

        Assert.True(AppDataPaths.IsSameOrChildPath(realRoot, temp.Root));
        Assert.False(AppDataPaths.AreDisjointPaths(temp.Root, realRoot));
    }

    [Fact]
    public void TemporaryRootIsDisjointFromRealProfile()
    {
        using var temp = new TempDirectory();
        var realRoot = temp.Subdirectory("profiles","OwnTV");
        var isolated = temp.Subdirectory("isolated");

        Assert.True(AppDataPaths.AreDisjointPaths(isolated, realRoot));
    }

    [Fact]
    public async Task ResolutionIsDeterministicUnderParallelCalls()
    {
        using var temp = new TempDirectory();
        var appDirectory = temp.Subdirectory("app");
        var realRoot = temp.Subdirectory("real");
        var environmentRoot = temp.Subdirectory("env-root");

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(
            () => AppDataPaths.ResolveDataRoot(appDirectory, realRoot, environmentRoot))));

        Assert.All(results, resolved => Assert.Equal(Path.GetFullPath(environmentRoot), resolved));
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "owntv-appdata-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Subdirectory(params string[] parts)
        {
            var path = Path.Combine(new[] { Root }.Concat(parts).ToArray());
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }
}
