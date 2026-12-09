using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class XtreamCatalogImporterTests
{
    [Fact]
    public async Task SyncScope_RunsOnlyNowSections_AndDoesNotFetchEpisodes()
    {
        using var temp = await TempDatabase.CreateAsync();
        var client = new FakeXtreamClient();
        var importer = new XtreamCatalogImporter(client, temp.Database);

        await importer.ImportAsync(
            Request(
                live: SyncScopeChoice.Now,
                movies: SyncScopeChoice.Later,
                series: SyncScopeChoice.Off),
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("live", client.CategoryKinds);
        Assert.DoesNotContain("vod", client.CategoryKinds);
        Assert.DoesNotContain("series", client.CategoryKinds);
        Assert.Equal(1, client.LiveCalls);
        Assert.Equal(0, client.MovieCalls);
        Assert.Equal(0, client.SeriesCalls);
        Assert.False(client.EpisodesCalled);

        var scope = await ScopeAsync(temp.Database, "xtream");
        Assert.True(scope.Live);
        Assert.True(scope.Movies);
        Assert.False(scope.Series);
    }

    [Fact]
    public async Task SyncScope_Later_IsEnabledButNotFetched_AndOff_IsNotFetched()
    {
        using var temp = await TempDatabase.CreateAsync();
        var client = new FakeXtreamClient();
        var importer = new XtreamCatalogImporter(client, temp.Database);

        await importer.ImportAsync(
            Request(
                live: SyncScopeChoice.Later,
                movies: SyncScopeChoice.Later,
                series: SyncScopeChoice.Off),
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(0, client.LiveCalls);
        Assert.Equal(0, client.MovieCalls);
        Assert.Equal(0, client.SeriesCalls);
        Assert.Empty(client.CategoryKinds);
        Assert.Equal(0, client.AccountCalls); // no immediate provider call when no Now section exists

        var scope = await ScopeAsync(temp.Database, "xtream");
        Assert.True(scope.Live);
        Assert.True(scope.Movies);
        Assert.False(scope.Series);
    }

    [Fact]
    public async Task SyncRemainder_RunsOnlyRequestedSections_OnExistingSource()
    {
        using var temp = await TempDatabase.CreateAsync();
        var client = new FakeXtreamClient();
        var importer = new XtreamCatalogImporter(client, temp.Database);

        await importer.ImportAsync(
            Request(live: SyncScopeChoice.Later, movies: SyncScopeChoice.Later, series: SyncScopeChoice.Off),
            ct: TestContext.Current.CancellationToken);

        client.CategoryKinds.Clear();
        await importer.SyncRemainderAsync(
            await SourceIdAsync(temp.Database, "xtream"),
            Request(),
            live: false,
            movies: true,
            series: false,
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("vod", client.CategoryKinds);
        Assert.DoesNotContain("live", client.CategoryKinds);
        Assert.DoesNotContain("series", client.CategoryKinds);
        Assert.Equal(1, client.MovieCalls);
        Assert.Equal(0, client.SeriesCalls);
        Assert.Equal(0, client.LiveCalls);
    }

    [Fact]
    public async Task ProviderConfiguration_IsPersisted_AndUnexposedFieldsSurviveReAdd()
    {
        using var temp = await TempDatabase.CreateAsync();
        var client = new FakeXtreamClient();
        var importer = new XtreamCatalogImporter(client, temp.Database);

        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor(
                "Xtream",
                "xtream",
                "http://panel.example",
                "http://panel.example",
                "user",
                "old-password",
                CatchupDays: 12,
                ServerTimeZone: "Europe/London",
                GiveUpMs: 30_000),
            TestContext.Current.CancellationToken);

        var request = Request() with
            {
                SourceName = "Xtream renamed",
                Username = "user",
                Password = "new-password",
                PreferHls = true,
                CatchupPreferHls = true,
                UserAgent = "OwnTV test",
                Referer = "http://referer.example",
                Live = SyncScopeChoice.Off,
                Movies = SyncScopeChoice.Off,
                Series = SyncScopeChoice.Off,
                ServerTimeZone = null,
                GiveUpMs = 0,
                CatchupDays = 7,
            };
        await importer.ImportAsync(request, ct: TestContext.Current.CancellationToken);

        var reloaded = await new SqliteSourceRepository(temp.Database).GetAsync(source.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded);
        Assert.Equal(source.Id, reloaded.Id);
        Assert.Equal("Xtream renamed", reloaded.Name);
        Assert.Equal("new-password", reloaded.Password);
        Assert.Equal("OwnTV test", reloaded.UserAgent);
        Assert.Equal("http://referer.example", reloaded.Referer);
        Assert.True(reloaded.PreferHls);
        Assert.True(reloaded.CatchupPreferHls);
        Assert.Equal(12, reloaded.CatchupDays);
        Assert.Equal(30_000, reloaded.GiveUpMs);
        Assert.Equal("Europe/London", reloaded.ServerTimeZone);
        Assert.False(reloaded.SyncLive);
        Assert.False(reloaded.SyncMovies);
        Assert.False(reloaded.SyncSeries);
    }

    [Fact]
    public async Task OffAndLater_DoNotFetchOrPruneExistingCache()
    {
        using var temp = await TempDatabase.CreateAsync();
        var client = new FakeXtreamClient();
        var importer = new XtreamCatalogImporter(client, temp.Database);

        await importer.ImportAsync(Request(), ct: TestContext.Current.CancellationToken);
        var sourceId = await SourceIdAsync(temp.Database, "xtream");
        var cachedChannels = await CountAsync(temp.Database, "channels", sourceId);
        var cachedCategories = await CountAsync(temp.Database, "categories", sourceId);
        var cachedVod = await CountAsync(temp.Database, "vod_titles", sourceId);

        client.CategoryKinds.Clear();
        await importer.ImportAsync(
            Request(live: SyncScopeChoice.Later, movies: SyncScopeChoice.Off, series: SyncScopeChoice.Off),
            ct: TestContext.Current.CancellationToken);

        // Later is scheduled by AppServices; the importer itself must not fetch it now.
        Assert.Empty(client.CategoryKinds);
        Assert.Equal(cachedChannels, await CountAsync(temp.Database, "channels", sourceId));
        Assert.Equal(cachedCategories, await CountAsync(temp.Database, "categories", sourceId));
        Assert.Equal(cachedVod, await CountAsync(temp.Database, "vod_titles", sourceId));
    }

    [Fact]
    public async Task PasswordWithLeadingAndTrailingSpaces_IsNotTrimmed()
    {
        using var temp = await TempDatabase.CreateAsync();
        var importer = new XtreamCatalogImporter(new FakeXtreamClient(), temp.Database);
        const string password = "  password with spaces  ";

        await importer.ImportAsync(Request() with { Password = password }, ct: TestContext.Current.CancellationToken);

        var source = await new SqliteSourceRepository(temp.Database).GetAsync(
            await SourceIdAsync(temp.Database, "xtream"),
            TestContext.Current.CancellationToken);
        Assert.Equal(password, source!.Password);
    }

    [Fact]
    public async Task SourceProviderUpdate_PreservesPasswordLeadingAndTrailingSpaces()
    {
        using var temp = await TempDatabase.CreateAsync();
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Xtream", "xtream", "http://panel.example", "http://panel.example", "user", "old"),
            TestContext.Current.CancellationToken);
        var repository = new SqliteSourceRepository(temp.Database);
        const string password = "  provider password  ";

        await repository.SaveProviderConfigAsync(
            source.Id,
            "user",
            password,
            null,
            null,
            preferHls: false,
            catchupDays: source.CatchupDays,
            catchupPreferHls: source.CatchupPreferHls,
            serverTimeZone: source.ServerTimeZone,
            giveUpMs: source.GiveUpMs,
            ct: TestContext.Current.CancellationToken);

        var reloaded = await repository.GetAsync(source.Id, TestContext.Current.CancellationToken);
        Assert.Equal(password, reloaded!.Password);
    }

    [Fact]
    public async Task ReAdd_UpdatesPasswordWithoutCreatingDuplicate()
    {
        using var temp = await TempDatabase.CreateAsync();
        var importer = new XtreamCatalogImporter(new FakeXtreamClient(), temp.Database);

        await importer.ImportAsync(Request(), ct: TestContext.Current.CancellationToken);
        await importer.ImportAsync(Request() with { Password = "new-password" }, ct: TestContext.Current.CancellationToken);

        await using var connection = await temp.Database.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*), MAX(password) FROM sources WHERE kind='xtream';";
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal("new-password", reader.GetString(1));
    }

    [Fact]
    public async Task FailedAdd_RemovesOnlyCreatedSource_AndLeavesNoPartialCatalog()
    {
        using var temp = await TempDatabase.CreateAsync();
        var client = new FakeXtreamClient { ThrowOnLiveStreams = true };
        var importer = new XtreamCatalogImporter(client, temp.Database);

        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(Request(), ct: TestContext.Current.CancellationToken));

        await using var connection = await temp.Database.OpenAsync(TestContext.Current.CancellationToken);
        foreach (var table in new[] { "sources", "channels", "categories", "vod_titles", "vod_episodes" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table};";
            var count = Convert.ToInt32(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, count);
        }
    }

    [Fact]
    public async Task FailedReAdd_RestoresSourceProviderScopeAndExistingCatalog()
    {
        using var temp = await TempDatabase.CreateAsync();
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor(
                "Xtream",
                "xtream",
                "http://panel.example",
                "http://panel.example",
                "user",
                "password",
                UserAgent: "original-agent",
                Referer: "http://original-referer",
                SyncLive: false,
                SyncMovies: false,
                SyncSeries: false),
            TestContext.Current.CancellationToken);

        // A cached live row and category are existing data and must survive a failed re-add.
        await using (var connection = await temp.Database.OpenAsync(TestContext.Current.CancellationToken))
        {
            await using var category = connection.CreateCommand();
            category.CommandText = "INSERT INTO categories(source_id,name) VALUES($source,'Original');";
            category.Parameters.AddWithValue("$source", source.Id);
            await category.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var original = await new SqliteSourceRepository(temp.Database).GetAsync(source.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(original);

        var client = new FakeXtreamClient { ThrowOnLiveStreams = true };
        var importer = new XtreamCatalogImporter(client, temp.Database);
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(
            Request() with
            {
                SourceName = "Changed",
                Password = "changed-password",
                UserAgent = "changed-agent",
                Referer = "http://changed-referer",
                Live = SyncScopeChoice.Now,
                Movies = SyncScopeChoice.Now,
                Series = SyncScopeChoice.Now,
            },
            ct: TestContext.Current.CancellationToken));

        var restored = await new SqliteSourceRepository(temp.Database).GetAsync(source.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(restored);
        Assert.Equal(original.Name, restored.Name);
        Assert.Equal(original.Username, restored.Username);
        Assert.Equal(original.Password, restored.Password);
        Assert.Equal(original.UserAgent, restored.UserAgent);
        Assert.Equal(original.Referer, restored.Referer);
        Assert.Equal(original.SyncLive, restored.SyncLive);
        Assert.Equal(original.SyncMovies, restored.SyncMovies);
        Assert.Equal(original.SyncSeries, restored.SyncSeries);

        await using var verify = await temp.Database.OpenAsync(TestContext.Current.CancellationToken);
        await using var query = verify.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM categories WHERE source_id=$source AND name='Original';";
        query.Parameters.AddWithValue("$source", source.Id);
        Assert.Equal(1, Convert.ToInt32(await query.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
    }

    private static XtreamImportRequest Request(
        SyncScopeChoice live = SyncScopeChoice.Now,
        SyncScopeChoice movies = SyncScopeChoice.Now,
        SyncScopeChoice series = SyncScopeChoice.Now) =>
        new(
            "Xtream",
            "http://panel.example",
            "user",
            "password",
            Live: live,
            Movies: movies,
            Series: series);

    private static async Task<long> SourceIdAsync(StorageDatabase database, string kind)
    {
        await using var connection = await database.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM sources WHERE kind=$kind LIMIT 1;";
        command.Parameters.AddWithValue("$kind", kind);
        return Convert.ToInt64(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<int> CountAsync(StorageDatabase database, string table, long sourceId)
    {
        await using var connection = await database.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        var sourceColumn = table == "sources" ? "id" : "source_id";
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {sourceColumn}=$source;";
        command.Parameters.AddWithValue("$source", sourceId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<(bool Live, bool Movies, bool Series)> ScopeAsync(StorageDatabase database, string kind)
    {
        await using var connection = await database.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sync_live,sync_movies,sync_series FROM sources WHERE kind=$kind LIMIT 1;";
        command.Parameters.AddWithValue("$kind", kind);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        return (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2));
    }

    private sealed class FakeXtreamClient : IXtreamClient
    {
        public int AccountCalls { get; private set; }
        public int LiveCalls { get; private set; }
        public int MovieCalls { get; private set; }
        public int SeriesCalls { get; private set; }
        public bool EpisodesCalled { get; private set; }
        public bool ThrowOnLiveStreams { get; init; }
        public List<string> CategoryKinds { get; } = [];

        public Task<XtreamAccountDetails> AccountStatusAsync(XtreamAccount account, CancellationToken ct = default)
        {
            AccountCalls++;
            return Task.FromResult(new XtreamAccountDetails(null, true, 1, 0, "Active", true, false, null));
        }

        public Task<bool> IsXtreamAccountAsync(XtreamAccount account, CancellationToken ct = default) => Task.FromResult(true);

        public async IAsyncEnumerable<XtreamCategory> CategoriesAsync(
            XtreamAccount account,
            string kind,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            CategoryKinds.Add(kind);
            await Task.Yield();
            yield return new XtreamCategory("1", "Category");
        }

        public async IAsyncEnumerable<XtreamLiveStream> LiveStreamsAsync(
            XtreamAccount account,
            string? categoryId = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            LiveCalls++;
            await Task.Yield();
            if (ThrowOnLiveStreams) throw new InvalidOperationException("Live streams failed.");
            yield return new XtreamLiveStream("1", "Channel", null, null, "1", 1);
        }

        public async IAsyncEnumerable<XtreamVod> VodStreamsAsync(
            XtreamAccount account,
            string? categoryId = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            MovieCalls++;
            await Task.Yield();
            yield return new XtreamVod("1", "Movie", null, null, null, "1", "mp4", null);
        }

        public async IAsyncEnumerable<XtreamSeries> SeriesAsync(
            XtreamAccount account,
            string? categoryId = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            SeriesCalls++;
            await Task.Yield();
            yield return new XtreamSeries("1", "Series", null, null, null, "1", null, null, null);
        }

        public Task<IReadOnlyList<XtreamEpisode>> EpisodesAsync(XtreamAccount account, string seriesId, CancellationToken ct = default)
        {
            EpisodesCalled = true;
            return Task.FromResult<IReadOnlyList<XtreamEpisode>>([]);
        }

        public Task<IReadOnlyList<XtreamScheduleEntry>> ScheduleAsync(XtreamAccount account, string streamId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<XtreamScheduleEntry>>([]);

        public Task<IReadOnlyList<XtreamScheduleEntry>> ShortEpgAsync(XtreamAccount account, string streamId, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<XtreamScheduleEntry>>([]);

        public Task<HlsProbeResult> ProbeHlsAsync(XtreamAccount account, string? knownStreamId = null, CancellationToken ct = default) =>
            Task.FromResult(new HlsProbeResult(HlsProbeKind.Inconclusive));
    }
}
