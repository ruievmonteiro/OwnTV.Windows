using System.Diagnostics;
using System.Text;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Wave 7 coverage ports for the legacy scale gates (50k-channel import/scan and the
/// >999-key programme query), now exercising the real Mobile import and query paths.
/// Budgets mirror the legacy assertions.
/// </summary>
public sealed class MobileCatalogScaleTests
{
    [Fact]
    public async Task FiftyThousandChannelsImportAndScanWithinBudget()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var playlist = BuildPlaylist(50_000);
        var importer = new MobileM3uPlaylistImporter(temp.Database);

        var importStopwatch = Stopwatch.StartNew();
        var result = await importer.ImportAllAsync(
            new PlaylistImportRequest(
                "Big",
                SourceUrl: "https://host/big.m3u",
                Content: new MemoryStream(Encoding.UTF8.GetBytes(playlist))),
            ct: TestContext.Current.CancellationToken);
        importStopwatch.Stop();

        Assert.Equal(50_000, result.Channels.Channels);

        var channelQuery = new MobileChannelQuery(temp.Database);
        var scanStopwatch = Stopwatch.StartNew();
        var count = 0;
        await foreach (var _ in channelQuery.StreamAsync(
            new ChannelFilter(null, null, null, PageSize: 1000), TestContext.Current.CancellationToken))
        {
            count++;
        }

        scanStopwatch.Stop();
        Assert.Equal(50_000, count);
        Assert.True(importStopwatch.Elapsed < TimeSpan.FromSeconds(30), $"import took {importStopwatch.Elapsed}");
        Assert.True(scanStopwatch.Elapsed < TimeSpan.FromSeconds(5), $"scan took {scanStopwatch.Elapsed}");
    }

    [Fact]
    public async Task ProgrammeQueryHandlesMoreKeysThanSqlVariables()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileEpgStore(temp.Database);
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var programmes = Enumerable.Range(0, 1500)
            .Select(i => new Programme($"ch-{i:D4}", now, now.AddHours(1), $"Show {i}", null, null, 9))
            .ToArray();
        await store.ApplyAsync(9, new EpgBatch(programmes, now), TestContext.Current.CancellationToken);

        var query = new MobileProgrammeQuery(temp.Database);
        var window = new GuideWindow(
            programmes.Select(p => p.ChannelKey).ToArray(),
            now.AddMinutes(-30), now.AddHours(2));
        var items = await query.ListAsync(window, TestContext.Current.CancellationToken);

        Assert.Equal(1500, items.Count);
    }

    [Fact]
    public async Task GuideChannelsReturnEveryMatchWithoutCap()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var descriptor = new CatalogSourceDescriptor(
            "P", "m3u", "https://host/big.m3u", "https://host/big.m3u", PreserveProviderConfig: true);
        var drafts = Enumerable.Range(0, 450)
            .Select(i => new CatalogChannelDraft(
                $"ch{i}#h{i}", $"Channel {i}", "G", $"http://host/{i}", null, false, EpgChannelId: $"ch{i}"))
            .ToArray();
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            temp.Database, descriptor, liveChannels: drafts, ct: TestContext.Current.CancellationToken);

        var guide = await new MobileChannelQuery(temp.Database).ListGuideChannelsAsync(null, null, TestContext.Current.CancellationToken);

        Assert.Equal(450, guide.Count);
    }

    private static string BuildPlaylist(int count)
    {
        var builder = new StringBuilder("#EXTM3U\n");
        for (var i = 0; i < count; i++)
        {
            builder.Append($"#EXTINF:-1 tvg-id=\"canal-{i:D5}\" group-title=\"G{i % 50}\",Canal {i:D5}\nhttp://host/{i}\n");
        }

        return builder.ToString();
    }
}
