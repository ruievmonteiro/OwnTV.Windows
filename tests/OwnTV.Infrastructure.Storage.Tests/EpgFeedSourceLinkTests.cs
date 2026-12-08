using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>Guide feeds registered by a playlist follow that playlist's lifecycle.</summary>
public sealed class EpgFeedSourceLinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AddAndUpdate_PersistTheSourceLink()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteEpgFeedStore(temp.Database);

        var feed = await store.AddAsync("Guide", "https://epg.example/a.xml", "ua", 7, Ct);
        var stored = await store.GetAsync(feed.Id, Ct);

        Assert.Equal(7, stored!.SourceId);
        Assert.Equal("ua", stored.UserAgent);

        await store.UpdateAsync(stored with { Name = "Renamed" }, Ct);
        var renamed = await store.GetAsync(feed.Id, Ct);
        Assert.Equal("Renamed", renamed!.Name);
        Assert.Equal(7, renamed.SourceId);
    }

    [Fact]
    public async Task RemoveBySource_RemovesThatPlaylistsFeedsAndProgrammesOnly()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteEpgFeedStore(temp.Database);
        var mine = await store.AddAsync("Mine", "https://epg.example/a.xml", null, 7, Ct);
        var other = await store.AddAsync("Other", "https://epg.example/b.xml", null, 8, Ct);
        var manual = await store.AddAsync("Manual", "https://epg.example/c.xml", null, null, Ct);
        var now = DateTimeOffset.UtcNow;
        var epg = new SqliteEpgStore(temp.Database);
        await epg.ApplyAsync(mine.Id, Batch(now, "news-a"), Ct);
        await epg.ApplyAsync(other.Id, Batch(now, "news-b"), Ct);
        await epg.ApplyAsync(manual.Id, Batch(now, "news-c"), Ct);

        await store.RemoveBySourceAsync(7, Ct);

        var feeds = await store.ListAsync(Ct);
        Assert.Equal([other.Id, manual.Id], feeds.Select(feed => feed.Id));
        Assert.Equal(0L, await ProgrammesAsync(temp, mine.Id));
        Assert.Equal(1L, await ProgrammesAsync(temp, other.Id));
        Assert.Equal(1L, await ProgrammesAsync(temp, manual.Id));
    }

    [Fact]
    public async Task RemoveAllLinked_KeepsManuallyAddedFeeds()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteEpgFeedStore(temp.Database);
        var linked = await store.AddAsync("Linked", "https://epg.example/a.xml", null, 7, Ct);
        var manual = await store.AddAsync("Manual", "https://epg.example/b.xml", null, null, Ct);
        await new SqliteEpgStore(temp.Database).ApplyAsync(linked.Id, Batch(DateTimeOffset.UtcNow), Ct);

        await store.RemoveAllLinkedAsync(Ct);

        var feed = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal(manual.Id, feed.Id);
        Assert.Equal(0L, await ProgrammesAsync(temp, linked.Id));
    }

    [Fact]
    public async Task BackupJsonCarriesFeedsWithoutTheirLocalSourceLink()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteEpgFeedStore(temp.Database);
        await store.AddAsync("Linked", "https://epg.example/a.xml", null, 7, Ct);

        var json = await store.ExportJsonAsync(Ct);
        await store.RemoveAllLinkedAsync(Ct);
        await store.MergeJsonAsync(json, Ct);

        var restored = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal("https://epg.example/a.xml", restored.Url);
        Assert.Null(restored.SourceId);
    }

    [Fact]
    public async Task RemoveProgrammes_DropsOnlyTheGivenFeedsCache()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteEpgFeedStore(temp.Database);
        var first = await store.AddAsync("First", "https://epg.example/a.xml", null, null, Ct);
        var second = await store.AddAsync("Second", "https://epg.example/b.xml", null, null, Ct);
        var epg = new SqliteEpgStore(temp.Database);
        await epg.ApplyAsync(first.Id, Batch(DateTimeOffset.UtcNow, "news-a"), Ct);
        await epg.ApplyAsync(second.Id, Batch(DateTimeOffset.UtcNow, "news-b"), Ct);

        await store.RemoveProgrammesAsync(first.Id, Ct);

        var feeds = await store.ListAsync(Ct);
        Assert.Equal(2, feeds.Count);   // feeds themselves stay
        Assert.Equal(0L, await ProgrammesAsync(temp, first.Id));
        Assert.Equal(1L, await ProgrammesAsync(temp, second.Id));
    }

    private static EpgBatch Batch(DateTimeOffset start, string channelKey = "news") =>
        new([new Programme(channelKey, start, start.AddHours(1), "Journal", null, null)], start);

    private static async Task<long> ProgrammesAsync(TempDatabase temp, long feedId)
    {
        await using var connection = await temp.Database.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM epg_programmes WHERE epg_source_id = $id;";
        command.Parameters.AddWithValue("$id", feedId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
