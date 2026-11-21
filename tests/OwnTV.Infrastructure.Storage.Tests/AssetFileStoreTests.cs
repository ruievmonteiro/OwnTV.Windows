using OwnTV.Backup.Own;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class AssetFileStoreTests
{
    [Fact]
    public async Task AssetsRoundTripAndRejectTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), "owntv-assets-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AssetFileStore(root);
            var assets = new Dictionary<string, byte[]>
            {
                [FormatConstants.WallpaperPrefix + "bg.jpg"] = [1, 2, 3],
                [FormatConstants.SubtitlesPrefix + "pt.srt"] = [4, 5]
            };

            Assert.Equal(2, await store.ApplyAsync(assets, CancellationToken.None));

            var loaded = await store.LoadAsync(CancellationToken.None);
            Assert.Equal(2, loaded.Count);
            Assert.Equal(assets[FormatConstants.WallpaperPrefix + "bg.jpg"],
                loaded[FormatConstants.WallpaperPrefix + "bg.jpg"]);
            Assert.Equal(assets[FormatConstants.SubtitlesPrefix + "pt.srt"],
                loaded[FormatConstants.SubtitlesPrefix + "pt.srt"]);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.ApplyAsync(
                new Dictionary<string, byte[]> { ["../evil.txt"] = [9] },
                CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
