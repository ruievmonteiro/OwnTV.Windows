using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Presentation;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 11B.6B deterministic profile-concurrency tests over the existing seams:
/// HomeLoadCoordinator, ProfileContextApplier and FavoriteToggleWorkflow.
/// Every ordering is forced through TaskCompletionSource gates
/// (RunContinuationsAsynchronously); no sleeps, delays, polling or reflection.
/// MainWindow integration is intentionally absent: those flows require
/// production seams that do not exist yet.
/// </summary>
public sealed class ProfileConcurrencyTests
{
    private sealed class MutableProfileContext
    {
        private readonly object _gate = new();
        private ProfileContext _current = new(1, 0, false);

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

    private sealed class GatedLoad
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

        public void Fail(int index, Exception exception)
        {
            TaskCompletionSource<string> tcs;
            lock (_gate)
            {
                tcs = _calls[index];
            }

            tcs.TrySetException(exception);
        }
    }

    private sealed class CoordinatorFixture
    {
        private readonly object _gate = new();

        public MutableProfileContext Context { get; } = new();

        public GatedLoad Load { get; } = new();

        public List<string> Applied { get; } = [];

        public List<PendingHomeNavigation<string>?> AppliedPending { get; } = [];

        public List<Exception> Errors { get; } = [];

        public HomeLoadCoordinator<string, string> Coordinator { get; }

        public CoordinatorFixture()
        {
            Coordinator = new HomeLoadCoordinator<string, string>(
                Context.Capture,
                Load.Invoke,
                new HomeLoadCallbacks<string, string>(
                    OnSuccess: (result, pending) =>
                    {
                        lock (_gate)
                        {
                            Applied.Add(result);
                            AppliedPending.Add(pending);
                        }
                    },
                    OnError: exception =>
                    {
                        lock (_gate)
                        {
                            Errors.Add(exception);
                        }
                    }));
        }

        public PendingHomeNavigationRequest<string> Pending(string navigation) =>
            new(Context.Capture(), navigation);
    }

    [Fact]
    public async Task StaleAlfaSuccessCompletingAfterBetaApplied_DoesNotPublishOrRequestAnotherReload()
    {
        var fx = new CoordinatorFixture();
        var alfaContext = fx.Context.Capture();
        var alfaGeneration = fx.Coordinator.BeginLoad(fx.Pending("nav-alfa"));
        var alfaTask = fx.Coordinator.CurrentTask!;
        Assert.Equal(1, fx.Load.CallCount);

        fx.Context.SwitchTo(2);
        var betaContext = fx.Context.Capture();
        Assert.True(fx.Coordinator.InvalidateForProfileChangeIfContextChanged());
        var betaGeneration = fx.Coordinator.BeginLoad(fx.Pending("nav-beta"));
        var betaTask = fx.Coordinator.CurrentTask!;
        Assert.Equal(2, fx.Load.CallCount);
        Assert.True(betaGeneration > alfaGeneration);
        Assert.True(betaContext.Version > alfaContext.Version);

        try
        {
            fx.Load.Complete(1, "home-beta");
            await betaTask;

            Assert.Equal(["home-beta"], fx.Applied);
            Assert.Single(fx.AppliedPending);
            Assert.Equal("nav-beta", fx.AppliedPending[0]!.Navigation);

            fx.Load.Complete(0, "home-alfa-stale");
            await alfaTask;

            Assert.Equal(["home-beta"], fx.Applied);
            Assert.Single(fx.AppliedPending);
            Assert.Equal("nav-beta", fx.AppliedPending[0]!.Navigation);
            Assert.Empty(fx.Errors);
            Assert.Equal(betaGeneration, fx.Coordinator.CurrentGeneration);
            Assert.Equal(betaContext, fx.Coordinator.CurrentContext);
            Assert.Null(fx.Coordinator.PendingNavigation);
            Assert.False(fx.Coordinator.IsCurrent(alfaGeneration, alfaContext));
            Assert.True(fx.Coordinator.IsCurrent(betaGeneration, betaContext));
            Assert.Equal(2, fx.Load.CallCount);
        }
        finally
        {
            fx.Load.Complete(0, "home-alfa-release");
            fx.Load.Complete(1, "home-beta-release");
        }
    }

