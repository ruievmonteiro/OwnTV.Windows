using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// GuideIdVariants fan-out in MobileEpgStore.ApplyAsync (Core 1.0.73 parity):
/// a programme listed under a base id is also stored under wanted quality-tagged channel ids
/// the guide does not list itself; regional tags and sources without EPG ids keep prior behavior.
/// </summary>
public sealed class GuideVariantFanoutTests
{
    [Fact]
    public async Task BaseProgrammeFillsTaggedChannelOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync(ct);
        await InsertSourceAsync(connection, 1, ct);
        await InsertChannelAsync(connection, 1, "Tag HD", "taghd@hd", ct);

        var store = new MobileEpgStore(temp.Database);
        var written = await store.ApplyAsync(1, Batch(Programme("taghd", "News")), ct);

        Assert.Equal(1, written);
        Assert.Equal(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM epg_programmes WHERE epgChannelId='taghd@hd'", ct));
        Assert.Equal(0L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM epg_programmes WHERE epgChannelId='taghd'", ct));
    }

    [Fact]
    public async Task TaggedIdListedByGuideKeepsOnlyItsOwn()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync(ct);
        await InsertSourceAsync(connection, 1, ct);
        await InsertChannelAsync(connection, 1, "Tag HD", "taghd@hd", ct);

        var store = new MobileEpgStore(temp.Database);
        var written = await store.ApplyAsync(1, Batch(
            Programme("taghd", "Base News"),
            Programme("taghd@hd", "Tagged News")), ct);

        Assert.Equal(1, written);
        Assert.Equal(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM epg_programmes WHERE epgChannelId='taghd@hd'", ct));
        Assert.Equal(0L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM epg_programmes WHERE epgChannelId='taghd'", ct));
    }

    [Fact]
    public async Task RegionalTagIsNeverFilledFromBase()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync(ct);
        await InsertSourceAsync(connection, 1, ct);
        await InsertChannelAsync(connection, 1, "Swiss", "ch@schweiz", ct);

        var store = new MobileEpgStore(temp.Database);
        var written = await store.ApplyAsync(1, Batch(Programme("ch", "News")), ct);

        Assert.Equal(0, written);
        Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM epg_programmes", ct));
    }

    [Fact]
    public async Task SourceWithoutEpgIds_KeepsOwnKeysAsBefore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync(ct);
        await InsertSourceAsync(connection, 2, ct);
        // A channel for source 2 without an EPG id: wanted set is empty -> store everything.
        await InsertChannelAsync(connection, 2, "Plain", null, ct);

        var store = new MobileEpgStore(temp.Database);
        var written = await store.ApplyAsync(2, Batch(Programme("anything", "News")), ct);

        Assert.Equal(1, written);
        Assert.Equal(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM epg_programmes WHERE epgChannelId='anything'", ct));
    }

    private static Programme Programme(string channelKey, string title)
    {
        var start = DateTimeOffset.UtcNow.AddMinutes(-30);
        return new Programme(channelKey, start, start.AddHours(2), title, null, null);
    }

    private static EpgBatch Batch(params Programme[] programmes) =>
        new(programmes, DateTimeOffset.UtcNow);

    private static async Task InsertSourceAsync(SqliteConnection connection, long id, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sources (`id`, `name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`,
                `hlsSupported`, `preferHls`, `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`,
                `maxConnectionsProbedAt`, `createdAt`)
            VALUES (@id, 'Playlist', 'M3U', 'http://example.test/list.m3u', 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
            """;
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertChannelAsync(
        SqliteConnection connection, long sourceId, string name, string? epgChannelId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO channels (`sourceId`, `categoryId`, `name`, `streamUrl`, `epgChannelId`, `remoteId`, `sortOrder`, `nameKey`, `catchup`, `catchupDays`)
            VALUES (@source, NULL, @name, 'http://example.test/stream.m3u8', @epg, @epg, 0, @nameKey, 0, 0)
            """;
        command.Parameters.AddWithValue("@source", sourceId);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@epg", (object?)epgChannelId ?? DBNull.Value);
        command.Parameters.AddWithValue("@nameKey", name.ToLowerInvariant());
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
