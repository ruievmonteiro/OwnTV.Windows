using System.IO;
using System.Reflection;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Two live <see cref="AppServices"/> instances in one process must keep their instance roots
/// (SQLite file, graph stores) separate. The static artwork/logo/log paths resolve through the
/// process-wide first-wins isolated root, so they must never resolve under the second
/// instance's root. Sentinel paths only: the real profile is never opened or written.
/// </summary>
public sealed class AppDataInstanceIsolationTests
{
    [Fact]
    public async Task TwoInstancesKeepGraphIsolated_WhileStaticsNeverResolveToSecondRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        var rootA = NewTempDirectory();
        var rootB = NewTempDirectory();
        AppServices? servicesA = null;
        AppServices? servicesB = null;
        try
        {
            servicesA = await AppServices.CreateAsync(Path.Combine(rootA, "owntv-core.db"), ct);
            var logPathAfterA = AppLogger.LogPath;
            servicesB = await AppServices.CreateAsync(Path.Combine(rootB, "owntv-core.db"), ct);

            // Instance roots: SQLite-selected graph roots are per-instance.
            Assert.Equal(AppDataPaths.NormalizePath(rootA), servicesA.DataRoot);
            Assert.Equal(AppDataPaths.NormalizePath(rootB), servicesB.DataRoot);
            Assert.True(AppDataPaths.IsSameOrChildPath(servicesA.DownloadsDirectory, rootA));
            Assert.True(AppDataPaths.IsSameOrChildPath(servicesB.DownloadsDirectory, rootB));
            Assert.True(AppDataPaths.IsSameOrChildPath(servicesA.RecordingsDirectory, rootA));
            Assert.True(AppDataPaths.IsSameOrChildPath(servicesB.RecordingsDirectory, rootB));

            // Sports stores are instance fields built from the instance root.
            Assert.Equal(
                Path.Combine(rootA, "sports", "config"),
                Normalize(GetPrivateFieldValue<string>(GetPrivateFieldValue<object>(servicesA, "_sportsConfigs"), "_root")));
            Assert.Equal(
                Path.Combine(rootB, "sports", "config"),
                Normalize(GetPrivateFieldValue<string>(GetPrivateFieldValue<object>(servicesB, "_sportsConfigs"), "_root")));
            Assert.Equal(
                Path.Combine(rootA, "sports"),
                Normalize(GetPrivateFieldValue<string>(GetPrivateFieldValue<object>(servicesA.Sports, "_cacheStore"), "_sportsRoot")));
            Assert.Equal(
                Path.Combine(rootB, "sports"),
                Normalize(GetPrivateFieldValue<string>(GetPrivateFieldValue<object>(servicesB.Sports, "_cacheStore"), "_sportsRoot")));

            // SQLite behavioral isolation: a profile created in A is invisible in B.
            var created = await servicesA.Profiles.CreateAsync("InstanceAOnly", isKids: false, null, ct);
            var namesInA = (await servicesA.Profiles.ListAsync(ct)).Select(p => p.Name).ToArray();
            var namesInB = (await servicesB.Profiles.ListAsync(ct)).Select(p => p.Name).ToArray();
            Assert.Contains(created.Name, namesInA);
            Assert.DoesNotContain(created.Name, namesInB);

            // Global statics: first-wins override means creating B never moves them to B.
            Assert.False(AppDataPaths.IsSameOrChildPath(AppPaths.DataRoot, rootB));
            Assert.False(AppDataPaths.IsSameOrChildPath(AppPaths.ArtworkRoot, rootB));
            Assert.False(AppDataPaths.IsSameOrChildPath(AppPaths.LogosRoot, rootB));
            Assert.Equal(logPathAfterA, AppLogger.LogPath);
            Assert.False(AppDataPaths.IsSameOrChildPath(AppLogger.LogPath, rootB));
            Assert.True(AppDataPaths.AreDisjointPaths(AppPaths.DataRoot, AppPaths.DefaultRealRoot));
        }
        finally
        {
            if (servicesB is not null) { await servicesB.DisposeAsync(); }
            if (servicesA is not null) { await servicesA.DisposeAsync(); }
            TryDelete(rootA);
            TryDelete(rootB);
        }
    }

    private static string Normalize(string path) => AppDataPaths.NormalizePath(path);

    private static T GetPrivateFieldValue<T>(object instance, string fieldName)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field {fieldName} not found on {instance.GetType().Name}.");
        return (T)field.GetValue(instance)!;
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "owntv-instance-isolation", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { /* best effort */ }
    }
}
