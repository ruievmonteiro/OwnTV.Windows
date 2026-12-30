using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileStalkerCatalogImporterTests
{
    private const string PortalUrl = "http://portal/stalker_portal";

    [Fact]
    public async Task Live_Import_Repeated_Replace_RollbackRetry()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var portal = new FakePortal(PortalUrl,
        [
            new StalkerChannel("chan1", "news", "Notícias", "News", "/stalker_portal/misc/logos/news.png", false,
                "ffmpeg http://localhost/ch/chan1_"),
            new StalkerChannel("radio1", "radio1", "Rádio", "Radio", null, true,
                "ffmpeg http://localhost/ch/radio1_"),
            new StalkerChannel("chan3", "zulu", "Zulu", "News", null, false),
        ]);
        var importer = new MobileStalkerCatalogImporter(portal, temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);

        var first = await importer.ImportAsync(
            new StalkerImportRequest("Stalker"), profileIds: [profileId]);
        var sourceId = first.SourceId;

        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM sources WHERE id={sourceId} AND type='STALKER' AND url='{PortalUrl}'"));
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM profile_source WHERE sourceId={sourceId} AND profileId={profileId}"));
            Assert.Equal(3L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels WHERE remoteId LIKE 'news#%' AND epgChannelId='news' AND streamUrl='stalker:chan1' || char(10) || 'ffmpeg http://localhost/ch/chan1_'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels WHERE logoUrl='http://portal/stalker_portal/misc/logos/news.png'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_channel_extensions w JOIN channels c ON c.id=w.channelId WHERE c.epgChannelId='radio1' AND w.isRadio=1"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_channel_extensions WHERE sortKey='0000000000'"));
            Assert.Equal("Notícias,Rádio,Zulu", await ScalarStringAsync(connection, "SELECT group_concat(name, ',') FROM (SELECT name FROM channels ORDER BY sortOrder)"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'Zulu'"));
        }

        var ids1 = await ChannelIdsAsync(temp.Database);

        // Repeated import: ids + counts stable.
        await importer.ImportAsync(new StalkerImportRequest("Stalker"), profileIds: [profileId]);
        Assert.Equal(ids1, await ChannelIdsAsync(temp.Database));

        // Replace: removing chan1 from the portal removes only that channel.
        portal.Channels = portal.Channels.Where(c => c.Id != "chan1").ToArray();
        await importer.ImportAsync(new StalkerImportRequest("Stalker"));
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels"));
            Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels WHERE epgChannelId='news'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels WHERE epgChannelId='zulu'"));
        }

        // Injected promotion failure rolls back to the pre-import snapshot; retry then works.
        var snapshot = await SnapshotAsync(temp.Database);
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(
            new StalkerImportRequest("Stalker"),
            metadata: (conn, id, token) => throw new InvalidOperationException("injected Stalker live failure")));
        Assert.Equal(snapshot, await SnapshotAsync(temp.Database));
        await importer.ImportAsync(new StalkerImportRequest("Stalker"));
    }

    [Fact]
    public async Task Vod_Titles_EpisodesOnDemand_Repeated_SeriesOnly_EmptyKeepsLibrary_NoReplaceKeepsTitlesUnwritten()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var vodSource = new FakeVodSource(PortalUrl + "/c", Batch(
            Movie("m:1", "Film"), Series("s:42", "Show")));
        var importer = new MobileStalkerVodImporter(vodSource, temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var request = new VodImportRequest("Portal", VodKind.Movie, ReplaceExisting: true);

        var result = await importer.ImportAsync(request, CancellationToken.None, includeMovies: true, includeSeries: true, profileIds: [profileId]);
        Assert.Equal(2, result.Titles);
        var sourceId = await ScalarAsync(await temp.Database.OpenAsync(), "SELECT id FROM sources WHERE type='STALKER'");
        Assert.True(sourceId > 0);

        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM profile_source WHERE sourceId={sourceId} AND profileId={profileId}"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE remoteId='m:1' AND name='Film'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series WHERE remoteId='s:42' AND name='Show'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM categories WHERE mediaType='MOVIE' AND name='Movies'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM categories WHERE mediaType='SERIES' AND name='Series'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'Film'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series_fts WHERE series_fts MATCH 'Show'"));
        }

        var ids1 = await VodIdsAsync(temp.Database);

        // Episodes on demand (s: prefix): shared stills dropped, air date preserved, synced stamped.
        vodSource.Episodes =
        [
            Episode("e:42:1:1:fp1", 1, 1, "Pilot", "https://img/shared.jpg", "2024-02-29"),
            Episode("e:42:1:2:fp2", 1, 2, "Second", "https://img/shared.jpg", null),
        ];
        var episodes = await importer.ImportSeriesEpisodesAsync(sourceId, "s:42");
        Assert.Equal(2, episodes.Count);
        var dayMs = new DateTimeOffset(2024, 2, 29, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes"));
            Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE imageUrl IS NOT NULL")); // shared picture dropped
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM episodes WHERE remoteId='e:42:1:1:fp1' AND airDateMs={dayMs}"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM seasons WHERE seasonNumber=1"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series WHERE remoteId='s:42' AND episodesSyncedAt>0"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'Pilot'"));
        }

        var episodeIds1 = await EpisodeIdsAsync(temp.Database);

        // Re-sync episodes by raw portal id: rename survivor (id kept), stale row removed.
        vodSource.Episodes = [Episode("e:42:1:1:fp1", 1, 1, "Pilot renamed", "https://img/own.jpg", "2024-02-29")];
        await importer.ImportSeriesEpisodesAsync(sourceId, "42");
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE name='Pilot renamed' AND imageUrl='https://img/own.jpg'"));
        }
        Assert.Equal(episodeIds1.Pilot, (await EpisodeIdsAsync(temp.Database)).Pilot);

        // Titles-only re-sync never prunes stored episodes, and repeats keep title ids.
        await importer.ImportAsync(request);
        Assert.Equal(ids1, await VodIdsAsync(temp.Database));
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes"));
        }

        // Series-only sync does not touch movies.
        vodSource.Batch = Batch(Series("s:42", "Show"));
        await importer.ImportAsync(request, CancellationToken.None, includeMovies: false, includeSeries: true);
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE remoteId='m:1'"));
        }

        // Empty portal catalog keeps the existing library intact.
        vodSource.Batch = new VodCatalogBatch([], []);
        var empty = await importer.ImportAsync(request);
        Assert.Equal(0, empty.Titles);
        Assert.NotEmpty(empty.Warnings);
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes"));
        }
    }

    [Fact]
    public async Task Vod_NoReplace_ErrorsUnchanged_EnsuresSourceWithoutWritingTitles()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var vodSource = new FakeVodSource(PortalUrl, Batch(Movie("m:1", "Film")));
        var importer = new MobileStalkerVodImporter(vodSource, temp.Database);

        var result = await importer.ImportAsync(
            new VodImportRequest("Portal", VodKind.Movie, ReplaceExisting: false));

        Assert.Equal(1, result.Titles);
        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources WHERE type='STALKER'"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies"));
    }

    [Fact]
    public async Task LegacySplit_MergedDuringVodImport_AndRepair_PromotesLegacyOnlySource()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var canonical = await new MobileCatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", "stalker", PortalUrl, PortalUrl, PreserveProviderConfig: true));
        var legacyId = await SeedLegacySourceAsync(temp.Database, PortalUrl);
        await new MobileVodWriter(temp.Database).UpsertSourceAsync(
            legacyId, "Portal",
            [
                new VodTitle(new VodKey(legacyId, "m:1"), VodKind.Movie, "Old Film", "Movies", "stalkervod:old"),
                new VodTitle(new VodKey(legacyId, "m:legacy"), VodKind.Movie, "Legacy Only", "Movies", "stalkervod:legacy"),
            ],
            [],
            prune: false);

        var vodSource = new FakeVodSource(PortalUrl, Batch(Movie("m:1", "Film")));
        await new MobileStalkerVodImporter(vodSource, temp.Database)
            .ImportAsync(new VodImportRequest("Portal", VodKind.Movie, ReplaceExisting: true), CancellationToken.None, includeMovies: true, includeSeries: true);

        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources WHERE type='STALKER'"));
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM sources WHERE id={canonical.Id}"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE remoteId='m:1' AND name='Film'")); // canonical/provider wins
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM movies WHERE remoteId='m:legacy' AND sourceId={canonical.Id}")); // legacy-only retained
        }

        // Repair with only a legacy-kind source: promoted in place, rows intact.
        using var temp2 = await TempMobileDatabase.CreateAsync();
        var onlyLegacyId = await SeedLegacySourceAsync(temp2.Database, PortalUrl);
        await new MobileVodWriter(temp2.Database).UpsertSourceAsync(
            onlyLegacyId, "Portal",
            [new VodTitle(new VodKey(onlyLegacyId, "m:9"), VodKind.Movie, "Film", "Movies", "stalkervod:cmd")],
            [],
            prune: false);

        await MobileStalkerSources.RepairAsync(temp2.Database);

        await using var verify = await temp2.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM sources WHERE type='STALKER'"));
        Assert.Equal(1L, await ScalarAsync(verify, $"SELECT COUNT(*) FROM sources WHERE id={onlyLegacyId}"));
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM windows_source_extensions WHERE sourceId=" + onlyLegacyId + " AND originalKind IS NULL"));
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM movies WHERE remoteId='m:9' AND name='Film'"));
    }

    private static VodCatalogBatch Batch(params VodTitle[] titles) => new(titles, []);

    private static VodTitle Movie(string nativeId, string name) =>
        new(new VodKey(0, nativeId), VodKind.Movie, name, "Movies", "stalkervod:cmd");

    private static VodTitle Series(string nativeId, string name) =>
        new(new VodKey(0, nativeId), VodKind.Series, name, "Series", "stalkervod:cmd");

    private static VodEpisode Episode(string nativeId, int season, int number, string name, string? still, string? airDate) =>
        new(nativeId, new VodKey(0, "s:42"), season, number, name, "stalkervod:ep", still, AirDate: airDate);

    private static async Task<long> SeedLegacySourceAsync(MobileDatabase database, string portalUrl)
    {
        await using var connection = await database.OpenAsync();
        long id;
        await using (var insert = connection.Command("""
            INSERT INTO sources (name, type, url, createdAt, syncLive, syncMovies, syncSeries,
                hlsSupported, preferHls, livePrerollSecs, liveLatencyCustomSecs, maxConnections, maxConnectionsProbedAt)
            VALUES ('Portal VOD', 'STALKER', $url, 1, 1, 1, 1, 0, 0, -1, -1, 0, 0)
            RETURNING id
            """).Bind("$url", portalUrl))
        {
            id = Convert.ToInt64(await insert.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        await using var extension = connection.Command("""
            INSERT INTO windows_source_extensions (sourceId, originalKind) VALUES ($id, 'vod-stalker')
            """).Bind("$id", id);
        await extension.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES('P',0,0,0,1) RETURNING id");
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<Dictionary<string, long>> ChannelIdsAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        return new Dictionary<string, long>
        {
            ["source"] = await ScalarAsync(connection, "SELECT id FROM sources WHERE type='STALKER'"),
            ["news"] = await ScalarAsync(connection, "SELECT id FROM channels WHERE epgChannelId='news'"),
            ["radio"] = await ScalarAsync(connection, "SELECT id FROM channels WHERE epgChannelId='radio1'"),
            ["zulu"] = await ScalarAsync(connection, "SELECT id FROM channels WHERE epgChannelId='zulu'"),
        };
    }

    private static async Task<(long Movie, long Series)> VodIdsAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        return (
            await ScalarAsync(connection, "SELECT id FROM movies WHERE remoteId='m:1'"),
            await ScalarAsync(connection, "SELECT id FROM series WHERE remoteId='s:42'"));
    }

    private static async Task<(long Pilot, long Second)> EpisodeIdsAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        return (
            await ScalarAsync(connection, "SELECT id FROM episodes WHERE remoteId='e:42:1:1:fp1'"),
            await ScalarAsync(connection, "SELECT id FROM episodes WHERE remoteId='e:42:1:2:fp2'"));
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

    private sealed class FakePortal(string portalUrl, IReadOnlyList<StalkerChannel> channels)
        : IStalkerPortalSource
    {
        public string PortalUrl => portalUrl;

        public IReadOnlyList<StalkerChannel> Channels { get; set; } = channels;

        public Task<IReadOnlyList<StalkerChannel>> ListChannelsAsync(CancellationToken ct = default) =>
            Task.FromResult(Channels);

        public Task<string> ResolveStreamUrlAsync(string channelId, string cmd, CancellationToken ct = default) =>
            Task.FromResult("http://cdn/" + channelId);

        public void Dispose()
        {
        }
    }

    private sealed class FakeVodSource(string portalUrl, VodCatalogBatch batch) : IStalkerVodSource
    {
        public string PortalUrl => portalUrl;

        public VodCatalogBatch Batch { get; set; } = batch;

        public IReadOnlyList<VodEpisode> Episodes { get; set; } = [];

        public Task<VodCatalogBatch> ListAsync(VodKind kind, CancellationToken ct = default) =>
            Task.FromResult(Batch);

        public Task<VodCatalogBatch> ListAllAsync(
            CancellationToken ct = default,
            IProgress<PlaylistImportProgress>? progress = null) =>
            Task.FromResult(Batch);

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(string nativeId, CancellationToken ct = default) =>
            Task.FromResult(Episodes);

        public Task<string> ResolveStreamUrlAsync(string cmd, CancellationToken ct = default, bool isEpisode = false, int? episodeNumber = null, string? movieId = null) =>
            Task.FromResult("http://cdn/" + cmd);

        public void Dispose()
        {
        }
    }
}
