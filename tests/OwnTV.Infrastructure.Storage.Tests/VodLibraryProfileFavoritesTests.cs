using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Application.Vod;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Deterministic tests for profile-safe VOD favorite persistence in VodLibraryService.
/// Verifies that explicit profileId parameters isolate favorites per profile and
/// that concurrent profile changes cannot redirect writes.
/// </summary>
public sealed class VodLibraryProfileFavoritesTests
{
    private sealed class TestFixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public long SourceId { get; }
        public long ProfileA { get; }
        public long ProfileB { get; }
        public VodLibraryService Service { get; }

        private TestFixture(TempMobileDatabase temp, long sourceId, long profileA, long profileB, VodLibraryService service)
        {
            Temp = temp;
            SourceId = sourceId;
            ProfileA = profileA;
            ProfileB = profileB;
            Service = service;
        }

        public static async Task<TestFixture> CreateAsync()
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var sourceId = await SeedAsync(temp.Database);
            var profileA = await SeedProfileAsync(temp.Database, "Profile A");
            var profileB = await SeedProfileAsync(temp.Database, "Profile B");
            var service = CreateService(temp.Database);
            return new TestFixture(temp, sourceId, profileA, profileB, service);
        }

        public async ValueTask DisposeAsync()
        {
            Temp.Dispose();
        }
    }

    private static async Task<long> SeedAsync(MobileDatabase database)
    {
        var source = await new MobileCatalogSource(database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true));
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            database,
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            liveChannels: [],
            vodTitles:
            [
                new VodTitle(new VodKey(source.Id, "movie:1"), VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4"),
                new VodTitle(new VodKey(source.Id, "movie:2"), VodKind.Movie, "Beta Movie", "Drama", "http://x/b.mp4"),
                new VodTitle(new VodKey(source.Id, "s:1"), VodKind.Series, "Gamma Series", "Sci-Fi", "http://x/g.mp4"),
            ],
            ct: CancellationToken.None,
            pruneVod: false,
            preserveProviderConfig: true);
        return source.Id;
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database, string name)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
            .Bind("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static VodLibraryService CreateService(MobileDatabase database)
    {
        var query = new MobileVodQuery(database);
        var store = new MobileVodLibraryStore(database);
        return new VodLibraryService(query, store);
    }

    [Fact]
    public async Task Favorite_WrittenToProfileA_RemainsInProfileA_ProfileBUnchanged()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        var movieTitle = new VodTitle(movieKey, VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");

        // Write favorite for Profile A using explicit profileId
        await fixture.Service.SetFavoriteAsync(movieTitle, favorite: true, fixture.ProfileA, ct);

        // Read back using explicit profileId for Profile A
        var isFavA = await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileA, ct);
        Assert.True(isFavA);

        // Profile B should NOT have the favorite
        var isFavB = await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileB, ct);
        Assert.False(isFavB);

        // Also verify via store directly
        var store = new MobileVodLibraryStore(fixture.Temp.Database);
        var favsA = await store.ListFavoritesAsync(fixture.ProfileA, VodKind.Movie, ct);
        var favsB = await store.ListFavoritesAsync(fixture.ProfileB, VodKind.Movie, ct);

        Assert.Contains(movieKey.Value, favsA);
        Assert.DoesNotContain(movieKey.Value, favsB);
    }

    [Fact]
    public async Task Favorite_ReadsUseExplicitProfileId_NotActiveProfile()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        var movieTitle = new VodTitle(movieKey, VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");

        // Set active profile to A
        fixture.Service.ProfileId = fixture.ProfileA;
        await fixture.Service.SetFavoriteAsync(movieTitle, favorite: true, fixture.ProfileA, ct);

        // Change active profile to B
        fixture.Service.ProfileId = fixture.ProfileB;

        // Explicit read for Profile A should still return true
        var isFavA = await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileA, ct);
        Assert.True(isFavA);

        // Explicit read for Profile B should return false
        var isFavB = await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileB, ct);
        Assert.False(isFavB);
    }

    [Fact]
    public async Task Favorite_WriteDuringProfileChange_CannotRedirectWrite()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        var movieTitle = new VodTitle(movieKey, VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");

        // Use SemaphoreSlim to control the exact interleaving
        var gate = new SemaphoreSlim(0, 1);
        var writeStarted = new TaskCompletionSource<bool>();

        // Start an async write for Profile A, but pause before the actual store write
        var writeTask = Task.Run(async () =>
        {
            // Set active profile to A
            fixture.Service.ProfileId = fixture.ProfileA;

            // Signal that we're about to write
            writeStarted.SetResult(true);

            // Wait for permission to proceed (simulating a slow async operation)
            await gate.WaitAsync(ct);

            // Now change active profile to B BEFORE the actual store write
            fixture.Service.ProfileId = fixture.ProfileB;

            // Perform the write using explicit profileId (Profile A)
            await fixture.Service.SetFavoriteAsync(movieTitle, favorite: true, fixture.ProfileA, ct);
        }, ct);

        // Wait for write to reach the gate
        await writeStarted.Task;

        // Verify nothing written yet
        var store = new MobileVodLibraryStore(fixture.Temp.Database);
        var favsBefore = await store.ListFavoritesAsync(fixture.ProfileA, VodKind.Movie, ct);
        Assert.DoesNotContain(movieKey.Value, favsBefore);

        // Release the gate - write proceeds with Profile A explicit
        gate.Release();

        await writeTask;

        // Verify write went to Profile A (explicit), not Profile B (active at time of store call)
        var favsA = await store.ListFavoritesAsync(fixture.ProfileA, VodKind.Movie, ct);
        var favsB = await store.ListFavoritesAsync(fixture.ProfileB, VodKind.Movie, ct);

        Assert.Contains(movieKey.Value, favsA);
        Assert.DoesNotContain(movieKey.Value, favsB);
    }

    [Fact]
    public async Task Favorite_ExplicitWrite_ThenExplicitRead_ProfileIsolation()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        var movieTitle = new VodTitle(movieKey, VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");
        var seriesKey = new VodKey(fixture.SourceId, "s:1");
        var seriesTitle = new VodTitle(seriesKey, VodKind.Series, "Gamma Series", "Sci-Fi", "http://x/g.mp4");

        // Write movie favorite for Profile A
        await fixture.Service.SetFavoriteAsync(movieTitle, favorite: true, fixture.ProfileA, ct);
        // Write series favorite for Profile B
        await fixture.Service.SetFavoriteAsync(seriesTitle, favorite: true, fixture.ProfileB, ct);

        // Explicit reads
        Assert.True(await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileA, ct));
        Assert.False(await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileB, ct));
        Assert.False(await fixture.Service.IsFavoriteAsync(seriesKey, fixture.ProfileA, ct));
        Assert.True(await fixture.Service.IsFavoriteAsync(seriesKey, fixture.ProfileB, ct));

        // Cross-kind isolation
        var store = new MobileVodLibraryStore(fixture.Temp.Database);
        var favsAMovie = await store.ListFavoritesAsync(fixture.ProfileA, VodKind.Movie, ct);
        var favsASeries = await store.ListFavoritesAsync(fixture.ProfileA, VodKind.Series, ct);
        var favsBMovie = await store.ListFavoritesAsync(fixture.ProfileB, VodKind.Movie, ct);
        var favsBSeries = await store.ListFavoritesAsync(fixture.ProfileB, VodKind.Series, ct);

        Assert.Contains(movieKey.Value, favsAMovie);
        Assert.DoesNotContain(seriesKey.Value, favsASeries);
        Assert.DoesNotContain(movieKey.Value, favsBMovie);
        Assert.Contains(seriesKey.Value, favsBSeries);
    }

    [Fact]
    public async Task Favorite_ExistingCallers_ContinueWorking_BackwardCompatibility()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        var movieTitle = new VodTitle(movieKey, VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");

        // Set active profile to A (legacy behavior)
        fixture.Service.ProfileId = fixture.ProfileA;

        // Use legacy API (no explicit profileId)
        await fixture.Service.SetFavoriteAsync(movieTitle, favorite: true, ct);

        // Legacy read should work
        var isFavLegacy = await fixture.Service.IsFavoriteAsync(movieKey, ct);
        Assert.True(isFavLegacy);

        // Verify it wrote to the active profile (Profile A)
        var store = new MobileVodLibraryStore(fixture.Temp.Database);
        var favsA = await store.ListFavoritesAsync(fixture.ProfileA, VodKind.Movie, ct);
        var favsB = await store.ListFavoritesAsync(fixture.ProfileB, VodKind.Movie, ct);

        Assert.Contains(movieKey.Value, favsA);
        Assert.DoesNotContain(movieKey.Value, favsB);

        // Change active profile to B
        fixture.Service.ProfileId = fixture.ProfileB;

        // Legacy read should now check Profile B
        var isFavLegacyB = await fixture.Service.IsFavoriteAsync(movieKey, ct);
        Assert.False(isFavLegacyB);

        // Explicit read for Profile A should still return true
        var isFavExplicitA = await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileA, ct);
        Assert.True(isFavExplicitA);
    }

    [Fact]
    public async Task Favorite_Unfavorite_ExplicitProfile_Works()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        var movieTitle = new VodTitle(movieKey, VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");

        // Favorite for Profile A
        await fixture.Service.SetFavoriteAsync(movieTitle, favorite: true, fixture.ProfileA, ct);
        Assert.True(await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileA, ct));

        // Unfavorite for Profile A
        await fixture.Service.SetFavoriteAsync(movieTitle, favorite: false, fixture.ProfileA, ct);
        Assert.False(await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileA, ct));

        // Profile B should still be unaffected
        Assert.False(await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileB, ct));
    }

    [Fact]
    public async Task Favorite_SequentialExplicitWrites_DifferentProfiles_Independent()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        var movieTitle = new VodTitle(movieKey, VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");

        // Write to Profile A
        await fixture.Service.SetFavoriteAsync(movieTitle, favorite: true, fixture.ProfileA, ct);

        // Write to Profile B
        await fixture.Service.SetFavoriteAsync(movieTitle, favorite: true, fixture.ProfileB, ct);

        // Both profiles should have the favorite independently
        var store = new MobileVodLibraryStore(fixture.Temp.Database);
        var favsA = await store.ListFavoritesAsync(fixture.ProfileA, VodKind.Movie, ct);
        var favsB = await store.ListFavoritesAsync(fixture.ProfileB, VodKind.Movie, ct);

        Assert.Contains(movieKey.Value, favsA);
        Assert.Contains(movieKey.Value, favsB);
    }

    [Fact]
    public async Task Favorite_VodLibraryService_LoadPageAsync_UsesActiveProfile()
    {
        // Verify that existing LoadPageAsync still uses the active ProfileId (not explicit)
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        var movieTitle = new VodTitle(movieKey, VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");

        // Write favorite for Profile A using explicit API
        await fixture.Service.SetFavoriteAsync(movieTitle, favorite: true, fixture.ProfileA, ct);

        // Set active profile to B
        fixture.Service.ProfileId = fixture.ProfileB;

        // LoadPageAsync should use active profile (B) and NOT show the favorite
        var snapshot = await fixture.Service.LoadPageAsync(VodKind.Movie, string.Empty, string.Empty, VodSort.Name, 0, 10, ct);

        Assert.DoesNotContain(snapshot.Favorites, f => f == movieKey.Value);
        Assert.Empty(snapshot.Favorites);

        // Switch active profile to A
        fixture.Service.ProfileId = fixture.ProfileA;

        // LoadPageAsync should now show the favorite
        var snapshotA = await fixture.Service.LoadPageAsync(VodKind.Movie, string.Empty, string.Empty, VodSort.Name, 0, 10, ct);

        Assert.Contains(snapshotA.Favorites, f => f == movieKey.Value);
    }
}