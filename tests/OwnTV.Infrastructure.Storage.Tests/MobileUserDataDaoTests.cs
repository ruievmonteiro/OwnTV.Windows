using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Wave 3 DAO completeness for the Room user-data surfaces without Windows port consumers yet
/// (playback prefs/quirks, content ordering, series sort order, tombstones, subtitles):
/// CRUD, counts, source-scoped deletion and orphan purging per the ported Room SQL.
/// </summary>
public sealed class MobileUserDataDaoTests
{
    [Fact]
    public async Task PlaybackPrefs_ZoomVolumeLangs_UpsertCounts_DeleteBySource()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await SeedProfileAsync(temp.Database);
        await using var connection = await temp.Database.OpenAsync();
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await PlaybackPrefsDao.SetZoomAsync(conn, profileId, "content-1", "16:9", token);
            await PlaybackPrefsDao.SetVolumeAsync(conn, profileId, "content-1", 12, token);
            await PlaybackPrefsDao.SetAudioLangAsync(conn, profileId, "content-1", "pt", token);
            await PlaybackPrefsDao.SetSubtitleLangAsync(conn, profileId, "content-1", "en", token);

            var row = await PlaybackPrefsDao.GetAsync(conn, profileId, "content-1", token);
            Assert.NotNull(row);
            Assert.Equal("16:9", row!.ZoomMode);
            Assert.Equal(12, row.VolumeBoost);
            Assert.Equal("pt", row.AudioLang);
            Assert.Equal("en", row.SubtitleLang);
            Assert.True(await PlaybackPrefsDao.ObserveZoomCountAsync(conn, token) >= 1);
            Assert.True(await PlaybackPrefsDao.ObserveVolumeCountAsync(conn, token) >= 1);