    [Fact]
    public async Task StaleAlfaFailureCompletingAfterBetaApplied_ReportsNoErrorAndKeepsBetaState()
    {
        var fx = new CoordinatorFixture();
        fx.Coordinator.BeginLoad(fx.Pending("nav-alfa"));
        var alfaTask = fx.Coordinator.CurrentTask!;

        fx.Context.SwitchTo(2);
        var betaContext = fx.Context.Capture();
        Assert.True(fx.Coordinator.InvalidateForProfileChangeIfContextChanged());
        var betaGeneration = fx.Coordinator.BeginLoad(fx.Pending("nav-beta"));
        var betaTask = fx.Coordinator.CurrentTask!;

        try
        {
            fx.Load.Complete(1, "home-beta");
            await betaTask;

            fx.Load.Fail(0, new InvalidOperationException("stale alfa failure"));
            await alfaTask;

            Assert.Equal(["home-beta"], fx.Applied);
            Assert.Empty(fx.Errors);
            Assert.Equal(betaGeneration, fx.Coordinator.CurrentGeneration);
            Assert.Equal(betaContext, fx.Coordinator.CurrentContext);
            Assert.Null(fx.Coordinator.PendingNavigation);
            Assert.Equal(2, fx.Load.CallCount);
        }
        finally
        {
            fx.Load.Complete(0, "home-alfa-release");
            fx.Load.Complete(1, "home-beta-release");
        }
    }

    [Fact]
    public async Task ProfileRoundTripABackToA_OriginalAlfaGenerationStaysStaleByMonotonicVersion()
    {
        var fx = new CoordinatorFixture();
        var originalAlfa = fx.Context.Capture();
        var originalGeneration = fx.Coordinator.BeginLoad(fx.Pending("nav-alfa-original"));
        var originalTask = fx.Coordinator.CurrentTask!;

        fx.Context.SwitchTo(2);
        var betaContext = fx.Context.Capture();
        Assert.True(fx.Coordinator.InvalidateForProfileChangeIfContextChanged());
        var betaGeneration = fx.Coordinator.BeginLoad(fx.Pending("nav-beta"));
        var betaTask = fx.Coordinator.CurrentTask!;

        fx.Context.SwitchTo(1);
        var newAlfa = fx.Context.Capture();
        Assert.Equal(originalAlfa.ProfileId, newAlfa.ProfileId);
        Assert.NotEqual(originalAlfa, newAlfa);
        Assert.True(newAlfa.Version > originalAlfa.Version);
        Assert.True(fx.Coordinator.InvalidateForProfileChangeIfContextChanged());
        var newGeneration = fx.Coordinator.BeginLoad(fx.Pending("nav-alfa-new"));
        var newTask = fx.Coordinator.CurrentTask!;
        Assert.Equal(3, fx.Load.CallCount);

        try
        {
            fx.Load.Complete(2, "home-alfa-new");
            await newTask;

            fx.Load.Complete(0, "home-alfa-original");
            await originalTask;
            fx.Load.Complete(1, "home-beta");
            await betaTask;

            Assert.Equal(["home-alfa-new"], fx.Applied);
            Assert.Single(fx.AppliedPending);
            Assert.Equal("nav-alfa-new", fx.AppliedPending[0]!.Navigation);
            Assert.Empty(fx.Errors);
            Assert.Equal(newGeneration, fx.Coordinator.CurrentGeneration);
            Assert.Equal(newAlfa, fx.Coordinator.CurrentContext);
            Assert.False(fx.Coordinator.IsCurrent(originalGeneration, originalAlfa));
            Assert.False(fx.Coordinator.IsCurrent(newGeneration, originalAlfa));
            Assert.False(fx.Coordinator.IsCurrent(betaGeneration, betaContext));
            Assert.True(fx.Coordinator.IsCurrent(newGeneration, newAlfa));
            Assert.Null(fx.Coordinator.PendingNavigation);
            Assert.Equal(3, fx.Load.CallCount);
        }
        finally
        {
            fx.Load.Complete(0, "home-alfa-original-release");
            fx.Load.Complete(1, "home-beta-release");
            fx.Load.Complete(2, "home-alfa-new-release");
        }
    }

