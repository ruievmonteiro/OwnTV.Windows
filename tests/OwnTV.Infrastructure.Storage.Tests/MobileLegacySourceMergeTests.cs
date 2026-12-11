using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileLegacySourceMergeTests
{
    [Fact]
    public async Task MergeSources_MovesCatalog_PreservesCanonicalConflicts_RekeysRelations_SeriesEpisodes_ProfileLinks_Fts_AndRollback()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var canonical = await SeedSourceAsync(temp.Database, "Canonical", "canonical");
        var legacy = await SeedSourceAsync(temp.Database, "Legacy", "legacy");
        var profileId = await SeedProfileAsync(temp.Database);

        await using var connection = await temp.Database.OpenAsync();
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var canonicalCategory = await InsertCategoryAsync(conn, canonical, "LIVE", "Live", "live");
            var legacyCategory = await InsertCategoryAsync(conn, legacy, "LIVE", "Live old", "live");
            var extraCategory = await InsertCategoryAsync(conn, legacy, "MOVIE", "Extra", "extra");

            var canonicalChannel = await InsertChannelAsync(conn, canonical, canonicalCategory, "c1", "Canonical channel");
            var legacyDuplicateChannel = await InsertChannelAsync(conn, legacy, legacyCategory, "c1", "Legacy duplicate");
            var legacyOnlyChannel = await InsertChannelAsync(conn, legacy, legacyCategory, "c2", "Legacy only");
            _ = legacyDuplicateChannel;

            var canonicalMovie = await InsertMovieAsync(conn, canonical, canonicalCategory, "m1", "Canonical movie");
            var legacyDuplicateMovie = await InsertMovieAsync(conn, legacy, legacyCategory, "m1", "Legacy movie");
            var legacyOnlyMovie = await InsertMovieAsync(conn, legacy, extraCategory, "m2", "Legacy movie 2");
            _ = legacyDuplicateMovie;

            var canonicalSeries = await InsertSeriesAsync(conn, canonical, canonicalCategory, "s1", "Canonical series");
            var legacyDuplicateSeries = await InsertSeriesAsync(conn, legacy, legacyCategory, "s1", "Legacy series");
            var legacyOnlySeries = await InsertSeriesAsync(conn, legacy, legacyCategory, "s2", "Legacy series 2");

            var canonicalSeason = await InsertSeasonAsync(conn, canonicalSeries, 1);
            var canonicalEpisode = await InsertEpisodeAsync(conn, canonicalSeries, canonicalSeason, "e1", 1, 1, "Canonical episode");
            var legacySeason1 = await InsertSeasonAsync(conn, legacyDuplicateSeries, 1);
            var legacyDuplicateEpisode = await InsertEpisodeAsync(conn, legacyDuplicateSeries, legacySeason1, "e1", 1, 1, "Legacy duplicate episode");
            var legacyOnlyEpisode = await InsertEpisodeAsync(conn, legacyDuplicateSeries, legacySeason1, "e2", 1, 2, "Legacy only episode");
            _ = legacyDuplicateEpisode;
            var legacySeason2 = await InsertSeasonAsync(conn, legacyOnlySeries, 1);
            var legacySeriesOnlyEpisode = await InsertEpisodeAsync(conn, legacyOnlySeries, legacySeason2, "e3", 1, 1, "Legacy series episode");
            _ = legacySeriesOnlyEpisode;

            await conn.Command("INSERT OR IGNORE INTO profile_source(profileId,sourceId) VALUES($p,$s)").Bind("$p", profileId).Bind("$s", canonical).ExecuteNonQueryAsync(token);
            await conn.Command("INSERT OR IGNORE INTO profile_source(profileId,sourceId) VALUES($p,$s)").Bind("$p", profileId).Bind("$s", legacy).ExecuteNonQueryAsync(token);

            var canonicalIds = (canonicalChannel, canonicalMovie, canonicalSeries, canonicalEpisode, legacyOnlyChannel, legacyOnlyMovie, legacyOnlyEpisode);
            _ = canonicalIds;

            await MobileLegacySourceMerge.MergeSourcesOnConnectionAsync(conn, canonical, [legacy], token);

            Assert.Equal(0L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM sources WHERE id={legacy}"));
            Assert.Equal(0L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM categories WHERE sourceId={legacy}"));
            Assert.Equal(0L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM channels WHERE sourceId={legacy}"));
            Assert.Equal(0L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM movies WHERE sourceId={legacy}"));
            Assert.Equal(0L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM series WHERE sourceId={legacy}"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM profile_source WHERE sourceId={canonical} AND profileId={profileId}"));
            Assert.Equal(0L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM profile_source WHERE sourceId={legacy}"));

            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM channels WHERE sourceId={canonical} AND remoteId='c1' AND name='Canonical channel'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM channels WHERE sourceId={canonical} AND remoteId='c1'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM channels WHERE sourceId={canonical} AND remoteId='c2'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM movies WHERE sourceId={canonical} AND remoteId='m1' AND name='Canonical movie'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM movies WHERE sourceId={canonical} AND remoteId='m1'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM movies WHERE sourceId={canonical} AND remoteId='m2'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM series WHERE sourceId={canonical} AND remoteId='s1' AND name='Canonical series'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM series WHERE sourceId={canonical} AND remoteId='s1'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM series WHERE sourceId={canonical} AND remoteId='s2'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM episodes WHERE seriesId={canonicalSeries} AND remoteId='e1' AND name='Canonical episode'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM episodes WHERE seriesId={canonicalSeries} AND remoteId='e1'"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM episodes WHERE seriesId={canonicalSeries} AND remoteId='e2'"));
            var legacySeriesMovedId = await ScalarAsync(conn, $"SELECT id FROM series WHERE sourceId={canonical} AND remoteId='s2'");
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM episodes WHERE seriesId={legacySeriesMovedId} AND remoteId='e3'"));
            Assert.Equal(canonicalEpisode, await ScalarAsync(conn, $"SELECT id FROM episodes WHERE seriesId={canonicalSeries} AND remoteId='e1'"));
            Assert.Equal(0L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM episodes WHERE id={legacyOnlyEpisode} AND seriesId={legacyDuplicateSeries}"));
            Assert.Equal(1L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH '\"Legacy movie 2\"' AND docid={legacyOnlyMovie}")); // moved FTS
            Assert.Equal(0L, await ScalarAsync(conn, $"SELECT COUNT(*) FROM movies_fts WHERE docid={legacyDuplicateMovie}")); // conflict FTS removed
        });
    }

    [Fact]
    public async Task MergeSources_FailureInsideOuterTransaction_RollsBackAllRemapping_AndRetryWorks()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var canonical = await SeedSourceAsync(temp.Database, "Canonical", "canonical");
        var legacy = await SeedSourceAsync(temp.Database, "Legacy", "legacy");
        await using var connection = await temp.Database.OpenAsync();
        await using (var seed = connection.Command("INSERT INTO movies(sourceId,name,streamUrl,remoteId,contentHash,nameKey,sortOrder,addedAt) VALUES($s,'Legacy only','x','m',0,'legacy only',0,1)").Bind("$s", legacy))
        { await seed.ExecuteNonQueryAsync(); }

        await Assert.ThrowsAsync<InvalidOperationException>(() => MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await MobileLegacySourceMerge.MergeSourcesOnConnectionAsync(conn, canonical, [legacy], token);
            throw new InvalidOperationException("injected merge failure");
        }));

        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM sources WHERE id={legacy}"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM movies WHERE sourceId={legacy} AND remoteId='m'"));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM movies WHERE sourceId={canonical} AND remoteId='m'"));

        await MobileTransactions.RunAsync(connection, (conn, token) => MobileLegacySourceMerge.MergeSourcesOnConnectionAsync(conn, canonical, [legacy], token));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM movies WHERE sourceId={canonical} AND remoteId='m'"));
    }

    private static async Task<long> SeedSourceAsync(MobileDatabase database, string name, string url)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("""
            INSERT INTO sources (name,type,url,syncLive,syncMovies,syncSeries,hlsSupported,preferHls,livePrerollSecs,liveLatencyCustomSecs,maxConnections,maxConnectionsProbedAt,createdAt)
            VALUES($name,'M3U',$url,1,1,1,0,0,-1,-1,0,0,1) RETURNING id
            """).Bind("$name", name).Bind("$url", url);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES('P',0,0,0,1) RETURNING id");
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> InsertCategoryAsync(SqliteConnection connection, long source, string type, string name, string remote)
    {
        await using var command = connection.Command("INSERT INTO categories(sourceId,mediaType,name,remoteId,sortOrder) VALUES($s,$t,$n,$r,0) RETURNING id")
            .Bind("$s", source).Bind("$t", type).Bind("$n", name).Bind("$r", remote);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> InsertChannelAsync(SqliteConnection connection, long source, long category, string remote, string name)
    {
        await using var command = connection.Command("""
            INSERT INTO channels(sourceId,categoryId,name,streamUrl,remoteId,contentHash,nameKey,sortOrder,catchup,catchupDays) VALUES($s,$c,$n,'url',$r,0,$k,0,0,0) RETURNING id
            """).Bind("$s", source).Bind("$c", category).Bind("$n", name).Bind("$r", remote).Bind("$k", name.ToLowerInvariant());
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> InsertMovieAsync(SqliteConnection connection, long source, long category, string remote, string name)
    {
        await using var command = connection.Command("""
            INSERT INTO movies(sourceId,categoryId,name,streamUrl,remoteId,contentHash,nameKey,sortOrder,addedAt) VALUES($s,$c,$n,'url',$r,0,$k,0,1) RETURNING id
            """).Bind("$s", source).Bind("$c", category).Bind("$n", name).Bind("$r", remote).Bind("$k", name.ToLowerInvariant());
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> InsertSeriesAsync(SqliteConnection connection, long source, long category, string remote, string name)
    {
        await using var command = connection.Command("""
            INSERT INTO series(sourceId,categoryId,name,remoteId,contentHash,nameKey,sortOrder,addedAt) VALUES($s,$c,$n,$r,0,$k,0,1) RETURNING id
            """).Bind("$s", source).Bind("$c", category).Bind("$n", name).Bind("$r", remote).Bind("$k", name.ToLowerInvariant());
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> InsertSeasonAsync(SqliteConnection connection, long series, int number)
    {
        await using var command = connection.Command("INSERT INTO seasons(seriesId,seasonNumber,name) VALUES($s,$n,$name) RETURNING id")
            .Bind("$s", series).Bind("$n", number).Bind("$name", number.ToString());
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> InsertEpisodeAsync(SqliteConnection connection, long series, long season, string remote, int seasonNumber, int episodeNumber, string name)
    {
        await using var command = connection.Command("""
            INSERT INTO episodes(seriesId,seasonId,seasonNumber,episodeNumber,name,streamUrl,remoteId) VALUES($s,$seasonId,$season,$episode,$n,'url',$r) RETURNING id
            """).Bind("$s", series).Bind("$seasonId", season).Bind("$season", seasonNumber).Bind("$episode", episodeNumber).Bind("$n", name).Bind("$r", remote);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
