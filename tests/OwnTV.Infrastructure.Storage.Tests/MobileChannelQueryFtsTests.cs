using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// W8-2: <see cref="MobileChannelQuery.StreamAsync"/> global search over the Room FTS4 index
/// (<c>channels_fts MATCH</c> via <see cref="FtsQuery.Build"/>) with the folded LIKE kept as
/// fallback for tokenless input. <c>ListGuideChannelsAsync</c> (Guide-scoped) is deliberately
/// not migrated and keeps its LIKE path.
/// </summary>
public sealed class MobileChannelQueryFtsTests
{
    private static readonly string[] Names =
    [
        "Évora TV",
        "Evora Radio",
        "Évora NFD",                        // stored decomposed (see SeedAsync)
        "Spider-Man: No Way Home",
        "The News Hour",
        "ABC News HD",
        "FC Porto",
        "Sporting CP",
        "100% Live",
        "A_B Test",
        "Back\\Slash TV",
        "Rock OR Roll",
        "Dash -- Dash",
        "Notícias 1",
    ];

    private static async Task<TempMobileDatabase> SeededAsync()
    {
        var temp = await TempMobileDatabase.CreateAsync();
        var stored = Names.Select(n => n == "Évora NFD" ? "Évora NFD" : n).ToArray();
        var drafts = stored.Select((name, i) =>
            new CatalogChannelDraft($"ch{i}#h{i}", name, "News", $"http://x/{i}", null, false)).ToList();
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            temp.Database,
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            liveChannels: drafts);
        return temp;
    }

    private static async Task<List<Channel>> CollectAsync(MobileDatabase db, string? search, int pageSize = 100)
    {
        var list = new List<Channel>();
        await foreach (var channel in new MobileChannelQuery(db)
                           .StreamAsync(new ChannelFilter(null, null, search, pageSize), CancellationToken.None))
        {
            list.Add(channel);
        }

        return list;
    }

    [Theory]
    [InlineData("Évora", 3)]
    [InlineData("Evora", 3)]
    [InlineData("EVORA", 3)]
    [InlineData("evo", 3)]          // prefix (old LIKE substring also matched; FTS prefix matches too)
    [InlineData("NOTICIAS", 1)]     // case + accent folded by unicode61
    [InlineData("spider man", 1)]   // punctuation-split tokens, AND
    [InlineData("spider ma", 1)]    // incomplete last term
    [InlineData("hour news", 1)]    // any order (old phrase LIKE missed this)
    [InlineData("100%", 1)]
    public async Task Search_MatchesMobileFtsSemantics(string search, int expected)
    {
        using var temp = await SeededAsync();
        var found = await CollectAsync(temp.Database, search);
        Assert.Equal(expected, found.Count);
        Assert.Equal(expected, found.Select(c => c.Id.NativeId).Distinct().Count());
    }

    [Fact]
    public async Task Search_PrefixDoesNotMatchMidWordSubstring()
    {
        using var temp = await SeededAsync();
        // FTS divergence from the old LIKE: 'port' is a prefix of token 'porto' only.
        var found = await CollectAsync(temp.Database, "port");
        Assert.Equal(["FC Porto"], found.Select(c => c.Name).ToArray());
    }

    [Fact]
    public async Task Search_UserOperatorsAreLiteralTerms()
    {
        using var temp = await SeededAsync();
        Assert.Equal(["Rock OR Roll"], (await CollectAsync(temp.Database, "rock or")).Select(c => c.Name).ToArray());
        Assert.Empty(await CollectAsync(temp.Database, "news or sport"));
        Assert.Empty(await CollectAsync(temp.Database, "news NOT hour")); // NOT becomes a literal token
    }

    [Theory]
    [InlineData("%", new[] { "100% Live" })]          // fallback: escaped literal %, not wildcard-all
    [InlineData("_", new[] { "A_B Test" })]           // fallback: escaped literal _
    [InlineData("\\", new[] { "Back\\Slash TV" })]    // fallback: escaped literal backslash
    [InlineData("--", new[] { "Dash -- Dash" })]      // fallback: punctuation-only literal substring
    [InlineData("-- !", new string[0])]
    public async Task Search_TokenlessInput_KeepsEscapedLikeFallback(string search, string[] expected)
    {
        using var temp = await SeededAsync();
        var found = await CollectAsync(temp.Database, search);
        Assert.Equal(expected, found.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Search_SpacesOnly_KeepsCurrentNoFilterBehaviour()
    {
        using var temp = await SeededAsync();
        var found = await CollectAsync(temp.Database, "   ");
        Assert.Equal(Names.Length, found.Count);
    }

    [Fact]
    public async Task Search_FiltersStillApply_DeletedSyncLiveAndCategory()
    {
        using var temp = await SeededAsync();
        var query = new MobileChannelQuery(temp.Database);
        await using var connection = await temp.Database.OpenAsync();

        // Deleted (Windows extension) hidden even when FTS matches.
        await using (var delete = connection.Command("UPDATE windows_channel_extensions SET deleted=1 WHERE channelId=(SELECT id FROM channels WHERE name LIKE '%Porto%')"))
        {
            await delete.ExecuteNonQueryAsync();
        }
        Assert.Empty(await CollectAsync(temp.Database, "port"));

        // Category filter composes with FTS.
        var newsCategoryId = (await new MobileCategoryQuery(temp.Database).ListAsync(null, CancellationToken.None))
            .Single(c => c.Name == "News").Id;
        var inCategory = new List<Channel>();
        await foreach (var ch in query.StreamAsync(new ChannelFilter(null, newsCategoryId, "news", 100), CancellationToken.None))
        {
            inCategory.Add(ch);
        }
        Assert.Equal(2, inCategory.Count);
        var wrongCategory = new List<Channel>();
        await foreach (var ch in query.StreamAsync(new ChannelFilter(null, 999999, "news", 100), CancellationToken.None))
        {
            wrongCategory.Add(ch);
        }
        Assert.Empty(wrongCategory);

        // syncLive gate still applies to FTS search.
        await using (var scope = connection.Command("UPDATE sources SET syncLive=0"))
        {
            await scope.ExecuteNonQueryAsync();
        }
        Assert.Empty(await CollectAsync(temp.Database, "news"));
    }

    [Fact]
    public async Task Search_PaginationOver50k_FtsPagesAreDisjointCompleteAndOrdered()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var prefixes = new[] { "News", "Sports", "Évora", "Cinema", "Music" };
        var playlist = new StringBuilder("#EXTM3U\n");
        var expectedNews = new List<string>();
        for (var i = 0; i < 50_000; i++)
        {
            var name = $"{prefixes[i % prefixes.Length]} Channel {i}";
            if (prefixes[i % prefixes.Length] == "News")
            {
                expectedNews.Add(name);
            }

            playlist.Append($"#EXTINF:-1,{name}\nhttp://x/{i}.ts\n");
        }

        var importer = new OwnTV.Infrastructure.Catalog.MobileM3uPlaylistImporter(temp.Database);
        await importer.ImportAllAsync(
            new PlaylistImportRequest("Big", SourceUrl: "https://host/big.m3u", Content: new MemoryStream(Encoding.UTF8.GetBytes(playlist.ToString()))),
            ct: CancellationToken.None);

        var found = await CollectAsync(temp.Database, "news", pageSize: 500);
        Assert.Equal(expectedNews.Count, found.Count);
        Assert.Equal(found.Count, found.Select(c => c.Id.NativeId).Distinct().Count()); // pages disjoint
        var expectedOrder = expectedNews.OrderBy(TextSearch.Fold, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedOrder, found.Select(c => c.Name).ToArray()); // stable sortKey order, no omissions
    }

    [Fact]
    public async Task GuideSearch_RemainsLike_SemanticallyUnchanged()
    {
        // ListGuideChannelsAsync is Guide-scoped (category + EPG-keyed channels) and is NOT
        // migrated: substring search still finds mid-word matches there.
        using var temp = await SeededAsync();
        var guide = await new MobileChannelQuery(temp.Database).ListGuideChannelsAsync(null, "port", CancellationToken.None);
        Assert.Contains(guide, g => g.Name == "FC Porto");
        Assert.Contains(guide, g => g.Name == "Sporting CP"); // substring 'port' inside 'Sporting' — LIKE only
    }
}
