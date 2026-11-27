using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class EpgSourceTests
{
    [Fact]
    public async Task PerSourceConfigStatusLogosAndRegexFilteredKeys()
    {
        using var temp = await TempDatabase.CreateAsync();
        var sources = new SqliteSourceRepository(temp.Database);
        var channels = new SqliteChannelQuery(temp.Database);

        var first = await ImportAsync(
            temp,
            "Portal A",
            "http://portal-a",
            [
                new StalkerChannel("1", "news", "Notícias", "News", null, false, "cmd-news"),
                new StalkerChannel("2", "adult", "Adultos", "Adult", null, false, "cmd-adult")
            ]);
        var second = await ImportAsync(
            temp,
            "Portal B",
            "http://portal-b",
            [new StalkerChannel("3", "sports", "Desporto", "Sports", null, false, "cmd-sports")]);

        await new SqliteSourceFilterStore(temp.Database).SaveAsync(
            new SourceFilterPreferences(CategoryRegex: "(?i)news|sports"),
            CancellationToken.None);

        await sources.SaveEpgConfigAsync(first, false, 12, false, CancellationToken.None);
        await sources.SaveEpgConfigAsync(second, true, 24, true, CancellationToken.None);

        var firstLoaded = await sources.GetAsync(first, CancellationToken.None);
        Assert.False(firstLoaded!.EpgEnabled);
        Assert.Equal(12, firstLoaded.EpgRefreshHours);
        Assert.False(firstLoaded.EpgUseLogos);
        var secondLoaded = await sources.GetAsync(second, CancellationToken.None);
        Assert.True(secondLoaded!.EpgEnabled);
        Assert.Equal(24, secondLoaded.EpgRefreshHours);
        Assert.True(secondLoaded.EpgUseLogos);

        await sources.SetEpgStatusAsync(first, EpgSyncStatus.Connecting, CancellationToken.None);
        Assert.Equal(
            EpgSyncStatus.Connecting,
            (await sources.GetAsync(first, CancellationToken.None))!.EpgStatus);

        var syncedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        await sources.RecordEpgSyncAsync(
            first, EpgSyncStatus.Synced, 1, 42, syncedAt, CancellationToken.None);
        firstLoaded = (await sources.GetAsync(first, CancellationToken.None))!;
        Assert.Equal(EpgSyncStatus.Synced, firstLoaded.EpgStatus);
        Assert.Equal(syncedAt.ToUnixTimeMilliseconds(), firstLoaded.EpgLastSyncUtc!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(1, firstLoaded.EpgChannels);
        Assert.Equal(42, firstLoaded.EpgProgrammes);

        await sources.RecordEpgSyncAsync(
            first, EpgSyncStatus.Failed, 0, 0, null, CancellationToken.None);
        firstLoaded = (await sources.GetAsync(first, CancellationToken.None))!;
        Assert.Equal(EpgSyncStatus.Failed, firstLoaded.EpgStatus);
        Assert.Equal(syncedAt.ToUnixTimeMilliseconds(), firstLoaded.EpgLastSyncUtc!.Value.ToUnixTimeMilliseconds());

        await sources.SetEpgStatusAsync(
            first, EpgSyncStatus.DisabledNoChannels, CancellationToken.None);
        Assert.Equal(
            EpgSyncStatus.DisabledNoChannels,
            (await sources.GetAsync(first, CancellationToken.None))!.EpgStatus);

        var firstKeys = await channels.ListEpgKeysAsync(first, CancellationToken.None);
        Assert.Contains("news", firstKeys);
        Assert.DoesNotContain("adult", firstKeys);
        Assert.DoesNotContain("sports", firstKeys);

        var firstIds = await channels.ListStalkerChannelIdsAsync(first, CancellationToken.None);
        Assert.Equal("news", firstIds["1"]);
        Assert.False(firstIds.ContainsKey("2"));
        var secondIds = await channels.ListStalkerChannelIdsAsync(second, CancellationToken.None);
        Assert.Equal("sports", secondIds["3"]);
        Assert.False(secondIds.ContainsKey("1"));

        var secondKeys = await channels.ListEpgKeysAsync(second, CancellationToken.None);
        Assert.Contains("sports", secondKeys);
        Assert.DoesNotContain("news", secondKeys);

        await sources.UpdateEpgLogosAsync(
            first,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["news"] = "http://cdn/news.png" },
            CancellationToken.None);

        var imported = new List<Channel>();
        await foreach (var channel in channels.StreamAsync(
                           new ChannelFilter(first, null, null, 100),
                           CancellationToken.None))
        {
            imported.Add(channel);
        }

        Assert.Equal("http://cdn/news.png", Assert.Single(imported).LogoUrl);
    }

    [Fact]
    public async Task ProgrammeCacheKeepsNewestSyncAndTracksSourceProvenance()
    {
        using var temp = await TempDatabase.CreateAsync();
        var sources = new SqliteSourceRepository(temp.Database);
        var first = await EnsureSourceAsync(temp, "Portal A", "http://portal-a");
        var second = await EnsureSourceAsync(temp, "Portal B", "http://portal-b");
        var store = new SqliteEpgStore(temp.Database);
        var query = new SqliteProgrammeQuery(temp.Database);
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var end = start.AddHours(1);

        await store.ApplyAsync(first, BatchAt(start, end, "Primeira", start.AddMinutes(-30)), CancellationToken.None);
        await store.ApplyAsync(second, BatchAt(start, end, "Segunda", start.AddMinutes(-10)), CancellationToken.None);
        await store.ApplyAsync(first, BatchAt(start, end, "Antiga", start.AddMinutes(-40)), CancellationToken.None);

        var programmes = await CollectAsync(query, new GuideWindow([], start.AddMinutes(-1), end.AddMinutes(1)));
        var news = Assert.Single(programmes);
        Assert.Equal("Segunda", news.Title);

        await using var connection = await temp.Database.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT epg_source_id FROM epg_programmes WHERE channel_key = 'news';";
        Assert.Equal(second, Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken.None)));
    }

    private static async Task<long> ImportAsync(
        TempDatabase temp,
        string name,
        string url,
        IReadOnlyList<StalkerChannel> channels)
    {
        using var portal = new FakePortal(url, channels);
        var result = await new StalkerCatalogImporter(temp.Database, portal)
            .ImportAsync(new StalkerImportRequest(name), CancellationToken.None);
        return result.SourceId;
    }

    private static async Task<long> EnsureSourceAsync(TempDatabase temp, string name, string url)
    {
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor(name, "stalker", url, url),
            CancellationToken.None);
        return source.Id;
    }

    private static EpgBatch BatchAt(
        DateTimeOffset start,
        DateTimeOffset end,
        string title,
        DateTimeOffset fetchedAt) =>
        new(
            [new Programme("news", start, end, title, null, null)],
            fetchedAt);

    private static async Task<List<Programme>> CollectAsync(IProgrammeQuery query, GuideWindow window)
    {
        var result = new List<Programme>();
        await foreach (var programme in query.StreamAsync(window, CancellationToken.None))
        {
            result.Add(programme);
        }

        return result;
    }

    private sealed class FakePortal(string portalUrl, IReadOnlyList<StalkerChannel> channels)
        : IStalkerPortalSource
    {
        public string PortalUrl => portalUrl;

        public Task<IReadOnlyList<StalkerChannel>> ListChannelsAsync(CancellationToken ct = default) =>
            Task.FromResult(channels);

        public Task<string> ResolveStreamUrlAsync(
            string channelId,
            string cmd,
            CancellationToken ct = default) =>
            Task.FromResult("http://cdn/" + channelId);

        public void Dispose()
        {
        }
    }
}
