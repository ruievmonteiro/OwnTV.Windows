using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileCatalogUnitOfWorkTests
{
    [Fact]
    public async Task PromoteSource_LiveAndVodPlusHooksShareOneTransaction_AnyFailureRestoresOriginal_AndRetryWorks()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var source = new CatalogSourceDescriptor("Playlist", "m3u", "https://example.test/list.m3u", PreserveProviderConfig: true);
        var profileId = await SeedProfileAsync(temp.Database);

        var originalMovie = Movie("m1", "Original movie", "Film");
        var originalSeries = Series("s1", "Original series", "Drama");
        var originalEpisodes = new List<VodEpisode>
        {
            new("e1", new VodKey(0, "s1"), 1, 1, "Pilot", "episode-1", AirDate: "2024-02-29"),
        };
        var originalLive = new List<CatalogChannelDraft>
        {
            new("c1", "Original channel", "Live", "live-1", null, false),
        };

        var first = await Promote(
            temp.Database, source, originalLive, [originalMovie, originalSeries], originalEpisodes, profileId, replace: true, merge: null, metadata: null);

        var sourceId = first.SourceId;
        var originalMovieId = await ScalarLongRawAsync(temp.Database, $"SELECT id FROM movies WHERE remoteId='m1'");
        var originalSeriesId = await ScalarLongRawAsync(temp.Database, $"SELECT id FROM series WHERE remoteId='s1'");
        var originalEpisodeId = await ScalarLongRawAsync(temp.Database, $"SELECT id FROM episodes WHERE remoteId='e1'");
        var originalChannelId = await ScalarLongRawAsync(temp.Database, $"SELECT id FROM channels WHERE remoteId='c1'");
        var originalExtensionCount = await ScalarLongRawAsync(temp.Database, "SELECT (SELECT COUNT(*) FROM windows_movie_extensions) + (SELECT COUNT(*) FROM windows_series_extensions) + (SELECT COUNT(*) FROM windows_episode_extensions)");

        var renamedSource = source with { Name = "Renamed playlist" };
        var failedLive = new List<CatalogChannelDraft>
        {
            new("c1", "Updated channel", "Live", "live-1-new", null, false),
            new("c2", "New channel", "Live", "live-2", null, false),
        };
        var failedTitles = new List<VodTitle>
        {
            Movie("m1", "Updated movie", "Film"),
            Series("s1", "Updated series", "Drama"),
            Movie("m2", "New movie", "Film"),
        };
        var failedEpisodes = new List<VodEpisode>
        {
            new("e1", new VodKey(0, "s1"), 1, 1, "Pilot updated", "episode-1-new"),
            new("e2", new VodKey(0, "s1"), 1, 2, "Inserted", "episode-2"),
        };

        var hooksReached = new List<string>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Promote(
            temp.Database,
            renamedSource,
            failedLive,
            failedTitles,
            failedEpisodes,
            profileId,
            replace: true,
            merge: async (connection, id, token) =>
            {
                hooksReached.Add("merge");
                await using var check = connection.Command("SELECT COUNT(*) FROM movies WHERE sourceId = $id AND remoteId='m2'").Bind("$id", id);
                Assert.Equal(1L, Convert.ToInt64(await check.ExecuteScalarAsync(token)));
            },
            sourceMerge: async (connection, id, token) =>
            {
                hooksReached.Add("sourceMerge");
                await using var check = connection.Command("SELECT COUNT(*) FROM channels WHERE sourceId = $id AND remoteId='c2'").Bind("$id", id);
                Assert.Equal(1L, Convert.ToInt64(await check.ExecuteScalarAsync(token)));
            },
            metadata: (connection, id, token) =>
            {
                hooksReached.Add("metadata");
                throw new InvalidOperationException("injected metadata/promotion failure");
            }));

        Assert.Equal(["sourceMerge", "merge", "metadata"], hooksReached);

        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal("Playlist", await ScalarStringAsync(connection, $"SELECT name FROM sources WHERE id = {sourceId}"));
            Assert.Equal("Original channel", await ScalarStringAsync(connection, $"SELECT name FROM channels WHERE id = {originalChannelId}"));
            Assert.Equal(0L, await ScalarLongDbAsync(connection, "SELECT COUNT(*) FROM channels WHERE remoteId='c2'"));
            Assert.Equal(originalChannelId, await ScalarLongDbAsync(connection, "SELECT id FROM channels WHERE remoteId='c1'"));
            Assert.Equal("Original movie", await ScalarStringAsync(connection, $"SELECT name FROM movies WHERE id = {originalMovieId}"));
            Assert.Equal("Original series", await ScalarStringAsync(connection, $"SELECT name FROM series WHERE id = {originalSeriesId}"));
            Assert.Equal(originalEpisodeId, await ScalarLongDbAsync(connection, "SELECT id FROM episodes WHERE remoteId='e1'"));
            Assert.Equal("Pilot", await ScalarStringAsync(connection, $"SELECT name FROM episodes WHERE id = {originalEpisodeId}"));
            Assert.Equal(0L, await ScalarLongDbAsync(connection, "SELECT COUNT(*) FROM movies WHERE remoteId='m2'"));
            Assert.Equal(0L, await ScalarLongDbAsync(connection, "SELECT COUNT(*) FROM episodes WHERE remoteId='e2'"));
            Assert.Equal(originalExtensionCount, await ScalarLongDbAsync(connection, "SELECT (SELECT COUNT(*) FROM windows_movie_extensions) + (SELECT COUNT(*) FROM windows_series_extensions) + (SELECT COUNT(*) FROM windows_episode_extensions)"));
            Assert.Equal(1L, await ScalarLongDbAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'original'"));
            Assert.Equal(0L, await ScalarLongDbAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'updated'"));
        }

        await Promote(temp.Database, renamedSource, failedLive, failedTitles, failedEpisodes, profileId, replace: true, merge: null, metadata: null);
        await using var verify = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarLongDbAsync(verify, "SELECT COUNT(*) FROM movies WHERE remoteId='m2'"));
        Assert.Equal(1L, await ScalarLongDbAsync(verify, "SELECT COUNT(*) FROM episodes WHERE remoteId='e2'"));
    }

    [Fact]
    public async Task ProfileLinks_ExplicitOnly_SourceRebinding_LiveVodSharedSource_AndUnrelatedDataSafe()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        _ = await SeedProfileAsync(temp.Database);
        _ = await SeedProfileAsync(temp.Database, "Second");
        var source = new CatalogSourceDescriptor("Playlist", "stalker", "http://portal");

        var result = await Promote(
            temp.Database,
            source,
            [new CatalogChannelDraft("1", "Channel", "Live", "live", null, false)],
            [Movie("m", "Movie", "X"), Series("s", "Series", "X")],
            [new VodEpisode("e", new VodKey(0, "s"), 1, 1, "E", "e")],
            profileId: null,
            replace: true,
            merge: null,
            metadata: null);

        Assert.True(result.SourceId > 0);
        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(0L, await ScalarLongDbAsync(connection, "SELECT COUNT(*) FROM profile_source")); // explicit, not inferred
        Assert.Equal(1L, await ScalarLongDbAsync(connection, "SELECT COUNT(*) FROM channels WHERE sourceId = " + result.SourceId));
        Assert.Equal(1L, await ScalarLongDbAsync(connection, "SELECT COUNT(*) FROM movies WHERE sourceId = " + result.SourceId));
        Assert.Equal(1L, await ScalarLongDbAsync(connection, "SELECT COUNT(*) FROM episodes e JOIN series s ON s.id=e.seriesId WHERE s.sourceId = " + result.SourceId));
    }

    private static async Task<MobileCatalogPromotionResult> Promote(
        MobileDatabase database,
        CatalogSourceDescriptor source,
        IReadOnlyList<CatalogChannelDraft> live,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        long? profileId,
        bool replace,
        Func<SqliteConnection, long, CancellationToken, Task>? merge,
        Func<SqliteConnection, long, CancellationToken, Task>? metadata,
        Func<SqliteConnection, long, CancellationToken, Task>? sourceMerge = null)
    {
        return await MobileCatalogUnitOfWork.PromoteSourceAsync(
            database,
            source,
            live,
            titles,
            episodes,
            CancellationToken.None,
            replaceVod: replace,
            pruneVod: replace,
            replaceLive: replace,
            preserveProviderConfig: source.PreserveProviderConfig,
            profileIds: profileId is null ? null : [profileId.Value],
            merge: merge,
            sourceMerge: sourceMerge,
            metadata: metadata);
    }

    private static VodTitle Movie(string remoteId, string name, string category) =>
        new(new VodKey(0, remoteId), VodKind.Movie, name, category, "movie-url");

    private static VodTitle Series(string remoteId, string name, string category) =>
        new(new VodKey(0, remoteId), VodKind.Series, name, category, string.Empty);

    private static async Task<long> SeedProfileAsync(MobileDatabase database, string name = "Default")
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("""
            INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
            VALUES ($name, 0, 0, 0, 1)
            RETURNING id
            """).Bind("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarLongRawAsync(MobileDatabase database, string sql)
    {
        await using var connection = await database.OpenAsync();
        return await ScalarLongDbAsync(connection, sql);
    }

    private static async Task<long> ScalarLongDbAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ScalarStringAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : value.ToString();
    }
}
