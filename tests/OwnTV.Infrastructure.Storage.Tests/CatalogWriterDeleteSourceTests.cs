using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class CatalogWriterDeleteSourceTests
{
    [Fact]
    public async Task DeleteSource_RemovesImportedDataAndKeepsOtherSource()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var writer = new CatalogWriter(temp.Database);
        var first = await writer.EnsureSourceAsync(
            new CatalogSourceDescriptor("First", "m3u", null), ct);
        var second = await writer.EnsureSourceAsync(
            new CatalogSourceDescriptor("Second", "stalker", null), ct);

        await SeedChannelAsync(temp.Database, first.Id, "c:first", "First category", ct);
        await SeedChannelAsync(temp.Database, second.Id, "c:second", "Second category", ct);
        await SeedEpgAsync(temp.Database, first.Id, "epg:first", ct);
        await SeedEpgAsync(temp.Database, second.Id, "epg:second", ct);

        var series = new VodTitle(new VodKey(first.Id, "s:show"), VodKind.Series,
            "Show", "Shows", string.Empty);
        await new SqliteVodWriter(temp.Database).ReplaceSourceAsync(
            first.Id,
            "First",
            [series],
            [new VodEpisode("e:1", series.Key, 1, 1, "Pilot", "https://host/e1.mp4")],
            ct);

        var filters = new SqliteSourceFilterStore(temp.Database);
        await filters.SaveAsync(new SourceFilterPreferences("Keep"), ct);

        await writer.DeleteSourceAsync(first.Id, ct);

        Assert.Equal(0, await CountAsync(temp.Database, "SELECT COUNT(*) FROM sources WHERE id = $id;", first.Id, ct));
        Assert.Equal(0, await CountAsync(temp.Database, "SELECT COUNT(*) FROM channels WHERE source_id = $id;", first.Id, ct));
        Assert.Equal(0, await CountAsync(temp.Database, "SELECT COUNT(*) FROM categories WHERE source_id = $id;", first.Id, ct));
        Assert.Equal(0, await CountAsync(temp.Database, "SELECT COUNT(*) FROM vod_titles WHERE source_id = $id;", first.Id, ct));
        Assert.Equal(0, await CountAsync(temp.Database, "SELECT COUNT(*) FROM vod_episodes WHERE source_id = $id;", first.Id, ct));
        Assert.Equal(0, await CountAsync(temp.Database, "SELECT COUNT(*) FROM epg_programmes WHERE epg_source_id = $id;", first.Id, ct));

        Assert.Equal(1, await CountAsync(temp.Database, "SELECT COUNT(*) FROM sources WHERE id = $id;", second.Id, ct));
        Assert.Equal(1, await CountAsync(temp.Database, "SELECT COUNT(*) FROM channels WHERE source_id = $id;", second.Id, ct));
        Assert.Equal(1, await CountAsync(temp.Database, "SELECT COUNT(*) FROM epg_programmes WHERE epg_source_id = $id;", second.Id, ct));
        Assert.Equal("Keep", (await filters.LoadAsync(ct)).CategoryRegex);
    }

    private static async Task SeedChannelAsync(
        StorageDatabase database,
        long sourceId,
        string nativeId,
        string categoryName,
        CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);

        await using var category = connection.CreateCommand();
        category.CommandText = "INSERT INTO categories (source_id, name) VALUES ($source, $name);";
        category.Parameters.AddWithValue("$source", sourceId);
        category.Parameters.AddWithValue("$name", categoryName);
        await category.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var channel = connection.CreateCommand();
        channel.CommandText = """
            INSERT INTO channels
                (source_id, native_id, name, name_search, sort_key, category_id, stream_url,
                 is_radio, version_ms, version_device, deleted)
            VALUES
                ($source, $id, $name, $name, $sort,
                 (SELECT id FROM categories WHERE source_id = $source AND name = $name),
                 'https://host/stream', 0, 0, '', 0);
            """;
        channel.Parameters.AddWithValue("$source", sourceId);
        channel.Parameters.AddWithValue("$id", nativeId);
        channel.Parameters.AddWithValue("$name", categoryName);
        channel.Parameters.AddWithValue("$sort", nativeId);
        await channel.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task SeedEpgAsync(
        StorageDatabase database,
        long sourceId,
        string key,
        CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO epg_programmes (channel_key, start_ms, end_ms, title, epg_source_id, fetched_at_ms)
            VALUES ($key, 0, 1000, 'Programme', $source, 0);
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$source", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> CountAsync(
        StorageDatabase database,
        string sql,
        long sourceId,
        CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", sourceId);
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(ct).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }
}
