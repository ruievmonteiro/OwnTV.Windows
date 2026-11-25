using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class UiSettingsPersistenceTests
{
    [Fact]
    public async Task UiPreferencesRoundTrip()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteUiSettings(temp.Database);

        Assert.Equal(UiPreferences.Default, await store.LoadAsync(CancellationToken.None));
        Assert.True(UiPreferences.Default.HideGuideChannelsWithoutEpg);

        var saved = new UiPreferences(125, false);
        await store.SaveAsync(saved, CancellationToken.None);

        Assert.Equal(saved, await store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task UiPreferencesRejectOutOfRangeScale()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteUiSettings(temp.Database);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveAsync(
            new UiPreferences(UiPreferences.MinScalePercent - 1),
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveAsync(
            new UiPreferences(UiPreferences.MaxScalePercent + 1),
            CancellationToken.None));
    }

    [Fact]
    public async Task WatchHistoryListsMostRecentAndClears()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteWatchHistory(temp.Database);
        var first = Channel("first");
        var second = Channel("second");

        await store.RecordAsync(first, "News", DateTimeOffset.UtcNow.AddMinutes(-2), CancellationToken.None);
        await store.RecordAsync(second, "Films", DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None);

        var history = await store.ListAsync(10, CancellationToken.None);
        Assert.Equal(2, history.Count);
        Assert.Equal("second", history[0].Name);
        Assert.Equal("Films", history[0].Category);
        Assert.Equal("first", history[1].Name);

        await store.RecordAsync(first, "News HD", DateTimeOffset.UtcNow, CancellationToken.None);
        history = await store.ListAsync(10, CancellationToken.None);
        Assert.Equal(2, history.Count);
        Assert.Equal("first", history[0].Name);
        Assert.Equal("News HD", history[0].Category);

        await store.ClearAsync(CancellationToken.None);
        Assert.Empty(await store.ListAsync(10, CancellationToken.None));
    }

    private static Channel Channel(string nativeId) => new(
        new ChannelId(1, nativeId),
        nativeId,
        1,
        $"http://stream/{nativeId}",
        $"http://logo/{nativeId}.png",
        IsRadio: false);
}
