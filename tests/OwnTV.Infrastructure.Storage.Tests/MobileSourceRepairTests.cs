using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileSourceRepairTests
{
    private const string PlaylistUrl = "https://example.test/list.m3u";

    [Fact]
    public async Task M3uRepair_SplitSource_MergesLegacyIntoCanonical()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var canonical = await new MobileCatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Playlist", "m3u", PlaylistUrl, PlaylistUrl, PreserveProviderConfig: true));
        var legacyId = await SeedLegacyM3uSourceAsync(temp.Database, PlaylistUrl);
        await new MobileVodWriter(temp.Database).UpsertSourceAsync(
            legacyId, "Playlist",
            [new VodTitle(new VodKey(legacyId, "movie:legacy"), VodKind.Movie, "Legacy Film", "Films", "http://example.test/legacy.mp4")],
            [],
            prune: false);

        await MobileM3uSources.RepairAsync(temp.Database);

        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources WHERE type='M3U'"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM sources WHERE id={canonical.Id}"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM movies WHERE remoteId='movie:legacy' AND sourceId={canonical.Id}"));
    }

    [Fact]
    public async Task M3uRepair_LegacyOnlySource_PromotedInPlace()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var legacyId = await SeedLegacyM3uSourceAsync(temp.Database, PlaylistUrl);
        await new MobileVodWriter(temp.Database).UpsertSourceAsync(
            legacyId, "Playlist",
            [new VodTitle(new VodKey(legacyId, "movie:1"), VodKind.Movie, "Film", "Films", "http://example.test/film.mp4")],
            [],
            prune: false);

        await MobileM3uSources.RepairAsync(temp.Database);

        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources WHERE type='M3U' AND id=" + legacyId));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_source_extensions WHERE sourceId=" + legacyId + " AND originalKind IS NULL"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE remoteId='movie:1' AND name='Film'"));
    }

    [Fact]
    public async Task M3uImport_LegacyOnlySource_PromotedAndRetained_InsidePromotion()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var legacyId = await SeedLegacyM3uSourceAsync(temp.Database, PlaylistUrl);
        await new MobileVodWriter(temp.Database).UpsertSourceAsync(
            legacyId, "Playlist",
            [new VodTitle(new VodKey(legacyId, "movie:legacy"), VodKind.Movie, "Legacy Film", "Films", "http://example.test/legacy.mp4")],
            [],
            prune: false);

        var playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="live1" group-title="Live",Channel
            http://example.test/live
            #EXTINF:-1 type="vod" group-title="Films",New Film
            http://example.test/new.mp4
            """;
        var importer = new MobileM3uPlaylistImporter(temp.Database);
        var result = await importer.ImportAllAsync(new PlaylistImportRequest(
            "Playlist",
            SourceUrl: PlaylistUrl,
            Content: new MemoryStream(System.Text.Encoding.UTF8.GetBytes(playlist)),
            ReplaceExistingChannels: true,
            PruneMissingVod: false,
            Kind: "m3u"));

        Assert.Equal(legacyId, result.Channels.SourceId);
        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources WHERE type='M3U'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_source_extensions WHERE sourceId=" + legacyId + " AND originalKind IS NULL"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels WHERE name='Channel'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE name='Legacy Film'")); // retained: prune disabled
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE name='New Film'"));
    }

    private static async Task<long> SeedLegacyM3uSourceAsync(MobileDatabase database, string url)
    {
        await using var connection = await database.OpenAsync();
        long id;
        await using (var insert = connection.Command("""
            INSERT INTO sources (name, type, url, createdAt, syncLive, syncMovies, syncSeries,
                hlsSupported, preferHls, livePrerollSecs, liveLatencyCustomSecs, maxConnections, maxConnectionsProbedAt)
            VALUES ('Playlist VOD', 'M3U', $url, 1, 1, 1, 1, 0, 0, -1, -1, 0, 0)
            RETURNING id
            """).Bind("$url", url))
        {
            id = Convert.ToInt64(await insert.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        await using var extension = connection.Command("""
            INSERT INTO windows_source_extensions (sourceId, originalKind) VALUES ($id, 'vod-m3u')
            """).Bind("$id", id);
        await extension.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
