using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Presentation;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Deterministic behavioral tests for <see cref="HomeLoadCoordinator{TNavigation,TResult}"/>
/// generation/pending-navigation/profile ownership, its favorite-toggle integration point,
/// and the profile-change ordering guard. All completion order is controlled with
/// TaskCompletionSource gates; no sleeps.
/// </summary>
public sealed class HomeLoadCoordinatorTests
{
    private sealed class MutableProfileContext(long profileId)
    {
        private ProfileContext _current = new(profileId, 0, false);
        private readonly object _gate = new();

        public ProfileContext Capture()
        {
            lock (_gate)
            {
                return _current;
            }
        }

        public void SwitchTo(long profileId, bool kidsOnly = false)
        {
            lock (_gate)
            {
                if (_current.ProfileId != profileId || _current.KidsOnly != kidsOnly)
                {
                    _current = new ProfileContext(profileId, _current.Version + 1, kidsOnly);
                }
            }
        }
    }

    private sealed class FakeLoad(bool honourCancellation = false)
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource<string>> _calls = [];

        public int CallCount
        {
            get { lock (_gate) { return _calls.Count; } }
        }

        public async Task<string> Invoke(CancellationToken ct, int generation)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (honourCancellation)
            {
                ct.Register(() => tcs.TrySetCanceled(ct));
            }

            lock (_gate)
            {
                _calls.Add(tcs);
            }

