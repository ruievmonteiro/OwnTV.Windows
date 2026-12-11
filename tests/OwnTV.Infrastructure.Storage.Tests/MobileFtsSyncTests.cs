using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Room v57 FTS4 contract: the four external-content FTS4 tables and their Room sync triggers are
/// preserved verbatim, and insert/update/delete/rollback keep every index consistent. There is no
/// FTS5 anywhere in this schema; the Mobile DAOs search these FTS4 tables.
/// </summary>
public sealed class MobileFtsSyncTests
{
    [Fact]
    public async Task Schema_HasFourFts4ExternalContentTables_WithRoomSyncTriggers()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        foreach (var (table, contentTable) in new[]
        {
            ("channels_fts", "channels"),
            ("movies_fts", "movies"),
            ("series_fts", "series"),
            ("episodes_fts", "episodes"),
        })
        {
            var sql = await ScalarStringAsync(connection,
                $"SELECT sql FROM sqlite_master WHERE type='table' AND name='{table}'");
            Assert.NotNull(sql);
            Assert.Contains("USING FTS4", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"content=`{contentTable}`", sql, StringComparison.OrdinalIgnoreCase);

            var triggers = await ScalarAsync(connection,
                $"SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND tbl_name='{contentTable}' AND name LIKE 'room_fts_content_sync_{table}_%'");
            Assert.Equal(4L, triggers); // BEFORE UPDATE/DELETE + AFTER UPDATE/INSERT
        }
    }

    [Fact]
    public async Task InsertUpdateDeleteAndRollback_KeepAllFourIndexesConsistent()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true));
        var writer = new MobileVodWriter(temp.Database);
        await writer.UpsertSourceAsync(
            source.Id,
            "P",
            [
                new VodTitle(new VodKey(source.Id, "movie:1"), VodKind.Movie, "Alpha", "Films", "http://x/a.mp4"),
                new VodTitle(new VodKey(source.Id, "series:1"), VodKind.Series, "Bravo Show", "Drama", ""),
            ],
            [new VodEpisode("e:1", new VodKey(source.Id, "series:1"), 1, 1, "Charlie Episode", "http://x/e.mp4")],
            prune: false);
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            temp.Database,
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            liveChannels: [new CatalogChannelDraft("news#h", "Delta Channel", "News", "http://x/live", null, false, EpgChannelId: "news")],
            ct: CancellationToken.None);

        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'Alpha'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series_fts WHERE series_fts MATCH 'Bravo'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'Charlie'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'Delta'"));

        // Update: old token gone, new token present (BEFORE/AFTER UPDATE triggers).
        await using (var update = connection.Command("UPDATE movies SET name = 'Zulu' WHERE name = 'Alpha'"))
        {
            await update.ExecuteNonQueryAsync();
        }
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'Alpha'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'Zulu'"));

        // Delete: row and index entry both gone (BEFORE DELETE trigger).
        await using (var delete = connection.Command("DELETE FROM series WHERE name = 'Bravo Show'"))
        {
            await delete.ExecuteNonQueryAsync();
        }
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series_fts WHERE series_fts MATCH 'Bravo'"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'Charlie'")); // cascade + triggers

        // Rollback: insert inside a rolled-back transaction never reaches the index.
        await Assert.ThrowsAsync<InvalidOperationException>(() => MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var insert = conn.Command("""
                INSERT INTO channels (sourceId, name, streamUrl, remoteId, sortOrder, catchup, catchupDays, catchupCorrectionMin)
                VALUES ($s, 'Ghost', 'http://x/ghost', 'ghost#h', 0, 0, 0, 0)
                """).Bind("$s", source.Id);
            await insert.ExecuteNonQueryAsync(token);
            throw new InvalidOperationException("rollback probe");
        }));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'Ghost'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'Delta'"));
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
}
