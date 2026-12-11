using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Wave 3 user-data layer: Room-native downloads/trending persistence, episode progress keys,
/// orphan purging per Room rules, custom-category DAO completeness, FK cascades and restart
/// persistence. Favorites/history/hidden/locked compatibility is covered by
/// <see cref="MobileVodLibraryStoreTests" />.
/// </summary>
public sealed class MobileUserDataWave3Tests
{
    [Fact]
    public async Task Downloads_AddUpdateListGetDelete_StateMapping_AndItemReplacement()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        _ = await SeedProfileAsync(temp.Database);
        var store = new MobileVodDownloadStore(temp.Database);
        var ct = CancellationToken.None;
        var itemKey = new VodKey(sourceId, "movie:1").Value;

        var added = await store.AddAsync(new VodDownload(
            0, itemKey, "Alpha Movie", "http://x/a.mp4", "/tmp/a.mp4", VodDownloadState.Queued,
            Error: null, BytesDone: 0, BytesTotal: 1000, AddedAtMs: 5000, Provider: "Panel",
            SpeedBytesPerSec: 0, EtaSeconds: null, Connections: 2), ct);
        Assert.True(added.Id > 0);
        Assert.Equal(5000, added.AddedAtMs);

        var fetched = await store.GetAsync(added.Id, ct);
        Assert.Equal(VodDownloadState.Queued, fetched!.State);
        Assert.Equal(itemKey, fetched.ItemKey);
        Assert.Equal("Panel", fetched.Provider);
        Assert.Equal(1000, fetched.BytesTotal);
        Assert.Equal(2, fetched.Connections);

        await store.UpdateAsync(added with
        {
            State = VodDownloadState.Downloading,
            BytesDone = 400,
            SpeedBytesPerSec = 1234,
            EtaSeconds = 2,
            Connections = 4,
        }, ct);
        fetched = await store.GetAsync(added.Id, ct);
        Assert.Equal(VodDownloadState.Downloading, fetched!.State);
        Assert.Equal(400, fetched.BytesDone);
        Assert.Equal(1234, fetched.SpeedBytesPerSec);
        Assert.Equal(2, fetched.EtaSeconds);
        Assert.Equal(4, fetched.Connections);

        await store.UpdateAsync(fetched with { State = VodDownloadState.Failed, Error = "boom" }, ct);
        fetched = await store.GetAsync(added.Id, ct);
        Assert.Equal(VodDownloadState.Failed, fetched!.State);
        Assert.Equal("boom", fetched.Error);

        // Room uniqueness (profile, media type, item): re-adding the same item replaces the row.
        var replaced = await store.AddAsync(new VodDownload(
            0, itemKey, "Alpha Movie", "http://x/a.mp4", "/tmp/a2.mp4", VodDownloadState.Queued), ct);
        var all = await store.ListAsync(ct);
        Assert.Single(all);
        Assert.Equal(replaced.Id, all[0].Id);

