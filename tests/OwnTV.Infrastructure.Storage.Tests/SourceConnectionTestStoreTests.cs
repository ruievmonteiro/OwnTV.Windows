using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class SourceConnectionTestStoreTests
{
    [Fact]
    public async Task LimitMeasurementAndIgnoreFlagRoundTripPerSource()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var store = new SqliteSourceConnectionTestStore(temp.Database);

        var initial = await store.LoadAsync(7, ct);
        Assert.False(initial.IsKnown);
        Assert.Null(initial.MeasuredAtUtc);
        Assert.False(initial.Ignore);

        var measured = DateTimeOffset.UtcNow;
        await store.SaveAsync(7, new ConnectionLimitInfo(3, measured, AtLeast: true), ct);
        await store.SaveAsync(8, new ConnectionLimitInfo(1, measured), ct);

        var saved = await store.LoadAsync(7, ct);
        Assert.Equal(3, saved.Streams);
        Assert.True(saved.AtLeast);
        Assert.False(saved.Ignore);
        Assert.Equal(measured.ToUnixTimeMilliseconds(), saved.MeasuredAtUtc!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(1, (await store.LoadAsync(8, ct)).Streams);

        await store.SaveAsync(7, saved with { Ignore = true }, ct);
        Assert.True((await store.LoadAsync(7, ct)).Ignore);
        Assert.False((await store.LoadAsync(8, ct)).Ignore);
    }

    [Fact]
    public async Task RemovingASourceClearsItsTestResultsOnly()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var store = new SqliteSourceConnectionTestStore(temp.Database);
        await store.SaveAsync(7, new ConnectionLimitInfo(2, DateTimeOffset.UtcNow, true, true), ct);
        await store.SaveAsync(8, new ConnectionLimitInfo(4, DateTimeOffset.UtcNow), ct);

        await store.RemoveSourceAsync(7, ct);

        Assert.False((await store.LoadAsync(7, ct)).IsKnown);
        Assert.Equal(4, (await store.LoadAsync(8, ct)).Streams);
    }
}
