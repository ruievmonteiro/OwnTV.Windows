using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class EpgPersistenceTests
{
    [Fact]
    public async Task EpgBatchRoundTripPrunesOldRowsAndFiltersChannels()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteEpgStore(temp.Database);
        var query = new SqliteProgrammeQuery(temp.Database);
        var settings = new SqliteEpgSettings(temp.Database);

        Assert.Null(await store.LastUpdatedAsync(CancellationToken.None));

        var now = DateTimeOffset.UtcNow;
        var fetchedAt = DateTimeOffset.FromUnixTimeMilliseconds(
            now.AddMinutes(-1).ToUnixTimeMilliseconds());
        var batch = new EpgBatch(
            [
                new Programme("news", now.AddHours(1), now.AddHours(2), "Jornal", "Notícias", "http://ts/news.ts"),
                new Programme("sports", now.AddHours(3), now.AddHours(4), "Desporto", null, null),
                new Programme("news", now.AddDays(-31), now.AddDays(-30), "Antigo", null, null)
            ],
            fetchedAt);

        Assert.Equal(3, await store.ApplyAsync(1, batch, CancellationToken.None));
        Assert.Equal(fetchedAt, await store.LastUpdatedAsync(CancellationToken.None));

        var all = await CollectAsync(query, new GuideWindow([], now, now.AddDays(1)));
        Assert.Equal(2, all.Count);
        Assert.Equal("news", all[0].ChannelKey);
        Assert.Equal("http://ts/news.ts", all[0].CatchupUrl);
        Assert.Equal("sports", all[1].ChannelKey);
        Assert.Null(all[1].CatchupUrl);

        var news = await CollectAsync(query, new GuideWindow(["news"], now, now.AddDays(1)));
        Assert.Single(news);
        Assert.Equal("Jornal", news[0].Title);

        var listed = await query.ListAsync(new GuideWindow([], now, now.AddDays(1)), CancellationToken.None);
        Assert.Equal(all, listed);
    }

    [Fact]
    public async Task EpgSettingsRoundTripAndRejectInvalidUris()
    {
        using var temp = await TempDatabase.CreateAsync();
        var settings = new SqliteEpgSettings(temp.Database);

        var saved = new EpgSettings(
            "http://portal/stalker", "token", "news=chan1", "{portal}/stream/{id}?t={token}",
            "00:1A:2B:3C:4D:5E", 12);
        await settings.SaveAsync(saved, CancellationToken.None);

        var loaded = await settings.LoadAsync(CancellationToken.None);
        Assert.Equal(saved, loaded);

        await Assert.ThrowsAsync<ArgumentException>(() => settings.SaveAsync(
            new EpgSettings("ftp://portal", null, string.Empty), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => settings.SaveAsync(
            new EpgSettings("http://portal", null, string.Empty, "{portal}/stream"),
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => settings.SaveAsync(
            saved with { RefreshHours = 0 }, CancellationToken.None));
    }

    private static async Task<List<Programme>> CollectAsync(
        IProgrammeQuery query,
        GuideWindow window)
    {
        var result = new List<Programme>();
        await foreach (var programme in query.StreamAsync(window, CancellationToken.None))
        {
            result.Add(programme);
        }

        return result;
    }
}
