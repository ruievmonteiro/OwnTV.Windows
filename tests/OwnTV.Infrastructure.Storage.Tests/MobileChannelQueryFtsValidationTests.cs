using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// W8-2 validation: concrete ID-level evidence that the FTS4 global channel search preserves
/// the full-tuple keyset order (including ties across page boundaries) and every pre-existing
/// filter. Characterizes current contracts; no production behavior is changed by these tests.
/// </summary>
public sealed class MobileChannelQueryFtsValidationTests
{
    private static async Task<long> PromoteAsync(TempMobileDatabase temp, string url, IReadOnlyList<CatalogChannelDraft> channels)
    {
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            temp.Database,
            new CatalogSourceDescriptor("P", "m3u", url, url, PreserveProviderConfig: true),
            liveChannels: channels);
        await using var connection = await temp.Database.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id FROM sources WHERE url=$u";
        cmd.Parameters.AddWithValue("$u", url);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<List<(long SourceId, string NativeId)>> CollectIdsAsync(
        MobileDatabase db, ChannelFilter filter)
    {
        var list = new List<(long, string)>();
        await foreach (var ch in new MobileChannelQuery(db).StreamAsync(filter, CancellationToken.None))
        {
            list.Add((ch.Id.SourceId, ch.Id.NativeId));
        }

        return list;
    }

    [Fact]
    public async Task Pagination_WithSortKeyTiesAcrossSourcesAndNullRemoteIds_PreservesFullTupleOrder()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        // Same display names (hence same sortKey after the override below) in every source,
        // with overlapping remoteIds; two rows get NULL remoteId to exercise COALESCE ordering.
        string[] names = ["Tie Alpha", "Tie Bravo", "Tie Charlie", "Tie Delta", "Tie Echo"];
        var sourceIds = new List<long>();
        for (var s = 0; s < 3; s++)
        {
            var drafts = names.Select((name, i) =>
                new CatalogChannelDraft($"#{i}", name, "News", $"http://x/s{s}/{i}", null, false)).ToList();
            sourceIds.Add(await PromoteAsync(temp, $"https://x.test/s{s}.m3u", drafts));
        }

        await using var connection = await temp.Database.OpenAsync();
        await using (var tie = connection.Command("UPDATE windows_channel_extensions SET sortKey='tie'"))
        {
            await tie.ExecuteNonQueryAsync();
        }
        await using (var nullRemote = connection.Command(
            "UPDATE channels SET remoteId=NULL WHERE name='Tie Bravo'"))
        {
            await nullRemote.ExecuteNonQueryAsync();
        }

        // Ground truth: the exact tuple the query orders by.
        var expected = new List<(long, string)>();
        using (var truth = connection.Command(
            "SELECT c.sourceId, COALESCE(c.remoteId,'') FROM channels c ORDER BY 'tie', c.sourceId, COALESCE(c.remoteId,'')"))
        await using (var reader = await truth.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                expected.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }

        // Page size 3 over 15 rows with identical sortKey: ties straddle every boundary.
        // Contract note: the keyset tuple (sortKey, sourceId, remoteId) must be unique — it is
        // the ChannelId identity (SourceId, NativeId) plus sortKey — so at most one NULL
        // remoteId per source is representable; two would be the same logical channel.
        var found = await CollectIdsAsync(temp.Database, new ChannelFilter(null, null, "tie", PageSize: 3));
        Assert.Equal(expected, found);
        Assert.Equal(found.Count, found.Distinct().Count()); // no duplicates across pages
        Assert.Equal(15, found.Count);                        // nothing omitted
        // NULL remoteIds (one per source) sort first within their source (COALESCE '').
        Assert.Equal(3, found.Count(x => x.NativeId.Length == 0));
    }

    [Fact]
    public async Task Filters_ById_SourceCategoryHiddenDeletedSyncLive_ComposeWithMatchAndPaging()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var s1 = await PromoteAsync(temp, "https://x.test/a.m3u",
        [
            new CatalogChannelDraft("n1#h", "News Daily", "News", "http://x/1", null, false),
            new CatalogChannelDraft("n2#h", "News Tonight", "Sports", "http://x/2", null, false),
        ]);
        var s2 = await PromoteAsync(temp, "https://x.test/b.m3u",
        [
            new CatalogChannelDraft("n3#h", "News Weekly", "News", "http://x/3", null, false),
        ]);

        async Task<List<string>> Ids(ChannelFilter f) =>
            (await CollectIdsAsync(temp.Database, f)).Select(x => x.NativeId).ToList();

        // Baseline FTS search over all sources/categories.
        var all = await Ids(new ChannelFilter(null, null, "news", 100));
        Assert.Equal(3, all.Count);

        // sourceId filter.
        Assert.Equal(["n1#h", "n2#h"], (await Ids(new ChannelFilter(s1, null, "news", 100))).OrderBy(x => x).ToArray());
        Assert.Equal(["n3#h"], await Ids(new ChannelFilter(s2, null, "news", 100)));

        // categoryId filter (News category only; Tonight lives in Sports). Categories are per-source.
        var cats = await new MobileCategoryQuery(temp.Database).ListAsync(s1, CancellationToken.None);
        var newsCat = cats.Single(c => c.Name == "News").Id;
        var sportsCat = cats.Single(c => c.Name == "Sports").Id;
        // s1's News category holds only n1 (s2 has its own per-source News category).
        Assert.Equal(["n1#h"], await Ids(new ChannelFilter(null, newsCat, "news", 100)));
        Assert.Equal(["n2#h"], await Ids(new ChannelFilter(null, sportsCat, "news", 100)));

        // Hidden-by-regex: allowlist "News" with showHidden=false excludes the Sports category...
        var filterStore = new MobileSourceFilterStore(temp.Database);
        await filterStore.SaveAsync(new SourceFilterPreferences("News", ShowHiddenCategories: false));
        Assert.Equal(2, (await Ids(new ChannelFilter(null, null, "news", 100))).Count);
        Assert.Empty(await Ids(new ChannelFilter(null, sportsCat, "news", 100)));
        // ...and is reversible by showing hidden categories again.
        await filterStore.SaveAsync(new SourceFilterPreferences("News", ShowHiddenCategories: true));
        Assert.Equal(3, (await Ids(new ChannelFilter(null, null, "news", 100))).Count);

        // Locked categories are a VOD concept (windows_vod_locked_categories by name);
        // channel search has never consulted them — characterize, do not change.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var locked = connection.Command(
                "INSERT OR REPLACE INTO windows_vod_locked_categories(categoryName, locked) VALUES ('News', 1)");
            await locked.ExecuteNonQueryAsync();
        }
        Assert.Equal(3, (await Ids(new ChannelFilter(null, null, "news", 100))).Count);

        // deleted extension flag excludes by ID even under MATCH.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var delete = connection.Command(
                "UPDATE windows_channel_extensions SET deleted=1 WHERE channelId=(SELECT id FROM channels WHERE remoteId='n1#h')");
            await delete.ExecuteNonQueryAsync();
        }
        Assert.DoesNotContain("n1#h", await Ids(new ChannelFilter(null, null, "news", 100)));

        // syncLive gate excludes the whole source by ID.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var scope = connection.Command("UPDATE sources SET syncLive=0 WHERE id=$id").Bind("$id", s2);
            await scope.ExecuteNonQueryAsync();
        }
        Assert.Equal(["n2#h"], await Ids(new ChannelFilter(null, null, "news", 100)));

        // Preserved with keyset paging: pageSize=1 still yields exactly the surviving set.
        var paged = await Ids(new ChannelFilter(null, null, "news", PageSize: 1));
        Assert.Equal(["n2#h"], paged);
    }

    [Fact]
    public async Task ImportPath_NeverProducesNullOrDuplicateKeysetTuples()
    {
        // Regression lock for the keyset-uniqueness investigation: through the real M3U import
        // path every channel has a non-null, non-empty remoteId (hash/tvg based native id) and
        // the (sortKey, sourceId, remoteId) tuple the cursor orders by is unique. Duplicate
        // URLs in the playlist collapse onto one row via the writer's upsert-by-remoteId.
        using var temp = await TempMobileDatabase.CreateAsync();
        var playlist = new StringBuilder("#EXTM3U\n");
        for (var i = 0; i < 200; i++)
        {
            playlist.Append($"#EXTINF:-1,Channel {i}\nhttp://x/{i % 100}.ts\n"); // each URL twice
        }

        await new OwnTV.Infrastructure.Catalog.MobileM3uPlaylistImporter(temp.Database).ImportAllAsync(
            new PlaylistImportRequest("P", SourceUrl: "https://host/p.m3u", Content: new MemoryStream(Encoding.UTF8.GetBytes(playlist.ToString()))),
            ct: CancellationToken.None);

        await using var connection = await temp.Database.OpenAsync();
        async Task<long> Scalar(string sql)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM channels WHERE remoteId IS NULL OR remoteId = ''"));
        Assert.Equal(0, await Scalar("""
            SELECT COUNT(*) FROM (
                SELECT 1 FROM channels c
                JOIN windows_channel_extensions w ON w.channelId = c.id
                GROUP BY COALESCE(w.sortKey,''), c.sourceId, COALESCE(c.remoteId,'')
                HAVING COUNT(*) > 1)
            """));
    }

    [Fact]
    public async Task Filters_WithNoSearch_UnchangedByFtsMigration()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await PromoteAsync(temp, "https://x.test/a.m3u",
        [
            new CatalogChannelDraft("n1#h", "News Daily", "News", "http://x/1", null, false),
            new CatalogChannelDraft("s1#h", "Sports Live", "Sports", "http://x/2", null, false),
        ]);
        var all = await CollectIdsAsync(temp.Database, new ChannelFilter(null, null, null, 100));
        Assert.Equal(2, all.Count);
        Assert.Equal(2, all.Distinct().Count());
    }
}