        await store.DeleteAsync(replaced.Id, ct);
        Assert.Empty(await store.ListAsync(ct));
        Assert.Null(await store.GetAsync(replaced.Id, ct));
    }

    [Fact]
    public async Task Trending_SaveGet_RoundTrip_BelowThreshold_AndRoomValidation()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var store = new MobileTrendingStore(temp.Database);
        var ct = CancellationToken.None;
        var movieKey = new VodKey(sourceId, "movie:1").Value;

        TrendingItem Item(int position, string key, int tmdb, string title) =>
            new(position, VodKind.Movie, key, tmdb, title, 2024, "https://img/p.jpg", null, "ov", 7.5, "trailer", "https://img/logo.png", position + 1);

        var ready = new OwnTV.Core.Domain.TrendingSnapshot(sourceId, OwnTV.Core.Domain.TrendingSnapshotStatus.Ready, "en", 10_000, 9_000, 20_000,
        [
            Item(0, movieKey, 101, "Alpha Movie"),
            Item(1, new VodKey(sourceId, "movie:2").Value, 102, "Beta"),
            Item(2, new VodKey(sourceId, "movie:3").Value, 103, "Gamma"),
            Item(3, new VodKey(sourceId, "movie:4").Value, 104, "Delta"),
        ]);
        await store.SaveAsync(ready, ct);

        var fetched = await store.GetAsync(sourceId, ct);
        Assert.NotNull(fetched);
        Assert.Equal(OwnTV.Core.Domain.TrendingSnapshotStatus.Ready, fetched!.Status);
        Assert.Equal("en", fetched.Language);
        Assert.Equal(10_000, fetched.RefreshedAtMs);
        Assert.Equal(9_000, fetched.CandidateFetchedAtMs);
        Assert.Equal(20_000, fetched.NextRefreshAtMs);
        Assert.Equal(4, fetched.Items.Count);
        Assert.Equal("Alpha Movie", fetched.Items[0].Title);
        Assert.Equal(movieKey, fetched.Items[0].ItemKey);
        Assert.Equal("https://img/logo.png", fetched.Items[0].LogoUrl);
        Assert.Equal(101, fetched.Items[0].TmdbId);

        // Room validation: an eligible snapshot under the minimum cannot be committed.
        var tooFew = ready with { Items = ready.Items.Take(2).ToArray() };
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(tooFew, ct));
        Assert.Equal(4, (await store.GetAsync(sourceId, ct))!.Items.Count); // unchanged

        // Below-threshold replaces the snapshot and clears items.
        await store.SaveAsync(
            new OwnTV.Core.Domain.TrendingSnapshot(sourceId, OwnTV.Core.Domain.TrendingSnapshotStatus.BelowThreshold, "en", 30_000, 29_000, 40_000, []), ct);
        fetched = await store.GetAsync(sourceId, ct);
        Assert.Equal(OwnTV.Core.Domain.TrendingSnapshotStatus.BelowThreshold, fetched!.Status);
        Assert.Empty(fetched.Items);
        Assert.Equal(40_000, fetched.NextRefreshAtMs);
    }

    [Fact]
    public async Task EpisodeProgress_CompositeKeys_RoundTrip_AndClear()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var store = new MobileVodLibraryStore(temp.Database);
        var ct = CancellationToken.None;
        var episodeKey = new VodKey(sourceId, "series:1").Value + ":e:1";

        await store.SaveProgressAsync(new VodProgress(profileId, episodeKey, 42_000, 900_000, 123), ct);
        var progress = await store.GetProgressAsync(profileId, episodeKey, ct);
        Assert.Equal(42_000, progress!.PositionMs);
        Assert.Contains(episodeKey, (await store.ListProgressAsync(profileId, ct)).Keys);

        await store.ClearProgressAsync(profileId, episodeKey, ct);
        Assert.Null(await store.GetProgressAsync(profileId, episodeKey, ct));
    }

    [Fact]
    public async Task PurgeOrphans_RemovesOnlyRowsWhoseCatalogItemsAreGone()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var ct = CancellationToken.None;
        var store = new MobileVodLibraryStore(temp.Database);
        var movieKey = new VodKey(sourceId, "movie:1").Value;
        var seriesKey = new VodKey(sourceId, "series:1").Value;

        await store.SetFavoriteAsync(profileId, VodKind.Movie, movieKey, favorite: true, ct);
        await store.SetFavoriteAsync(profileId, VodKind.Series, seriesKey, favorite: true, ct);
        await store.SaveProgressAsync(new VodProgress(profileId, movieKey, 10, 100, 1), ct);
        await store.SaveProgressAsync(new VodProgress(profileId, seriesKey, 20, 100, 1), ct);

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var delete = connection.Command("DELETE FROM movies WHERE remoteId = 'movie:1'");
            await delete.ExecuteNonQueryAsync(ct);
        }

        await using (var connection = await temp.Database.OpenAsync())
        {
            await MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                await FavoriteDao.PurgeOrphansAsync(conn, token);
                await ProgressDao.PurgeOrphansAsync(conn, token);
            }, ct);
        }

        Assert.DoesNotContain(movieKey, await store.ListFavoritesAsync(profileId, VodKind.Movie, ct));
        Assert.Contains(seriesKey, await store.ListFavoritesAsync(profileId, VodKind.Series, ct));
        Assert.Null(await store.GetProgressAsync(profileId, movieKey, ct));
        Assert.NotNull(await store.GetProgressAsync(profileId, seriesKey, ct));
    }

    [Fact]
    public async Task CustomCategoryDao_Crud_PositionPaging_AndPurge()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var ct = CancellationToken.None;

        await using var connection = await temp.Database.OpenAsync();
        var movieId = await ScalarAsync(connection, "SELECT id FROM movies WHERE remoteId='movie:1'");
        var seriesIdRow = await ScalarAsync(connection, "SELECT id FROM series WHERE remoteId='series:1'");

        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await CustomCategoryDao.InsertAllAsync(conn,
            [
                new CustomCategoryMemberEntity { ProfileId = profileId, MediaType = MediaType.Movie, ContextKey = "fav", ItemId = movieId, Position = 0 },
                new CustomCategoryMemberEntity { ProfileId = profileId, MediaType = MediaType.Series, ContextKey = "fav", ItemId = seriesIdRow, Position = 1 },
            ], token);

            Assert.Equal([movieId], await CustomCategoryDao.ItemIdsAsync(conn, profileId, MediaType.Movie, "fav", token));
            Assert.Equal(1, await CustomCategoryDao.CountMembersAsync(conn, profileId, MediaType.Movie, "fav", [sourceId], token));
            Assert.Contains("fav", await CustomCategoryDao.ObserveContextKeysAsync(conn, profileId, MediaType.Movie, token));
            Assert.Contains("fav", await CustomCategoryDao.ContextsOfAsync(conn, profileId, MediaType.Movie, movieId, token));

            var paging = await CustomCategoryDao.PagingMoviesAsync(conn, profileId, "fav", [sourceId], alpha: false, token);
            Assert.Equal([movieId], paging.Select(m => m.Id).ToArray());

            await CustomCategoryDao.DeleteItemAsync(conn, profileId, MediaType.Movie, "fav", movieId, token);
            Assert.Equal(0, await CustomCategoryDao.CountMembersAsync(conn, profileId, MediaType.Movie, "fav", [sourceId], token));

            // Re-add then delete the catalog row: purge removes the member.
            await CustomCategoryDao.InsertAllAsync(conn,
            [
                new CustomCategoryMemberEntity { ProfileId = profileId, MediaType = MediaType.Movie, ContextKey = "fav", ItemId = movieId, Position = 0 },
            ], token);
            await using var deleteMovie = conn.Command("DELETE FROM movies WHERE remoteId = 'movie:1'");
            await deleteMovie.ExecuteNonQueryAsync(token);
            await CustomCategoryDao.PurgeOrphansAsync(conn, token);
            Assert.Equal(0, await CustomCategoryDao.CountMembersAsync(conn, profileId, MediaType.Movie, "fav", [sourceId], token));
        }, ct);
    }

    [Fact]
    public async Task RestartPersistence_ProgressAndFavoritesSurviveReopen()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave3.db");
        try
        {
            long profileId;
            long sourceId;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                sourceId = await SeedAsync(database);
                profileId = await SeedProfileAsync(database);
                var store = new MobileVodLibraryStore(database);
                var movieKey = new VodKey(sourceId, "movie:1").Value;
                await store.SetFavoriteAsync(profileId, VodKind.Movie, movieKey, favorite: true);
                await store.SaveProgressAsync(new VodProgress(profileId, movieKey, 777, 1000, 55));
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();
            var reopenedStore = new MobileVodLibraryStore(reopened);
            var reopenedKey = new VodKey(sourceId, "movie:1").Value;
            Assert.Contains(reopenedKey, await reopenedStore.ListFavoritesAsync(profileId, VodKind.Movie));
            Assert.Equal(777, (await reopenedStore.GetProgressAsync(profileId, reopenedKey))!.PositionMs);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch (IOException) { }
            }
        }
    }

    [Fact]
    public async Task ProfileDelete_CascadesUserData()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var ct = CancellationToken.None;
        var store = new MobileVodLibraryStore(temp.Database);
        var movieKey = new VodKey(sourceId, "movie:1").Value;
        await store.SetFavoriteAsync(profileId, VodKind.Movie, movieKey, favorite: true, ct);
        await store.SaveProgressAsync(new VodProgress(profileId, movieKey, 10, 100, 1), ct);
        await store.SetHiddenAsync(profileId, movieKey, hidden: true, ct);

        await using var connection = await temp.Database.OpenAsync();
        await using var delete = connection.Command("DELETE FROM profiles WHERE id = $id").Bind("$id", profileId);
        await delete.ExecuteNonQueryAsync(ct);

        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM favorites"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM playback_progress"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_vod_hidden"));
    }

    private static async Task<long> SeedAsync(MobileDatabase database)
    {
        var source = await new MobileCatalogSource(database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true));
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            database,
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            vodTitles:
            [
                new VodTitle(new VodKey(source.Id, "movie:1"), VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4"),
                new VodTitle(new VodKey(source.Id, "series:1"), VodKind.Series, "Show One", "Drama", ""),
            ],
            vodEpisodes:
            [
                new VodEpisode("e:1", new VodKey(source.Id, "series:1"), 1, 1, "Pilot", "http://x/e1.mp4"),
            ],
            ct: CancellationToken.None,
            pruneVod: false,
            preserveProviderConfig: true);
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
