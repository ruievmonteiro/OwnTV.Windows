using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Presentation;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 11B.7B deterministic component tests for shutdown-shaped cancellation:
/// cancellation/disposal of a <see cref="CancellationTokenSource"/> while work is pending,
/// coordinator shutdown during a genuinely started load, guard publication suppression after
/// cancel+dispose, favorite-toggle cancellation after the write has landed, and a dispatcher
/// callback queued before shutdown. Every ordering is forced with
/// <see cref="TaskCompletionSource{T}"/> barriers (RunContinuationsAsynchronously) or explicit
/// started-signals; waits carry a bounded safety timeout only so a regression fails fast instead
/// of hanging the suite. No sleeps, no reflection into MainWindow, no production seams added.
/// Existing guarantees (coordinator shutdown discarding late success/failure, repeated shutdown,
/// guard cancel/close suppression, favorite captured-profile persistence, UiDispatch
/// post-after-shutdown no-op) are covered in HomeLoadCoordinatorTests,
/// MainWindowConcurrencyRemediationTests and ProfileConcurrencyTests and are not duplicated here.
/// </summary>
public sealed class ShutdownSafetyTests
{
    private static readonly TimeSpan SafetyTimeout = TimeSpan.FromSeconds(10);

    // ---- CancellationTokenSource lifetime (actual .NET 10 behavior, probed before asserting) ----

    [Fact]
    public void CapturedToken_AfterCancelAndDispose_RemainsReadableRegisterableAndLinkable()
    {
        var source = new CancellationTokenSource();
        var token = source.Token;
        source.Cancel();
        source.Dispose();

        // Token struct operations do not require a live source.
        Assert.True(token.IsCancellationRequested);
        Assert.True(token.CanBeCanceled);
        Assert.ThrowsAny<OperationCanceledException>(() => token.ThrowIfCancellationRequested());

        // Registering on an already-cancelled token invokes the callback synchronously,
        // even though the source was disposed first.
        var callbackInvoked = false;
        using (token.Register(() => callbackInvoked = true))
        {
            Assert.True(callbackInvoked, "Cancelled token must invoke Register callbacks before Register returns.");
        }

        // Linking from the captured token propagates the cancelled state.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        Assert.True(linked.Token.IsCancellationRequested);
    }

