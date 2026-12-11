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

    [Fact]
    public async Task Downloads_CompletedReaddReplacesRow_SourceDeleteKeepsRowAndFile_DeleteKeepsFile()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var store = new MobileVodDownloadStore(temp.Database);
        var ct = CancellationToken.None;
        var itemKey = new VodKey(sourceId, "movie:1").Value;
        var filePath = Path.Combine(Path.GetTempPath(), "owntv-tests", Guid.NewGuid().ToString("N") + ".mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllTextAsync(filePath, "bytes");
        try
        {
            var completed = await store.AddAsync(new VodDownload(
                0, itemKey, "Alpha Movie", "http://x/a.mp4", filePath, VodDownloadState.Completed,
                BytesDone: 100, BytesTotal: 100, AddedAtMs: 1, Provider: "Panel"), ct);

            // Re-adding a completed download replaces the (profile,type,item) row + extension.
            var readded = await store.AddAsync(new VodDownload(
                0, itemKey, "Alpha Movie", "http://x/a.mp4", filePath, VodDownloadState.Queued,
                Provider: "Other"), ct);
            Assert.NotEqual(completed.Id, readded.Id);
            var single = Assert.Single(await store.ListAsync(ct));
            Assert.Equal(readded.Id, single.Id);
            Assert.Equal("Other", single.Provider);
            Assert.Equal(VodDownloadState.Queued, single.State);

            // Deleting the catalog source keeps the download row, extension and local file.
            await new MobileCatalogWriter(temp.Database).DeleteSourceAsync(sourceId, ct);
            Assert.Single(await store.ListAsync(ct));
            Assert.True(File.Exists(filePath));

            // Deleting the download row never deletes the local file.
            await store.DeleteAsync(readded.Id, ct);
            Assert.Empty(await store.ListAsync(ct));
            Assert.True(File.Exists(filePath));
            _ = profileId;
        }
        finally
        {
            try { File.Delete(filePath); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Downloads_RestartDuringTransfer_PersistsRunningState_ProfileDeleteCascadesRowButKeepsFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave3dl.db");
        var filePath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".mp4");
        await File.WriteAllTextAsync(filePath, "partial");
        try
        {
            long profileId;
            long downloadId;
            string itemKey;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                var sourceId = await SeedAsync(database);
                profileId = await SeedProfileAsync(database);
                itemKey = new VodKey(sourceId, "movie:1").Value;
                var store = new MobileVodDownloadStore(database);
                var added = await store.AddAsync(new VodDownload(
                    0, itemKey, "Alpha Movie", "http://x/a.mp4", filePath, VodDownloadState.Downloading,
                    BytesDone: 40, BytesTotal: 100), CancellationToken.None);
                downloadId = added.Id;
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();
            var reopenedStore = new MobileVodDownloadStore(reopened);
            var persisted = await reopenedStore.GetAsync(downloadId);
            Assert.Equal(VodDownloadState.Downloading, persisted!.State); // service re-queues on start
            Assert.Equal(40, persisted.BytesDone);

            await using var connection = await reopened.OpenAsync();
            await using var deleteProfile = connection.Command("DELETE FROM profiles WHERE id = $id").Bind("$id", profileId);
            await deleteProfile.ExecuteNonQueryAsync();
            Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM downloads"));
            Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_download_extensions"));
            Assert.True(File.Exists(filePath)); // DB cascades never touch local files
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch (IOException) { }
            }

            try { File.Delete(filePath); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task EpisodeProgress_SameRemoteIdAcrossSeriesAndSources_ResolvesCorrectly()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await SeedProfileAsync(temp.Database);
        var store = new MobileVodLibraryStore(temp.Database);
        var ct = CancellationToken.None;

        // Source A: series:1 and series:2, both with episode remoteId "e:1".
        var sourceA = await SeedTwoSeriesAsync(temp.Database, "https://a.test/list.m3u");
        // Source B: series:1 with episode "e:1" (same remote ids, different source).
        var sourceB = await SeedTwoSeriesAsync(temp.Database, "https://b.test/list.m3u", onlyFirstSeries: true);

        var keyA1 = new VodKey(sourceA, "series:1").Value + ":e:1";
        var keyA2 = new VodKey(sourceA, "series:2").Value + ":e:1";
        var keyB1 = new VodKey(sourceB, "series:1").Value + ":e:1";
        await store.SaveProgressAsync(new VodProgress(profileId, keyA1, 111, 1000, 1), ct);
        await store.SaveProgressAsync(new VodProgress(profileId, keyA2, 222, 1000, 1), ct);
        await store.SaveProgressAsync(new VodProgress(profileId, keyB1, 333, 1000, 1), ct);

        Assert.Equal(111, (await store.GetProgressAsync(profileId, keyA1, ct))!.PositionMs);
        Assert.Equal(222, (await store.GetProgressAsync(profileId, keyA2, ct))!.PositionMs);
        Assert.Equal(333, (await store.GetProgressAsync(profileId, keyB1, ct))!.PositionMs);
        var listed = await store.ListProgressAsync(profileId, ct);
        Assert.Equal(3, listed.Count);
        Assert.Equal(111, listed[keyA1].PositionMs);
        Assert.Equal(222, listed[keyA2].PositionMs);
        Assert.Equal(333, listed[keyB1].PositionMs);
    }

    [Fact]
    public async Task EpisodeProgress_IncrementalReimportPreserves_RemovedRecreatedEpisodeOrphansThenPurges()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var store = new MobileVodLibraryStore(temp.Database);
        var ct = CancellationToken.None;
        var episodeKey = new VodKey(sourceId, "series:1").Value + ":e:1";
        await store.SaveProgressAsync(new VodProgress(profileId, episodeKey, 4242, 9000, 1), ct);
        var writer = new MobileVodWriter(temp.Database);

        // Incremental reimport: episode 1 updated (same remoteId), episode 2 added — row id preserved.
        await writer.UpsertEpisodesAsync(sourceId,
        [
            new VodEpisode("e:1", new VodKey(sourceId, "series:1"), 1, 1, "Pilot Renamed", "http://x/e1.mp4"),
            new VodEpisode("e:2", new VodKey(sourceId, "series:1"), 1, 2, "Second", "http://x/e2.mp4"),
        ], ct);
        Assert.Equal(4242, (await store.GetProgressAsync(profileId, episodeKey, ct))!.PositionMs);

        // Removed + recreated with the same remoteId gets a new row id: old progress is orphaned
        // (Room id-based semantics) and invisible to reads. Mobile's global purgeOrphans
        // deliberately excludes EPISODE rows; snapshot purge is the episode cleanup path.
        long oldEpisodeId;
        await using (var connection = await temp.Database.OpenAsync())
        {
            oldEpisodeId = await ScalarAsync(connection, "SELECT id FROM episodes WHERE remoteId = 'e:1'");
            await using var delete = connection.Command("DELETE FROM episodes WHERE remoteId = 'e:1'");
            await delete.ExecuteNonQueryAsync(ct);
        }
        await writer.UpsertEpisodesAsync(sourceId,
        [
            new VodEpisode("e:1", new VodKey(sourceId, "series:1"), 1, 1, "Pilot New", "http://x/e1new.mp4"),
        ], ct);
        Assert.Null(await store.GetProgressAsync(profileId, episodeKey, ct));
        Assert.DoesNotContain(episodeKey, (await store.ListProgressAsync(profileId, ct)).Keys);

        await using (var connection = await temp.Database.OpenAsync())
        {
            await MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                await ProgressDao.PurgeOrphansAsync(conn, token);
            }, ct);
            Assert.Equal(1L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM playback_progress WHERE profileId = " + profileId)); // episode rows excluded from global purge

            await MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                await ProgressDao.PurgeSnapshotOrphanAsync(conn, profileId, MediaType.Episode, oldEpisodeId, token);
            }, ct);
            Assert.Equal(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM playback_progress WHERE profileId = " + profileId));
        }
    }

    [Fact]
    public async Task Metadata_SaveResolvesCatalogTitle_WhenTitleAvailable()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var store = new MobileVodLibraryStore(temp.Database);
        var ct = CancellationToken.None;
        var itemKey = new VodKey(sourceId, "movie:1").Value;

        await store.SaveMetadataAsync(new VodMetadata(itemKey, TmdbId: "101", Rating: 8.0, FetchedAtMs: 42), ct);

        await using var connection = await temp.Database.OpenAsync();
        var title = await ScalarStringAsync(connection, "SELECT title FROM metadata_cache WHERE `key` = $k", itemKey);
        Assert.Equal("Alpha Movie", title);
    }

    private static async Task<long> SeedTwoSeriesAsync(MobileDatabase database, string url, bool onlyFirstSeries = false)
    {
        var descriptor = new CatalogSourceDescriptor("P", "m3u", url, url, PreserveProviderConfig: true);
        var source = await new MobileCatalogSource(database).EnsureSourceAsync(descriptor);
        var titles = new List<VodTitle>
        {
            new(new VodKey(source.Id, "series:1"), VodKind.Series, "Show One", "Drama", ""),
        };
        if (!onlyFirstSeries)
        {
            titles.Add(new VodTitle(new VodKey(source.Id, "series:2"), VodKind.Series, "Show Two", "Drama", ""));
        }

        var episodes = new List<VodEpisode>
        {
            new("e:1", new VodKey(source.Id, "series:1"), 1, 1, "Pilot", "http://x/e1.mp4"),
        };
        if (!onlyFirstSeries)
        {
            episodes.Add(new VodEpisode("e:1", new VodKey(source.Id, "series:2"), 1, 1, "Pilot", "http://x/e1.mp4"));
        }

        await new MobileVodWriter(database).UpsertSourceAsync(
            source.Id, "P", titles, episodes, CancellationToken.None, prune: false);
        return source.Id;
    }

    private static async Task<string?> ScalarStringAsync(SqliteConnection connection, string sql, string bindValue)
    {
        await using var command = connection.Command(sql).Bind("$k", bindValue);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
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
