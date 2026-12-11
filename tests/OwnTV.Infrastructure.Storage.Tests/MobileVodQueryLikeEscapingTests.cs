using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// W8-4: VOD LIKE searches (category/Favorites/History contexts and the tokenless global
/// fallback) escape %, _ and \ literally via <c>CatalogText.LikePattern</c> + ESCAPE '\',
/// preserving folded substring semantics. The FTS global path (W8-3) is untouched.
/// </summary>
public sealed class MobileVodQueryLikeEscapingTests
{
    private static VodTitle T(long s, string id, VodKind kind, string name, string cat = "Cat") =>
        new(new VodKey(s, id), kind, name, cat, "http://x/" + id);

    private static async Task<(TempMobileDatabase Temp, long SourceId, long ProfileId)> SeededAsync()
    {
        var temp = await TempMobileDatabase.CreateAsync();
        var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/l.m3u", "https://x.test/l.m3u", PreserveProviderConfig: true));
        var writer = new MobileVodWriter(temp.Database);
        await writer.UpsertSourceAsync(source.Id, "P",
        [
            T(source.Id, "m:pct", VodKind.Movie, "100% Live"),
            T(source.Id, "m:pct2", VodKind.Movie, "1000 Ways"),
            T(source.Id, "m:under", VodKind.Movie, "A_B Test"),
            T(source.Id, "m:axb", VodKind.Movie, "AXB Test"),
            T(source.Id, "m:bs", VodKind.Movie, "Back\\Slash"),
            T(source.Id, "m:bs2", VodKind.Movie, "BackSlash"),
            T(source.Id, "m:porto", VodKind.Movie, "FC Porto"),
            T(source.Id, "m:evo", VodKind.Movie, "Évora Nights"),
            T(source.Id, "m:combo", VodKind.Movie, "Mix %_\\ End"),
            T(source.Id, "s:pct", VodKind.Series, "100% Series"),
            T(source.Id, "s:under", VodKind.Series, "A_B Series"),
            T(source.Id, "s:porto", VodKind.Series, "Porto Series"),
        ], [], prune: false);

        long profileId;
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var profile = connection.Command(
                "INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES('P',0,0,0,1) RETURNING id");
            profileId = Convert.ToInt64(await profile.ExecuteScalarAsync());
            foreach (var remote in new[] { "m:pct", "m:under", "m:bs" })
            {
                await using var fav = connection.Command(
                    "INSERT INTO favorites(profileId, mediaType, itemId, addedAt) SELECT $p,'MOVIE',id,1 FROM movies WHERE remoteId=$r")
                    .Bind("$p", profileId).Bind("$r", remote);
                await fav.ExecuteNonQueryAsync();
                await using var hist = connection.Command(
                    "INSERT INTO watch_history(profileId, mediaType, itemId, watchedAt) SELECT $p,'MOVIE',id,1 FROM movies WHERE remoteId=$r")
                    .Bind("$p", profileId).Bind("$r", remote);
                await hist.ExecuteNonQueryAsync();
            }
        }

