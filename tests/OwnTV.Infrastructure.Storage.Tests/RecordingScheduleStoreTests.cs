using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class RecordingScheduleStoreTests
{
    [Fact]
    public async Task RemindersRoundTripAndRemove()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteRecordingScheduleStore(temp.Database);
        var ct = TestContext.Current.CancellationToken;
        var added = await store.AddAsync(new RecordingSchedule(
            0, "1:42", "Canal 1", "Jornal", 1_700_000_000_000, 1_700_000_600_000), ct);

        Assert.True(added.Id > 0);

        var loaded = await store.ListAsync(ct);
        var item = Assert.Single(loaded);
        Assert.Equal("1:42", item.ChannelKey);
        Assert.Equal("Jornal", item.Title);
        Assert.Equal(1_700_000_000_000, item.StartUtcMs);

        await store.RemoveAsync(added.Id, ct);
        Assert.Empty(await store.ListAsync(ct));
    }

    [Fact]
    public async Task CaptureFlagAndLeadMinutesRoundTrip()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteRecordingScheduleStore(temp.Database);
        var ct = TestContext.Current.CancellationToken;
        var added = await store.AddAsync(new RecordingSchedule(
            0, "1:42", "Canal 1", "Jogo", 1_700_000_000_000, 1_700_000_600_000,
            null, 0, true, 1), ct);

        var item = Assert.Single(await store.ListAsync(ct));
        Assert.True(item.Capture);
        Assert.Equal(1, item.LeadMinutes);
        Assert.Equal(added.Id, item.Id);
    }
}
