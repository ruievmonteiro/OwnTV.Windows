using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Behavioral coverage for the unified VOD item-key resolver and its HomeLibraryService
/// integration. Fake-query tests pin each branch of the resolution policy; real SQLite tests
/// verify source identity, read-only behavior and the end-to-end Home rows.
/// </summary>
public sealed class VodTargetResolverTests
{
    [Fact]
    public async Task ResolveAsync_OrdinaryEpisode_ReturnsParentSeriesAndEpisode()
    {
        const long sourceId = 7;
        var ct = TestContext.Current.CancellationToken;
        var seriesKey = new VodKey(sourceId, "series:1");
        var series = SeriesTitle(sourceId, "series:1");
        var episode = Episode(seriesKey, "ep3", 2, 3, "Third");
        var query = new FakeVodQuery()
            .AddTitle(series)
            .AddEpisodes(seriesKey, 1_000, episode);
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("7:series:1:ep3", ct);

        Assert.Equal(VodTargetStatus.Resolved, target.Status);
        Assert.True(target.IsResolved);
        Assert.Equal(series, target.Title);
        Assert.Equal(episode, target.Episode);
        Assert.Equal(
            [new VodKey(sourceId, "series:1:ep3"), new VodKey(sourceId, "series"), seriesKey],
            query.TitleLookups);
        Assert.Equal([seriesKey], query.EpisodeListings);
        Assert.Empty(query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_StalkerMultiColonEpisode_ResolvesExactParentDespitePrefixCandidate()
    {
        const long sourceId = 6;
        var ct = TestContext.Current.CancellationToken;
        var parentKey = new VodKey(sourceId, "s:35:35");
        var parent = SeriesTitle(sourceId, "s:35:35", "Stalker Show");
        var episode = Episode(parentKey, "e:35:35:1:1:abc123", 1, 1, "Pilot");
        var prefixKey = new VodKey(sourceId, "s:35");
        var prefixSeries = SeriesTitle(sourceId, "s:35", "Prefix Decoy");
        var query = new FakeVodQuery()
            .AddTitle(parent)
            .AddTitle(prefixSeries)
            .AddEpisodes(parentKey, 1_000, episode)
            .AddEpisodes(prefixKey, 0);
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("6:s:35:35:e:35:35:1:1:abc123", ct);

        Assert.Equal(VodTargetStatus.Resolved, target.Status);
        Assert.Equal(parent, target.Title);
        Assert.Equal(episode, target.Episode);
        Assert.Equal(parentKey, target.Episode?.SeriesKey);
        Assert.Equal([prefixKey, parentKey], query.EpisodeListings);
        Assert.Equal([prefixKey], query.SyncedAtLookups);
        Assert.All(query.TitleLookups, key => Assert.Equal(sourceId, key.SourceId));
    }

    [Fact]
    public async Task ResolveAsync_ExactTitleKeyWithColon_WinsBeforeAnyEpisodeSplit()
    {
        const long sourceId = 9;
        var ct = TestContext.Current.CancellationToken;
        var exactKey = new VodKey(sourceId, "series:1");
        var exactTitle = SeriesTitle(sourceId, "series:1", "Exact Show");
        var parentKey = new VodKey(sourceId, "series");
        var parent = SeriesTitle(sourceId, "series", "Episode Parent");
        var parentEpisode = Episode(parentKey, "1");
        var query = new FakeVodQuery()
            .AddTitle(exactTitle)
            .AddTitle(parent)
            .AddEpisodes(parentKey, 1_000, parentEpisode);
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("9:series:1", ct);

        Assert.Equal(VodTargetStatus.Resolved, target.Status);
        Assert.Equal(exactTitle, target.Title);
        Assert.Null(target.Episode);
        Assert.Equal([exactKey], query.TitleLookups);
        Assert.Empty(query.EpisodeListings);
        Assert.Empty(query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_TwoParentsContainingEpisode_ReturnsAmbiguous()
    {
        const long sourceId = 4;
        var ct = TestContext.Current.CancellationToken;
        var shortParentKey = new VodKey(sourceId, "s:35");
        var fullParentKey = new VodKey(sourceId, "s:35:35");
        var shortParent = SeriesTitle(sourceId, "s:35", "Short Parent");
        var fullParent = SeriesTitle(sourceId, "s:35:35", "Full Parent");
        var shortEpisode = Episode(shortParentKey, "35:e:1");
        var fullEpisode = Episode(fullParentKey, "e:1");
        var query = new FakeVodQuery()
            .AddTitle(shortParent)
            .AddTitle(fullParent)
            .AddEpisodes(shortParentKey, 1_000, shortEpisode)
            .AddEpisodes(fullParentKey, 1_000, fullEpisode);
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("4:s:35:35:e:1", ct);

        Assert.Equal(VodTargetStatus.Ambiguous, target.Status);
        Assert.False(target.IsResolved);
        Assert.Null(target.Title);
        Assert.Null(target.Episode);
        Assert.Equal([shortParentKey, fullParentKey], query.EpisodeListings);
        Assert.Empty(query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_MissingParent_ReturnsNotFound()
    {
        const long sourceId = 3;
        var ct = TestContext.Current.CancellationToken;
        var query = new FakeVodQuery();
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("3:missing:1:ep1", ct);

        Assert.Equal(VodTargetStatus.NotFound, target.Status);
        Assert.False(target.IsResolved);
        Assert.Null(target.Title);
        Assert.Null(target.Episode);
        Assert.All(query.TitleLookups, key => Assert.Equal(sourceId, key.SourceId));
        Assert.Empty(query.EpisodeListings);
        Assert.Empty(query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_MissingEpisodeInCompleteCache_ReturnsNotFound()
    {
        const long sourceId = 5;
        var ct = TestContext.Current.CancellationToken;
        var seriesKey = new VodKey(sourceId, "series:1");
        var series = SeriesTitle(sourceId, "series:1");
        var query = new FakeVodQuery()
            .AddTitle(series)
            .AddEpisodes(seriesKey, 1_700_000_000_000, Episode(seriesKey, "ep1"));
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("5:series:1:missing", ct);

        Assert.Equal(VodTargetStatus.NotFound, target.Status);
        Assert.False(target.IsResolved);
        Assert.Null(target.Title);
        Assert.Null(target.Episode);
        Assert.Equal([seriesKey], query.EpisodeListings);
        Assert.Equal([seriesKey], query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_CandidateWithoutMatchingMembership_IsRejected()
    {
        const long sourceId = 8;
        var ct = TestContext.Current.CancellationToken;
        var seriesKey = new VodKey(sourceId, "series:1");
        var series = SeriesTitle(sourceId, "series:1");
        // Native ids are compared ordinally; similarly-spelled or prefix-adjacent ids are not membership.
        var query = new FakeVodQuery()
            .AddTitle(series)
            .AddEpisodes(
                seriesKey,
                1_700_000_000_000,
                Episode(seriesKey, "ep1"),
                Episode(seriesKey, "ep10"),
                Episode(seriesKey, "EP2"));
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("8:series:1:ep2", ct);

        Assert.Equal(VodTargetStatus.NotFound, target.Status);
        Assert.Null(target.Title);
        Assert.Null(target.Episode);
        Assert.Equal([seriesKey], query.EpisodeListings);
        Assert.Equal([seriesKey], query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_NonSeriesCandidate_IsIgnoredWithoutListingEpisodes()
    {
        const long sourceId = 14;
        var ct = TestContext.Current.CancellationToken;
        var movieKey = new VodKey(sourceId, "show");
        var movie = new VodTitle(movieKey, VodKind.Movie, "Show Movie", "Drama", "http://x/show.mp4");
        var query = new FakeVodQuery().AddTitle(movie);
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("14:show:ep1", ct);

        Assert.Equal(VodTargetStatus.NotFound, target.Status);
        Assert.Empty(query.EpisodeListings);
        Assert.Empty(query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_PreservesSourceIdAcrossEveryCandidateAndQuery()
    {
        const long sourceId = 22;
        const long otherSourceId = 11;
        var ct = TestContext.Current.CancellationToken;
        var rightKey = new VodKey(sourceId, "series:1");
        var wrongKey = new VodKey(otherSourceId, "series:1");
        var rightSeries = SeriesTitle(sourceId, "series:1", "Right Show");
        var wrongSeries = SeriesTitle(otherSourceId, "series:1", "Wrong Show");
        var rightEpisode = Episode(rightKey, "ep2", 1, 2, "Right Episode");
        var wrongEpisode = Episode(wrongKey, "ep2", 1, 2, "Wrong Episode");
        var query = new FakeVodQuery()
            .AddTitle(rightSeries)
            .AddTitle(wrongSeries)
            .AddEpisodes(rightKey, 1_000, rightEpisode)
            .AddEpisodes(wrongKey, 1_000, wrongEpisode);
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("22:series:1:ep2", ct);

        Assert.Equal(VodTargetStatus.Resolved, target.Status);
        Assert.Equal(rightSeries, target.Title);
        Assert.Equal(rightEpisode, target.Episode);
        Assert.Equal(sourceId, target.Title?.Key.SourceId);
        Assert.Equal(sourceId, target.Episode?.SeriesKey.SourceId);
        Assert.All(query.TitleLookups, key => Assert.Equal(sourceId, key.SourceId));
        Assert.All(query.EpisodeListings, key => Assert.Equal(sourceId, key.SourceId));
        Assert.All(query.SyncedAtLookups, key => Assert.Equal(sourceId, key.SourceId));
    }

    [Fact]
    public async Task ResolveAsync_UnsynchronizedCacheWithoutMembership_ReturnsIncompleteCache()
    {
        const long sourceId = 12;
        var ct = TestContext.Current.CancellationToken;
        var seriesKey = new VodKey(sourceId, "series:1");
        var series = SeriesTitle(sourceId, "series:1");
        var query = new FakeVodQuery()
            .AddTitle(series)
            .AddEpisodes(seriesKey, 0, Episode(seriesKey, "ep1"));
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("12:series:1:ep2", ct);

        Assert.Equal(VodTargetStatus.IncompleteCache, target.Status);
        Assert.False(target.IsResolved);
        Assert.Null(target.Title);
        Assert.Null(target.Episode);
        Assert.Equal([seriesKey], query.EpisodeListings);
        Assert.Equal([seriesKey], query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_VerifiedMembership_IsAcceptedEvenWhenSyncStampIsZero()
    {
        const long sourceId = 12;
        var ct = TestContext.Current.CancellationToken;
        var seriesKey = new VodKey(sourceId, "series:1");
        var series = SeriesTitle(sourceId, "series:1");
        var episode = Episode(seriesKey, "ep1");
        var query = new FakeVodQuery()
            .AddTitle(series)
            .AddEpisodes(seriesKey, 0, episode);
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("12:series:1:ep1", ct);

        Assert.Equal(VodTargetStatus.Resolved, target.Status);
        Assert.Equal(series, target.Title);
        Assert.Equal(episode, target.Episode);
        Assert.Empty(query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_OneVerifiedParentWithIncompleteOtherCandidate_ReturnsResolved()
    {
        const long sourceId = 13;
        var ct = TestContext.Current.CancellationToken;
        var prefixKey = new VodKey(sourceId, "s:35");
        var prefix = SeriesTitle(sourceId, "s:35", "Prefix Decoy");
        var parentKey = new VodKey(sourceId, "s:35:35");
        var parent = SeriesTitle(sourceId, "s:35:35", "Verified Parent");
        var episode = Episode(parentKey, "e:1");
        var query = new FakeVodQuery()
            .AddTitle(prefix)
            .AddTitle(parent)
            .AddEpisodes(prefixKey, 0)
            .AddEpisodes(parentKey, 1_000, episode);
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync("13:s:35:35:e:1", ct);

        Assert.Equal(VodTargetStatus.Resolved, target.Status);
        Assert.Equal(parent, target.Title);
        Assert.Equal(episode, target.Episode);
        Assert.Equal([prefixKey, parentKey], query.EpisodeListings);
        Assert.Equal([prefixKey], query.SyncedAtLookups);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-key")]
    [InlineData(":missing-source")]
    [InlineData("12:")]
    [InlineData("abc:native")]
    public async Task ResolveAsync_InvalidKey_ReturnsNotFoundWithoutQuerying(string itemKey)
    {
        var ct = TestContext.Current.CancellationToken;
        var query = new FakeVodQuery();
        var resolver = new VodTargetResolver(query);

        var target = await resolver.ResolveAsync(itemKey, ct);

        Assert.Equal(VodTargetStatus.NotFound, target.Status);
        Assert.False(target.IsResolved);
        Assert.Empty(query.TitleLookups);
        Assert.Empty(query.EpisodeListings);
        Assert.Empty(query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_CancelledToken_PropagatesBeforeQuerying()
    {
        var query = new FakeVodQuery();
        var resolver = new VodTargetResolver(query);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.ResolveAsync("1:series:1:ep1", cts.Token));

        Assert.Empty(query.TitleLookups);
        Assert.Empty(query.EpisodeListings);
        Assert.Empty(query.SyncedAtLookups);
    }

    [Fact]
    public async Task ResolveAsync_RealDatabaseReadOnlyResolution_DoesNotChangeAnyTable()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            ct);
        var sourceId = source.Id;
        var regularKey = new VodKey(sourceId, "series:1");
        var stalkerKey = new VodKey(sourceId, "s:35:35");
        var incompleteKey = new VodKey(sourceId, "s:99");
        var writer = new MobileVodWriter(temp.Database);
        await writer.ReplaceSourceAsync(
            sourceId,
            "P",
            [
                SeriesTitle(sourceId, "series:1", "Regular Show"),
                SeriesTitle(sourceId, "s:35:35", "Stalker Show"),
                SeriesTitle(sourceId, "s:99", "Incomplete Show"),
            ],
            [
                Episode(regularKey, "e:1", 1, 1),
                Episode(regularKey, "e:2", 1, 2),
                Episode(stalkerKey, "e:35:35:1:1:abc123", 1, 1),
            ],
            ct);
        await writer.MarkEpisodesSyncedAsync(regularKey, 1_700_000_000_000, ct);
        await writer.MarkEpisodesSyncedAsync(stalkerKey, 1_700_000_000_000, ct);
        var resolver = new VodTargetResolver(new MobileVodQuery(temp.Database));

        var before = await SnapshotDatabaseAsync(temp.Database);
        var regular = await resolver.ResolveAsync($"{sourceId}:series:1:e:2", ct);
        var stalker = await resolver.ResolveAsync($"{sourceId}:s:35:35:e:35:35:1:1:abc123", ct);
        var incomplete = await resolver.ResolveAsync($"{sourceId}:s:99:e:missing", ct);
        var missing = await resolver.ResolveAsync($"{sourceId}:s:88:e:missing", ct);
        var after = await SnapshotDatabaseAsync(temp.Database);

        Assert.Equal(VodTargetStatus.Resolved, regular.Status);
        Assert.Equal("Regular Show", regular.Title?.Name);
        Assert.Equal("e:2", regular.Episode?.NativeId);
        Assert.Equal(VodTargetStatus.Resolved, stalker.Status);
        Assert.Equal("Stalker Show", stalker.Title?.Name);
        Assert.Equal("e:35:35:1:1:abc123", stalker.Episode?.NativeId);
        Assert.Equal(VodTargetStatus.IncompleteCache, incomplete.Status);
        Assert.Equal(VodTargetStatus.NotFound, missing.Status);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task HomeLibraryService_ResolvesOrdinaryAndStalkerEpisodesToParentSeries()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            ct);
        var sourceId = source.Id;
        var profileId = await CreateProfileAsync(temp.Database, ct);
        var regularKey = new VodKey(sourceId, "series:1");
        var stalkerKey = new VodKey(sourceId, "s:35:35");
        var prefixKey = new VodKey(sourceId, "s:35");
        var regularTitle = SeriesTitle(sourceId, "series:1", "Ordinary Show");
        var stalkerTitle = SeriesTitle(sourceId, "s:35:35", "Stalker Show");
        var prefixTitle = SeriesTitle(sourceId, "s:35", "Prefix Decoy");
        var regularEpisode = Episode(regularKey, "ep2", 1, 2, "Second");
        var stalkerEpisode = Episode(stalkerKey, "e:35:35:1:1:abc123", 1, 1, "Pilot");
        var writer = new MobileVodWriter(temp.Database);
        await writer.ReplaceSourceAsync(
            sourceId,
            "P",
            [regularTitle, stalkerTitle, prefixTitle],
            [regularEpisode, stalkerEpisode, Episode(prefixKey, "e:1", 1, 1, "Decoy Episode")],
            ct);
        await writer.MarkEpisodesSyncedAsync(regularKey, 1_700_000_000_000, ct);
        await writer.MarkEpisodesSyncedAsync(stalkerKey, 1_700_000_000_000, ct);
        var regularEpisodeKey = regularKey.Value + ":" + regularEpisode.NativeId;
        var stalkerEpisodeKey = stalkerKey.Value + ":" + stalkerEpisode.NativeId;
        var store = new MobileVodLibraryStore(temp.Database);
        await store.SetFavoriteAsync(profileId, VodKind.Series, regularKey.Value, true, ct);
        await store.SetFavoriteAsync(profileId, VodKind.Series, stalkerKey.Value, true, ct);
        await store.SaveProgressAsync(
            new VodProgress(profileId, regularEpisodeKey, 30_000, 120_000, 1_000), ct);
        await store.SaveProgressAsync(
            new VodProgress(profileId, stalkerEpisodeKey, 60_000, 120_000, 2_000), ct);
        var service = new HomeLibraryService(new MobileVodQuery(temp.Database), store);

        var rows = await service.BuildAsync(profileId, 8, ct: ct);

        Assert.Equal(2, rows.ContinueSeries.Count);
        var stalkerTile = Assert.Single(rows.ContinueSeries, tile => tile.ItemKey == stalkerEpisodeKey);
        Assert.Equal(stalkerTitle.Key, stalkerTile.Title.Key);
        Assert.Equal("Stalker Show", stalkerTile.Title.Name);
        Assert.Equal(stalkerEpisode, stalkerTile.Episode);
        Assert.Equal("S1 E1", stalkerTile.Subtitle);
        Assert.Equal(50, stalkerTile.Progress);
        Assert.Equal(50, stalkerTile.ResumeSeconds);
        Assert.True(stalkerTile.Favorite);
        var regularTile = Assert.Single(rows.ContinueSeries, tile => tile.ItemKey == regularEpisodeKey);
        Assert.Equal(regularTitle.Key, regularTile.Title.Key);
        Assert.Equal("Ordinary Show", regularTile.Title.Name);
        Assert.Equal(regularEpisode, regularTile.Episode);
        Assert.Equal("S1 E2", regularTile.Subtitle);
        Assert.Equal(25, regularTile.Progress);
        Assert.Equal(20, regularTile.ResumeSeconds);
        Assert.True(regularTile.Favorite);
        Assert.Equal([stalkerEpisodeKey, regularEpisodeKey], rows.ContinueSeries.Select(tile => tile.ItemKey).ToArray());
        Assert.Empty(rows.ContinueMovies);

        Assert.Equal(2, rows.FavoriteSeries.Count);
        var regularFavorite = Assert.Single(rows.FavoriteSeries, tile => tile.Title.Key == regularKey);
        Assert.Null(regularFavorite.Episode);
        Assert.True(regularFavorite.Favorite);
        var stalkerFavorite = Assert.Single(rows.FavoriteSeries, tile => tile.Title.Key == stalkerKey);
        Assert.Null(stalkerFavorite.Episode);
        Assert.True(stalkerFavorite.Favorite);
        Assert.Empty(rows.FavoriteMovies);
    }

    [Fact]
    public async Task HomeLibraryService_AmbiguousEpisodeKey_IsSkippedInsteadOfPickingAParent()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            ct);
        var sourceId = source.Id;
        var profileId = await CreateProfileAsync(temp.Database, ct);
        var shortParentKey = new VodKey(sourceId, "s:35");
        var fullParentKey = new VodKey(sourceId, "s:35:35");
        var shortParent = SeriesTitle(sourceId, "s:35", "Short Parent");
        var fullParent = SeriesTitle(sourceId, "s:35:35", "Full Parent");
        var shortEpisode = Episode(shortParentKey, "35:e:1");
        var fullEpisode = Episode(fullParentKey, "e:1");
        var writer = new MobileVodWriter(temp.Database);
        await writer.ReplaceSourceAsync(
            sourceId,
            "P",
            [shortParent, fullParent],
            [shortEpisode, fullEpisode],
            ct);
        await writer.MarkEpisodesSyncedAsync(shortParentKey, 1_700_000_000_000, ct);
        await writer.MarkEpisodesSyncedAsync(fullParentKey, 1_700_000_000_000, ct);
        var ambiguousKey = fullParentKey.Value + ":" + fullEpisode.NativeId;
        var store = new MobileVodLibraryStore(temp.Database);
        await store.SaveProgressAsync(
            new VodProgress(profileId, ambiguousKey, 30_000, 120_000, 1_000), ct);
        await store.SetFavoriteAsync(profileId, VodKind.Series, fullParentKey.Value, true, ct);
        var service = new HomeLibraryService(new MobileVodQuery(temp.Database), store);

        var rows = await service.BuildAsync(profileId, 8, ct: ct);

        Assert.Empty(rows.ContinueSeries);
        Assert.Empty(rows.ContinueMovies);
        Assert.Empty(rows.KeepWatching);
        var favorite = Assert.Single(rows.FavoriteSeries);
        Assert.Equal(fullParentKey, favorite.Title.Key);
        Assert.Null(favorite.Episode);
        Assert.True(favorite.Favorite);
    }

    private static VodTitle SeriesTitle(long sourceId, string nativeId, string name = "Series")
    {
        return new VodTitle(
            new VodKey(sourceId, nativeId),
            VodKind.Series,
            name,
            "Drama",
            "http://x/" + nativeId + ".mp4",
            PosterUrl: "http://x/" + nativeId + ".jpg");
    }

    private static VodEpisode Episode(
        VodKey seriesKey,
        string nativeId,
        int seasonNumber = 1,
        int episodeNumber = 1,
        string? name = null)
    {
        return new VodEpisode(
            nativeId,
            seriesKey,
            seasonNumber,
            episodeNumber,
            name ?? nativeId,
            "http://x/" + nativeId + ".mp4");
    }

    private static async Task<long> CreateProfileAsync(MobileDatabase database, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct);
        await using var command = connection
            .Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
            .Bind("$name", "Resolver Test Profile");
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<IReadOnlyList<string>> SnapshotDatabaseAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        var tables = new List<string>();
        await using (var command = connection.Command(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var snapshot = new List<string>();
        foreach (var table in tables)
        {
            var quoted = "\"" + table.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            var rows = new List<string>();
            await using var command = connection.Command($"SELECT * FROM {quoted};");
            await using var reader = await command.ExecuteReaderAsync();
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            while (await reader.ReadAsync())
            {
                var values = new StringBuilder();
                for (var i = 0; i < columns.Length; i++)
                {
                    if (i > 0)
                    {
                        values.Append('|');
                    }

                    values.Append(columns[i]).Append('=').Append(SnapshotValue(reader, i));
                }

                rows.Add(values.ToString());
            }

            rows.Sort(StringComparer.Ordinal);
            snapshot.Add(table + ":" + string.Join("\n", rows));
        }

        return snapshot;
    }

    private static string SnapshotValue(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return "<null>";
        }

        var value = reader.GetValue(ordinal);
        return value switch
        {
            byte[] bytes => Convert.ToBase64String(bytes),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
    }

    private sealed class FakeVodQuery : IVodQuery
    {
        private readonly Dictionary<VodKey, VodTitle> _titles = [];
        private readonly Dictionary<VodKey, IReadOnlyList<VodEpisode>> _episodes = [];
        private readonly Dictionary<VodKey, long> _syncedAt = [];

        public List<VodKey> TitleLookups { get; } = [];

        public List<VodKey> EpisodeListings { get; } = [];

        public List<VodKey> SyncedAtLookups { get; } = [];

        public FakeVodQuery AddTitle(VodTitle title)
        {
            _titles[title.Key] = title;
            return this;
        }

        public FakeVodQuery AddEpisodes(VodKey seriesKey, long syncedAt, params VodEpisode[] episodes)
        {
            _episodes[seriesKey] = episodes;
            _syncedAt[seriesKey] = syncedAt;
            return this;
        }

        public Task<VodTitle?> GetAsync(VodKey key, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            TitleLookups.Add(key);
            _titles.TryGetValue(key, out var title);
            return Task.FromResult(title);
        }

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(VodKey seriesKey, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            EpisodeListings.Add(seriesKey);
            return Task.FromResult(
                _episodes.TryGetValue(seriesKey, out var episodes) ? episodes : (IReadOnlyList<VodEpisode>)[]);
        }

        public Task<long> GetEpisodesSyncedAtAsync(VodKey seriesKey, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            SyncedAtLookups.Add(seriesKey);
            return Task.FromResult(_syncedAt.GetValueOrDefault(seriesKey));
        }

        public Task<IReadOnlyList<VodCategoryInfo>> ListCategoriesAsync(
            VodKind kind, bool kidsOnly = false, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<VodTitle>> ListAsync(VodFilter filter, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> CountAsync(
            VodKind kind, string category, string search, bool kidsOnly = false, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VodFilterCounts> CountMatchingCategoriesAsync(string? pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VodEpisode?> GetEpisodeAsync(string nativeId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
