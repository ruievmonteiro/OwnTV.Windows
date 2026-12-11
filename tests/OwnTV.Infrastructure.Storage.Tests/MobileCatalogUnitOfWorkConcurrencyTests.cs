using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileCatalogUnitOfWorkConcurrencyTests
{
    [Fact]
    public async Task ConcurrentSameSource_ValidFullPayloads_PreserveIds_NoDuplicateSource_NoLostContent_NoPartial()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var source = Source("Playlist", "https://example.test/list.m3u");

        var calls = Enumerable.Range(1, 8).Select(index => PromoteValidAsync(temp.Database, source, index)).ToArray();
        await Task.WhenAll(calls);

        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources"));
        Assert.Equal(8L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels"));
        Assert.Equal(8L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies"));
        Assert.Equal(8L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series"));
        Assert.Equal(8L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes"));
        Assert.Equal(8L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'movie'"));
    }

    [Fact]
    public async Task ConcurrentDifferentSources_SameRemoteIds_NoCrossSourcePrune_IdsUnrelatedDataSafe()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var source1 = Source("One", "https://example.test/one.m3u");
        var source2 = Source("Two", "https://example.test/two.m3u");

        await Task.WhenAll(
            PromoteValidAsync(temp.Database, source1, 1, pruneVod: true, replaceLive: true),
            PromoteValidAsync(temp.Database, source2, 1, pruneVod: true, replaceLive: true));

        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE remoteId='movie-1'"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series WHERE remoteId='series-1'"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE remoteId='episode-1'")); // per-series scope; sources distinct
    }

    [Fact]
    public async Task Cancellation_BeforePromotion_DoesNotMutate_AndRetryWorks()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var source = Source("Playlist", "https://example.test/list.m3u");
        await PromoteValidAsync(temp.Database, source, 1);
        var original = await SnapshotAsync(temp.Database);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PromoteValidAsync(temp.Database, source, 2, ct: cts.Token));
        Assert.Equal(original, await SnapshotAsync(temp.Database));

        await PromoteValidAsync(temp.Database, source, 3);
        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE remoteId='movie-3'"));
    }

    [Fact]
    public async Task Cancellation_DuringPromotion_RollsBackSourceLiveVodMergeMetadataExtensionsFts_AndRetryWorks()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var source = Source("Playlist", "https://example.test/list.m3u");
        await PromoteValidAsync(temp.Database, source, 1);
        var original = await SnapshotAsync(temp.Database);

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MobileCatalogUnitOfWork.PromoteSourceAsync(
            temp.Database,
            source,
            [new CatalogChannelDraft("new-live", "New live", "Live", "new-live", null, false)],
            [Movie("new-movie", "New movie"), Series("new-series", "New series")],
            [new VodEpisode("new-episode", new VodKey(0, "new-series"), 1, 1, "New episode", "new-episode")],
            cts.Token,
            replaceVod: true,
            pruneVod: true,
            replaceLive: true,
            preserveProviderConfig: true,
            sourceMerge: (connection, id, token) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            },
            merge: async (connection, id, token) =>
            {
                await using var command = connection.Command("INSERT INTO categories (sourceId,mediaType,name,remoteId,sortOrder) VALUES ($id,'LIVE','Extra','extra',99)").Bind("$id", id);
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            },
            metadata: (connection, id, token) =>
            {
                throw new InvalidOperationException("must not reach metadata after cancellation");
            }));

        Assert.Equal(original, await SnapshotAsync(temp.Database));
        await PromoteValidAsync(temp.Database, source, 4);
    }

    private static async Task PromoteValidAsync(
        MobileDatabase database,
        CatalogSourceDescriptor source,
        int index,
        bool pruneVod = false,
        bool replaceLive = false,
        bool replaceVod = false,
        CancellationToken ct = default)
    {
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            database,
            source,
            [new CatalogChannelDraft($"live-{index}", $"Live {index}", "Live", $"live-{index}", null, false)],
            [Movie($"movie-{index}", $"Movie {index}"), Series($"series-{index}", $"Series {index}")],
            [new VodEpisode($"episode-{index}", new VodKey(0, $"series-{index}"), 1, 1, "Episode", $"episode-{index}", AirDate: "2024-02-29")],
            ct,
            replaceVod: replaceVod,
            pruneVod: pruneVod,
            replaceLive: replaceLive,
            preserveProviderConfig: true);
    }

    private static async Task<string> SnapshotAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        var tables = new[]
        {
            "sources", "profile_source", "categories", "channels", "movies", "series", "seasons", "episodes",
            "windows_source_extensions", "windows_channel_extensions", "windows_movie_extensions", "windows_series_extensions", "windows_episode_extensions",
        };
        var rows = new List<string>();
        foreach (var table in tables)
        {
            await using var command = connection.Command($"SELECT * FROM {table} ORDER BY 1"); // test-only fixed identifiers
            await using var reader = await command.ExecuteReaderAsync();
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            while (await reader.ReadAsync())
            {
                rows.Add(table + ":" + string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "<null>" : reader.GetValue(i).ToString())));
            }
            rows.Add(table + ":columns=" + string.Join(",", columns));
        }

        // Snapshot FTS content through FTS itself; shadow table ordering differs across runs.
        foreach (var fts in new[] { "channels_fts", "movies_fts", "series_fts", "episodes_fts" })
        {
            await using var command = connection.Command($"SELECT docid, * FROM {fts} ORDER BY docid"); // test-only fixed identifiers
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add(fts + ":" + string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "<null>" : reader.GetValue(i).ToString())));
            }
        }

        return string.Join("\n", rows.OrderBy(row => row, StringComparer.Ordinal));
    }

    private static CatalogSourceDescriptor Source(string name, string url) =>
        new(name, "m3u", url, PreserveProviderConfig: true);

    private static VodTitle Movie(string remoteId, string name) =>
        new(new VodKey(0, remoteId), VodKind.Movie, name, "Movies", $"movie-{remoteId}", ProviderName: "Provider");

    private static VodTitle Series(string remoteId, string name) =>
        new(new VodKey(0, remoteId), VodKind.Series, name, "Series", string.Empty, ProviderName: "Provider");

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
