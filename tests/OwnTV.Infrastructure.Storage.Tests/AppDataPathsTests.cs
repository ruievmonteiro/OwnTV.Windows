using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class AppDataPathsTests
{
    [Fact]
    public void IsPortable_DetectsMarkerFile()
    {
        var directory = NewDirectory();
        try
        {
            Assert.False(AppDataPaths.IsPortable(directory));
            File.WriteAllText(Path.Combine(directory, AppDataPaths.PortableMarker), string.Empty);
            Assert.True(AppDataPaths.IsPortable(directory));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void DataRoot_UsesLocalAppDataWithoutMarker()
    {
        var directory = NewDirectory();
        try
        {
            var local = Path.Combine(directory, "local");
            Assert.Equal(local, AppDataPaths.DataRoot(directory, local));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void DataRoot_UsesSiblingDataFolderWithMarker()
    {
        var directory = NewDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, AppDataPaths.PortableMarker), string.Empty);
            var local = Path.Combine(directory, "local");
            Assert.Equal(
                Path.Combine(directory, AppDataPaths.DataFolder),
                AppDataPaths.DataRoot(directory, local));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static string NewDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "owntv-paths-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
