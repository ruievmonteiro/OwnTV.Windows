using System.Globalization;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Behavioral tests for <see cref="FavoriteToggleWorkflow"/> profile races, the per-title
/// concurrency guard and reload signalling, driven by controlled TaskCompletionSource gates
/// (no sleeps) over a real SQLite catalog/store.
/// </summary>
public sealed class FavoriteToggleWorkflowTests
{
    private sealed class MutableProfileContext(long profileId, bool kidsOnly = false)
    {
        private ProfileContext _current = new(profileId, 0, kidsOnly);

        public ProfileContext Capture() => _current;

        public long Version => _current.Version;

        public void SwitchTo(long profileId, bool kidsOnly = false)
        {
            if (_current.ProfileId != profileId || _current.KidsOnly != kidsOnly)
            {
                _current = new ProfileContext(profileId, _current.Version + 1, kidsOnly);
            }
        }
    }

    private sealed class Gate
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WaitAsync(CancellationToken ct)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed class ControlledStore(IVodLibraryStore inner) : IVodLibraryStore
    {
        private Func<CancellationToken, Task>? _setFavoriteGate;
        private int _listFavoritesCalls;

        public Func<int, CancellationToken, Task>? ListFavoritesGate { get; set; }

        public bool FailNextSetFavorite { get; set; }

        public bool SwallowNextSetFavorite { get; set; }

        public void GateNextSetFavorite(Gate gate) => _setFavoriteGate = gate.WaitAsync;

        private Func<Task>? _setFavoriteGateIgnoringCancellation;

        /// <summary>
        /// Gates the next write without observing its token, simulating a persistence
        /// operation that has already started (past the cancellation point) when the
        /// window closes: the write lands on the captured profile with a fresh token.
        /// </summary>
        public void GateNextSetFavoriteIgnoringCancellation(Gate gate) =>
            _setFavoriteGateIgnoringCancellation = async () =>
            {
                gate.Started.TrySetResult();
                await gate.Release.Task.ConfigureAwait(false);
            };

        public async Task<IReadOnlySet<string>> ListFavoritesAsync(long profileId, VodKind kind, CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _listFavoritesCalls);
            if (ListFavoritesGate is { } gate)
            {
                await gate(call, ct).ConfigureAwait(false);
            }

            return await inner.ListFavoritesAsync(profileId, kind, ct).ConfigureAwait(false);
        }

