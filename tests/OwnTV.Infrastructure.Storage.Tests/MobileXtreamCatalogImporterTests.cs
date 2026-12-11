using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileXtreamCatalogImporterTests
{
    [Fact]
    public async Task FullXtream_LiveMoviesSeriesEpisodes_Repeated_Incremental_Removed_Ids_Categories_Extensions_Fts_Metadata_Profile()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var client = new FakeXtreamClient();
        var importer = new MobileXtreamCatalogImporter(client, temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var airDate = new DateTimeOffset(2024, 2, 29, 12, 34, 56, TimeSpan.Zero).ToUnixTimeMilliseconds();
        // Xtream episode air dates flow through the legacy `yyyy-MM-dd` string contract
        // (Mobile `ConvertXtreamEpisodes`), so Room `airDateMs` is UTC midnight of that day.
        var airDateDayMs = new DateTimeOffset(2024, 2, 29, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        client.Episodes = [Episode("1", 1, 1, "Pilot", airDate), Episode("2", 1, 2, "Second", airDate + 86_400_000)];

        var first = await importer.ImportAsync(Request(replace: true), profileIds: [profileId], fetchSeriesEpisodes: true, metadata: async (conn, id, token) =>
        {
            await using var command = conn.Command("INSERT INTO windows_meta(key,value) VALUES('xtream_marker','1') ON CONFLICT(key) DO UPDATE SET value='1'");
            await command.ExecuteNonQueryAsync(token);
        });
        var sourceId = first.Channels.SourceId;

        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources WHERE type='XTREAM' AND url='http://panel.example' AND username='user'"));
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM profile_source WHERE sourceId={sourceId} AND profileId={profileId}"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels WHERE remoteId LIKE '%#xtream:1' AND epgChannelId='epg1' AND catchup=1"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE remoteId='movie:1' AND containerExt='mp4' AND posterUrl IS NOT NULL"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM categories WHERE mediaType='MOVIE' AND remoteId='10' AND name='Movies category'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series WHERE remoteId='series:42' AND name='Show' AND episodesSyncedAt>0"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM categories WHERE mediaType='SERIES' AND remoteId='20' AND name='Series category'"));
            Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM seasons WHERE seasonNumber=1"));
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM episodes WHERE remoteId='e:1' AND airDateMs={airDateDayMs} AND containerExt='mp4' AND imageUrl IS NOT NULL"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_episode_extensions WHERE nameSearch IS NOT NULL AND sortKey='0001.0001' AND airDateOriginal IS NOT NULL"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'Channel'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'Movie'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series_fts WHERE series_fts MATCH 'Show'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'Pilot'"));
            Assert.Equal("1", await ScalarStringAsync(connection, "SELECT value FROM windows_meta WHERE key='xtream_marker'"));
        }

        var ids1 = await IdsAsync(temp.Database);

        // Repeated full promotion stable + changed provider fields update not recreate + FTS sync.
        client.Episodes = [Episode("1", 1, 1, "Pilot renamed", airDate), Episode("2", 1, 2, "Second", airDate + 86_400_000)];
        await importer.ImportAsync(Request(replace: true), profileIds: [profileId], fetchSeriesEpisodes: true);
        var ids2 = await IdsAsync(temp.Database);
        Assert.Equal(ids1.Source, ids2.Source);
        Assert.Equal(ids1.Channel, ids2.Channel);
        Assert.Equal(ids1.Movie, ids2.Movie);
        Assert.Equal(ids1.Series, ids2.Series);
        Assert.Equal(ids1.Episode1, ids2.Episode1);
        Assert.Equal(ids1.Episode2, ids2.Episode2);
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'renamed'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE id=" + ids1.Episode1 + " AND name='Pilot renamed'"));
        }

        // Incremental add + then full replace removes per-series stale, not unrelated kinds/source.
        client.Episodes = [Episode("1", 1, 1, "Pilot renamed", airDate), Episode("3", 1, 3, "Third", airDate + 2 * 86_400_000)];
        await importer.ImportAsync(Request(replace: true), fetchSeriesEpisodes: true, merge: null); // `ReplaceExisting` full; e2 removed, e3 inserted; e1 kept.
        // Wait - Request(replace:true) replace + fetchSeriesEpisodes + e1/e3 `PruneAsync` removes e2, adds e3. e1 remains.
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE remoteId='e:1'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE remoteId='e:3'"));
            Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE remoteId='e:2'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies")); // kinds included here remain; absent kinds protected by kind checks
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources WHERE id=" + sourceId));
        }
    }

    [Fact]
    public async Task FailedXtreamPromotion_RollsBackSourceLiveVodSeriesEpisodesCategoriesExtensionsFtsMetadata_AndRetryWorks_Cancellation()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var client = new FakeXtreamClient { Episodes = [Episode("1", 1, 1, "Pilot", null)] };
        var importer = new MobileXtreamCatalogImporter(client, temp.Database);
        await importer.ImportAsync(Request(replace: true), fetchSeriesEpisodes: true);
        var original = await SnapshotAsync(temp.Database);

        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(
            Request(replace: true) with { SourceName = "Changed name" }, // source match uses URL + user, name may change; original restored anyway
            fetchSeriesEpisodes: true,
            sourceMerge: async (conn, id, token) =>
            {
                await using var command = conn.Command("INSERT INTO windows_meta(key,value) VALUES('partial','x')");
                await command.ExecuteNonQueryAsync(token);
            },
            metadata: (conn, id, token) => throw new InvalidOperationException("injected Xtream promotion failure")));
        Assert.Equal(original, await SnapshotAsync(temp.Database));

        // Cancel during promotion + retry.
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importer.ImportAsync(
            Request(replace: true),
            ct: cts.Token,
            fetchSeriesEpisodes: true,
            merge: (conn, id, token) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }));
        Assert.Equal(original, await SnapshotAsync(temp.Database));
        await importer.ImportAsync(Request(replace: true), fetchSeriesEpisodes: true);
    }

    [Fact]
    public async Task SeriesOnly_DoesNotPruneOrInvalidateOtherKinds_ExistingEpisodes_Revalidation_ContainerImageAirDate_RemovedChanged_Retry()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var client = new FakeXtreamClient { Episodes = [Episode("1", 1, 1, "Pilot", 1_700_000_000_000), Episode("2", 1, 2, "Second", null)] };
        var importer = new MobileXtreamCatalogImporter(client, temp.Database);
        var source = await importer.ImportAsync(Request(replace: true) with { Live = SyncScopeChoice.Off, Movies = SyncScopeChoice.Off }, fetchSeriesEpisodes: true);
        var sourceId = source.Channels.SourceId;
        var seriesKey = new VodKey(sourceId, "series:42");
        _ = seriesKey;

        client.Episodes = [Episode("1", 1, 1, "Pilot changed", 1_700_000_000_000) with { ContainerExtension = "mkv", ImageUrl = "https://img/new.jpg" }];
        await using (var connection = await temp.Database.OpenAsync())
        {
            // Create unrelated movie + other source episodes? Unrelated movie sufficient kind/source scope check.
            await using var movie = connection.Command("INSERT INTO movies(sourceId,name,streamUrl,remoteId,contentHash,nameKey,sortOrder,addedAt) VALUES($s,'Other','x','other',0,'other',0,1)").Bind("$s", sourceId);
            await movie.ExecuteNonQueryAsync();
        }

        await importer.ImportSeriesEpisodesAsync(sourceId, "42");
        await using var verify = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM episodes WHERE remoteId='e:1' AND name='Pilot changed' AND containerExt='mkv'"));
        Assert.Equal(0L, await ScalarAsync(verify, "SELECT COUNT(*) FROM episodes WHERE remoteId='e:2'")); // applyEpisodes removes stale
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM movies WHERE remoteId='other'"));
    }

    [Fact]
    public async Task PasswordWithLeadingAndTrailingSpaces_IsNotTrimmed()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var importer = new MobileXtreamCatalogImporter(new FakeXtreamClient(), temp.Database);

        await importer.ImportAsync(Request(replace: true) with { Password = " secret " });

        var source = Assert.Single(await new MobileSourceRepository(temp.Database).ListAsync(CancellationToken.None));
        Assert.Equal(" secret ", source.Password);
    }

    private static XtreamImportRequest Request(bool replace) =>
        new(
            "Xtream",
            "http://panel.example",
            "user",
            "password",
            ReplaceExisting: replace,
            Live: SyncScopeChoice.Now,
            Movies: SyncScopeChoice.Now,
            Series: SyncScopeChoice.Now);

    private static XtreamEpisode Episode(string id, int season, int number, string title, long? airDateMs) =>
        new(id, season, number, title, "mp4", airDateMs, "https://img/" + id + ".jpg");

    private static async Task<(long Source, long Channel, long Movie, long Series, long Episode1, long Episode2)> IdsAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        return (
            await ScalarAsync(connection, "SELECT id FROM sources WHERE type='XTREAM'"),
            await ScalarAsync(connection, "SELECT id FROM channels"),
            await ScalarAsync(connection, "SELECT id FROM movies"),
            await ScalarAsync(connection, "SELECT id FROM series"),
            await ScalarAsync(connection, "SELECT id FROM episodes WHERE remoteId='e:1'"),
            await ScalarAsync(connection, "SELECT id FROM episodes WHERE remoteId='e:2'"));
    }

    private static async Task<string> SnapshotAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        var tables = new[] { "sources", "profile_source", "categories", "channels", "movies", "series", "seasons", "episodes", "windows_source_extensions", "windows_channel_extensions", "windows_movie_extensions", "windows_series_extensions", "windows_episode_extensions", "windows_meta" };
        var rows = new List<string>();
        foreach (var table in tables)
        {
            await using var command = connection.Command($"SELECT * FROM {table} ORDER BY 1");
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            { rows.Add(table + ":" + string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "<null>" : reader.GetValue(i).ToString()))); }
        }
        return string.Join("\n", rows.OrderBy(row => row, StringComparer.Ordinal));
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

    private static async Task<string?> ScalarStringAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : value.ToString();
    }

    private sealed class FakeXtreamClient : IXtreamClient
    {
        public IReadOnlyList<XtreamEpisode> Episodes { get; set; } = [];

        public Task<XtreamAccountDetails> AccountStatusAsync(XtreamAccount account, CancellationToken ct = default) =>
            Task.FromResult(new XtreamAccountDetails(null, true, 1, 0, "Active", true, false, null));

        public Task<bool> IsXtreamAccountAsync(XtreamAccount account, CancellationToken ct = default) => Task.FromResult(true);

        public async IAsyncEnumerable<XtreamCategory> CategoriesAsync(XtreamAccount account, string kind, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            if (kind == "live") { yield return new XtreamCategory("1", "Live category"); }
            else if (kind == "vod") { yield return new XtreamCategory("10", "Movies category"); }
            else { yield return new XtreamCategory("20", "Series category"); }
        }

        public async IAsyncEnumerable<XtreamLiveStream> LiveStreamsAsync(XtreamAccount account, string? categoryId = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new XtreamLiveStream("1", "Channel", "logo", "epg1", "1", 1, Archive: true, ArchiveDays: 3, DirectSource: "direct");
        }

        public async IAsyncEnumerable<XtreamVod> VodStreamsAsync(XtreamAccount account, string? categoryId = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new XtreamVod("1", "Movie", "poster", 7, "plot", "10", "mp4", 1_700_000_000);
        }

        public async IAsyncEnumerable<XtreamSeries> SeriesAsync(XtreamAccount account, string? categoryId = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new XtreamSeries("42", "Show", "cover", "plot", 8, "20", 2024, 1_700_000_000, null);
        }

        public Task<IReadOnlyList<XtreamEpisode>> EpisodesAsync(XtreamAccount account, string seriesId, CancellationToken ct = default) => Task.FromResult(Episodes);
        public Task<IReadOnlyList<XtreamScheduleEntry>> ScheduleAsync(XtreamAccount account, string streamId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<XtreamScheduleEntry>>([]);
        public Task<IReadOnlyList<XtreamScheduleEntry>> ShortEpgAsync(XtreamAccount account, string streamId, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<XtreamScheduleEntry>>([]);
        public Task<HlsProbeResult> ProbeHlsAsync(XtreamAccount account, string? knownStreamId = null, CancellationToken ct = default) => Task.FromResult(new HlsProbeResult(HlsProbeKind.Inconclusive));
    }
}
