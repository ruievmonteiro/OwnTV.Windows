using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// MobileDatabase read layer: sources, LIVE categories (visibility), keyset channel paging,
/// EPG/guide/Stalker mappings and catalog statistics. Seeded through the same promotion the
/// importers use, so reads verify the Room + Windows-extension write contract.
/// </summary>
public sealed class MobileCatalogQueryTests
{
    private const string Url = "https://example.test/list.m3u";

    [Fact]
    public async Task SourceRepository_RoundTrips_LegacyContract()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var repo = new MobileSourceRepository(temp.Database);

        var source = Assert.Single(await repo.ListAsync(CancellationToken.None));
        Assert.Equal(sourceId, source.Id);
        Assert.Equal("m3u", source.Kind);
        Assert.Equal(Url, source.Url);
        Assert.Equal("cat@example.test", source.ImportOrigin);
        Assert.True(source.SyncLive);
        Assert.True(source.SyncSeries);
        Assert.Equal(source, await repo.GetAsync(sourceId, CancellationToken.None));
        Assert.Null(await repo.GetAsync(9999, CancellationToken.None));

        await repo.SaveProviderConfigAsync(sourceId, "user", "secret", "UA/1.0", "https://ref",
            preferHls: true, catchupDays: 5, catchupPreferHls: true, serverTimeZone: "Europe/Lisbon", giveUpMs: 12345);
        source = await repo.GetAsync(sourceId, CancellationToken.None);
        Assert.Equal("user", source!.Username);
        Assert.Equal("secret", source.Password);
        Assert.Equal("UA/1.0", source.UserAgent);
        Assert.Equal("https://ref", source.Referer);
        Assert.True(source.PreferHls);
        Assert.Equal(5, source.CatchupDays);
        Assert.True(source.CatchupPreferHls);
        Assert.Equal("Europe/Lisbon", source.ServerTimeZone);
        Assert.Equal(12345, source.GiveUpMs); // original ms survives the Room seconds column

        await repo.SaveScopeAsync(sourceId, syncLive: true, syncMovies: false, syncSeries: true);
        source = await repo.GetAsync(sourceId, CancellationToken.None);
        Assert.False(source!.SyncMovies);

        await repo.UpdateSourceAsync(sourceId, "Renamed", "https://other.test/x.m3u", "origin2");
        source = await repo.GetAsync(sourceId, CancellationToken.None);
        Assert.Equal("Renamed", source!.Name);
        Assert.Equal("https://other.test/x.m3u", source.Url);
        Assert.Equal("origin2", source.ImportOrigin);