        return (temp, source.Id, profileId);
    }

    private static async Task<List<string>> NativeIdsAsync(MobileDatabase db, VodFilter filter) =>
        (await new MobileVodQuery(db).ListAsync(filter, CancellationToken.None))
        .Select(t => t.Key.NativeId).OrderBy(x => x, StringComparer.Ordinal).ToList();

    [Theory]
    // Local category context: literal match only (wildcard interpretation would over-match).
    [InlineData("100%", new[] { "m:pct" })]          // not m:pct2 ("1000 Ways")
    [InlineData("%", new[] { "m:combo", "m:pct" })]
    [InlineData("A_B", new[] { "m:under" })]         // not m:axb
    [InlineData("_", new[] { "m:combo", "m:under" })]
    [InlineData("a\\b", new string[0])]              // literal a\b occurs nowhere (name has Back\Slash)
    [InlineData("\\", new[] { "m:bs", "m:combo" })]  // literal backslash; not m:bs2
    [InlineData("%_\\", new[] { "m:combo" })]        // all three literals together
    [InlineData("port", new[] { "m:porto" })]        // substring preserved
    [InlineData("vor", new[] { "m:evo" })]           // folded substring preserved
    [InlineData("ÉVORA", new[] { "m:evo" })]         // Fold: case+accent insensitive
    public async Task LocalCategory_LiteralEscapingAndSubstring(string search, string[] expected)
    {
        var (temp, _, _) = await SeededAsync();
        using var _ = temp;
        var ids = await NativeIdsAsync(temp.Database,
            new VodFilter(VodKind.Movie, Category: "Cat", Search: search, Limit: 1000));
        Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal).ToArray(), ids.ToArray());
    }

    [Theory]
    [InlineData("100%", new[] { "s:pct" })]
    [InlineData("A_B", new[] { "s:under" })]
    [InlineData("port", new[] { "s:porto" })]
    public async Task LocalCategory_SeriesEscapingConsistent(string search, string[] expected)
    {
        var (temp, _, _) = await SeededAsync();
        using var _ = temp;
        var ids = await NativeIdsAsync(temp.Database,
            new VodFilter(VodKind.Series, Category: "Cat", Search: search, Limit: 1000));
        Assert.Equal(expected, ids.ToArray());
    }

    [Theory]
    [InlineData("%", new[] { "m:combo", "m:pct" })]
    [InlineData("A_B", new[] { "m:under" })]
    [InlineData("\\", new[] { "m:bs", "m:combo" })]
    public async Task FavoritesAndHistory_LiteralEscaping(string search, string[] expected)
    {
        var (temp, _, profileId) = await SeededAsync();
        using var _ = temp;
        foreach (var category in new[] { VodCategoryKeys.Favorites, VodCategoryKeys.History })
        {
            var ids = await NativeIdsAsync(temp.Database,
                new VodFilter(VodKind.Movie, Category: category, Search: search, ProfileId: profileId, Limit: 1000));
            // favorites/history only contain m:pct, m:under, m:bs among the fixture
            var want = expected.Where(e => e is "m:pct" or "m:under" or "m:bs").ToArray();
            Assert.Equal(want, ids.ToArray());
        }
    }

    [Theory]
    [InlineData("%", new[] { "m:combo", "m:pct" })]   // tokenless fallback: literal %, not "% %"
    [InlineData("_", new[] { "m:combo", "m:under" })]
    [InlineData("\\", new[] { "m:bs", "m:combo" })]
    [InlineData("--", new string[0])]
    public async Task GlobalTokenlessFallback_LiteralLike(string search, string[] expected)
    {
        var (temp, _, _) = await SeededAsync();
        using var _ = temp;
        var ids = await NativeIdsAsync(temp.Database,
            new VodFilter(VodKind.Movie, Search: search, GlobalSearch: true, Limit: 1000));
        Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal).ToArray(), ids.ToArray());
    }

    [Fact]
    public async Task GlobalFtsPath_UnchangedByEscapingFix()
    {
        var (temp, _, _) = await SeededAsync();
        using var _ = temp;
        // 'a%' has a tokenizable term -> FTS 'a*' (W8-3), NOT diverted to LIKE.
        var ids = await NativeIdsAsync(temp.Database,
            new VodFilter(VodKind.Movie, Search: "a%", GlobalSearch: true, Limit: 1000));
        Assert.Contains("m:under", ids); // "A_B Test" token 'a' matches a*
        Assert.Contains("m:axb", ids);   // "AXB Test" token 'axb' matches a*
        Assert.DoesNotContain("m:pct", ids);
    }

    [Fact]
    public async Task CountAgreesWithList_ForSpecialCharSearches()
    {
        var (temp, _, _) = await SeededAsync();
        using var _ = temp;
        var query = new MobileVodQuery(temp.Database);
        foreach (var (category, search) in new[] { ("Cat", "%"), ("Cat", "A_B"), ("Cat", "\\"), ("", "%"), ("", "100%") })
        {
            var list = await query.ListAsync(
                new VodFilter(VodKind.Movie, Category: category, Search: search, GlobalSearch: category.Length == 0, Limit: 1000),
                CancellationToken.None);
            var count = await query.CountAsync(VodKind.Movie, category, search, ct: CancellationToken.None);
            Assert.Equal(list.Count, count);
        }
    }

    [Fact]
    public async Task SpecialCharSearch_PaginationDisjointAndComplete()
    {
        var (temp, sourceId, _) = await SeededAsync();
        using var _ = temp;
        var writer = new MobileVodWriter(temp.Database);
        var extra = Enumerable.Range(0, 9)
            .Select(i => T(sourceId, $"m:pc{i}", VodKind.Movie, $"100% Movie {i:D2}", "Cat"))
            .ToList();
        await writer.UpsertSourceAsync(sourceId, "P", extra, [], prune: false);

        var query = new MobileVodQuery(temp.Database);
        var seen = new List<string>();
        for (var offset = 0; ; offset += 4)
        {
            var page = await query.ListAsync(
                new VodFilter(VodKind.Movie, Category: "Cat", Search: "%", Sort: VodSort.Provider, Offset: offset, Limit: 4),
                CancellationToken.None);
            if (page.Count == 0)
            {
                break;
            }

            seen.AddRange(page.Select(t => t.Key.NativeId));
        }

        Assert.Equal(11, seen.Count); // 100% Live + Mix %_\ End? no: literal % titles = pct, combo, pc0..pc8 = 11
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }
}
