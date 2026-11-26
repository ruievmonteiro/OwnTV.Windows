using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class PlaylistPreferencesTests
{
    [Fact]
    public async Task PlaylistPreferencesRoundTripAndCleanupOnDelete()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var store = new SqlitePlaylistPreferences(temp.Database);

        var initial = await store.LoadAsync(ct);
        Assert.Equal(-1, initial.DefaultSourceId);
        Assert.Equal(PlaylistRefresh.Off, initial.RefreshFor(7));
        Assert.Equal(ChannelNameCleanupSettings.Default, await store.GetNameCleanupAsync(7, ct));

        await store.SetDefaultSourceAsync(7, ct);
        await store.SetRefreshAsync(7, new PlaylistRefresh(PlaylistRefreshMode.Manual, 14), ct);
        await store.SetRefreshAsync(8, new PlaylistRefresh(PlaylistRefreshMode.Hours6), ct);
        await store.SetNameCleanupAsync(7, new ChannelNameCleanupSettings(true, " Promo; Extra "), ct);

        var saved = await store.LoadAsync(ct);
        Assert.Equal(7, saved.DefaultSourceId);
        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Manual, 14), saved.RefreshFor(7));
        Assert.Equal(TimeSpan.FromDays(14), saved.RefreshFor(7).Threshold);
        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Hours6), saved.RefreshFor(8));
        Assert.Equal(new ChannelNameCleanupSettings(true, "Promo; Extra"),
            await store.GetNameCleanupAsync(7, ct));

        await store.RemoveSourceAsync(7, ct);

        var afterDelete = await store.LoadAsync(ct);
        Assert.Equal(-1, afterDelete.DefaultSourceId);
        Assert.Equal(PlaylistRefresh.Off, afterDelete.RefreshFor(7));
        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Hours6), afterDelete.RefreshFor(8));
        Assert.Equal(ChannelNameCleanupSettings.Default, await store.GetNameCleanupAsync(7, ct));
    }

    [Fact]
    public void PlaylistRefreshReadsLegacyIntervalsAndClampsDays()
    {
        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Manual, 1), PlaylistRefresh.Parse("HOURS_24"));
        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Manual, 2), PlaylistRefresh.Parse("HOURS_48"));
        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Manual, 7), PlaylistRefresh.Parse("DAYS_7"));
        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Manual, 7), PlaylistRefresh.Parse("MANUAL"));
        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Manual, 99), PlaylistRefresh.Parse("MANUAL:500"));
        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Hours12), PlaylistRefresh.Parse("HOURS_12"));
        Assert.Equal(PlaylistRefresh.Off, PlaylistRefresh.Parse("something else"));

        Assert.Equal("STARTUP", new PlaylistRefresh(PlaylistRefreshMode.Startup).Serialize());
        Assert.Equal("MANUAL:14", new PlaylistRefresh(PlaylistRefreshMode.Manual, 14).Serialize());
    }
}
