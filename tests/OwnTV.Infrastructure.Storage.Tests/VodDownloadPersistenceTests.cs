using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodDownloadPersistenceTests
{
    [Fact]
    public async Task RampAndRateFieldsRoundTrip()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteVodDownloadStore(temp.Database);
        var ct = TestContext.Current.CancellationToken;
        var added = await store.AddAsync(new VodDownload(
            0, "1:m:42", "Filme", "https://cdn.test/filme.mp4", "C:\\downloads\\filme.mp4",
            VodDownloadState.Downloading, null, 1_000, 10_000, 1_700_000_000_000,
            "cdn.test", 2_048, 5, 4), ct);

        await store.UpdateAsync(added with
        {
            State = VodDownloadState.Completed,
            BytesDone = 10_000,
            SpeedBytesPerSec = 0,
            EtaSeconds = 0,
            Connections = 0
        }, ct);

        var loaded = await store.GetAsync(added.Id, ct);
        Assert.NotNull(loaded);
        Assert.Equal("cdn.test", loaded.Provider);
        Assert.Equal(0, loaded.SpeedBytesPerSec);
        Assert.Equal(0, loaded.EtaSeconds);
        Assert.Equal(0, loaded.Connections);
        Assert.Equal(10_000, loaded.BytesDone);
        Assert.Equal(VodDownloadState.Completed, loaded.State);
    }
}