    [Fact]
    public void CapturedToken_AfterDisposeWithoutCancel_RemainsUncancelledAndLinkable()
    {
        var source = new CancellationTokenSource();
        var token = source.Token;
        var registration = token.Register(() => { });
        source.Dispose();

        Assert.False(token.IsCancellationRequested);
        token.ThrowIfCancellationRequested();

        var callbackInvoked = false;
        using (token.Register(() => callbackInvoked = true))
        {
            Assert.False(callbackInvoked, "Uncancelled token must not invoke Register callbacks.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        Assert.False(linked.Token.IsCancellationRequested);

        // Disposing a registration after its source is gone is a safe no-op.
        registration.Dispose();
    }

    [Fact]
    public void SourceMembers_AfterDispose_TokenAndCancelThrowButPropertyAndTokenRemainUsable()
    {
        var source = new CancellationTokenSource();
        var token = source.Token;
        source.Cancel();
        source.Dispose();

        // Source members (other than the token struct itself) after disposal.
        Assert.Throws<ObjectDisposedException>(() => _ = source.Token);
        Assert.Throws<ObjectDisposedException>(() => source.Cancel());
        Assert.True(source.IsCancellationRequested);

        // The captured token still reports the cancelled state, and disposal is idempotent.
        Assert.True(token.IsCancellationRequested);
        source.Dispose();
    }

    // ---- HomeLoadCoordinator: shutdown while a genuinely started load is pending ----

    private sealed class MutableContext(ProfileContext initial)
    {
        private readonly object _gate = new();
        private ProfileContext _current = initial;

        public ProfileContext Capture()
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    [Fact]
    public async Task ShutdownWhileLoadPending_LoadStartedBeforeShutdown_TokenCancelledAndLateSuccessDiscarded()
    {
        var context = new ProfileContext(1, 1, false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedToken = default(CancellationToken);
        var applied = new List<string>();
        var errors = new List<Exception>();
        var startedCount = 0;

        var coordinator = new HomeLoadCoordinator<string, string>(
            () => context,
            async (ct, _) =>
            {
                capturedToken = ct;
                started.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            },
            new HomeLoadCallbacks<string, string>(
                OnStarted: () => startedCount++,
                OnSuccess: (result, _) => applied.Add(result),
                OnError: errors.Add));

        try
        {
            coordinator.BeginLoad(new PendingHomeNavigationRequest<string>(context, "nav-a"));
            var task = coordinator.CurrentTask!;

            await started.Task.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            Assert.False(task.IsCompleted, "Load must still be pending at the release barrier before shutdown.");

            coordinator.Shutdown();

            Assert.True(coordinator.IsShutdown);
            Assert.True(capturedToken.IsCancellationRequested,
                "Shutdown must cancel the token handed to the pending load (readable even though the source is disposed).");
            Assert.Null(coordinator.PendingNavigation);

            release.TrySetResult("late-success");
            await task.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(1, startedCount);
            Assert.Empty(applied);
            Assert.Empty(errors);
        }
        finally
        {
            release.TrySetResult("cleanup");
            coordinator.Shutdown();
        }
    }

    [Fact]
    public async Task ShutdownWhileLoadPending_LoadHonoursCancellation_CompletesSilentlyAndStaysTerminal()
    {
        var context = new ProfileContext(1, 1, false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new List<string>();
        var errors = new List<Exception>();
        var loadCalls = 0;

        var coordinator = new HomeLoadCoordinator<string, string>(
            () => context,
            (ct, _) =>
            {
                loadCalls++;
                ct.Register(() => loadTcs.TrySetCanceled(ct));
                started.TrySetResult();
                return loadTcs.Task;
            },
            new HomeLoadCallbacks<string, string>(
                OnSuccess: (result, _) => applied.Add(result),
                OnError: errors.Add));

        try
        {
            var generation = coordinator.BeginLoad();
            var task = coordinator.CurrentTask!;

            await started.Task.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            Assert.False(task.IsCompleted, "Load must still be pending at shutdown.");

            coordinator.Shutdown();

            // The coordinator absorbs the load's OperationCanceledException: its task
            // completes normally (not faulted, not cancelled) with no callbacks.
            await task.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            Assert.Equal(TaskStatus.RanToCompletion, task.Status);
            Assert.Empty(applied);
            Assert.Empty(errors);

            // Terminal and idempotent: repeated shutdown and further BeginLoad start nothing.
            coordinator.Shutdown();
            Assert.Equal(generation + 1, coordinator.CurrentGeneration);
            Assert.Equal(generation + 1, coordinator.BeginLoad());
            Assert.Equal(1, loadCalls);
        }
        finally
        {
            loadTcs.TrySetCanceled(TestContext.Current.CancellationToken);
            coordinator.Shutdown();
        }
    }

    // ---- ProfileUiLoadGuard: cancel+dispose while pending (mirrors MainWindow.OnClosed order) ----

    [Fact]
    public async Task Guard_SourceCancelledAndDisposedWhilePending_LateSuccessPublishesNothing()
    {
        var context = new ProfileContext(1, 1, false);
        var guard = new ProfileUiLoadGuard();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishCount = 0;
        var fallbackCount = 0;
        var source = new CancellationTokenSource();
        var token = source.Token;
        Task? runTask = null;

        try
        {
            runTask = guard.RunAsync(
                () => context,
                (_, _) => gate.Task,
                _ => true,
                _ => publishCount++,
                () => fallbackCount++,
                () => false,
                token);

            // Same order as MainWindow.OnClosed: Cancel() immediately followed by Dispose().
            source.Cancel();
            source.Dispose();

            gate.TrySetResult("late-after-cancel-dispose");
            await runTask.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(0, publishCount);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            gate.TrySetResult("cleanup");
            if (runTask is not null)
            {
                await runTask.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task Guard_LoadThrowsCancellationAfterSourceDisposed_SuppressedSilently()
    {
        var context = new ProfileContext(1, 1, false);
        var guard = new ProfileUiLoadGuard();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishCount = 0;
        var fallbackCount = 0;
        var source = new CancellationTokenSource();
        var token = source.Token;
        Task? runTask = null;

        try
        {
            runTask = guard.RunAsync(
                () => context,
                (_, _) => gate.Task,
                _ => true,
                _ => publishCount++,
                () => fallbackCount++,
                () => false,
                token);

            source.Cancel();
            source.Dispose();

            gate.TrySetException(new OperationCanceledException(token));
            await runTask.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(0, publishCount);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            gate.TrySetResult("cleanup");
            if (runTask is not null)
            {
                await runTask.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task Guard_LoadFailsAfterWindowClosed_PublishesNoFallback()
    {
        var context = new ProfileContext(1, 1, false);
        var guard = new ProfileUiLoadGuard();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishCount = 0;
        var fallbackCount = 0;
        var closed = false;
        Task? runTask = null;

        try
        {
            runTask = guard.RunAsync(
                () => context,
                (_, _) => gate.Task,
                _ => true,
                _ => publishCount++,
                () => fallbackCount++,
                () => closed,
                CancellationToken.None);

            closed = true;
            gate.TrySetException(new InvalidOperationException("late failure after close"));
            await runTask.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(0, publishCount);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            gate.TrySetResult("cleanup");
            if (runTask is not null)
            {
                await runTask.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            }
        }
    }

    // ---- FavoriteToggleWorkflow: cancellation after the write has landed ----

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

    /// <summary>
    /// Store whose favorites land synchronously in <see cref="SetFavoriteAsync"/> and whose
    /// confirmation read (the second <see cref="ListFavoritesAsync"/> call) is held at a barrier.
    /// With <c>honourCancellation</c> the confirmation await observes the workflow token; without
    /// it the confirmation completes when released, like a read that finishes despite cancellation.
    /// </summary>
    private sealed class GatedConfirmationStore(bool honourCancellation) : IVodLibraryStore
    {
        private readonly object _gate = new();
        private readonly HashSet<(long ProfileId, VodKind Kind, string Key)> _favorites = [];
        private readonly List<long> _writeProfileIds = [];
        private int _listCalls;
        private readonly TaskCompletionSource _confirmationStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _confirmationGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ConfirmationStarted => _confirmationStarted.Task;

        public IReadOnlyList<long> WriteProfileIds
        {
            get { lock (_gate) { return _writeProfileIds.ToArray(); } }
        }

        public void ReleaseConfirmation() => _confirmationGate.TrySetResult();

        public bool HasFavorite(long profileId, string key)
        {
            lock (_gate)
            {
                return _favorites.Contains((profileId, VodKind.Movie, key));
            }
        }

        public async Task<IReadOnlySet<string>> ListFavoritesAsync(
            long profileId, VodKind kind, CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _listCalls);
            if (call > 1)
            {
                _confirmationStarted.TrySetResult();
                if (honourCancellation)
                {
                    await _confirmationGate.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await _confirmationGate.Task.ConfigureAwait(false);
                }
            }

            lock (_gate)
            {
                return _favorites.Where(f => f.ProfileId == profileId && f.Kind == kind)
                    .Select(f => f.Key)
                    .ToHashSet();
            }
        }

        public Task SetFavoriteAsync(
            long profileId, VodKind kind, string itemKey, bool favorite, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _writeProfileIds.Add(profileId);
                if (favorite)
                {
                    _favorites.Add((profileId, kind, itemKey));
                }
                else
                {
                    _favorites.Remove((profileId, kind, itemKey));
                }
            }

            return Task.CompletedTask;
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

    private sealed class FavoriteFixture
    {
        public GatedConfirmationStore Store { get; }

        public List<FavoriteToggleResult> Confirmed { get; } = [];

        public string MovieKey { get; } = new VodKey(1, "s:movie1").Value;

        public FavoriteToggleWorkflow Workflow { get; }

        public FavoriteFixture(bool honourCancellation)
        {
            Store = new GatedConfirmationStore(honourCancellation);
            var movieKey = new VodKey(1, "s:movie1");
            var query = new FakeQuery(new VodTitle(movieKey, VodKind.Movie, "Movie", "Drama", "http://x/m.mp4"));
            var library = new VodLibraryService(query, Store);
            Workflow = new FavoriteToggleWorkflow(
                library, query, () => new ProfileContext(1, 0, false), Confirmed.Add);
        }
    }

    [Fact]
    public async Task Favorite_CancelAfterWriteLanded_ConfirmationHonouringTokenCancelsButCapturedWriteRemains()
    {
        var fx = new FavoriteFixture(honourCancellation: true);
        using var cts = new CancellationTokenSource();
        Task<FavoriteToggleResult>? toggle = null;

        try
        {
            toggle = fx.Workflow.ToggleAsync(fx.MovieKey, cts.Token);
            await fx.Store.ConfirmationStarted.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);

            // The write has already landed (synchronously in the store) on profile 1;
            // only the confirmation read is still pending.
            Assert.Equal([1L], fx.Store.WriteProfileIds);
            Assert.True(fx.Store.HasFavorite(1, fx.MovieKey));

            await cts.CancelAsync();
            var result = await toggle.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(FavoriteToggleStatus.Cancelled, result.Status);
            Assert.Empty(fx.Confirmed);
            // Landed write is neither redirected nor rolled back by the workflow;
            // it stays on the captured profile and never appears on profile 2.
            Assert.Equal([1L], fx.Store.WriteProfileIds);
            Assert.True(fx.Store.HasFavorite(1, fx.MovieKey));
            Assert.False(fx.Store.HasFavorite(2, fx.MovieKey));
        }
        finally
        {
            fx.Store.ReleaseConfirmation();
            if (toggle is not null)
            {
                await toggle.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task Favorite_CancelAfterWriteLanded_ConfirmationCompletes_ConfirmedWriteReportedSucceededOnce()
    {
        var fx = new FavoriteFixture(honourCancellation: false);
        using var cts = new CancellationTokenSource();
        Task<FavoriteToggleResult>? toggle = null;

        try
        {
            toggle = fx.Workflow.ToggleAsync(fx.MovieKey, cts.Token);
            await fx.Store.ConfirmationStarted.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            Assert.True(fx.Store.HasFavorite(1, fx.MovieKey));

            // Cancellation arrives after landing but before confirmation completes.
            // A confirmation read that still completes must not downgrade the landed
            // write to Cancelled/Failed: the workflow reports the confirmed outcome.
            await cts.CancelAsync();
            fx.Store.ReleaseConfirmation();

            var result = await toggle.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(FavoriteToggleStatus.Succeeded, result.Status);
            var confirmed = Assert.Single(fx.Confirmed);
            Assert.Equal(FavoriteToggleStatus.Succeeded, confirmed.Status);
            Assert.Equal(1, confirmed.Context.ProfileId);
            Assert.Equal([1L], fx.Store.WriteProfileIds);
            Assert.True(fx.Store.HasFavorite(1, fx.MovieKey));
            Assert.False(fx.Store.HasFavorite(2, fx.MovieKey));
        }
        finally
        {
            fx.Store.ReleaseConfirmation();
            if (toggle is not null)
            {
                await toggle.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            }
        }
    }

    // ---- Dispatcher: callback queued before shutdown must not execute (UiDispatch) ----

    [Fact]
    public async Task UiDispatch_QueuedBeforeShutdown_NeverExecutesAfterShutdownInitiated()
    {
        var ready = new TaskCompletionSource<Dispatcher>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcherExited = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var blockerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? staFailure = null;

        var staThread = new Thread(() =>
        {
            Dispatcher? dispatcher = null;
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                ready.TrySetResult(dispatcher);
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                staFailure = ex;
                ready.TrySetException(ex);
            }
            finally
            {
                dispatcherExited.TrySetResult();
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();

        var dispatcher = await ready.Task.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
        var queuedCount = 0;

        try
        {
            // Occupy the dispatcher with a gated callback so the next post is queued
            // (still before shutdown) behind it.
            UiDispatch.Post(dispatcher, () =>
            {
                blockerEntered.TrySetResult();
                releaseBlocker.Task.GetAwaiter().GetResult();
                // Shutdown is initiated on the owning thread, from inside the occupying
                // callback, while the next callback is still queued behind it. (Calling
                // InvokeShutdown from this thread while the STA thread is occupied would
                // deadlock: shutdown cannot progress until the occupying callback returns.)
                dispatcher.InvokeShutdown();
            });
            await blockerEntered.Task.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);

            UiDispatch.Post(dispatcher, () => Interlocked.Increment(ref queuedCount));
            Assert.Equal(0, Volatile.Read(ref queuedCount));

            // Release the occupying callback; it initiates shutdown before returning,
            // so the queued callback must be dropped, not run.
            releaseBlocker.TrySetResult();

            await dispatcherExited.Task.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
        }
        finally
        {
            releaseBlocker.TrySetResult();
            if (!dispatcher.HasShutdownStarted)
            {
                dispatcher.InvokeShutdown();
            }

            await dispatcherExited.Task.WaitAsync(SafetyTimeout, TestContext.Current.CancellationToken);
            staThread.Join();
        }

        Assert.Null(staFailure);
        Assert.True(dispatcher.HasShutdownFinished);
        Assert.Equal(0, Volatile.Read(ref queuedCount));
    }
}