        public async Task SetFavoriteAsync(long profileId, VodKind kind, string itemKey, bool favorite, CancellationToken ct = default)
        {
            if (FailNextSetFavorite)
            {
                FailNextSetFavorite = false;
                throw new InvalidOperationException("boom");
            }

            if (SwallowNextSetFavorite)
            {
                SwallowNextSetFavorite = false;
                return;
            }

            var gate = Interlocked.Exchange(ref _setFavoriteGate, null);
            if (gate is not null)
            {
                await gate(ct).ConfigureAwait(false);
            }

            var ignoringGate = Interlocked.Exchange(ref _setFavoriteGateIgnoringCancellation, null);
            if (ignoringGate is not null)
            {
                await ignoringGate().ConfigureAwait(false);
                await inner.SetFavoriteAsync(profileId, kind, itemKey, favorite, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            await inner.SetFavoriteAsync(profileId, kind, itemKey, favorite, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlySet<string>> ListHiddenAsync(long profileId, CancellationToken ct = default) =>
            inner.ListHiddenAsync(profileId, ct);

        public Task SetHiddenAsync(long profileId, string itemKey, bool hidden, CancellationToken ct = default) =>
            inner.SetHiddenAsync(profileId, itemKey, hidden, ct);

        public Task<IReadOnlyDictionary<string, VodProgress>> ListProgressAsync(long profileId, CancellationToken ct = default) =>
            inner.ListProgressAsync(profileId, ct);

        public Task<VodProgress?> GetProgressAsync(long profileId, string itemKey, CancellationToken ct = default) =>
            inner.GetProgressAsync(profileId, itemKey, ct);

        public Task SaveProgressAsync(VodProgress progress, CancellationToken ct = default) =>
            inner.SaveProgressAsync(progress, ct);

        public Task ClearProgressAsync(long profileId, string itemKey, CancellationToken ct = default) =>
            inner.ClearProgressAsync(profileId, itemKey, ct);

        public Task<IReadOnlyList<string>> ListHistoryAsync(long profileId, VodKind kind, int limit, CancellationToken ct = default) =>
            inner.ListHistoryAsync(profileId, kind, limit, ct);

        public Task RecordHistoryAsync(long profileId, VodKind kind, string itemKey, CancellationToken ct = default) =>
            inner.RecordHistoryAsync(profileId, kind, itemKey, ct);

        public Task RemoveHistoryAsync(long profileId, string itemKey, CancellationToken ct = default) =>
            inner.RemoveHistoryAsync(profileId, itemKey, ct);

        public Task ClearHistoryAsync(long profileId, VodKind kind, CancellationToken ct = default) =>
            inner.ClearHistoryAsync(profileId, kind, ct);

        public Task<VodMetadata?> GetMetadataAsync(string itemKey, CancellationToken ct = default) =>
            inner.GetMetadataAsync(itemKey, ct);

        public Task<IReadOnlyDictionary<string, VodMetadata>> ListMetadataAsync(IReadOnlyCollection<string> itemKeys, CancellationToken ct = default) =>
            inner.ListMetadataAsync(itemKeys, ct);

        public Task SaveMetadataAsync(VodMetadata metadata, CancellationToken ct = default) =>
            inner.SaveMetadataAsync(metadata, ct);

        public Task<IReadOnlySet<string>> ListLockedCategoriesAsync(CancellationToken ct = default) =>
            inner.ListLockedCategoriesAsync(ct);

        public Task SetCategoryLockedAsync(string category, bool locked, CancellationToken ct = default) =>
            inner.SetCategoryLockedAsync(category, locked, ct);

        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) =>
            inner.GetSettingAsync(key, ct);

        public Task SetSettingAsync(string key, string? value, CancellationToken ct = default) =>
            inner.SetSettingAsync(key, value, ct);
    }

    private sealed class GatedQuery(IVodQuery inner) : IVodQuery
    {
        private Func<CancellationToken, Task>? _getGate;

        public void GateNextGet(Gate gate) => _getGate = gate.WaitAsync;

        public async Task<VodTitle?> GetAsync(VodKey key, CancellationToken ct = default)
        {
            var gate = Interlocked.Exchange(ref _getGate, null);
            if (gate is not null)
            {
                await gate(ct).ConfigureAwait(false);
            }

            return await inner.GetAsync(key, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<VodCategoryInfo>> ListCategoriesAsync(VodKind kind, bool kidsOnly = false, CancellationToken ct = default) =>
            inner.ListCategoriesAsync(kind, kidsOnly, ct);

        public Task<IReadOnlyList<VodTitle>> ListAsync(VodFilter filter, CancellationToken ct = default) =>
            inner.ListAsync(filter, ct);

        public Task<int> CountAsync(VodKind kind, string category, string search, bool kidsOnly = false, CancellationToken ct = default) =>
            inner.CountAsync(kind, category, search, kidsOnly, ct);

        public Task<VodFilterCounts> CountMatchingCategoriesAsync(string? pattern, CancellationToken ct = default) =>
            inner.CountMatchingCategoriesAsync(pattern, ct);

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(VodKey seriesKey, CancellationToken ct = default) =>
            inner.ListEpisodesAsync(seriesKey, ct);

        public Task<long> GetEpisodesSyncedAtAsync(VodKey seriesKey, CancellationToken ct = default) =>
            inner.GetEpisodesSyncedAtAsync(seriesKey, ct);

        public Task<VodEpisode?> GetEpisodeAsync(string nativeId, CancellationToken ct = default) =>
            inner.GetEpisodeAsync(nativeId, ct);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public long SourceId { get; }
        public long ProfileA { get; }
        public long ProfileB { get; }
        public MobileVodLibraryStore InnerStore { get; }
        public ControlledStore Store { get; }
        public GatedQuery Query { get; }
        public VodLibraryService Library { get; }
        public MutableProfileContext Context { get; }
        public int ReloadRequests { get; private set; }

        private Fixture(TempMobileDatabase temp, long sourceId, long profileA, long profileB,
            MobileVodLibraryStore innerStore, ControlledStore store, GatedQuery query,
            VodLibraryService library, MutableProfileContext context)
        {
            Temp = temp;
            SourceId = sourceId;
            ProfileA = profileA;
            ProfileB = profileB;
            InnerStore = innerStore;
            Store = store;
            Query = query;
            Library = library;
            Context = context;
        }

        public VodKey MovieKey => new(SourceId, "s:movie1");

        public VodKey SeriesKey => new(SourceId, "series:1");

        public VodKey StalkerSeriesKey => new(SourceId, "s:35:35");

        public string SeriesEpisodeKey => SeriesKey.Value + ":ep2";

        public string StalkerEpisodeKey => StalkerSeriesKey.Value + ":e:35:35:1:1:abc123";

        public FavoriteToggleWorkflow CreateWorkflow() =>
            new(Library, Query, Context.Capture, _ => ReloadRequests++);

        public static async Task<Fixture> CreateAsync()
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
                new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true));
            var sourceId = source.Id;
            var profileA = await CreateProfileAsync(temp.Database, "Profile A");
            var profileB = await CreateProfileAsync(temp.Database, "Profile B");

            var titles = new List<VodTitle>
            {
                new(new VodKey(sourceId, "s:movie1"), VodKind.Movie, "S Movie", "Drama", "http://x/m.mp4"),
                new(new VodKey(sourceId, "series:1"), VodKind.Series, "Ordinary Series", "Drama", "http://x/s.mp4"),
                new(new VodKey(sourceId, "s:35:35"), VodKind.Series, "Stalker Series", "Drama", "http://x/st.mp4"),
            };
            var episodes = new List<VodEpisode>
            {
                new("ep2", new VodKey(sourceId, "series:1"), 1, 2, "Second", "http://x/ep2.mp4"),
                new("e:35:35:1:1:abc123", new VodKey(sourceId, "s:35:35"), 1, 1, "Pilot", "http://x/pilot.mp4"),
            };
            var writer = new MobileVodWriter(temp.Database);
            await writer.ReplaceSourceAsync(sourceId, "P", titles, episodes);
            await writer.MarkEpisodesSyncedAsync(new VodKey(sourceId, "series:1"), 1_700_000_000_000);
            await writer.MarkEpisodesSyncedAsync(new VodKey(sourceId, "s:35:35"), 1_700_000_000_000);

            var innerStore = new MobileVodLibraryStore(temp.Database);
            var store = new ControlledStore(innerStore);
            var query = new GatedQuery(new MobileVodQuery(temp.Database));
            var library = new VodLibraryService(query, store);
            return new Fixture(temp, sourceId, profileA, profileB, innerStore, store, query, library,
                new MutableProfileContext(profileA));
        }

        public ValueTask DisposeAsync()
        {
            Temp.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Toggle_Success_PersistsConfirmsAndRequestsReloadExactlyOncePerToggle()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();

        var on = await workflow.ToggleAsync(fx.MovieKey.Value);

        Assert.Equal(FavoriteToggleStatus.Succeeded, on.Status);
        Assert.Equal(true, on.NewFavoriteState);
        Assert.Equal(1, fx.ReloadRequests);
        Assert.Contains(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));

        var off = await workflow.ToggleAsync(fx.MovieKey.Value);

        Assert.Equal(FavoriteToggleStatus.Succeeded, off.Status);
        Assert.Equal(false, off.NewFavoriteState);
        Assert.Equal(2, fx.ReloadRequests);
        Assert.DoesNotContain(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
    }

    [Fact]
    public async Task Toggle_PersistenceThrows_FailsWithoutReloadAndReleasesGuard()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        fx.Store.FailNextSetFavorite = true;

        var failed = await workflow.ToggleAsync(fx.MovieKey.Value);

        Assert.Equal(FavoriteToggleStatus.Failed, failed.Status);
        Assert.Contains("boom", failed.ErrorMessage);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.DoesNotContain(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));

        var retry = await workflow.ToggleAsync(fx.MovieKey.Value);
        Assert.Equal(FavoriteToggleStatus.Succeeded, retry.Status);
        Assert.Equal(1, fx.ReloadRequests);
    }

