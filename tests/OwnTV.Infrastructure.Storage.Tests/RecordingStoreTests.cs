using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class RecordingStoreTests
{
    [Fact]
    public async Task CapturesRoundTripAndReminderFiresOnce()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteRecordingStore(temp.Database);
        var ct = TestContext.Current.CancellationToken;
        var start = 1_700_000_000_000L;
        var added = await store.AddAsync(new LocalRecording(
            0, 7, "1:42", "Canal 1", "Jornal", "C:\\recordings\\jornal.ts",
            LocalRecordingState.Recording, start, start + 600_000,
            UpdatedAtUtcMs: start), ct);

        Assert.True(added.Id > 0);
        var bySchedule = await store.GetByScheduleAsync(7, ct);
        Assert.NotNull(bySchedule);
        Assert.Equal(LocalRecordingState.Recording, bySchedule.State);
        Assert.Equal("Jornal", bySchedule.Title);

        await store.UpdateAsync(bySchedule with
        {
            State = LocalRecordingState.Completed,
            Bytes = 1_000_000,
            UpdatedAtUtcMs = start + 600_000
        }, ct);

        var done = Assert.Single(await store.ListAsync(ct));
        Assert.Equal(LocalRecordingState.Completed, done.State);
        Assert.Equal(1_000_000, done.Bytes);
        Assert.True(await store.MarkOnceAsync(7, start, ct));
        Assert.False(await store.MarkOnceAsync(7, start + 1, ct));
    }
}
