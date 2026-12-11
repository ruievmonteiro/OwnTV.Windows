using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileSeriesRepositoryTests
{
    [Fact]
    public async Task ApplyEpisodes_PreservesSurvivingIds_RemovesStale_UpdatesFts_MergesAirDate()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var seriesId = await SeedSeriesAsync(temp.Database);

        long keepId;
        long staleId;
        await using (var connection = await temp.Database.OpenAsync())
        {
            var ids = await SeriesDao.UpsertEpisodesAsync(connection, [
                new EpisodeEntity { SeriesId = seriesId, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot old", StreamUrl = "old", RemoteId = "keep", AirDateMs = 123 },
                new EpisodeEntity { SeriesId = seriesId, SeasonNumber = 1, EpisodeNumber = 2, Name = "Removed", StreamUrl = "removed", RemoteId = "remove" },
            ]);
            keepId = ids[0];
            staleId = ids[1];
        }

        await using (var connection = await temp.Database.OpenAsync())
        {
            await MobileTransactions.RunAsync(connection, (conn, token) => MobileSeriesRepository.ApplyEpisodesAsync(
                conn,
                seriesId,
                [
                    new EpisodeEntity { SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot new", StreamUrl = "new", RemoteId = "keep", ContainerExt = "mkv" },
                    new EpisodeEntity { SeasonNumber = 1, EpisodeNumber = 3, Name = "Pilot inserted", StreamUrl = "insert", RemoteId = "new", AirDateMs = 456, ImageUrl = "https://x/image.jpg" },
                ],
                atMs: 999,
                token));
        }

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var check = connection.Command("""
                SELECT id, name, remoteId, airDateMs, containerExt, imageUrl FROM episodes ORDER BY episodeNumber
                """);
            await using var reader = await check.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(keepId, reader.GetInt64(0));
            Assert.Equal("Pilot new", reader.GetString(1));
            Assert.Equal("keep", reader.GetString(2));
            Assert.Equal(123L, reader.GetInt64(3)); // incoming null keeps existing date
            Assert.Equal("mkv", reader.GetString(4));
            Assert.True(reader.IsDBNull(5)); // not accidentally set

            Assert.True(await reader.ReadAsync());
            Assert.NotEqual(keepId, reader.GetInt64(0));
            Assert.Equal("Pilot inserted", reader.GetString(1));
            Assert.Equal("new", reader.GetString(2));
            Assert.Equal(456L, reader.GetInt64(3));
            Assert.Equal("https://x/image.jpg", reader.GetString(5));
            Assert.False(await reader.ReadAsync());
        }

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var stale = connection.Command("SELECT COUNT(*) FROM episodes WHERE id = $id").Bind("$id", staleId);
            Assert.Equal(0L, Convert.ToInt64(await stale.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
            await using var fts = connection.Command("SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'removed'");
            Assert.Equal(0L, Convert.ToInt64(await fts.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
            await using var synced = connection.Command("SELECT episodesSyncedAt FROM series WHERE id = $id").Bind("$id", seriesId);
            Assert.Equal(999L, Convert.ToInt64(await synced.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task WriteM3uEpisodes_CreatesSeasonsAndLinksEpisodes_WithExtras_AndEpisodeStills()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var seriesId = await SeedSeriesAsync(temp.Database);
        var shared = "https://cdn.test/shared.jpg";
        var showPoster = "https://cdn.test/show.jpg";
        var unique = "https://cdn.test/unique.jpg";

        await using var connection = await temp.Database.OpenAsync();
        await MobileTransactions.RunAsync(connection, (conn, token) => MobileSeriesRepository.WriteM3uEpisodesAsync(
            conn,
            seriesId,
            [
                new EpisodeEntity { SeasonNumber = 1, EpisodeNumber = 1, Name = "S1E1", StreamUrl = "a", ImageUrl = shared, HttpHeaders = "X:1", DrmConfig = "drm", ManifestType = "hls" },
                new EpisodeEntity { SeasonNumber = 1, EpisodeNumber = 2, Name = "S1E2", StreamUrl = "b", ImageUrl = shared },
                new EpisodeEntity { SeasonNumber = 2, EpisodeNumber = 1, Name = "S2E1", StreamUrl = "c", ImageUrl = showPoster },
                new EpisodeEntity { SeasonNumber = 2, EpisodeNumber = 2, Name = "S2E2", StreamUrl = "d", ImageUrl = unique },
            ],
            new HashSet<string>(StringComparer.Ordinal) { showPoster },
            token));

        await using var check = connection.Command("""
            SELECT seasonNumber, episodeNumber, seasonId, remoteId, httpHeaders, drmConfig, manifestType, imageUrl
            FROM episodes ORDER BY seasonNumber, episodeNumber
            """);
        await using var reader = await check.ExecuteReaderAsync();
        var seasons = new List<(int Number, int Episode, long? SeasonId, string? RemoteId, string? Headers, string? Drm, string? Manifest, string? Image)>();
        while (await reader.ReadAsync())
        {
            seasons.Add((
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        Assert.Equal(4, seasons.Count);
        Assert.NotNull(seasons[0].SeasonId); // season created + linked
        Assert.Null(seasons[0].Image); // shared image removed
        Assert.Equal("X:1", seasons[0].Headers);
        Assert.Equal("drm", seasons[0].Drm);
        Assert.Equal("hls", seasons[0].Manifest);
        Assert.Null(seasons[1].Image);
        Assert.Null(seasons[2].Image); // show art removed
        Assert.Equal(unique, seasons[3].Image);

        await using var seasonCount = connection.Command("SELECT COUNT(*) FROM seasons WHERE seriesId = $id").Bind("$id", seriesId);
        Assert.Equal(2L, Convert.ToInt64(await seasonCount.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task<long> SeedSeriesAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var source = connection.Command("""
            INSERT INTO sources (`name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`, `hlsSupported`, `preferHls`,
                `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`, `maxConnectionsProbedAt`, `createdAt`)
            VALUES ('Playlist', 'M3U', 'http://example.test/list.m3u', 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
            RETURNING id
            """);
        var sourceId = Convert.ToInt64(await source.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);

        await using var series = connection.Command("""
            INSERT INTO series (`sourceId`, `name`, `sortOrder`, `contentHash`, `canonicalTitle`, `titleSignature`, `nameKey`, `remoteId`)
            VALUES ($sourceId, 'Show', 0, 0, '', '', 'show', 'series-1')
            RETURNING id
            """).Bind("$sourceId", sourceId);
        return Convert.ToInt64(await series.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