            return await tcs.Task.ConfigureAwait(false);
        }

        public void Complete(int index, string value)
        {
            TaskCompletionSource<string> tcs;
            lock (_gate)
            {
                tcs = _calls[index];
            }

            tcs.TrySetResult(value);
        }

        public void Fail(int index, Exception ex)
        {
            TaskCompletionSource<string> tcs;
            lock (_gate)
            {
                tcs = _calls[index];
            }

            tcs.TrySetException(ex);
        }
    }

    private sealed class Harness
    {
        private readonly object _gate = new();

        public MutableProfileContext Context { get; } = new(1);

        public FakeLoad Load { get; }

        public List<string> Applied { get; } = [];

        public List<PendingHomeNavigation<string>?> AppliedPending { get; } = [];

        public List<Exception> Errors { get; } = [];

        public int StartedCount { get; private set; }

        public HomeLoadCoordinator<string, string> Coordinator { get; }

        public Harness(bool honourCancellation = false)
        {
            Load = new FakeLoad(honourCancellation);
            Coordinator = new HomeLoadCoordinator<string, string>(
                Context.Capture,
                Load.Invoke,
                new HomeLoadCallbacks<string, string>(
                    OnStarted: () =>
                    {
                        lock (_gate)
                        {
                            StartedCount++;
                        }
                    },
                    OnSuccess: (result, pending) =>
                    {
                        lock (_gate)
                        {
                            Applied.Add(result);
                            AppliedPending.Add(pending);
                        }
                    },
                    OnError: ex =>
                    {
                        lock (_gate)
                        {
                            Errors.Add(ex);
                        }
                    }));
        }

        public PendingHomeNavigationRequest<string> Pending(string navigation) =>
            new(Context.Capture(), navigation);

        public Task CurrentTask() => Coordinator.CurrentTask!;
    }

    [Fact]
    public async Task BeginLoad_Success_AppliesContentForCurrentGeneration()
    {
        var h = new Harness();

        var generation = h.Coordinator.BeginLoad();
        var task = h.CurrentTask();
        h.Load.Complete(0, "content-1");
        await task;

        Assert.Equal(1, generation);
        Assert.Equal(["content-1"], h.Applied);
        Assert.Equal([null], h.AppliedPending);
        Assert.Empty(h.Errors);
        Assert.Null(h.Coordinator.PendingNavigation);
    }

    [Fact]
    public async Task OlderLoadCompletingAfterNewerLoad_IsDiscarded()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad();
        var first = h.CurrentTask();
        h.Coordinator.BeginLoad();
        var second = h.CurrentTask();

        h.Load.Complete(1, "content-2");
        await second;
        h.Load.Complete(0, "content-1");
        await first;

        Assert.Equal(["content-2"], h.Applied);
        Assert.Empty(h.Errors);
    }

    [Fact]
    public async Task OlderLoadFailingAfterNewerStarts_ReportsNoError()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad();
        var first = h.CurrentTask();
        h.Coordinator.BeginLoad();
        var second = h.CurrentTask();

        h.Load.Fail(0, new InvalidOperationException("stale boom"));
        await first;
        Assert.Empty(h.Errors);

        h.Load.Complete(1, "content-2");
        await second;
        Assert.Equal(["content-2"], h.Applied);
        Assert.Empty(h.Errors);
    }

    [Fact]
    public async Task OlderFailure_CannotClearNewerPendingState()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad(h.Pending("nav-old"));
        var first = h.CurrentTask();
        h.Coordinator.BeginLoad(h.Pending("nav-new"));
        var second = h.CurrentTask();

        h.Load.Fail(0, new InvalidOperationException("stale boom"));
        await first;

        Assert.NotNull(h.Coordinator.PendingNavigation);
        Assert.Equal("nav-new", h.Coordinator.PendingNavigation!.Navigation);

        h.Load.Complete(1, "content-2");
        await second;
        Assert.Equal("nav-new", h.AppliedPending[0]!.Navigation);
    }

    [Fact]
    public async Task Cancellation_DisplaysNoErrorAndDoesNotClearReplacementPending()
    {
        var h = new Harness(honourCancellation: true);
        h.Coordinator.BeginLoad(h.Pending("nav-old"));
        var first = h.CurrentTask();
        h.Coordinator.BeginLoad(h.Pending("nav-new"));
        var second = h.CurrentTask();

        await first; // Token of load 1 was cancelled by load 2's Begin.

        Assert.Empty(h.Errors);
        Assert.Empty(h.Applied);
        Assert.Equal("nav-new", h.Coordinator.PendingNavigation?.Navigation);

        h.Load.Complete(1, "content-2");
        await second;
        Assert.Equal(["content-2"], h.Applied);
    }

    [Fact]
    public async Task NewLoadWithoutPending_CannotReuseOlderNavigation()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad(h.Pending("nav-old"));
        var first = h.CurrentTask();
        h.Coordinator.BeginLoad();
        var second = h.CurrentTask();

        Assert.Null(h.Coordinator.PendingNavigation);

        h.Load.Complete(1, "content-2");
        await second;
        Assert.Equal([null], h.AppliedPending);

        h.Load.Complete(0, "content-1");
        await first;
        Assert.Equal(["content-2"], h.Applied);
    }

    [Fact]
    public async Task ProfileChange_InvalidatesCurrentLoadAndPending()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad(h.Pending("nav-a"));
        var task = h.CurrentTask();

        h.Context.SwitchTo(2);
        h.Coordinator.InvalidateForProfileChange();

        Assert.Null(h.Coordinator.PendingNavigation);

        h.Load.Complete(0, "content-a");
        await task;

        Assert.Empty(h.Applied);
        Assert.Empty(h.Errors);
    }

    [Fact]
    public async Task ProfileChangeWhileHomeHidden_NoLoadStartsUntilNextBegin()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad();
        var first = h.CurrentTask();

        h.Context.SwitchTo(2);
        h.Coordinator.InvalidateForProfileChange();
        Assert.Equal(1, h.Load.CallCount); // Invalidation alone starts nothing.

        var generation = h.Coordinator.BeginLoad(); // Home becomes active later.
        var second = h.CurrentTask();
        Assert.Equal(2, h.Load.CallCount);
        Assert.True(generation > 1);

        h.Load.Complete(0, "content-a");
        h.Load.Complete(1, "content-b");
        await first;
        await second;

        Assert.Equal(["content-b"], h.Applied);
    }

    [Fact]
    public async Task ProfileRoundTripABackToA_InvalidatesStaleGenerations()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad();
        var first = h.CurrentTask();

        h.Context.SwitchTo(2);
        h.Coordinator.InvalidateForProfileChange();
        h.Coordinator.BeginLoad();
        var second = h.CurrentTask();

        h.Context.SwitchTo(1);
        h.Coordinator.InvalidateForProfileChange();
        h.Coordinator.BeginLoad();
        var third = h.CurrentTask();

        h.Load.Complete(0, "content-a1");
        h.Load.Complete(1, "content-b");
        h.Load.Complete(2, "content-a2");
        await first;
        await second;
        await third;

        Assert.Equal(["content-a2"], h.Applied);
        Assert.Equal(1, h.Context.Capture().ProfileId);
        Assert.Equal(2, h.Context.Capture().Version);
    }

    [Fact]
    public async Task ProfileContextMismatchAtCompletion_PreventsContentApplication()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad(h.Pending("nav-a"));
        var task = h.CurrentTask();

        // Context changes without coordinator invalidation (missed lifecycle path):
        // the completion-time context check must still reject the result.
        h.Context.SwitchTo(2);
        h.Load.Complete(0, "content-a");
        await task;

        Assert.Empty(h.Applied);
        Assert.Empty(h.Errors);
    }

    [Fact]
    public async Task CurrentGenerationFailure_ClearsOwnPendingAndReportsErrorOnce()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad(h.Pending("nav-a"));
        var task = h.CurrentTask();

        h.Load.Fail(0, new InvalidOperationException("boom"));
        await task;

        Assert.Null(h.Coordinator.PendingNavigation);
        var error = Assert.Single(h.Errors);
        Assert.Equal("boom", error.Message);
        Assert.Empty(h.Applied);
    }

    [Fact]
    public async Task SuccessfulConsumption_ClearsPendingAfterApply()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad(h.Pending("nav-a"));
        var task = h.CurrentTask();

        h.Load.Complete(0, "content");
        await task;

        Assert.Equal("nav-a", h.AppliedPending[0]!.Navigation);

        Assert.Null(h.Coordinator.PendingNavigation);
    }

    [Fact]
    public async Task PendingRequestWithStaleContext_IsDroppedButLoadStillApplies()
    {
        var h = new Harness();
        var staleRequest = new PendingHomeNavigationRequest<string>(
            new ProfileContext(1, 99, false), "nav-stale");

        h.Coordinator.BeginLoad(staleRequest);
        var task = h.CurrentTask();
        Assert.Null(h.Coordinator.PendingNavigation);

        h.Load.Complete(0, "content");
        await task;

        Assert.Equal(["content"], h.Applied);
        Assert.Equal([null], h.AppliedPending);
    }

    [Fact]
    public async Task TwoRapidLoads_OnlyLatestGenerationApplies()
    {
        var h = new Harness();
        var gen1 = h.Coordinator.BeginLoad();
        var first = h.CurrentTask();
        var gen2 = h.Coordinator.BeginLoad();
        var second = h.CurrentTask();

        Assert.True(gen2 > gen1);
        h.Load.Complete(0, "first");
        h.Load.Complete(1, "second");
        await first;
        await second;

        Assert.Equal(["second"], h.Applied);
        Assert.Equal(2, h.StartedCount);
    }

    [Fact]
    public async Task ApplyAsync_StaleOverlappingProfileRead_IsDroppedDeterministically()
    {
        var applier = new OwnTV.Desktop.App.ProfileContextApplier();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new List<string>();

        var first = applier.ApplyAsync(
            async () =>
            {
                await gate.Task.ConfigureAwait(false);
                return new Profile(2, "B", false, null);
            },
            profile => applied.Add(profile!.Name));
        var firstSequence = 1;

        var secondSequence = await applier.ApplyAsync(
            () => Task.FromResult<Profile?>(new Profile(3, "C", false, null)),
            profile => applied.Add(profile!.Name));

        gate.SetResult();
        var firstResult = await first;

        Assert.Equal(-1, firstResult);
        Assert.Equal(firstSequence + 1, secondSequence);
        Assert.Equal(["C"], applied);
        Assert.False(applier.IsLatest(firstSequence));
        Assert.True(applier.IsLatest(secondSequence));
    }

    [Fact]
    public async Task ApplyAsync_SequentialChanges_BothApplyInOrder()
    {
        var applier = new OwnTV.Desktop.App.ProfileContextApplier();
        var applied = new List<string>();

        await applier.ApplyAsync(
            () => Task.FromResult<Profile?>(new Profile(2, "B", true, null)),
            profile => applied.Add(profile!.Name + ":" + profile.IsKids));
        await applier.ApplyAsync(
            () => Task.FromResult<Profile?>(new Profile(3, "C", false, null)),
            profile => applied.Add(profile!.Name + ":" + profile.IsKids));

        Assert.Equal(["B:True", "C:False"], applied);
    }

    // ---- FavoriteToggleWorkflow integration (reload requests) ----

    private sealed class FakeQuery(params VodTitle[] titles) : IVodQuery
    {
        private readonly Dictionary<VodKey, VodTitle> _titles = titles.ToDictionary(t => t.Key);

        public Task<VodTitle?> GetAsync(VodKey key, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_titles.GetValueOrDefault(key));
        }

        public Task<IReadOnlyList<VodCategoryInfo>> ListCategoriesAsync(VodKind kind, bool kidsOnly = false, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<VodTitle>> ListAsync(VodFilter filter, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> CountAsync(VodKind kind, string category, string search, bool kidsOnly = false, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VodFilterCounts> CountMatchingCategoriesAsync(string? pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(VodKey seriesKey, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<long> GetEpisodesSyncedAtAsync(VodKey seriesKey, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VodEpisode?> GetEpisodeAsync(string nativeId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeStore : IVodLibraryStore
    {
        private readonly HashSet<(long ProfileId, VodKind Kind, string Key)> _favorites = [];

        public bool FailNextSet { get; set; }

        public Task<IReadOnlySet<string>> ListFavoritesAsync(long profileId, VodKind kind, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<string>>(
                _favorites.Where(f => f.ProfileId == profileId && f.Kind == kind).Select(f => f.Key).ToHashSet());

        public Task SetFavoriteAsync(long profileId, VodKind kind, string itemKey, bool favorite, CancellationToken ct = default)
        {
            if (FailNextSet)
            {
                FailNextSet = false;
                throw new InvalidOperationException("store boom");
            }

            if (favorite)
            {
                _favorites.Add((profileId, kind, itemKey));
            }
            else
            {
                _favorites.Remove((profileId, kind, itemKey));
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlySet<string>> ListHiddenAsync(long profileId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetHiddenAsync(long profileId, string itemKey, bool hidden, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, VodProgress>> ListProgressAsync(long profileId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VodProgress?> GetProgressAsync(long profileId, string itemKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveProgressAsync(VodProgress progress, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearProgressAsync(long profileId, string itemKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListHistoryAsync(long profileId, VodKind kind, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RecordHistoryAsync(long profileId, VodKind kind, string itemKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveHistoryAsync(long profileId, string itemKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearHistoryAsync(long profileId, VodKind kind, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VodMetadata?> GetMetadataAsync(string itemKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, VodMetadata>> ListMetadataAsync(IReadOnlyCollection<string> itemKeys, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveMetadataAsync(VodMetadata metadata, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlySet<string>> ListLockedCategoriesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetCategoryLockedAsync(string category, bool locked, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetSettingAsync(string key, string? value, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static (FavoriteToggleWorkflow Workflow, Harness Harness, FakeStore Store, VodKey MovieKey)
        CreateFavoriteHarness()
    {
        var harness = new Harness();
        var store = new FakeStore();
        var movieKey = new VodKey(1, "s:movie1");
        var query = new FakeQuery(new VodTitle(movieKey, VodKind.Movie, "Movie", "Drama", "http://x/m.mp4"));
        var library = new VodLibraryService(query, store);
        var workflow = new FavoriteToggleWorkflow(
            library,
            query,
            harness.Context.Capture,
            result => harness.Coordinator.BeginLoad(
                new PendingHomeNavigationRequest<string>(
                    result.Context, "nav-after-favorite")));
        return (workflow, harness, store, movieKey);
    }

    [Fact]
    public async Task FavoriteSuccess_RequestsExactlyOneFullReloadWithPending()
    {
        var (workflow, harness, _, movieKey) = CreateFavoriteHarness();

        var result = await workflow.ToggleAsync(movieKey.Value, TestContext.Current.CancellationToken);

        Assert.Equal(FavoriteToggleStatus.Succeeded, result.Status);
        Assert.Equal(1, harness.Load.CallCount);
        var task = harness.CurrentTask();
        harness.Load.Complete(0, "home-after-favorite");
        await task;

        Assert.Equal(["home-after-favorite"], harness.Applied);
        Assert.Equal("nav-after-favorite", harness.AppliedPending[0]!.Navigation);

        Assert.Null(harness.Coordinator.PendingNavigation);
    }

    [Fact]
    public async Task FavoriteFailure_RequestsNoReload()
    {
        var (workflow, harness, store, movieKey) = CreateFavoriteHarness();
        store.FailNextSet = true;

        var result = await workflow.ToggleAsync(movieKey.Value, TestContext.Current.CancellationToken);

        Assert.Equal(FavoriteToggleStatus.Failed, result.Status);
        Assert.Equal(0, harness.Load.CallCount);
        Assert.Equal(0, harness.Coordinator.CurrentGeneration);
        Assert.Empty(harness.Applied);
    }

    [Fact]
    public async Task TwoRapidSuccessfulToggles_ProduceDistinctGenerationsAndOneReloadEach()
    {
        var (workflow, harness, _, movieKey) = CreateFavoriteHarness();

        var first = await workflow.ToggleAsync(movieKey.Value, TestContext.Current.CancellationToken);
        var gen1 = harness.Coordinator.CurrentGeneration;
        var task1 = harness.CurrentTask();

        var second = await workflow.ToggleAsync(movieKey.Value, TestContext.Current.CancellationToken);
        var gen2 = harness.Coordinator.CurrentGeneration;
        var task2 = harness.CurrentTask();

        Assert.Equal(FavoriteToggleStatus.Succeeded, first.Status);
        Assert.Equal(FavoriteToggleStatus.Succeeded, second.Status);
        Assert.True(gen2 > gen1);
        Assert.Equal(2, harness.Load.CallCount);

        harness.Load.Complete(1, "home-2");
        await task2;
        harness.Load.Complete(0, "home-1");
        await task1;

        Assert.Equal(["home-2"], harness.Applied);
    }

    // ---- Step 10A Correction A: profile notifications without effective change ----

    [Fact]
    public async Task ProfileNotification_UnchangedContext_PreservesLoadAndPending()
    {
        var h = new Harness();
        var generation = h.Coordinator.BeginLoad(h.Pending("nav-a"));
        var task = h.CurrentTask();

        // Notification with the same effective context (rename / non-active CRUD):
        // the coordinator must not invalidate, cancel, or discard pending navigation.
        var changed = h.Coordinator.InvalidateForProfileChangeIfContextChanged();

        Assert.False(changed);
        Assert.Equal(generation, h.Coordinator.CurrentGeneration);
        Assert.Equal("nav-a", h.Coordinator.PendingNavigation?.Navigation);

        h.Load.Complete(0, "content-a");
        await task;

        Assert.Equal(["content-a"], h.Applied);
        Assert.Equal("nav-a", h.AppliedPending[0]!.Navigation);
    }

    [Fact]
    public async Task ProfileNotification_ChangedContext_InvalidatesLoadAndPending()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad(h.Pending("nav-a"));
        var task = h.CurrentTask();

        h.Context.SwitchTo(2);
        var changed = h.Coordinator.InvalidateForProfileChangeIfContextChanged();

        Assert.True(changed);
        Assert.Null(h.Coordinator.PendingNavigation);

        h.Load.Complete(0, "content-a");
        await task;

        Assert.Empty(h.Applied);
        Assert.Empty(h.Errors);
    }

    [Fact]
    public async Task ProfileNotification_KidsOnlyChange_InvalidatesLoad()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad(h.Pending("nav-a"));
        var task = h.CurrentTask();

        h.Context.SwitchTo(1, kidsOnly: true);
        var changed = h.Coordinator.InvalidateForProfileChangeIfContextChanged();

        Assert.True(changed);
        Assert.Null(h.Coordinator.PendingNavigation);

        h.Load.Complete(0, "content-a");
        await task;

        Assert.Empty(h.Applied);
    }

    [Fact]
    public async Task ProfileNotification_RoundTripABackToA_InvalidatesEachGeneration()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad();
        var first = h.CurrentTask();

        h.Context.SwitchTo(2);
        Assert.True(h.Coordinator.InvalidateForProfileChangeIfContextChanged());
        h.Coordinator.BeginLoad();
        var second = h.CurrentTask();

        // Back to A: ProfileId matches the original load again, but Version differs,
        // so the notification must still invalidate the B generation.
        h.Context.SwitchTo(1);
        Assert.True(h.Coordinator.InvalidateForProfileChangeIfContextChanged());
        h.Coordinator.BeginLoad();
        var third = h.CurrentTask();

        // A repeated notification at the now-current context preserves the A load.
        Assert.False(h.Coordinator.InvalidateForProfileChangeIfContextChanged());

        h.Load.Complete(0, "content-a1");
        h.Load.Complete(1, "content-b");
        h.Load.Complete(2, "content-a2");
        await first;
        await second;
        await third;

        Assert.Equal(["content-a2"], h.Applied);
    }

    // ---- Step 10A Correction B: terminal coordinator shutdown ----

    [Fact]
    public void Shutdown_BeforeAnyLoad_BeginLoadStartsNoWork()
    {
        var h = new Harness();

        h.Coordinator.Shutdown();

        Assert.True(h.Coordinator.IsShutdown);
        Assert.Equal(1, h.Coordinator.BeginLoad());
        Assert.Equal(0, h.Load.CallCount);
        Assert.Equal(0, h.StartedCount);
        Assert.Null(h.Coordinator.CurrentTask);
        Assert.Null(h.Coordinator.PendingNavigation);
    }

    [Fact]
    public async Task Shutdown_DuringActiveLoad_DiscardsCompletionAndPending()
    {
        var h = new Harness();
        var generation = h.Coordinator.BeginLoad(h.Pending("nav-a"));
        var task = h.CurrentTask();
        var context = h.Context.Capture();

        h.Coordinator.Shutdown();

        Assert.True(h.Coordinator.IsShutdown);
        Assert.Null(h.Coordinator.PendingNavigation);
        Assert.False(h.Coordinator.IsCurrent(generation, context));

        h.Load.Complete(0, "content-a");
        await task;

        Assert.Empty(h.Applied);
        Assert.Empty(h.Errors);
    }

    [Fact]
    public async Task Shutdown_DuringActiveLoad_DiscardsFailureWithoutErrorCallback()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad(h.Pending("nav-a"));
        var task = h.CurrentTask();

        h.Coordinator.Shutdown();
        h.Load.Fail(0, new InvalidOperationException("late boom"));
        await task;

        Assert.Empty(h.Errors);
        Assert.Empty(h.Applied);
    }

    [Fact]
    public void BeginLoadAfterShutdown_IsRejectedSafelyWithoutStartingWork()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad();
        var generationAtShutdown = h.Coordinator.CurrentGeneration;

        h.Coordinator.Shutdown();
        var returned = h.Coordinator.BeginLoad(h.Pending("nav-after-shutdown"));

        Assert.Equal(generationAtShutdown + 1, returned);
        Assert.Equal(1, h.Load.CallCount);
        Assert.Null(h.Coordinator.PendingNavigation);

        // Ordinary profile invalidation after shutdown must not revive the coordinator.
        Assert.False(h.Coordinator.InvalidateForProfileChangeIfContextChanged());
        h.Coordinator.InvalidateForProfileChange();
        Assert.Equal(generationAtShutdown + 1, h.Coordinator.BeginLoad());
        Assert.Equal(1, h.Load.CallCount);
    }

    [Fact]
    public void RepeatedShutdown_IsSafeAndRemainsTerminal()
    {
        var h = new Harness();
        h.Coordinator.BeginLoad();

        h.Coordinator.Shutdown();
        var generation = h.Coordinator.CurrentGeneration;
        h.Coordinator.Shutdown();
        h.Coordinator.Shutdown();

        Assert.True(h.Coordinator.IsShutdown);
        Assert.Equal(generation, h.Coordinator.CurrentGeneration);
        Assert.Equal(generation, h.Coordinator.BeginLoad());
        Assert.Equal(1, h.Load.CallCount);
    }

    [Fact]
    public async Task Shutdown_IsDistinguishableFromProfileInvalidation()
    {
        var h = new Harness();

        // Ordinary invalidation is not terminal: the next BeginLoad still works.
        h.Context.SwitchTo(2);
        Assert.True(h.Coordinator.InvalidateForProfileChangeIfContextChanged());
        h.Coordinator.BeginLoad();
        var task = h.CurrentTask();
        Assert.Equal(1, h.Load.CallCount);

        // Shutdown is terminal.
        h.Coordinator.Shutdown();
        h.Coordinator.BeginLoad();
        Assert.Equal(1, h.Load.CallCount);

        h.Load.Complete(0, "content-b");
        await task;
        Assert.Empty(h.Applied);
    }

    [Fact]
    public async Task FavoriteToggle_SucceedingAfterShutdown_RequestsNoReload()
    {
        var (workflow, harness, store, movieKey) = CreateFavoriteHarness();
        harness.Coordinator.Shutdown();

        // Production MainWindow constructs the workflow without the success callback and
        // guards its post-await continuation with the closed state; here the workflow's
        // confirmed success reaches a shut-down coordinator, which must reject the reload.
        var result = await workflow.ToggleAsync(movieKey.Value, TestContext.Current.CancellationToken);

        Assert.Equal(FavoriteToggleStatus.Succeeded, result.Status);
        Assert.Equal(0, harness.Load.CallCount);
        Assert.Empty(harness.Applied);

        // Persistence itself still landed on the captured profile.
        var favorites = await store.ListFavoritesAsync(1, VodKind.Movie, TestContext.Current.CancellationToken);
        Assert.Contains(movieKey.Value, favorites);
    }

    [Fact]
    public async Task FavoriteToggle_FailingAfterShutdown_RequestsNoReload()
    {
        var (workflow, harness, store, movieKey) = CreateFavoriteHarness();
        store.FailNextSet = true;
        harness.Coordinator.Shutdown();

        var result = await workflow.ToggleAsync(movieKey.Value, TestContext.Current.CancellationToken);

        Assert.Equal(FavoriteToggleStatus.Failed, result.Status);
        Assert.Equal(0, harness.Load.CallCount);
        Assert.Empty(harness.Applied);
        Assert.Empty(harness.Errors);
    }

    [Fact]
    public async Task FavoriteToggle_CancelledToken_RequestsNoReload()
    {
        var (workflow, harness, _, movieKey) = CreateFavoriteHarness();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await workflow.ToggleAsync(movieKey.Value, cts.Token);

        Assert.Equal(FavoriteToggleStatus.Cancelled, result.Status);
        Assert.Equal(0, harness.Load.CallCount);
        Assert.Empty(harness.Applied);
    }
}
