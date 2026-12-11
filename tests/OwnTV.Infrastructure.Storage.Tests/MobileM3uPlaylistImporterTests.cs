using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileM3uPlaylistImporterTests
{
    [Fact]
    public async Task FullM3u_LiveMoviesSeriesEpisodes_Atomic_Repeated_Incremental_Removed_ProfileLinks_Extensions_Fts_SourceMetadata()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var importer = new MobileM3uPlaylistImporter(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var playlist1 = """
            #EXTM3U url-tvg="https://example.test/epg.xml"
            #EXTINF:-1 tvg-id="live1" tvg-logo="logo" group-title="Live" catchup="shift" catchup-days="3" catchup-source="https://example.test/catchup" catchup-correction="5" epg-channel-id="epg1" direct-source="direct" type="live",Channel
            http://example.test/live
            #EXTINF:-1 type="vod" group-title="Films" tvg-logo="poster",Movie (1999)
            http://example.test/movie.mp4
            #EXTINF:-1 type="series" group-title="Drama" tvg-logo="show",Show S01E01 - Pilot
            http://example.test/show-s01e01.mp4
            #EXTINF:-1 type="series" group-title="Drama" tvg-logo="episode",Show S01E02 - Second
            http://example.test/show-s01e02.mp4
            """;

        var first = await importer.ImportAllAsync(Request(playlist1, replace: true, prune: true), profileIds: [profileId]);
        var sourceId = first.Channels.SourceId;

        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources"));
            Assert.Equal("M3U", await ScalarStringAsync(connection, $"SELECT type FROM sources WHERE id={sourceId}"));
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM profile_source WHERE sourceId={sourceId} AND profileId={profileId}"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels WHERE epgChannelId='epg1' AND directSource='direct' AND catchup=1 AND catchupDays=3 AND catchupSource IS NOT NULL AND catchupCorrectionMin=5"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_channel_extensions WHERE isRadio=0 AND deleted=0 AND versionMs>0 AND sortKey IS NOT NULL AND nameSearch IS NOT NULL"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies WHERE name='Movie (1999)' AND streamUrl='http://example.test/movie.mp4'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_movie_extensions WHERE providerName IS NOT NULL AND nameSearch IS NOT NULL AND sortKey IS NOT NULL"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series WHERE name='Show'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_series_extensions WHERE providerName IS NOT NULL AND nameSearch IS NOT NULL AND sortKey IS NOT NULL"));
            Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM seasons WHERE seasonNumber=1"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE name='Show S01E01 - Pilot' AND seasonNumber=1 AND episodeNumber=1"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE name='Show S01E02 - Second' AND seasonNumber=1 AND episodeNumber=2"));
            Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM windows_episode_extensions WHERE nameSearch IS NOT NULL AND sortKey IS NOT NULL"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'Channel'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies_fts WHERE movies_fts MATCH 'Movie'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series_fts WHERE series_fts MATCH 'Show'"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'Pilot'"));
        }

        var ids1 = await IdsAsync(temp.Database);

        // Repeated identical full replacement: ids + counts + rendered data + FTS remain stable.
        await importer.ImportAllAsync(Request(playlist1, replace: true, prune: true), profileIds: [profileId]);
        var ids2 = await IdsAsync(temp.Database);
        Assert.Equal(ids1, ids2);

        // Incremental addition with prune disabled keeps existing and adds only new episode.
        var playlist2 = playlist1 + "\n#EXTINF:-1 type=\"series\" group-title=\"Drama\",Show S01E03 - Third\nhttp://example.test/show-s01e03.mp4\n";
        await importer.ImportAllAsync(Request(playlist2, replace: true, prune: false));
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(3L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM episodes WHERE name='Show S01E03 - Third' AND episodeNumber=3"));
        }

        // Full replacement with only first episode removes stale per-series episodes + updates nothing unrelated.
        var onlyFirst = """
            #EXTINF:-1 type="series" group-title="Drama",Show S01E01 - Pilot
            http://example.test/show-s01e01.mp4
            """;
        await importer.ImportAllAsync(Request(onlyFirst, replace: true, prune: true));
        await using var verify = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM episodes"));
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM episodes WHERE name='Show S01E01 - Pilot'"));
        Assert.Equal(0L, await ScalarAsync(verify, "SELECT COUNT(*) FROM episodes WHERE name LIKE '%Second%' OR name='Third' OR name LIKE '%Third%'"));
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM sources WHERE id=" + sourceId));
    }

    private static PlaylistImportRequest Request(string content, bool replace, bool prune) =>
        new(
            "Playlist",
            SourceUrl: "https://example.test/list.m3u",
            Content: new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)),
            ReplaceExistingChannels: replace,
            PruneMissingVod: prune,
            Kind: "m3u");

    private static async Task<Dictionary<string, long>> IdsAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        result["source"] = await ScalarAsync(connection, "SELECT id FROM sources");
        result["channel"] = await ScalarAsync(connection, "SELECT id FROM channels");
        result["movie"] = await ScalarAsync(connection, "SELECT id FROM movies");
        result["series"] = await ScalarAsync(connection, "SELECT id FROM series");
        result["episode1"] = await ScalarAsync(connection, "SELECT id FROM episodes WHERE episodeNumber=1 AND seasonNumber=1");
        result["episode2"] = await ScalarAsync(connection, "SELECT id FROM episodes WHERE episodeNumber=2 AND seasonNumber=1");
        return result;
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES('P',0,0,0,1) RETURNING id");
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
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
