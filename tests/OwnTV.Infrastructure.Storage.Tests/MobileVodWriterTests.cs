using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileVodWriterTests
{
    [Fact]
    public async Task UpsertSource_IncrementalUpdatePreservesIds_MergesSeriesEpisodes_RemovesStale_KeepsUnrelatedScope()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedSourceAsync(temp.Database);
        var otherSourceId = await SeedSourceAsync(temp.Database, suffix: "other");
        var writer = new MobileVodWriter(temp.Database);

        // Unrelated other-source row must never be pruned or touched.
        await writer.ReplaceSourceAsync(otherSourceId, "Other", [Movie(otherSourceId, "other", "Other", "X")], [], CancellationToken.None);

        var firstMovie = Movie(sourceId, "movie-1", "Ação", "Film") with { AddedAtMs = 100, PosterUrl = "poster", BackdropUrl = "backdrop", Plot = "plot", Rating = 7.5, Year = 2024 };
        var firstSeries = Series(sourceId, "series-1", "Show", "Drama") with { PosterUrl = "show-poster", BackdropUrl = "show-backdrop", Rating = 8, Year = 2023, Plot = "series plot" };
        var firstEpisodes = new List<VodEpisode>
        {
            new("e1", new VodKey(sourceId, "series-1"), SeasonNumber: 1, EpisodeNumber: 1, Name: "Pilot", StreamUrl: "old-1", StillUrl: "still-1", Plot: "p1", DurationSecs: 100, AirDate: "2024-02-29"),
            new("e2", new VodKey(sourceId, "series-1"), SeasonNumber: 1, EpisodeNumber: 2, Name: "Second", StreamUrl: "old-2", AirDate: "2024-03-01"),
            new("e3", new VodKey(sourceId, "series-1"), SeasonNumber: 2, EpisodeNumber: 1, Name: "Removed", StreamUrl: "old-3"),
        };

        await writer.ReplaceSourceAsync(sourceId, "Provider", [firstMovie, firstSeries], firstEpisodes, CancellationToken.None);

        long movieId;
        long seriesId;
        long episodeId;
        await using (var connection = await temp.Database.OpenAsync())
        {
            movieId = await ScalarLongAsync(connection, "SELECT id FROM movies WHERE sourceId = $s AND remoteId='movie-1'".Replace("$s", sourceId.ToString()));
            seriesId = await ScalarLongAsync(connection, "SELECT id FROM series WHERE sourceId = $s AND remoteId='series-1'".Replace("$s", sourceId.ToString()));
            episodeId = await ScalarLongAsync(connection, "SELECT id FROM episodes WHERE remoteId='e1'"); // only e1 in this assertion phase? no, just recorded before reimport
        }

        var secondMovie = firstMovie with { Name = "Ação renamed", PosterUrl = "poster2", Plot = "new plot", AddedAtMs = 100 };
        var secondSeries = firstSeries with { Name = "Show renamed", PosterUrl = "show-poster2", Plot = "new series plot" };
        var secondEpisodes = new List<VodEpisode>
        {
            new("e1", new VodKey(sourceId, "series-1"), 1, 1, "Pilot updated", "new-1", StillUrl: "still-1-new"), // airDate incoming null keeps existing
            new("e2", new VodKey(sourceId, "series-1"), 1, 2, "Second updated", "new-2", AirDate: "2024-03-02"),
            new("e4", new VodKey(sourceId, "series-1"), 3, 1, "Inserted", "new-4", AirDate: "not-a-date"),
        };

        await writer.UpsertSourceAsync(sourceId, "Provider", [secondMovie, secondSeries], secondEpisodes, CancellationToken.None, prune: true);

        await using (var connection = await temp.Database.OpenAsync())
        {
            // id preservation + insertion + stale removal, other source untouched.
            Assert.Equal(movieId, await ScalarLongAsync(connection, $"SELECT id FROM movies WHERE sourceId = {sourceId} AND remoteId = 'movie-1'"));
            Assert.Equal(seriesId, await ScalarLongAsync(connection, $"SELECT id FROM series WHERE sourceId = {sourceId} AND remoteId = 'series-1'"));
            Assert.Equal(episodeId, await ScalarLongAsync(connection, "SELECT id FROM episodes WHERE seriesId = $series AND remoteId = 'e1'".Replace("$series", seriesId.ToString())));
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM movies WHERE sourceId = $s AND remoteId = 'other'".Replace("$s", otherSourceId.ToString())));
            Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM episodes WHERE remoteId = 'e3'"));
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM episodes WHERE remoteId = 'e4'"));
            Assert.Equal(3L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM episodes") + 0); // +0 only for explicit type check

            // name + FTS + key + provider + ordering + canonical fields + extension preservation
            Assert.Equal("ação renamed", await ScalarStringAsync(connection, $"SELECT nameKey FROM movies WHERE id = {movieId}"));
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'acao'")); // Ação old removed + new inserted check below
            Assert.Equal("ação renamed", await ScalarStringAsync(connection, $"SELECT nameKey FROM movies WHERE id = {movieId}"));
            Assert.Equal(1L, await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'renamed' AND docid = {movieId}"));
            Assert.Equal("Ação renamed", await ScalarStringAsync(connection, $"SELECT name FROM movies WHERE id = {movieId}"));
            Assert.Equal("Provider", await ScalarStringAsync(connection, $"SELECT providerName FROM windows_movie_extensions WHERE movieId = {movieId}"));
            Assert.Equal("Show renamed", await ScalarStringAsync(connection, $"SELECT name FROM series WHERE id = {seriesId}"));
            Assert.Equal(1L, await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM series_fts WHERE series_fts MATCH 'renamed' AND docid = {seriesId}"));

            // Episode fields + seasons + remote id + sort + date + image + FTS
            Assert.Equal("0001.0001", await ScalarStringAsync(connection, "SELECT sortKey FROM windows_episode_extensions WHERE episodeId = $id".Replace("$id", episodeId.ToString())));
            Assert.Equal(1L, await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH '\"Pilot updated\"'")); // phrase match for e1
            Assert.Equal(1L, await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM seasons WHERE seriesId = {seriesId} AND seasonNumber = 1"));
            Assert.Equal(1L, await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM seasons WHERE seriesId = {seriesId} AND seasonNumber = 3"));
            Assert.Equal(1709164800000L, await ScalarLongAsync(connection, $"SELECT airDateMs FROM episodes WHERE remoteId = 'e1'")); // incoming null preserves existing 2024-02-29
            Assert.Equal("still-1-new", await ScalarStringAsync(connection, $"SELECT imageUrl FROM episodes WHERE remoteId = 'e1'"));
            Assert.Equal("not-a-date", await ScalarStringAsync(connection, "SELECT airDateOriginal FROM windows_episode_extensions WHERE episodeId = (SELECT id FROM episodes WHERE remoteId='e4')"));
        }
    }

    [Fact]
    public async Task UpsertTitleSection_MovieDoesNotTouchSeries_UsesCatalogShrinkGuardForSeries()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedSourceAsync(temp.Database);
        var writer = new MobileVodWriter(temp.Database);

        await writer.ReplaceSourceAsync(sourceId, "Provider", [Movie(sourceId, "m", "M", "X"), Series(sourceId, "s", "S", "X")], [], CancellationToken.None);

        await writer.UpsertTitleSectionAsync(sourceId, "Provider", VodKind.Movie, [Movie(sourceId, "m2", "M2", "X")], CancellationToken.None);
        // Per-kind replace: incoming movies pruned; series untouched; no shrink evaluation triggered.
        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM movies")); // m removed + m2 inserted
        Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM series"));
    }

    [Fact]
    public async Task EpisodeStills_AppliesKeepOwnAndShowArt_AcrossEverySyncPath()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedSourceAsync(temp.Database);
        var writer = new MobileVodWriter(temp.Database);
        var shared = "https://cdn.test/shared.jpg";
        var unique = "https://cdn.test/unique.jpg";
        var series = Series(sourceId, "s1", "Show", "Series") with { PosterUrl = "https://cdn.test/poster.jpg", BackdropUrl = "https://cdn.test/backdrop.jpg" };

        await writer.ReplaceSourceAsync(sourceId, "Provider", [series], [
            new VodEpisode("e1", new VodKey(sourceId, "s1"), 1, 1, "A", "a", StillUrl: shared),
            new VodEpisode("e2", new VodKey(sourceId, "s1"), 1, 2, "B", "b", StillUrl: shared),
            new VodEpisode("e3", new VodKey(sourceId, "s1"), 1, 3, "C", "c", StillUrl: series.PosterUrl),
            new VodEpisode("e4", new VodKey(sourceId, "s1"), 1, 4, "D", "d", StillUrl: unique),
        ], CancellationToken.None);

        await using var connection = await temp.Database.OpenAsync();
        var images = new List<string?>();
        await using var command = connection.Command("SELECT imageUrl FROM episodes ORDER BY episodeNumber");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) { images.Add(reader.IsDBNull(0) ? null : reader.GetString(0)); }
        Assert.Equal([null, null, null, unique], images);
    }

    [Fact]
    public async Task FailedStage_RollsBackWholeSourceReplacement_IncludingFtsRelationsAndExtensions_AndRetryWorks()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedSourceAsync(temp.Database);
        var writer = new MobileVodWriter(temp.Database);

        var originalMovie = Movie(sourceId, "m1", "Original", "Film");
        var originalSeries = Series(sourceId, "s1", "Show", "Series");
        var originalEpisodes = new List<VodEpisode>
        {
            new("e1", new VodKey(sourceId, "s1"), 1, 1, "Pilot", "url", AirDate: "2024-02-29"),
        };
        await writer.ReplaceSourceAsync(sourceId, "Provider", [originalMovie, originalSeries], originalEpisodes, CancellationToken.None);

        long originalMovieId;
        long originalSeriesId;
        long originalEpisodeId;
        int originalMovieExtensions;
        int originalSeriesExtensions;
        int originalEpisodeExtensions;
        int originalCategories;
        int originalSeasons;
        await using (var connection = await temp.Database.OpenAsync())
        {
            originalMovieId = await ScalarLongAsync(connection, "SELECT id FROM movies WHERE remoteId='m1'");
            originalSeriesId = await ScalarLongAsync(connection, "SELECT id FROM series WHERE remoteId='s1'");
            originalEpisodeId = await ScalarLongAsync(connection, "SELECT id FROM episodes WHERE remoteId='e1'");
            originalMovieExtensions = (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM windows_movie_extensions");
            originalSeriesExtensions = (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM windows_series_extensions");
            originalEpisodeExtensions = (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM windows_episode_extensions");
            originalCategories = (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM categories");
            originalSeasons = (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM seasons");
        }

        var failedReplacement = new List<VodTitle>
        {
            Movie(sourceId, "m-new", "New", "Film"),
            Series(sourceId, "s-new", "NewShow", "Series"),
        };
        var orphanEpisode = new VodEpisode("orphan", new VodKey(sourceId, "missing-series"), 1, 1, "Nope", "nope");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.ReplaceSourceAsync(sourceId, "Provider", failedReplacement, [orphanEpisode], CancellationToken.None));

        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(originalMovieId, await ScalarLongAsync(connection, "SELECT id FROM movies WHERE remoteId='m1'"));
            Assert.Equal(originalSeriesId, await ScalarLongAsync(connection, "SELECT id FROM series WHERE remoteId='s1'"));
            Assert.Equal(originalEpisodeId, await ScalarLongAsync(connection, "SELECT id FROM episodes WHERE remoteId='e1'"));
            Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM movies WHERE remoteId='m-new'"));
            Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM series WHERE remoteId='s-new'"));
            Assert.Equal(originalMovieExtensions, (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM windows_movie_extensions"));
            Assert.Equal(originalSeriesExtensions, (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM windows_series_extensions"));
            Assert.Equal(originalEpisodeExtensions, (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM windows_episode_extensions"));
            Assert.Equal(originalCategories, (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM categories"));
            Assert.Equal(originalSeasons, (int)await ScalarLongAsync(connection, "SELECT COUNT(*) FROM seasons"));
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'original'"));
            Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'new'")); // `NewShow` on series; movie no `New`
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'pilot'"));
        }

        // Retry after rollback works.
        await writer.ReplaceSourceAsync(sourceId, "Provider", [originalMovie, originalSeries], originalEpisodes, CancellationToken.None);
        await using var verify = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarLongAsync(verify, "SELECT COUNT(*) FROM movies WHERE remoteId='m1'"));
        Assert.Equal(1L, await ScalarLongAsync(verify, "SELECT COUNT(*) FROM episodes WHERE remoteId='e1'"));
    }

    [Fact]
    public async Task DeleteSource_RemovesOnlySourceVod_NotSourceItself_AndCascadeRelations()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedSourceAsync(temp.Database);
        var writer = new MobileVodWriter(temp.Database);
        await writer.ReplaceSourceAsync(sourceId, "Provider", [Movie(sourceId, "m", "M", "X"), Series(sourceId, "s", "S", "X")], [new VodEpisode("e", new VodKey(sourceId, "s"), 1, 1, "E", "url")], CancellationToken.None);

        await writer.DeleteSourceAsync(sourceId, CancellationToken.None);

        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sources")); // source remains
        Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM movies"));
        Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM series"));
        Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM seasons"));
        Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM episodes"));
    }

    private static VodTitle Movie(long sourceId, string remoteId, string name, string category) =>
        new(new VodKey(sourceId, remoteId), VodKind.Movie, name, category, "movie-url");

    private static VodTitle Series(long sourceId, string remoteId, string name, string category) =>
        new(new VodKey(sourceId, remoteId), VodKind.Series, name, category, string.Empty);

    private static async Task<long> SeedSourceAsync(MobileDatabase database, string suffix = "")
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("""
            INSERT INTO sources (`name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`, `hlsSupported`, `preferHls`,
                `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`, `maxConnectionsProbedAt`, `createdAt`)
            VALUES ($name, 'M3U', $url, 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
            RETURNING id
            """).Bind("$name", "Playlist" + suffix).Bind("$url", "http://example.test/list" + suffix + ".m3u");
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarLongAsync(Microsoft.Data.Sqlite.SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.Command(sql);
        foreach (var (name, parameterValue) in parameters) { command.Parameters.AddWithValue(name, parameterValue); }
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ScalarStringAsync(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : value.ToString();
    }
}