            await PlaybackPrefsDao.UpsertAsync(conn, new PlaybackPrefsEntity
            {
                ProfileId = profileId, ContentKey = "content-2", SourceId = 42, ZoomMode = "4:3", UpdatedAt = 1,
            }, token);
            await PlaybackPrefsDao.DeleteBySourceAsync(conn, 42, token);
            Assert.Null(await PlaybackPrefsDao.GetAsync(conn, profileId, "content-2", token));
        });
    }

    [Fact]
    public async Task PlaybackQuirks_EnginePinAudioOnlyDelay_AndDeleteBySource()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await PlaybackQuirkDao.SetEnginePinAsync(conn, "content-1", sourceId: 7, "MOVIE", "mpv", token);
            await PlaybackQuirkDao.SetAudioOnlyAsync(conn, "content-1", sourceId: 7, "MOVIE", audioOnly: true, token);
            await PlaybackQuirkDao.SetAudioDelayAsync(conn, "content-1", sourceId: 7, "MOVIE", 250, token);

            var row = await PlaybackQuirkDao.GetAsync(conn, "content-1", token);
            Assert.NotNull(row);
            Assert.Equal("mpv", row!.EnginePin);
            Assert.True(row.AudioOnly);
            Assert.Equal(250, row.AudioDelayMs);
            Assert.Contains("content-1", await PlaybackQuirkDao.ObservePinnedAsync(conn, "mpv", live: false, token));
            Assert.Contains("content-1", await PlaybackQuirkDao.ObserveAudioOnlyAsync(conn, token));
            Assert.True(await PlaybackQuirkDao.ObserveAudioDelayCountAsync(conn, token) >= 1);

            await PlaybackQuirkDao.DeleteBySourceAsync(conn, 7, token);
            Assert.Null(await PlaybackQuirkDao.GetAsync(conn, "content-1", token));
        });
    }

    [Fact]
    public async Task ContentOrder_InsertExistsMovedReplaceClear_AndPurge()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await SeedProfileAsync(temp.Database);
        await using var connection = await temp.Database.OpenAsync();
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            ContentOrderEntity Row(long itemId, int position) => new()
            {
                ProfileId = profileId, MediaType = MediaType.Movie, ContextKey = "ctx", ItemId = itemId, Position = position,
            };

            await ContentOrderDao.InsertAllAsync(conn, [Row(11, 0), Row(22, 1)], token);
            Assert.True(await ContentOrderDao.ExistsAsync(conn, profileId, MediaType.Movie, "ctx", 11, token));
            Assert.Equal([11L, 22L], await ContentOrderDao.MovedItemIdsAsync(conn, profileId, MediaType.Movie, "ctx", token));
            Assert.Contains("ctx", await ContentOrderDao.ObserveContextKeysAsync(conn, profileId, MediaType.Movie, token));

            await ContentOrderDao.ReplaceContextAsync(conn, profileId, MediaType.Movie, "ctx", [Row(22, 0)], token);
            Assert.Equal([22L], await ContentOrderDao.MovedItemIdsAsync(conn, profileId, MediaType.Movie, "ctx", token));

            await ContentOrderDao.ClearContextAsync(conn, profileId, MediaType.Movie, "ctx", token);
            Assert.Empty(await ContentOrderDao.MovedItemIdsAsync(conn, profileId, MediaType.Movie, "ctx", token));

            // Orphan purge: row pointing at a missing movie is dropped, live rows stay.
            await ContentOrderDao.InsertAllAsync(conn, [Row(999_999, 0)], token);
            await ContentOrderDao.PurgeOrphansAsync(conn, token);
            Assert.Empty(await ContentOrderDao.MovedItemIdsAsync(conn, profileId, MediaType.Movie, "ctx", token));
        });
    }

    [Fact]
    public async Task SeriesSortOrder_SetObserve_PurgeAfterSeriesDelete()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedSeriesAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        await using var connection = await temp.Database.OpenAsync();
        var seriesId = await ScalarAsync(connection, "SELECT id FROM series WHERE remoteId='series:1'");

        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await SeriesSortOrderDao.SetOrderAsync(conn, profileId, seriesId, seasonsDescending: true, episodesDescending: false, token);
            var row = await SeriesSortOrderDao.ObserveAsync(conn, profileId, seriesId, token);
            Assert.NotNull(row);
            Assert.True(row!.SeasonsDescending);
            Assert.False(row.EpisodesDescending);
            _ = sourceId;
        });

        await using (var delete = connection.Command("DELETE FROM series WHERE id = $id").Bind("$id", seriesId))
        {
            await delete.ExecuteNonQueryAsync();
        }

        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await SeriesSortOrderDao.PurgeOrphansAsync(conn, token);
            Assert.Null(await SeriesSortOrderDao.ObserveAsync(conn, profileId, seriesId, token));
        });
    }

    [Fact]
    public async Task Tombstones_RecordLookupPrune()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await SeedProfileAsync(temp.Database);
        await using var connection = await temp.Database.OpenAsync();
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await TombstoneDao.RecordAsync(conn, profileId, "favorite", "item-1", deletedAt: 100, token);
            await TombstoneDao.RecordAsync(conn, profileId, "favorite", "item-2", deletedAt: 200, token);
            await TombstoneDao.RecordAsync(conn, profileId, "favorite", "item-3", deletedAt: 300, token);

            Assert.Equal(100L, await TombstoneDao.DeletedAtAsync(conn, profileId, "favorite", "item-1", token));
            Assert.Equal(3, await TombstoneDao.CountAsync(conn, token));

            await TombstoneDao.PruneAsync(conn, keep: 1, token);
            Assert.Equal(1, await TombstoneDao.CountAsync(conn, token));
            Assert.Null(await TombstoneDao.DeletedAtAsync(conn, profileId, "favorite", "item-1", token));
            Assert.Equal(300L, await TombstoneDao.DeletedAtAsync(conn, profileId, "favorite", "item-3", token));
        });
    }

    [Fact]
    public async Task Subtitles_CacheSelectionTimingLink_RoundTrip()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await SeedProfileAsync(temp.Database);
        await using var connection = await temp.Database.OpenAsync();
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var cacheId = await SubtitleDao.InsertCacheAsync(conn, new SubtitleCacheEntity
            {
                Source = "LOCAL",
                Language = "pt",
                FileName = "movie.pt.srt",
                CachedPath = "/subs/movie.pt.srt",
            }, token);
            Assert.True(cacheId > 0);
            Assert.NotNull(await SubtitleDao.CacheByIdAsync(conn, cacheId, token));
            Assert.NotNull(await SubtitleDao.FindLocalByFileNameAsync(conn, "movie.pt.srt", token));

            await SubtitleDao.UpsertSelectionAsync(conn, new SubtitleSelectionEntity
            {
                ProfileId = profileId, ContentKey = "content-1", CacheId = cacheId, Off = false, UpdatedAt = 10,
            }, token);
            var selection = await SubtitleDao.SelectionAsync(conn, profileId, "content-1", token);
            Assert.Equal(cacheId, selection!.CacheId);

            await SubtitleDao.UpsertTimingAsync(conn, new SubtitleTimingEntity
            {
                ProfileId = profileId, ContentKey = "content-1", SubtitleKey = "movie.pt.srt", OffsetMs = 250, UpdatedAt = 11,
            }, token);
            Assert.Equal(250, await SubtitleDao.TimingOffsetAsync(conn, profileId, "content-1", "movie.pt.srt", token));

            await SubtitleDao.InsertLinkAsync(conn, new SubtitleLinkEntity
            {
                ProfileId = profileId, ContentKey = "content-1", CacheId = cacheId,
                MediaType = "MOVIE", ContentTitle = "Movie", AddedAt = 12,
            }, token);
            var links = await SubtitleDao.LinksForContentAsync(conn, profileId, "content-1", token);
            Assert.Single(links);
            Assert.Equal(cacheId, links[0].CacheId);

            await SubtitleDao.DeleteLinksForProfileAsync(conn, profileId, cacheId, token);
            Assert.Empty(await SubtitleDao.LinksForContentAsync(conn, profileId, "content-1", token));
        });
    }

    private static async Task<long> SeedSeriesAsync(MobileDatabase database)
    {
        var source = await new MobileCatalogSource(database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true));
        await new MobileVodWriter(database).UpsertSourceAsync(
            source.Id, "P",
            [new VodTitle(new VodKey(source.Id, "series:1"), VodKind.Series, "Show", "Drama", "")],
            [],
            CancellationToken.None,
            prune: false);
        return source.Id;
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES('P',0,0,0,1) RETURNING id");
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
