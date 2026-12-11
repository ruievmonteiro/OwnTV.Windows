using System.Diagnostics;
using System.Text;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class CatalogStorageTests
{
    private const string Playlist = """
        #EXTM3U
        #EXTINF:-1 tvg-id="a.pt" group-title="Notícias",Canal A
        https://stream.example/a.m3u8
        #EXTINF:-1 tvg-id="b.pt" group-title="Notícias",Canal B
        https://stream.example/b.m3u8
        #EXTINF:-1 group-title="Rádio",Rádio C
        https://stream.example/c.mp3
        """;

    [Fact]
    public async Task MigrationCreatesSchemaAndDefaultProfile()
    {
        using var temp = await TempDatabase.CreateAsync();

        var counts = await new SqliteCatalogStats(temp.Database).GetCountsAsync(CancellationToken.None);

        await using var connection = await temp.Database.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM profiles WHERE is_current = 1 LIMIT 1;";
        var currentName = await command.ExecuteScalarAsync(CancellationToken.None);
        Assert.Equal("Default", currentName);
        Assert.Equal(new CatalogCounts(0, 0, 0), counts);
    }

    [Fact]
    public async Task ImportWritesChannelsAndCategories()
    {
        using var temp = await TempDatabase.CreateAsync();
        var result = await ImportAsync(temp, Playlist);

        Assert.Equal(3, result.Channels);
        Assert.Equal(2, result.Categories);

        var channels = await ReadAllAsync(temp, new ChannelFilter(null, null, null));
        Assert.Equal(3, channels.Count);
        Assert.Equal("Canal A", channels[0].Name);
        Assert.All(channels, channel => Assert.False(string.IsNullOrWhiteSpace(channel.StreamUrl)));

        var radio = Assert.Single(channels, c => c.Name == "Rádio C");
        Assert.True(radio.IsRadio);

        var categories = await new SqliteCategoryQuery(temp.Database).ListAsync(null, CancellationToken.None);
        Assert.Equal(new[] { "Notícias", "Rádio" }, categories.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReimportReplacesInsteadOfDuplicating()
    {
        using var temp = await TempDatabase.CreateAsync();
        await ImportAsync(temp, Playlist);
        await ImportAsync(temp, Playlist);

        var channels = await ReadAllAsync(temp, new ChannelFilter(null, null, null));
        Assert.Equal(3, channels.Count);

        var counts = await new SqliteCatalogStats(temp.Database).GetCountsAsync(CancellationToken.None);
        Assert.Equal(1, counts.Sources);
        Assert.Equal(3, counts.Channels);
    }

    [Fact]
    public async Task SearchIgnoresCaseAndAccents()
    {
        using var temp = await TempDatabase.CreateAsync();
        await ImportAsync(temp, """
            #EXTM3U
            #EXTINF:-1,Café Central
            https://stream.example/cafe.m3u8
            #EXTINF:-1,Outro Canal
            https://stream.example/outro.m3u8
            """);

        var byAccent = await ReadAllAsync(temp, new ChannelFilter(null, null, "CAFÉ"));
        var byPlain = await ReadAllAsync(temp, new ChannelFilter(null, null, "cafe"));

        Assert.Single(byAccent);
        Assert.Single(byPlain);
        Assert.Equal("Café Central", byAccent[0].Name);
    }

    [Fact]
    public async Task KeysetPaginationReturnsEveryChannelOnce()
    {
        using var temp = await TempDatabase.CreateAsync();
        await ImportAsync(temp, BuildPlaylist(25));

        var all = await ReadAllAsync(temp, new ChannelFilter(null, null, null, PageSize: 4));
        var distinct = all.Select(c => c.Id).Distinct().Count();

        Assert.Equal(25, all.Count);
        Assert.Equal(25, distinct);
        Assert.Equal(all.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal), all.Select(c => c.Name));
    }

    [Fact]
    public async Task GuideChannelsDeriveEpgKeyFromNativeId()
    {
        using var temp = await TempDatabase.CreateAsync();
        await ImportAsync(temp, Playlist);
        await SeedAsync(temp,
            ("a.pt#deadbeef", "Guia A", 1, "a.pt", "logo-a", "https://stream.example/a", false),
            ("b.pt#cafebabe", "Guia B", 1, "b.pt", null, "https://stream.example/b", false),
            ("c.pt#feedface", "Guia Rádio", 2, "c.pt", null, "https://stream.example/c", true));

        var query = new SqliteChannelQuery(temp.Database);
        var rows = await query.ListGuideChannelsAsync(null, "guia", CancellationToken.None);

        Assert.Equal(3, rows.Count);
        Assert.Equal("a.pt", rows[0].EpgKey);
        Assert.Equal("a.pt#deadbeef", rows[0].Id.NativeId);
        Assert.Equal("Guia A", rows[0].Name);
        Assert.Equal("logo-a", rows[0].LogoUrl);
        Assert.Equal("Test source", rows[0].ProviderName);
        Assert.Equal("Notícias", rows[0].CategoryName);
        Assert.Equal("b.pt", rows[1].EpgKey);
        Assert.Equal("https://stream.example/b", rows[1].StreamUrl);

        var radios = await query.ListGuideChannelsAsync(2, "guia", CancellationToken.None);
        Assert.Single(radios);
        Assert.True(radios[0].IsRadio);
        Assert.Equal("c.pt", radios[0].EpgKey);

        var filtered = await query.ListGuideChannelsAsync(null, "guia b", CancellationToken.None);
        Assert.Single(filtered);
        Assert.Equal("b.pt", filtered[0].EpgKey);
    }

    [Fact]
    public async Task GuideChannelsReturnEveryMatchWithoutCap()
    {
        using var temp = await TempDatabase.CreateAsync();
        await ImportAsync(temp, BuildPlaylist(450));

        var rows = await new SqliteChannelQuery(temp.Database)
            .ListGuideChannelsAsync(null, null, CancellationToken.None);

        Assert.Equal(450, rows.Count);
    }

    [Fact]
    public async Task ProgrammeQueryHandlesMoreKeysThanSqlVariables()
    {
        using var temp = await TempDatabase.CreateAsync();
        await ImportAsync(temp, BuildPlaylist(1000));

        var channels = await new SqliteChannelQuery(temp.Database)
            .ListGuideChannelsAsync(null, null, CancellationToken.None);
        Assert.Equal(1000, channels.Count);

        var now = DateTimeOffset.UtcNow;
        var last = channels[^1];
        await new SqliteEpgStore(temp.Database).ApplyAsync(
            1,
            new EpgBatch(
                [new Programme(last.EpgKey, now.AddHours(1), now.AddHours(2), "Bluey", null, null)],
                now),
            CancellationToken.None);

        var keys = channels.Select(channel => channel.EpgKey).Distinct(StringComparer.Ordinal).ToArray();
        var programmes = await new SqliteProgrammeQuery(temp.Database).ListAsync(
            new GuideWindow(keys, now, now.AddDays(1)), CancellationToken.None);

        var programme = Assert.Single(programmes);
        Assert.Equal("Bluey", programme.Title);
    }

    private static async Task SeedAsync(
        TempDatabase temp,
        params (string NativeId, string Name, long CategoryId, string? EpgKey, string? LogoUrl, string StreamUrl, bool IsRadio)[] channels)
    {
        await using var connection = await temp.Database.OpenAsync(CancellationToken.None);
        foreach (var channel in channels)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO channels(source_id, native_id, name, name_search, category_id, logo_url,
                                     stream_url, is_radio, sort_key, deleted)
                VALUES (1, $native, $name, $search, $category, $logo, $stream, $radio, $sort, 0);
                """;
            command.Parameters.AddWithValue("$native", channel.NativeId);
            command.Parameters.AddWithValue("$name", channel.Name);
            command.Parameters.AddWithValue("$search", channel.Name.ToLowerInvariant());
            command.Parameters.AddWithValue("$category", channel.CategoryId);
            command.Parameters.AddWithValue("$logo", (object?)channel.LogoUrl ?? DBNull.Value);
            command.Parameters.AddWithValue("$stream", channel.StreamUrl);
            command.Parameters.AddWithValue("$radio", channel.IsRadio ? 1 : 0);
            command.Parameters.AddWithValue("$sort", channel.NativeId);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FiftyThousandChannelsImportAndScanWithinBudget()
    {
        using var temp = await TempDatabase.CreateAsync();

        var importStopwatch = Stopwatch.StartNew();
        var result = await ImportAsync(temp, BuildPlaylist(50_000));
        importStopwatch.Stop();

        Assert.Equal(50_000, result.Channels);

        var channelQuery = new SqliteChannelQuery(temp.Database);
        var scanStopwatch = Stopwatch.StartNew();
        var count = 0;
        await foreach (var _ in channelQuery.StreamAsync(new ChannelFilter(null, null, null, PageSize: 1000), CancellationToken.None))
        {
            count++;
        }

        scanStopwatch.Stop();

        Assert.Equal(50_000, count);
        Assert.True(importStopwatch.Elapsed < TimeSpan.FromSeconds(30), $"import took {importStopwatch.Elapsed}");
        Assert.True(scanStopwatch.Elapsed < TimeSpan.FromSeconds(5), $"scan took {scanStopwatch.Elapsed}");

        var firstPage = new List<OwnTV.Core.Domain.Channel>();
        await foreach (var channel in channelQuery.StreamAsync(new ChannelFilter(null, null, "canal 00001", PageSize: 10), CancellationToken.None))
        {
            firstPage.Add(channel);
        }

        Assert.Single(firstPage);
    }

    private static async Task<PlaylistImportResult> ImportAsync(TempDatabase temp, string playlist)
    {
        var importer = new M3uPlaylistImporter(temp.Database);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(playlist));

        return await importer.ImportAsync(new PlaylistImportRequest("Test source", "https://example/test.m3u", Content: stream));
    }

    private static async Task<List<OwnTV.Core.Domain.Channel>> ReadAllAsync(TempDatabase temp, ChannelFilter filter)
    {
        var query = new SqliteChannelQuery(temp.Database);
        var channels = new List<OwnTV.Core.Domain.Channel>();
        await foreach (var channel in query.StreamAsync(filter, CancellationToken.None))
        {
            channels.Add(channel);
        }

        return channels;
    }

    private static string BuildPlaylist(int count)
    {
        var builder = new StringBuilder(count * 120);
        builder.AppendLine("#EXTM3U");

        for (var i = 0; i < count; i++)
        {
            var group = $"Grupo {i % 50:00}";
            builder.Append("#EXTINF:-1 tvg-id=\"id-")
                .Append(i)
                .Append("\" group-title=\"")
                .Append(group)
                .Append("\",Canal ")
                .Append(i.ToString("00000", System.Globalization.CultureInfo.InvariantCulture))
                .AppendLine();
            builder.Append("https://stream.example/channel/")
                .Append(i)
                .AppendLine(".m3u8");
        }

        return builder.ToString();
    }
}
