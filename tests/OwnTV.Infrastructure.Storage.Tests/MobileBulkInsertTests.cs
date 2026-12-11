using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Port of Mobile's BulkInsertHelper contract: drop non-unique indexes while a table is being filled,
/// restore the canonical set and rebuild FTS afterwards.
/// </summary>
public sealed class MobileBulkInsertTests
{
    [Fact]
    public async Task EligibleEmptyTable_DropsAndRestoresIndexesAndFtsTrigger()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        await EnsureSourceAsync(connection);

        Assert.Equal(7, await CountChannelIndexesAsync(connection));
        Assert.Equal(4, await CountFtsTriggersAsync(connection));

        await MobileBulkInsert.WithOptimizedBulkInsertAsync(
            connection,
            "channels",
            "channels_fts",
            eligible: true,
            async () =>
            {
                Assert.Equal(1, await CountChannelIndexesAsync(connection));
                Assert.Equal(3, await CountFtsTriggersAsync(connection));

                await InsertChannelAsync(connection, "Ação", "1");
                await InsertChannelAsync(connection, "Rádio", "2");
                return 0;
            });

        Assert.Equal(7, await CountChannelIndexesAsync(connection));
        Assert.Equal(4, await CountFtsTriggersAsync(connection));
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'acao'"));
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'radio'"));
    }

    [Fact]
    public async Task NonEligibleOrNonEmptyTable_KeepsIndexes()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        await EnsureSourceAsync(connection);

        await InsertChannelAsync(connection, "News");

        await MobileBulkInsert.WithOptimizedBulkInsertAsync(
            connection,
            "channels",
            "channels_fts",
            eligible: true,
            async () =>
            {
                Assert.Equal(7, await CountChannelIndexesAsync(connection));
                return 0;
            });

        await using var second = await temp.Database.OpenAsync();
        await MobileBulkInsert.WithOptimizedBulkInsertAsync(
            connection,
            "channels",
            "channels_fts",
            eligible: false,
            async () =>
            {
                Assert.Equal(7, await CountChannelIndexesAsync(connection));
                return 0;
            });
    }

    [Fact]
    public async Task CancelledBody_StillRestoresIndexes()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        await EnsureSourceAsync(connection);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MobileBulkInsert.WithOptimizedBulkInsertAsync<int>(
                connection,
                "channels",
                "channels_fts",
                eligible: true,
                () => throw new InvalidOperationException("import failed")));

        Assert.Equal(7, await CountChannelIndexesAsync(connection));
        Assert.Equal(4, await CountFtsTriggersAsync(connection));
    }

    [Fact]
    public async Task UpdateChannelStreamUrls_OnlyTouchesChangedRows()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        await EnsureSourceAsync(connection);

        await InsertChannelAsync(connection, "One", "1", "http://old/one");
        await InsertChannelAsync(connection, "Two", "2", "http://same/two");

        await MobileBulkInsert.UpdateChannelStreamUrlsAsync(
            connection,
            sourceId: 1,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["1"] = "http://new/one",
                ["2"] = "http://same/two",
                ["3"] = "http://missing/three",
            });

        Assert.Equal("http://new/one", await ScalarAsync<string>(connection, "SELECT streamUrl FROM channels WHERE remoteId = '1'"));
        Assert.Equal("http://same/two", await ScalarAsync<string>(connection, "SELECT streamUrl FROM channels WHERE remoteId = '2'"));
        Assert.Equal(2L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM channels"));
    }

    [Fact]
    public async Task AnalyzeTables_RejectsUnknownTables()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        await EnsureSourceAsync(connection);

        await MobileBulkInsert.AnalyzeTablesAsync(connection, ct: default, "channels", "categories", "epg_channels");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            MobileBulkInsert.AnalyzeTablesAsync(connection, ct: default, "not_a_table"));
    }

    private static async Task EnsureSourceAsync(SqliteConnection connection)
    {
        await using var command = connection.Command("""
            INSERT OR IGNORE INTO sources (`id`, `name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`,
                `hlsSupported`, `preferHls`, `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`,
                `maxConnectionsProbedAt`, `createdAt`)
            VALUES (1, 'Playlist', 'M3U', 'http://example.test/list.m3u', 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
            """);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertChannelAsync(
        SqliteConnection connection,
        string name,
        string remoteId = "r1",
        string url = "http://example.test/live")
    {
        await using var command = connection.Command("""
            INSERT INTO channels (`sourceId`, `name`, `streamUrl`, `remoteId`, `sortOrder`, `catchup`, `catchupDays`,
                `contentHash`, `catchupCorrectionMin`, `nameKey`)
            VALUES (1, $name, $url, $remoteId, 0, 0, 0, 0, 0, $nameKey)
            """)
            .Bind("$name", name)
            .Bind("$url", url)
            .Bind("$remoteId", remoteId)
            .Bind("$nameKey", MobileText.NameKey(name));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountChannelIndexesAsync(SqliteConnection connection) =>
        await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'index' AND tbl_name = 'channels' AND sql IS NOT NULL
            """);

    private static async Task<long> CountFtsTriggersAsync(SqliteConnection connection) =>
        await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'trigger' AND name LIKE 'room_fts_content_sync_channels_fts_%'
            """);

    private static async Task<T> ScalarAsync<T>(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        Assert.NotNull(value);
        return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }
}