    [Fact]
    public async Task Toggle_VerificationMismatch_FailsWithoutReload()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        fx.Store.SwallowNextSetFavorite = true;

        var result = await workflow.ToggleAsync(fx.MovieKey.Value);

        Assert.Equal(FavoriteToggleStatus.VerificationFailed, result.Status);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.DoesNotContain(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
    }

    [Fact]
    public async Task Toggle_CancelledDuringPersistence_ReleasesGuardAndRetrySucceeds()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.GateNextSetFavorite(gate);
        using var cts = new CancellationTokenSource();

        var pending = workflow.ToggleAsync(fx.MovieKey.Value, cts.Token);
        await gate.Started.Task;
        await cts.CancelAsync();
        var cancelled = await pending;

        Assert.Equal(FavoriteToggleStatus.Cancelled, cancelled.Status);
        Assert.Equal(0, fx.ReloadRequests);

        var retry = await workflow.ToggleAsync(fx.MovieKey.Value);
        Assert.Equal(FavoriteToggleStatus.Succeeded, retry.Status);
        Assert.Equal(1, fx.ReloadRequests);
    }

    [Fact]
    public async Task Toggle_ProfileChangesDuringResolution_AbortsBeforeWriting()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Query.GateNextGet(gate);

        var pending = workflow.ToggleAsync(fx.SeriesEpisodeKey);
        await gate.Started.Task;
        fx.Context.SwitchTo(fx.ProfileB);
        gate.Release.TrySetResult();
        var result = await pending;

        Assert.Equal(FavoriteToggleStatus.AbortedStaleContext, result.Status);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.DoesNotContain(fx.SeriesKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Series));
        Assert.DoesNotContain(fx.SeriesKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileB, VodKind.Series));
    }

    [Fact]
    public async Task Toggle_ProfileChangesBeforeWriting_AbortsWithoutWriting()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.ListFavoritesGate = async (call, ct) =>
        {
            if (call == 1)
            {
                await gate.WaitAsync(ct);
            }
        };

        var pending = workflow.ToggleAsync(fx.MovieKey.Value);
        await gate.Started.Task;
        fx.Context.SwitchTo(fx.ProfileB);
        gate.Release.TrySetResult();
        var result = await pending;

        Assert.Equal(FavoriteToggleStatus.AbortedStaleContext, result.Status);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.Empty(await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
        Assert.Empty(await fx.InnerStore.ListFavoritesAsync(fx.ProfileB, VodKind.Movie));
    }

    [Fact]
    public async Task Toggle_ProfileChangesDuringWriting_PersistsToCapturedProfileOnly()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.GateNextSetFavorite(gate);

        var pending = workflow.ToggleAsync(fx.MovieKey.Value);
        await gate.Started.Task;
        fx.Context.SwitchTo(fx.ProfileB);
        gate.Release.TrySetResult();
        var result = await pending;

        Assert.Equal(FavoriteToggleStatus.PersistedStaleContext, result.Status);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.Contains(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
        Assert.DoesNotContain(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileB, VodKind.Movie));
    }

    [Fact]
    public async Task Toggle_ProfileChangesDuringVerification_NoReload()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.ListFavoritesGate = async (call, ct) =>
        {
            if (call == 2)
            {
                await gate.WaitAsync(ct);
            }
        };

        var pending = workflow.ToggleAsync(fx.MovieKey.Value);
        await gate.Started.Task;
        fx.Context.SwitchTo(fx.ProfileB);
        gate.Release.TrySetResult();
        var result = await pending;

        Assert.Equal(FavoriteToggleStatus.PersistedStaleContext, result.Status);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.Contains(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
        Assert.DoesNotContain(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileB, VodKind.Movie));
    }

    [Fact]
    public async Task Toggle_ProfileRoundTripABackToA_StillInvalidatesByVersion()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.ListFavoritesGate = async (call, ct) =>
        {
            if (call == 1)
            {
                await gate.WaitAsync(ct);
            }
        };

        var pending = workflow.ToggleAsync(fx.MovieKey.Value);
        await gate.Started.Task;
        fx.Context.SwitchTo(fx.ProfileB);
        fx.Context.SwitchTo(fx.ProfileA);
        gate.Release.TrySetResult();
        var result = await pending;

        Assert.Equal(FavoriteToggleStatus.AbortedStaleContext, result.Status);
        Assert.Equal(fx.ProfileA, result.Context.ProfileId);
        Assert.Equal(0, result.Context.Version);
        Assert.Equal(2, fx.Context.Version);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.Empty(await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
    }

    [Fact]
    public async Task Toggle_SimultaneousSameTarget_SecondIsAlreadyInProgress()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.GateNextSetFavorite(gate);

        var first = workflow.ToggleAsync(fx.MovieKey.Value);
        await gate.Started.Task;
        var second = await workflow.ToggleAsync(fx.MovieKey.Value);

        Assert.Equal(FavoriteToggleStatus.AlreadyInProgress, second.Status);
        Assert.Equal(0, fx.ReloadRequests);

        gate.Release.TrySetResult();
        var firstResult = await first;
        Assert.Equal(FavoriteToggleStatus.Succeeded, firstResult.Status);
        Assert.Equal(1, fx.ReloadRequests);
    }

    [Fact]
    public async Task Toggle_DirectSeriesConcurrentWithEpisode_SecondIsAlreadyInProgress()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.GateNextSetFavorite(gate);

        var first = workflow.ToggleAsync(fx.SeriesEpisodeKey);
        await gate.Started.Task;
        var second = await workflow.ToggleAsync(fx.SeriesKey.Value);

        Assert.Equal(FavoriteToggleStatus.AlreadyInProgress, second.Status);
        Assert.Equal(fx.SeriesKey, second.Title?.Key);

        gate.Release.TrySetResult();
        var firstResult = await first;
        Assert.Equal(FavoriteToggleStatus.Succeeded, firstResult.Status);
        Assert.Equal(fx.SeriesKey, firstResult.Title?.Key);
        Assert.Contains(fx.SeriesKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Series));
    }

    [Fact]
    public async Task Toggle_EpisodeTargetsResolvedParentSeries()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();

        var result = await workflow.ToggleAsync(fx.StalkerEpisodeKey);

        Assert.Equal(FavoriteToggleStatus.Succeeded, result.Status);
        Assert.Equal(fx.StalkerSeriesKey, result.Title?.Key);
        Assert.Contains(fx.StalkerSeriesKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Series));
        Assert.Equal(1, fx.ReloadRequests);
    }

    [Fact]
    public async Task Toggle_DifferentProfilesSameKey_ProceedIndependently()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.GateNextSetFavorite(gate);

        var pendingA = workflow.ToggleAsync(fx.MovieKey.Value);
        await gate.Started.Task;

        fx.Context.SwitchTo(fx.ProfileB);
        var resultB = await workflow.ToggleAsync(fx.MovieKey.Value);
        Assert.Equal(FavoriteToggleStatus.Succeeded, resultB.Status);
        Assert.Equal(1, fx.ReloadRequests);

        fx.Context.SwitchTo(fx.ProfileA);
        gate.Release.TrySetResult();
        var resultA = await pendingA;

        // A's context went A → B → A while its write was gated: persisted to A, but stale.
        Assert.Equal(FavoriteToggleStatus.PersistedStaleContext, resultA.Status);
        Assert.Equal(1, fx.ReloadRequests);
        Assert.Contains(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
        Assert.Contains(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileB, VodKind.Movie));
    }

    [Fact]
    public async Task Toggle_UnknownTarget_ReturnsTargetNotFoundWithoutReloadOrWrite()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();

        var result = await workflow.ToggleAsync(fx.SourceId + ":no:such:ep1");

        Assert.Equal(FavoriteToggleStatus.TargetNotFound, result.Status);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.Empty(await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
        Assert.Empty(await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Series));
    }

    // ---- Step 10A Correction B: window-lifetime cancellation (simulated OnClosed) ----

    [Fact]
    public async Task Toggle_CancelledDuringPersistence_ReturnsCancelledWithoutReloadOrWrite()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.GateNextSetFavorite(gate);
        using var lifetime = new CancellationTokenSource();

        var pending = workflow.ToggleAsync(fx.MovieKey.Value, lifetime.Token);
        await gate.Started.Task;

        // Simulates MainWindow.OnClosed cancelling the window-lifetime token.
        lifetime.Cancel();
        var result = await pending;

        Assert.Equal(FavoriteToggleStatus.Cancelled, result.Status);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.Empty(await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
        Assert.Empty(await fx.InnerStore.ListFavoritesAsync(fx.ProfileB, VodKind.Movie));
    }

    [Fact]
    public async Task Toggle_PersistenceAlreadyInProgressAtCancellation_LandsOnCapturedProfileOnlyWithoutReload()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        var gate = new Gate();
        fx.Store.GateNextSetFavoriteIgnoringCancellation(gate);
        using var lifetime = new CancellationTokenSource();

        var pending = workflow.ToggleAsync(fx.MovieKey.Value, lifetime.Token);
        await gate.Started.Task;

        // Closure happens while the write is already in progress: cancellation is not
        // atomic, the write still lands on the captured profile (never redirected),
        // and no success/reload signal may follow.
        lifetime.Cancel();
        gate.Release.TrySetResult();
        var result = await pending;

        Assert.Equal(FavoriteToggleStatus.Cancelled, result.Status);
        Assert.Equal(0, fx.ReloadRequests);
        Assert.Contains(fx.MovieKey.Value,
            await fx.InnerStore.ListFavoritesAsync(fx.ProfileA, VodKind.Movie));
        Assert.Empty(await fx.InnerStore.ListFavoritesAsync(fx.ProfileB, VodKind.Movie));
    }

    [Fact]
    public async Task Toggle_FailsAfterLifetimeCancellation_ReturnsFailedWithoutReload()
    {
        await using var fx = await Fixture.CreateAsync();
        var workflow = fx.CreateWorkflow();
        fx.Store.FailNextSetFavorite = true;
        using var lifetime = new CancellationTokenSource();
        lifetime.Cancel();

        // The pre-cancelled lifetime token surfaces as Cancelled (never a false success);
        // the store failure path separately yields Failed without a reload when live.
        var cancelled = await workflow.ToggleAsync(fx.MovieKey.Value, lifetime.Token);
        Assert.Equal(FavoriteToggleStatus.Cancelled, cancelled.Status);
        Assert.Equal(0, fx.ReloadRequests);

        var failed = await workflow.ToggleAsync(fx.MovieKey.Value, CancellationToken.None);
        Assert.Equal(FavoriteToggleStatus.Failed, failed.Status);
        Assert.Equal(0, fx.ReloadRequests);
    }

    private static async Task<long> CreateProfileAsync(MobileDatabase database, string name)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection
            .Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
            .Bind("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