        await repo.SaveEpgConfigAsync(sourceId, enabled: false, refreshHours: 12, useLogos: false);
        await repo.RecordEpgSyncAsync(sourceId, EpgSyncStatus.Synced, 7, 42, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        source = await repo.GetAsync(sourceId, CancellationToken.None);
        Assert.False(source!.EpgEnabled);
        Assert.Equal(12, source.EpgRefreshHours);
        Assert.False(source.EpgUseLogos);
        Assert.Equal(EpgSyncStatus.Synced, source.EpgStatus);
        Assert.Equal(7, source.EpgChannels);
        Assert.Equal(42, source.EpgProgrammes);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), source.EpgLastSyncUtc);

        await repo.SetEpgStatusAsync(sourceId, EpgSyncStatus.Failed);
        Assert.Equal(EpgSyncStatus.Failed, (await repo.GetAsync(sourceId, CancellationToken.None))!.EpgStatus);

        // EPG logos map by EPG key (native-id prefix), exactly like the legacy repository.
        await repo.UpdateEpgLogosAsync(sourceId, new Dictionary<string, string> { ["news"] = "https://img/news.png" });
        await using var connection = await temp.Database.OpenAsync();
        // Every channel carrying the EPG key gets the logo (legacy UpdateEpgLogos semantics).
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels WHERE logoUrl='https://img/news.png' AND epgChannelId='news'"));
    }

    [Fact]
    public async Task CategoryQuery_LiveOnly_OrderedByName_VisibilityRegex_AndShowHidden()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var categories = new MobileCategoryQuery(temp.Database);

        // Only LIVE categories surface here; MOVIE/SERIES categories belong to MobileVodQuery.
        var list = await categories.ListAsync(sourceId, CancellationToken.None);
        Assert.Equal(["News", "Sports"], list.Select(c => c.Name).ToArray());
        Assert.Equal(["News", "Sports"], (await categories.ListAsync(null, CancellationToken.None)).Select(c => c.Name).ToArray());

        var filterStore = new MobileSourceFilterStore(temp.Database);
        await filterStore.SaveAsync(new SourceFilterPreferences("News", ShowHiddenCategories: false));
        Assert.Equal(["News"], (await categories.ListAsync(sourceId, CancellationToken.None)).Select(c => c.Name).ToArray());
        Assert.Equal(["News", "Sports"], (await categories.ListAllAsync(sourceId, CancellationToken.None)).Select(c => c.Name).ToArray());

        await filterStore.SaveAsync(new SourceFilterPreferences("News", ShowHiddenCategories: true));
        Assert.Equal(["News", "Sports"], (await categories.ListAsync(sourceId, CancellationToken.None)).Select(c => c.Name).ToArray());
    }

    [Fact]
    public async Task ChannelQuery_KeysetPaging_Search_SyncLiveGate_Deleted_EpgKeys_Guide()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var query = new MobileChannelQuery(temp.Database);
        var ct = CancellationToken.None;

        // Full stream in keyset order; page size 2 must not duplicate or skip rows.
        var all = new List<Channel>();
        await foreach (var channel in query.StreamAsync(new ChannelFilter(null, null, null, 100), ct))
        {
            all.Add(channel);
        }
        Assert.Equal(3, all.Count);

        var page1 = new List<Channel>();
        await foreach (var channel in query.StreamAsync(new ChannelFilter(null, null, null, 2), ct))
        {
            page1.Add(channel);
        }
        Assert.Equal(3, page1.Count); // StreamAsync pages internally until exhaustion

        // Folded (accent/case-insensitive) search over Windows nameSearch.
        var found = new List<Channel>();
        await foreach (var channel in query.StreamAsync(new ChannelFilter(null, null, "NOTICIAS", 100), ct))
        {
            found.Add(channel);
        }
        Assert.Equal(["Notícias 1", "Notícias 2"], found.Select(c => c.Name).ToArray());

        // Source filter + category filter.
        var bySource = new List<Channel>();
        await foreach (var channel in query.StreamAsync(new ChannelFilter(sourceId, null, null, 100), ct))
        {
            bySource.Add(channel);
        }
        Assert.Equal(3, bySource.Count);
        var newsCategoryId = (await new MobileCategoryQuery(temp.Database).ListAsync(sourceId, ct)).Single(c => c.Name == "News").Id;
        var byCategory = new List<Channel>();
        await foreach (var channel in query.StreamAsync(new ChannelFilter(null, newsCategoryId, null, 100), ct))
        {
            byCategory.Add(channel);
        }
        Assert.Equal(2, byCategory.Count);

        // EPG keys derive from the native-id prefix; guide rows carry provider/category names.
        Assert.Equal(["news", "sports1"], await query.ListEpgKeysAsync(ct));
        Assert.Equal(["news", "sports1"], await query.ListEpgKeysAsync(sourceId, ct));
        var guide = await query.ListGuideChannelsAsync(newsCategoryId, null, ct);
        Assert.Equal(2, guide.Count);
        Assert.All(guide, row => Assert.Equal("news", row.EpgKey));
        Assert.All(guide, row => Assert.Equal("News", row.CategoryName));

        // Deleted channels (Windows extension) disappear from every read.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var delete = connection.Command("""
                UPDATE windows_channel_extensions SET deleted = 1
                WHERE channelId = (SELECT id FROM channels WHERE epgChannelId = 'sports1')
                """);
            await delete.ExecuteNonQueryAsync(ct);
        }
        Assert.Equal(["news"], await query.ListEpgKeysAsync(ct));

        // syncLive = 0 hides the whole source from channel reads.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var scope = connection.Command("UPDATE sources SET syncLive = 0 WHERE id = $id").Bind("$id", sourceId);
            await scope.ExecuteNonQueryAsync(ct);
        }
        Assert.Empty(await query.ListEpgKeysAsync(ct));
        var remaining = 0;
        await foreach (var _ in query.StreamAsync(new ChannelFilter(null, null, null, 100), ct))
        {
            remaining++;
        }
        Assert.Equal(0, remaining);
    }

    [Fact]
    public async Task ChannelQuery_StalkerIds_AreMappedFromStreamReference()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var descriptor = new CatalogSourceDescriptor("Portal", "stalker", "http://portal", "http://portal", PreserveProviderConfig: true);
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            temp.Database,
            descriptor,
            liveChannels:
            [
                new CatalogChannelDraft("news#abc123", "News", "News", "stalker:chan1\nffmpeg http://x/chan1_", null, false, EpgChannelId: "news"),
                new CatalogChannelDraft("plain#def456", "Plain", "News", "http://cdn/plain", null, false, EpgChannelId: "plain"),
            ],
            ct: CancellationToken.None);
        var sourceId = await ScalarAsync(await temp.Database.OpenAsync(), "SELECT id FROM sources WHERE type='STALKER'");

        var map = await new MobileChannelQuery(temp.Database)
            .ListStalkerChannelIdsAsync(sourceId, CancellationToken.None);

        Assert.Equal(new Dictionary<string, string> { ["chan1"] = "news" }, map);
    }

    [Fact]
    public async Task CatalogStats_CountStoredCatalog_ExcludedDeletedChannels()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var stats = new MobileCatalogStats(temp.Database);

        var counts = await stats.GetCountsAsync(CancellationToken.None);
        Assert.Equal(1, counts.Sources);
        Assert.Equal(2, counts.Categories); // LIVE only
        Assert.Equal(3, counts.Channels);

        var perSource = Assert.Single(await stats.GetSourceCountsAsync(CancellationToken.None));
        Assert.Equal(new SourceCounts(sourceId, 3, 1, 1), perSource);

        await using var connection = await temp.Database.OpenAsync();
        await using var delete = connection.Command("""
            UPDATE windows_channel_extensions SET deleted = 1 WHERE channelId = (SELECT MIN(id) FROM channels)
            """);
        await delete.ExecuteNonQueryAsync();
        Assert.Equal(2, (await stats.GetCountsAsync(CancellationToken.None)).Channels);
        Assert.Equal(2, Assert.Single(await stats.GetSourceCountsAsync(CancellationToken.None)).Channels);
    }

    [Fact]
    public async Task ClearAsync_RemovesAllCatalogRows()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        _ = await SeedAsync(temp.Database);
        var writer = new MobileCatalogWriter(temp.Database);

        var removed = await writer.ClearAsync(CancellationToken.None);

        Assert.Equal(3, removed); // channels removed (legacy ClearAsync parity)
        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sources"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM channels"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM categories"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM movies"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM series"));
    }

    /// <summary>Seeds one M3U-shaped source: 3 channels / 2 LIVE categories + 1 movie + 1 series w/ episode.</summary>
    private static async Task<long> SeedAsync(MobileDatabase database)
    {
        var descriptor = new CatalogSourceDescriptor(
            "Playlist", "m3u", Url, "cat@example.test", CatchupDays: 3, PreserveProviderConfig: true);
        var result = await MobileCatalogUnitOfWork.PromoteSourceAsync(
            database,
            descriptor,
            liveChannels:
            [
                new CatalogChannelDraft("news#h1", "Notícias 1", "News", "http://x/1", "logo1", false, Catchup: true, CatchupDays: 3, EpgChannelId: "news"),
                new CatalogChannelDraft("news#h2", "Notícias 2", "News", "http://x/2", null, false, EpgChannelId: "news"),
                new CatalogChannelDraft("sports1#h3", "Desporto", "Sports", "http://x/3", null, true, EpgChannelId: "sports1"),
            ],
            vodTitles:
            [
                new VodTitle(new VodKey(0, "movie:1"), VodKind.Movie, "Film One", "Films", "http://x/film.mp4", ProviderName: "Playlist"),
                new VodTitle(new VodKey(0, "series:1"), VodKind.Series, "Show One", "Drama", "", ProviderName: "Playlist"),
            ],
            vodEpisodes:
            [
                new VodEpisode("e:1", new VodKey(0, "series:1"), 1, 1, "Pilot", "http://x/ep1.mp4"),
            ],
            ct: CancellationToken.None,
            pruneVod: false,
            replaceLive: false,
            preserveProviderConfig: true);
        return result.SourceId;
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
