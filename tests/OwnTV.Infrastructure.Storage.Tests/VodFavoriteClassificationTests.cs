using System.Globalization;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// C4: favorite reads must classify by the authoritative catalog <see cref="VodTitle.Kind"/>,
/// never by NativeId shape, and Home indicators must consult the kind-specific favorite set
/// (episode cards via their resolved parent series).
/// </summary>
public sealed class VodFavoriteClassificationTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public long SourceId { get; }
        public long ProfileA { get; }
        public long ProfileB { get; }
        public VodLibraryService Service { get; }
        public MobileVodLibraryStore Store { get; }
        public MobileVodQuery Query { get; }

        private Fixture(TempMobileDatabase temp, long sourceId, long profileA, long profileB,
            VodLibraryService service, MobileVodLibraryStore store, MobileVodQuery query)
        {
            Temp = temp;
            SourceId = sourceId;
            ProfileA = profileA;
            ProfileB = profileB;
            Service = service;
            Store = store;
            Query = query;
        }

        public static async Task<Fixture> CreateAsync(bool includeSharedDualKindTitle = false)
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
                new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true));
            var sourceId = source.Id;
            var profileA = await CreateProfileAsync(temp.Database, "Profile A");
            var profileB = await CreateProfileAsync(temp.Database, "Profile B");

            var titles = new List<VodTitle>
            {
                SeriesTitle(sourceId, "series:1", "Ordinary Series"),
                SeriesTitle(sourceId, "s:35:35", "Stalker Series"),
                SeriesTitle(sourceId, "series:9", "Unfavorited Series"),
                MovieTitle(sourceId, "s:movie1", "S-Prefixed Movie"),
            };
            if (includeSharedDualKindTitle)
            {
                titles.Add(MovieTitle(sourceId, "shared:1", "Shared Movie"));
                titles.Add(SeriesTitle(sourceId, "shared:1", "Shared Series"));
            }

            var episodes = new List<VodEpisode>
            {
                Episode(new VodKey(sourceId, "series:1"), "ep2", 1, 2),
                Episode(new VodKey(sourceId, "s:35:35"), "e:35:35:1:1:abc123", 1, 1),
                Episode(new VodKey(sourceId, "series:9"), "ep1", 1, 1),
            };
            var writer = new MobileVodWriter(temp.Database);
            await writer.ReplaceSourceAsync(sourceId, "P", titles, episodes);
            await writer.MarkEpisodesSyncedAsync(new VodKey(sourceId, "series:1"), 1_700_000_000_000);
            await writer.MarkEpisodesSyncedAsync(new VodKey(sourceId, "s:35:35"), 1_700_000_000_000);
            await writer.MarkEpisodesSyncedAsync(new VodKey(sourceId, "series:9"), 1_700_000_000_000);

            var query = new MobileVodQuery(temp.Database);
            var store = new MobileVodLibraryStore(temp.Database);
            var service = new VodLibraryService(query, store);
            return new Fixture(temp, sourceId, profileA, profileB, service, store, query);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task IsFavorite_SeriesWithoutSPrefix_UsesSeriesFavoritesBothOverloads()
    {
        await using var fx = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var title = SeriesTitle(fx.SourceId, "series:1", "Ordinary Series");

        await fx.Service.SetFavoriteAsync(title, true, fx.ProfileA, ct);

        // Existing record lands under SERIES mediaType, not MOVIE.
        Assert.Contains(title.Key.Value, await fx.Store.ListFavoritesAsync(fx.ProfileA, VodKind.Series, ct));
        Assert.DoesNotContain(title.Key.Value, await fx.Store.ListFavoritesAsync(fx.ProfileA, VodKind.Movie, ct));

        Assert.True(await fx.Service.IsFavoriteAsync(title.Key, fx.ProfileA, ct));
        fx.Service.ProfileId = fx.ProfileA;
        Assert.True(await fx.Service.IsFavoriteAsync(title.Key, ct));
    }

    [Fact]
    public async Task IsFavorite_MovieWithSPrefix_UsesMovieFavoritesBothOverloads()
    {
        await using var fx = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var title = MovieTitle(fx.SourceId, "s:movie1", "S-Prefixed Movie");

        await fx.Service.SetFavoriteAsync(title, true, fx.ProfileA, ct);

        Assert.Contains(title.Key.Value, await fx.Store.ListFavoritesAsync(fx.ProfileA, VodKind.Movie, ct));
        Assert.DoesNotContain(title.Key.Value, await fx.Store.ListFavoritesAsync(fx.ProfileA, VodKind.Series, ct));

        Assert.True(await fx.Service.IsFavoriteAsync(title.Key, fx.ProfileA, ct));
        fx.Service.ProfileId = fx.ProfileA;
        Assert.True(await fx.Service.IsFavoriteAsync(title.Key, ct));
    }

    [Fact]
    public async Task IsFavorite_UnknownOrMissingTitle_ReturnsFalseBothOverloads()
    {
        await using var fx = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var unknownNative = new VodKey(fx.SourceId, "no:such:title");
        var unknownSource = new VodKey(999_999, "series:1");

        Assert.False(await fx.Service.IsFavoriteAsync(unknownNative, fx.ProfileA, ct));
        Assert.False(await fx.Service.IsFavoriteAsync(unknownSource, fx.ProfileA, ct));
        fx.Service.ProfileId = fx.ProfileA;
        Assert.False(await fx.Service.IsFavoriteAsync(unknownNative, ct));
        Assert.False(await fx.Service.IsFavoriteAsync(unknownSource, ct));
    }

    [Fact]
    public async Task IsFavorite_ProfileIsolationHoldsForBothKindsAndOverloads()
    {
        await using var fx = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var series = SeriesTitle(fx.SourceId, "series:1", "Ordinary Series");
        var movie = MovieTitle(fx.SourceId, "s:movie1", "S-Prefixed Movie");

        await fx.Service.SetFavoriteAsync(series, true, fx.ProfileA, ct);
        await fx.Service.SetFavoriteAsync(movie, true, fx.ProfileB, ct);

        Assert.True(await fx.Service.IsFavoriteAsync(series.Key, fx.ProfileA, ct));
        Assert.False(await fx.Service.IsFavoriteAsync(series.Key, fx.ProfileB, ct));
        Assert.False(await fx.Service.IsFavoriteAsync(movie.Key, fx.ProfileA, ct));
        Assert.True(await fx.Service.IsFavoriteAsync(movie.Key, fx.ProfileB, ct));

        fx.Service.ProfileId = fx.ProfileA;
        Assert.True(await fx.Service.IsFavoriteAsync(series.Key, ct));
        Assert.False(await fx.Service.IsFavoriteAsync(movie.Key, ct));

        fx.Service.ProfileId = fx.ProfileB;
        Assert.False(await fx.Service.IsFavoriteAsync(series.Key, ct));
        Assert.True(await fx.Service.IsFavoriteAsync(movie.Key, ct));
    }

    [Fact]
    public async Task IsFavorite_IdenticalTextualKey_KindSpecificMembershipDecides()
    {
        await using var fx = await Fixture.CreateAsync(includeSharedDualKindTitle: true);
        var ct = TestContext.Current.CancellationToken;
        var sharedKey = new VodKey(fx.SourceId, "shared:1");

        // Catalog resolves the shared key to the movie row (movie-first GetAsync).
        var resolved = await fx.Query.GetAsync(sharedKey, ct);
        Assert.NotNull(resolved);
        Assert.Equal(VodKind.Movie, resolved.Kind);

        // Series favorite record exists under the identical textual key...
        await fx.Store.SetFavoriteAsync(fx.ProfileA, VodKind.Series, sharedKey.Value, true, ct);
        Assert.Contains(sharedKey.Value, await fx.Store.ListFavoritesAsync(fx.ProfileA, VodKind.Series, ct));
        Assert.DoesNotContain(sharedKey.Value, await fx.Store.ListFavoritesAsync(fx.ProfileA, VodKind.Movie, ct));

        // ...but the title classifies as Movie, so it is NOT a favorite via either overload.
        Assert.False(await fx.Service.IsFavoriteAsync(sharedKey, fx.ProfileA, ct));
        fx.Service.ProfileId = fx.ProfileA;
        Assert.False(await fx.Service.IsFavoriteAsync(sharedKey, ct));

        // Once the movie favorite exists, both overloads report true.
        await fx.Store.SetFavoriteAsync(fx.ProfileA, VodKind.Movie, sharedKey.Value, true, ct);
        Assert.True(await fx.Service.IsFavoriteAsync(sharedKey, fx.ProfileA, ct));
        Assert.True(await fx.Service.IsFavoriteAsync(sharedKey, ct));
    }

    [Fact]
    public async Task Home_IdenticalTextualKey_SeriesFavoriteDoesNotMarkMovieCard()
    {
        await using var fx = await Fixture.CreateAsync(includeSharedDualKindTitle: true);
        var ct = TestContext.Current.CancellationToken;
        var sharedKey = new VodKey(fx.SourceId, "shared:1");
        await fx.Store.SetFavoriteAsync(fx.ProfileA, VodKind.Series, sharedKey.Value, true, ct);
        await fx.Store.SaveProgressAsync(
            new VodProgress(fx.ProfileA, sharedKey.Value, 30_000, 120_000, 1_000), ct);
        var home = new HomeLibraryService(fx.Query, fx.Store);

        var rows = await home.BuildAsync(fx.ProfileA, 8, ct: ct);

        var tile = Assert.Single(rows.ContinueMovies);
        Assert.Equal(sharedKey, tile.Title.Key);
        Assert.False(tile.Favorite);

        await fx.Store.SetFavoriteAsync(fx.ProfileA, VodKind.Movie, sharedKey.Value, true, ct);
        var rowsAfter = await home.BuildAsync(fx.ProfileA, 8, ct: ct);
        var tileAfter = Assert.Single(rowsAfter.ContinueMovies);
        Assert.True(tileAfter.Favorite);
    }

    [Fact]
    public async Task Home_EpisodeCards_UseResolvedParentSeriesFavoriteMembership()
    {
        await using var fx = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var ordinaryKey = new VodKey(fx.SourceId, "series:1");
        var stalkerKey = new VodKey(fx.SourceId, "s:35:35");
        var unfavoritedKey = new VodKey(fx.SourceId, "series:9");
        await fx.Store.SetFavoriteAsync(fx.ProfileA, VodKind.Series, ordinaryKey.Value, true, ct);
        await fx.Store.SetFavoriteAsync(fx.ProfileA, VodKind.Series, stalkerKey.Value, true, ct);
        // series:9 intentionally left unfavorited.
        await fx.Store.SaveProgressAsync(new VodProgress(fx.ProfileA, ordinaryKey.Value + ":ep2", 30_000, 120_000, 3_000), ct);
        await fx.Store.SaveProgressAsync(new VodProgress(fx.ProfileA, stalkerKey.Value + ":e:35:35:1:1:abc123", 60_000, 120_000, 2_000), ct);
        await fx.Store.SaveProgressAsync(new VodProgress(fx.ProfileA, unfavoritedKey.Value + ":ep1", 30_000, 120_000, 1_000), ct);
        var home = new HomeLibraryService(fx.Query, fx.Store);

        var rows = await home.BuildAsync(fx.ProfileA, 8, ct: ct);

        Assert.Equal(3, rows.ContinueSeries.Count);
        Assert.True(Assert.Single(rows.ContinueSeries, t => t.Title.Key == ordinaryKey).Favorite);
        Assert.True(Assert.Single(rows.ContinueSeries, t => t.Title.Key == stalkerKey).Favorite);
        Assert.False(Assert.Single(rows.ContinueSeries, t => t.Title.Key == unfavoritedKey).Favorite);
        Assert.All(rows.ContinueSeries, t => Assert.NotNull(t.Episode));
    }

    [Fact]
    public async Task Home_RepeatedBuildAsync_ReflectsFavoriteChangesAndKindSeparation()
    {
        await using var fx = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var movie = MovieTitle(fx.SourceId, "s:movie1", "S-Prefixed Movie");
        await fx.Store.SaveProgressAsync(
            new VodProgress(fx.ProfileA, movie.Key.Value, 30_000, 120_000, 1_000), ct);
        var home = new HomeLibraryService(fx.Query, fx.Store);

        var first = await home.BuildAsync(fx.ProfileA, 8, ct: ct);
        Assert.False(Assert.Single(first.ContinueMovies).Favorite);
        Assert.Empty(first.FavoriteMovies);

        await fx.Store.SetFavoriteAsync(fx.ProfileA, VodKind.Movie, movie.Key.Value, true, ct);
        var second = await home.BuildAsync(fx.ProfileA, 8, ct: ct);
        Assert.True(Assert.Single(second.ContinueMovies).Favorite);
        var favoriteMovie = Assert.Single(second.FavoriteMovies);
        Assert.Equal(movie.Key, favoriteMovie.Title.Key);
        Assert.True(favoriteMovie.Favorite);
        Assert.Empty(second.FavoriteSeries);

        await fx.Store.SetFavoriteAsync(fx.ProfileA, VodKind.Movie, movie.Key.Value, false, ct);
        var third = await home.BuildAsync(fx.ProfileA, 8, ct: ct);
        Assert.False(Assert.Single(third.ContinueMovies).Favorite);
        Assert.Empty(third.FavoriteMovies);
    }

    private static VodTitle SeriesTitle(long sourceId, string nativeId, string name) =>
        new(new VodKey(sourceId, nativeId), VodKind.Series, name, "Drama",
            "http://x/" + nativeId + ".mp4", PosterUrl: "http://x/" + nativeId + ".jpg");

    private static VodTitle MovieTitle(long sourceId, string nativeId, string name) =>
        new(new VodKey(sourceId, nativeId), VodKind.Movie, name, "Drama",
            "http://x/" + nativeId + ".mp4", PosterUrl: "http://x/" + nativeId + ".jpg");

    private static VodEpisode Episode(VodKey seriesKey, string nativeId, int season, int episode) =>
        new(nativeId, seriesKey, season, episode, nativeId, "http://x/" + nativeId + ".mp4");

    private static async Task<long> CreateProfileAsync(MobileDatabase database, string name)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection
            .Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
            .Bind("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