    private sealed class PendingWriteStore : IVodLibraryStore
    {
        private readonly object _gate = new();
        private readonly HashSet<(long ProfileId, VodKind Kind, string Key)> _favorites = [];
        private readonly List<long> _writeProfileIds = [];
        private TaskCompletionSource? _heldWriteGate;
        private readonly TaskCompletionSource _writeStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _landedWrites;

        public Task WriteStarted => _writeStarted.Task;

        public int LandedWrites
        {
            get { lock (_gate) { return _landedWrites; } }
        }

        public IReadOnlyList<long> WriteProfileIds
        {
            get { lock (_gate) { return _writeProfileIds.ToArray(); } }
        }

        public void HoldNextWrite()
        {
            lock (_gate)
            {
                _heldWriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void ReleaseWrite()
        {
            TaskCompletionSource? gate;
            lock (_gate)
            {
                gate = _heldWriteGate;
                _heldWriteGate = null;
            }

            gate?.TrySetResult();
        }

        public async Task SetFavoriteAsync(
            long profileId, VodKind kind, string itemKey, bool favorite, CancellationToken ct = default)
        {
            TaskCompletionSource? gate;
            lock (_gate)
            {
                _writeProfileIds.Add(profileId);
                gate = _heldWriteGate;
            }

            if (gate is not null)
            {
                _writeStarted.TrySetResult();
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            lock (_gate)
            {
                if (favorite)
                {
                    _favorites.Add((profileId, kind, itemKey));
                }
                else
                {
                    _favorites.Remove((profileId, kind, itemKey));
                }

                _landedWrites++;
            }
        }

        public Task<IReadOnlySet<string>> ListFavoritesAsync(
            long profileId, VodKind kind, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                return Task.FromResult<IReadOnlySet<string>>(
                    _favorites.Where(f => f.ProfileId == profileId && f.Kind == kind)
                        .Select(f => f.Key)
                        .ToHashSet());
            }
        }

        public Task<IReadOnlySet<string>> ListHiddenAsync(long profileId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task SetHiddenAsync(long profileId, string itemKey, bool hidden, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, VodProgress>> ListProgressAsync(long profileId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<VodProgress?> GetProgressAsync(long profileId, string itemKey, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task SaveProgressAsync(VodProgress progress, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task ClearProgressAsync(long profileId, string itemKey, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListHistoryAsync(long profileId, VodKind kind, int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task RecordHistoryAsync(long profileId, VodKind kind, string itemKey, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task RemoveHistoryAsync(long profileId, string itemKey, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task ClearHistoryAsync(long profileId, VodKind kind, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<VodMetadata?> GetMetadataAsync(string itemKey, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, VodMetadata>> ListMetadataAsync(IReadOnlyCollection<string> itemKeys, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task SaveMetadataAsync(VodMetadata metadata, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlySet<string>> ListLockedCategoriesAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task SetCategoryLockedAsync(string category, bool locked, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task SetSettingAsync(string key, string? value, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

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

    private sealed class FavoriteFixture
    {
        public MutableProfileContext Context { get; } = new();

        public PendingWriteStore Store { get; } = new();

        public List<FavoriteToggleResult> Confirmed { get; } = [];

        public string MovieKey { get; }

        public FavoriteToggleWorkflow Workflow { get; }

        public FavoriteFixture()
        {
            var movieKey = new VodKey(1, "s:movie1");
            MovieKey = movieKey.Value;
            var query = new FakeQuery(new VodTitle(movieKey, VodKind.Movie, "Movie", "Drama", "http://x/m.mp4"));
            var library = new VodLibraryService(query, Store);
            Workflow = new FavoriteToggleWorkflow(library, query, Context.Capture, Confirmed.Add);
        }
    }

    [Fact]
    public async Task FavoriteToggle_ProfileChangesWhileWriteIsPending_PersistsToCapturedAlfaOnly()
    {
        var fx = new FavoriteFixture();
        var alfaContext = fx.Context.Capture();
        fx.Store.HoldNextWrite();

        var toggle = fx.Workflow.ToggleAsync(fx.MovieKey, TestContext.Current.CancellationToken);
        await fx.Store.WriteStarted;

        Assert.Equal([1L], fx.Store.WriteProfileIds);

        fx.Context.SwitchTo(2);
        var betaContext = fx.Context.Capture();
        Assert.NotEqual(alfaContext, betaContext);

        try
        {
            fx.Store.ReleaseWrite();
            var result = await toggle;

            Assert.Equal(FavoriteToggleStatus.PersistedStaleContext, result.Status);
            Assert.Equal(alfaContext, result.Context);
            Assert.NotEqual(betaContext, result.Context);
            Assert.Equal([1L], fx.Store.WriteProfileIds);
            Assert.Contains(fx.MovieKey, await fx.Store.ListFavoritesAsync(1, VodKind.Movie, TestContext.Current.CancellationToken));
            Assert.DoesNotContain(fx.MovieKey, await fx.Store.ListFavoritesAsync(2, VodKind.Movie, TestContext.Current.CancellationToken));
            Assert.Empty(fx.Confirmed);
        }
        finally
        {
            fx.Store.ReleaseWrite();
        }
    }

    [Fact]
    public async Task FavoriteToggle_ContextChangeAndCancellationWhileWritePending_ReturnsCancelledWithoutLandingWrite()
    {
        var fx = new FavoriteFixture();
        var alfaContext = fx.Context.Capture();
        fx.Store.HoldNextWrite();
        using var cts = new CancellationTokenSource();

        var toggle = fx.Workflow.ToggleAsync(fx.MovieKey, cts.Token);
        await fx.Store.WriteStarted;
        Assert.Equal([1L], fx.Store.WriteProfileIds);

        fx.Context.SwitchTo(2);

        try
        {
            await cts.CancelAsync();
            var result = await toggle;

            Assert.Equal(FavoriteToggleStatus.Cancelled, result.Status);
            Assert.Equal(alfaContext, result.Context);
            Assert.NotEqual(FavoriteToggleStatus.PersistedStaleContext, result.Status);
            Assert.Equal([1L], fx.Store.WriteProfileIds);
            Assert.Equal(0, fx.Store.LandedWrites);
            Assert.Empty(await fx.Store.ListFavoritesAsync(1, VodKind.Movie, TestContext.Current.CancellationToken));
            Assert.Empty(await fx.Store.ListFavoritesAsync(2, VodKind.Movie, TestContext.Current.CancellationToken));
            Assert.Empty(fx.Confirmed);
        }
        finally
        {
            fx.Store.ReleaseWrite();
        }
    }

    [Fact]
    public async Task ProfileContextApplier_OverlappingReads_LatestBetaAppliesAndStaleAlfaEmitsNoNotification()
    {
        var applier = new ProfileContextApplier();
        var alfaReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new List<ProfileContext>();
        var notifications = new List<ProfileContext>();
        var current = new ProfileContext(1, 0, false);
        var version = 0L;

        void Apply(Profile? profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            version++;
            current = new ProfileContext(profile.Id, version, profile.IsKids);
            applied.Add(current);
            notifications.Add(current);
        }

        var alfaApplication = applier.ApplyAsync(
            async () =>
            {
                await alfaReadGate.Task.ConfigureAwait(false);
                return new Profile(1, "Alfa", false, null);
            },
            Apply);
        Assert.False(alfaApplication.IsCompleted);

        var betaSequence = await applier.ApplyAsync(
            () => Task.FromResult<Profile?>(new Profile(2, "Beta", false, null)),
            Apply);

        Assert.True(betaSequence > 1);
        Assert.True(applier.IsLatest(betaSequence));
        Assert.Equal(new ProfileContext(2, 1, false), current);
        Assert.Equal([new ProfileContext(2, 1, false)], applied);
        Assert.Equal([new ProfileContext(2, 1, false)], notifications);

        try
        {
            alfaReadGate.TrySetResult();
            var alfaSequence = await alfaApplication;

            Assert.Equal(-1, alfaSequence);
            Assert.False(applier.IsLatest(1));
            Assert.True(applier.IsLatest(betaSequence));
            Assert.Equal(new ProfileContext(2, 1, false), current);
            Assert.Equal(1, version);
            Assert.Equal([new ProfileContext(2, 1, false)], applied);
            Assert.Equal([new ProfileContext(2, 1, false)], notifications);
        }
        finally
        {
            alfaReadGate.TrySetResult();
        }
    }
}
