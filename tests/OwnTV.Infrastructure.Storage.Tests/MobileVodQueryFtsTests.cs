using Microsoft.Data.Sqlite;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// W8-3: global movie/series search (<see cref="VodFilter.GlobalSearch"/>) over the Room FTS4
/// tables, with category/Favorites/History searches keeping the folded LIKE substring path.
/// Fallback expectations characterize the CURRENT VOD LIKE behaviour (%/_ become spaces);
/// uniformizing that escaping is explicitly W8-4, not this checkpoint.
/// </summary>
public sealed class MobileVodQueryFtsTests
{
    private static VodTitle Movie(long sourceId, string id, string name, string category = "Action") =>
        new(new VodKey(sourceId, id), VodKind.Movie, name, category, "http://x/" + id + ".mp4");

    private static VodTitle Series(long sourceId, string id, string name, string category = "Drama") =>
        new(new VodKey(sourceId, id), VodKind.Series, name, category, "");

    private static async Task<(TempMobileDatabase Temp, long SourceId)> SeededAsync()
    {
        var temp = await TempMobileDatabase.CreateAsync();
        var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true));
        var writer = new MobileVodWriter(temp.Database);
        await writer.UpsertSourceAsync(
            source.Id,
            "P",
            [
                Movie(source.Id, "movie:evo1", "Évora Chronicle"),
                Movie(source.Id, "movie:evo2", "Evora Nights"),
                Movie(source.Id, "movie:spider", "Spider-Man: No Way Home"),
                Movie(source.Id, "movie:ocean", "Ocean's 11"),
                Movie(source.Id, "movie:news", "The News Hour"),
                Movie(source.Id, "movie:100", "100% Live", "Comedy"),
                Movie(source.Id, "movie:bs", "Back\\Slash", "Comedy"),
                Movie(source.Id, "movie:dash", "Dash -- Dash", "Comedy"),
                Movie(source.Id, "movie:rock", "Rock OR Roll", "Comedy"),
                Series(source.Id, "series:evo", "Évora Files"),
                Series(source.Id, "series:news", "Newsroom"),
            ],
            [],
            prune: false);
        return (temp, source.Id);
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase db, string name)
    {
        await using var connection = await db.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($n,0,0,0,1) RETURNING id")
            .Bind("$n", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<List<string>> KeysAsync(MobileDatabase db, VodFilter filter) =>
        (await new MobileVodQuery(db).ListAsync(filter, CancellationToken.None)).Select(t => t.Key.Value).ToList();

    private static VodFilter Global(VodKind kind, string search) =>
        new(kind, Search: search, GlobalSearch: true, Limit: 1000);

    [Theory]
    [InlineData("Évora", 2)]        // accent-insensitive both directions (movies)
    [InlineData("Evora", 2)]
    [InlineData("evo", 2)]          // prefix
    [InlineData("spider man", 1)]   // hyphen tokenized AND
    [InlineData("spider ma", 1)]    // incomplete last term
    [InlineData("hour news", 1)]    // any order (old phrase LIKE missed)
    [InlineData("ocean s", 1)]      // apostrophe split token
    [InlineData("100%", 1)]         // % is a separator for FTS tokenization
    public async Task GlobalMovieSearch_FtsSemantics(string search, int expected)
    {
        var (temp, _) = await SeededAsync();
        using var _ = temp;
        Assert.Equal(expected, (await KeysAsync(temp.Database, Global(VodKind.Movie, search))).Count);
    }

    [Fact]
    public async Task GlobalSeriesSearch_IsIndependentFromMovies()
    {
        var (temp, sourceId) = await SeededAsync();
        using var _ = temp;
        Assert.Equal([$"{sourceId}:series:evo"], await KeysAsync(temp.Database, Global(VodKind.Series, "Évora")));
        var movieKeys = await KeysAsync(temp.Database, Global(VodKind.Movie, "newsroom"));
        Assert.Empty(movieKeys); // 'newsroom' exists only as a series
        Assert.Single(await KeysAsync(temp.Database, Global(VodKind.Series, "newsroom")));
    }

    [Fact]
    public async Task GlobalSearch_OperatorsAreLiteralTerms()
    {
        var (temp, _) = await SeededAsync();
        using var _ = temp;
        Assert.Single(await KeysAsync(temp.Database, Global(VodKind.Movie, "rock or")));
        Assert.Empty(await KeysAsync(temp.Database, Global(VodKind.Movie, "news or hour"))); // OR is a required token
    }

    [Fact]
    public async Task GlobalVsLocal_MidWordSubstringOnlyMatchesLocally()
    {
        var (temp, _) = await SeededAsync();
        using var _ = temp;
        // 'lph' inside 'Alpha'-like tokens: no fixture token starts with it.
        Assert.Empty(await KeysAsync(temp.Database, Global(VodKind.Movie, "vora ch")));
        // Local (category) search keeps substring LIKE: 'vor' inside 'Évora' folded names.
        var local = await KeysAsync(temp.Database, new VodFilter(VodKind.Movie, Category: "Action", Search: "vor", Limit: 1000));
        Assert.Equal(2, local.Count);
        // And the same mid-word term in the global path finds nothing:
        Assert.Empty(await KeysAsync(temp.Database, Global(VodKind.Movie, "hron")));
        Assert.Single(await KeysAsync(temp.Database, Global(VodKind.Movie, "chron"))); // token prefix
        Assert.Single(await KeysAsync(temp.Database, Global(VodKind.Movie, "chronic")));
    }

    [Theory]
    // Fallback = CURRENT VOD LIKE ('%'/'_' replaced by space, no ESCAPE): characterized, W8-4 fixes.
    [InlineData("%", 8)]            // '% %' pattern: titles whose folded name contains a space (all but "Back\Slash")
    [InlineData("_", 8)]            // same
    [InlineData("\\", 1)]           // literal backslash substring
    [InlineData("--", 1)]           // punctuation-only literal
    [InlineData("   ", 9)]          // no tokens + empty folded -> no filter
    public async Task GlobalSearch_TokenlessInput_KeepsCurrentLikeFallback(string search, int expected)
    {
        var (temp, sourceId) = await SeededAsync();
        using var _ = temp;
        var keys = await KeysAsync(temp.Database, Global(VodKind.Movie, search));
        Assert.Equal(expected, keys.Count);
        if (search == "\\")
        {
            Assert.Equal([$"{sourceId}:movie:bs"], keys);
        }
    }

    [Fact]
    public async Task GlobalSearch_CountAsyncAgreesWithList()
    {
        var (temp, _) = await SeededAsync();
        using var _ = temp;
        var query = new MobileVodQuery(temp.Database);
        Assert.Equal(2, await query.CountAsync(VodKind.Movie, "", "Évora", ct: CancellationToken.None));
        Assert.Equal(1, await query.CountAsync(VodKind.Movie, "", "spider man", ct: CancellationToken.None));
        Assert.Equal(1, await query.CountAsync(VodKind.Series, "", "Évora", ct: CancellationToken.None));
        // Category-scoped counts keep LIKE semantics (mid-word substring works there).
        Assert.Equal(2, await query.CountAsync(VodKind.Movie, "Action", "vor", ct: CancellationToken.None));
    }

    [Fact]
    public async Task GlobalSearch_FiltersPreserved_SyncHiddenLockedCategory()
    {
        var (temp, sourceId) = await SeededAsync();
        using var _ = temp;
        var query = new MobileVodQuery(temp.Database);
        var ct = CancellationToken.None;

        // Category filter composes (global flag only set by the service for All; here directly).
        var inComedy = await KeysAsync(temp.Database,
            new VodFilter(VodKind.Movie, Category: "Comedy", Search: "100", GlobalSearch: true, Limit: 100));
        Assert.Single(inComedy);

        await using var connection = await temp.Database.OpenAsync();

        // Hidden title (per profile) excluded.
        var profileId = await SeedProfileAsync(temp.Database, "P1");
        await using (var hide = connection.Command(
            "INSERT INTO windows_vod_hidden(profileId, itemKey) VALUES($p, $k)").Bind("$p", profileId).Bind("$k", $"{sourceId}:movie:evo1"))
        {
            await hide.ExecuteNonQueryAsync();
        }
        Assert.Single(await KeysAsync(temp.Database, Global(VodKind.Movie, "Évora")));

        // Locked category excluded unless unlocked for the session.
        await using (var locked = connection.Command(
            "INSERT INTO windows_vod_locked_categories(categoryName, locked) VALUES('Action',1)"))
        {
            await locked.ExecuteNonQueryAsync();
        }
        Assert.Empty(await KeysAsync(temp.Database, Global(VodKind.Movie, "spider")));
        var unlocked = await KeysAsync(temp.Database,
            new VodFilter(VodKind.Movie, Search: "spider", GlobalSearch: true, Limit: 100, UnlockedCategories: new HashSet<string> { "Action" }));
        Assert.Single(unlocked);

        // syncMovies gate excludes the whole source.
        await using (var scope = connection.Command("UPDATE sources SET syncMovies=0 WHERE id=$id").Bind("$id", sourceId))
        {
            await scope.ExecuteNonQueryAsync();
        }
        Assert.Empty(await query.ListAsync(Global(VodKind.Movie, "evora"), ct));
    }

    [Fact]
    public async Task GlobalSearch_FavoritesKeepLocalLikeSemantics()
    {
        var (temp, sourceId) = await SeededAsync();
        using var _ = temp;
        var profileId = await SeedProfileAsync(temp.Database, "P1");
        await using var connection = await temp.Database.OpenAsync();
        await using (var fav = connection.Command("""
            INSERT INTO favorites(profileId, itemId, mediaType, addedAt)
            SELECT $p, id, 'MOVIE', 1 FROM movies WHERE remoteId='movie:evo1'
            """).Bind("$p", profileId))
        {
            await fav.ExecuteNonQueryAsync();
        }

        // Favorites (special category) + mid-word substring: local LIKE path, not FTS.
        var favs = await KeysAsync(temp.Database,
            new VodFilter(VodKind.Movie, Category: VodCategoryKeys.Favorites, Search: "vor", ProfileId: profileId, Limit: 100));
        Assert.Equal([$"{sourceId}:movie:evo1"], favs);
    }

    [Fact]
    public async Task GlobalSearch_PaginationDisjointCompleteOrdered()
    {
        var (temp, sourceId) = await SeededAsync();
        using var _ = temp;
        var writer = new MobileVodWriter(temp.Database);
        var extra = Enumerable.Range(0, 30)
            .Select(i => Movie(sourceId, $"movie:n{i:D2}", $"News Movie {i:D2}", "News"))
            .ToList();
        await writer.UpsertSourceAsync(sourceId, "P", extra, [], prune: false);

        var expected = extra.Select(t => t.Name).OrderBy(TextSearch.Fold, StringComparer.Ordinal).ToArray();
        var query = new MobileVodQuery(temp.Database);
        var seen = new List<string>();
        for (var offset = 0; ; offset += 7)
        {
            var page = await query.ListAsync(
                new VodFilter(VodKind.Movie, Search: "news", Sort: VodSort.Provider, Offset: offset, Limit: 7, GlobalSearch: true),
                CancellationToken.None);
            if (page.Count == 0)
            {
                break;
            }

            seen.AddRange(page.Select(t => t.Name));
        }

        Assert.Equal(expected.Length + 1, seen.Count); // + "The News Hour" also matches 'news*'
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.True(seen.Zip(seen.Skip(1)).All(p => StringComparer.Ordinal.Compare(TextSearch.Fold(p.First), TextSearch.Fold(p.Second)) <= 0));
    }
}
