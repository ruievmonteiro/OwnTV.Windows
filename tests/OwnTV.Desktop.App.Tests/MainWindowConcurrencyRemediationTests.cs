using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using OwnTV.Application.Vod;
using OwnTV.Desktop.App.Presentation;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 11B.6C-B C3 tests: deterministic dispatcher affinity/ordering tests for the
/// production <see cref="UiDispatch"/> helper (real WPF Dispatcher on STA threads, explicit
/// TaskCompletionSource/event gates, no sleeps) plus source-contract evidence for the
/// MainWindow.OnProfilesChanged wiring. MainWindow itself is not instantiated (no WPF shell
/// fixture); the source checks are supplementary wiring evidence, not runtime proof.
/// </summary>
public sealed class MainWindowConcurrencyRemediationTests
{
    [Fact]
    public void Post_OnOwningDispatcherThread_ExecutesCallbackInlineExactlyOnce()
    {
        RunSta(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var owningThreadId = Environment.CurrentManagedThreadId;
            var callbackCount = 0;
            var callbackThreadId = 0;
            var callbackObservedImmediately = false;

            UiDispatch.Post(dispatcher, () =>
            {
                callbackCount++;
                callbackThreadId = Environment.CurrentManagedThreadId;
                callbackObservedImmediately = true;
                Assert.True(dispatcher.CheckAccess());
            });

            Assert.True(callbackObservedImmediately, "Inline callback must run before Post returns.");
            Assert.Equal(1, callbackCount);
            Assert.Equal(owningThreadId, callbackThreadId);
        });
    }

    [Fact]
    public async Task Post_FromBackgroundThread_DoesNotBlockCallerAndRunsOnOwningDispatcher()
    {
        var ready = new TaskCompletionSource<(Dispatcher Dispatcher, int ThreadId)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcherExited = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? staFailure = null;

        var staThread = new Thread(() =>
        {
            Dispatcher? dispatcher = null;
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                ready.TrySetResult((dispatcher, Environment.CurrentManagedThreadId));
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

        var (dispatcher, hostThreadId) = await ready.Task;

        var callbackEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var postReturned = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;
        var callbackThreadId = 0;
        var postThreadId = 0;
        Exception? postFailure = null;

        var poster = new Thread(() =>
        {
            try
            {
                postThreadId = Environment.CurrentManagedThreadId;
                UiDispatch.Post(dispatcher, () =>
                {
                    Interlocked.Increment(ref callbackCount);
                    callbackThreadId = Environment.CurrentManagedThreadId;
                    Assert.True(dispatcher.CheckAccess());
                    callbackEntered.TrySetResult();
                    releaseCallback.Task.GetAwaiter().GetResult();
                    callbackFinished.TrySetResult();
                });
                postReturned.TrySetResult();
            }
            catch (Exception ex)
            {
                postFailure = ex;
                postReturned.TrySetException(ex);
                callbackEntered.TrySetException(ex);
                callbackFinished.TrySetException(ex);
            }
        });
        poster.IsBackground = true;
        poster.Start();

        try
        {
            // The callback stays gated, so postReturned completing proves Post did not wait
            // for callback completion (no Dispatcher.Invoke).
            await postReturned.Task;
            Assert.NotEqual(hostThreadId, postThreadId);

            await callbackEntered.Task;
            Assert.Equal(1, Volatile.Read(ref callbackCount));
            Assert.Equal(hostThreadId, callbackThreadId);

            releaseCallback.TrySetResult();
            await callbackFinished.Task;

            Assert.Null(postFailure);
            Assert.Equal(1, Volatile.Read(ref callbackCount));
        }
        finally
        {
            releaseCallback.TrySetResult();
            if (!dispatcher.HasShutdownStarted)
            {
                dispatcher.InvokeShutdown();
            }

            await dispatcherExited.Task;
            staThread.Join();
        }

        if (staFailure is not null)
        {
            ExceptionDispatchInfo.Capture(staFailure).Throw();
        }
    }

    [Fact]
    public async Task Post_FromSingleBackgroundThread_PreservesEnqueueOrderWithoutDuplicates()
    {
        var ready = new TaskCompletionSource<(Dispatcher Dispatcher, int ThreadId)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcherExited = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var pumpGate = new ManualResetEventSlim(false);
        Exception? staFailure = null;

        var staThread = new Thread(() =>
        {
            Dispatcher? dispatcher = null;
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                ready.TrySetResult((dispatcher, Environment.CurrentManagedThreadId));
                pumpGate.Wait();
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

        var (dispatcher, hostThreadId) = await ready.Task;
        var order = new List<string>();
        var callbackThreadIds = new List<int>();
        var bothExecuted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var poster = new Thread(() =>
        {
            try
            {
                UiDispatch.Post(dispatcher, () =>
                {
                    order.Add("first");
                    callbackThreadIds.Add(Environment.CurrentManagedThreadId);
                });
                UiDispatch.Post(dispatcher, () =>
                {
                    order.Add("second");
                    callbackThreadIds.Add(Environment.CurrentManagedThreadId);
                    bothExecuted.TrySetResult();
                });
                posted.TrySetResult();
            }
            catch (Exception ex)
            {
                posted.TrySetException(ex);
                bothExecuted.TrySetException(ex);
            }
        });
        poster.IsBackground = true;
        poster.Start();

        try
        {
            await posted.Task;
            pumpGate.Set();
            await bothExecuted.Task;

            Assert.Equal(["first", "second"], order);
            Assert.Equal(2, callbackThreadIds.Count);
            Assert.All(callbackThreadIds, id => Assert.Equal(hostThreadId, id));
        }
        finally
        {
            pumpGate.Set();
            if (!dispatcher.HasShutdownStarted)
            {
                dispatcher.InvokeShutdown();
            }

            await dispatcherExited.Task;
            staThread.Join();
        }

        if (staFailure is not null)
        {
            ExceptionDispatchInfo.Capture(staFailure).Throw();
        }
    }

    [Fact]
    public async Task Post_WhenDispatcherShutdownStartedOrFinished_ReturnsWithoutExceptionOrCallback()
    {
        var ready = new TaskCompletionSource<(Dispatcher Dispatcher, int ThreadId)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdownFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcherExited = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? staFailure = null;

        var staThread = new Thread(() =>
        {
            Dispatcher? dispatcher = null;
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.ShutdownFinished += (_, _) => shutdownFinished.TrySetResult();
                ready.TrySetResult((dispatcher, Environment.CurrentManagedThreadId));
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                staFailure = ex;
                ready.TrySetException(ex);
                shutdownFinished.TrySetException(ex);
            }
            finally
            {
                dispatcherExited.TrySetResult();
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();

        var (dispatcher, _) = await ready.Task;
        var callbackCount = 0;
        Exception? schedulingFailure = null;

        try
        {
            dispatcher.InvokeShutdown();
            Assert.True(dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished);

            // Scheduling attempt during shutdown must return without throwing.
            UiDispatch.Post(dispatcher, () => Interlocked.Increment(ref callbackCount));

            await shutdownFinished.Task;

            // And a scheduling attempt after shutdown finished must also be a no-op.
            UiDispatch.Post(dispatcher, () => Interlocked.Increment(ref callbackCount));
        }
        catch (Exception ex)
        {
            schedulingFailure = ex;
        }
        finally
        {
            if (!dispatcher.HasShutdownStarted)
            {
                dispatcher.InvokeShutdown();
            }

            await dispatcherExited.Task;
            staThread.Join();
        }

        Assert.Null(schedulingFailure);
        Assert.Null(staFailure);
        Assert.True(dispatcher.HasShutdownFinished);
        Assert.Equal(0, Volatile.Read(ref callbackCount));
    }

    [Fact]
    public void MainWindow_OnProfilesChanged_DispatchesEntireBodyThroughOnUiThread()
    {
        var source = MainWindowSource();
        var onUiThread = ExtractBetween(source, "private void OnUiThread(Action action)", "private void OnProgressChanged");
        Assert.Contains("UiDispatch.Post(Dispatcher, action);", onUiThread);

        var handler = ExtractBetween(source, "private void OnProfilesChanged", "private void SetAvatarInitial");
        var dispatchIndex = handler.IndexOf("OnUiThread(", StringComparison.Ordinal);
        Assert.True(dispatchIndex > 0, "OnProfilesChanged must dispatch through OnUiThread.");

        var beforeDispatch = handler[..dispatchIndex];
        var afterDispatch = handler[dispatchIndex..];
        Assert.Contains("if (_isClosed)", beforeDispatch);
        Assert.DoesNotContain("LoadProfileAsync", beforeDispatch);
        Assert.DoesNotContain("ReloadAsync", beforeDispatch);
        Assert.DoesNotContain("RefreshHomeAsync", beforeDispatch);
        Assert.DoesNotContain("_view", beforeDispatch);
        Assert.Contains("OnUiThread(() =>", afterDispatch);
        Assert.Contains("if (_isClosed)", afterDispatch);

        foreach (var expected in new[]
                 {
                     "_ = LoadProfileAsync();",
                     "_ = ReloadAsync();",
                     "_ = RefreshHomeAsync(CancellationToken.None);",
                     "_ = _moviesView.RefreshAsync();",
                     "_ = _seriesView.RefreshAsync();",
                     "_ = _moreLeafView.RefreshAsync();",
                     "_homeLoadCoordinator.InvalidateForProfileChangeIfContextChanged()",
                     "BeginHomeLoad();"
                 })
        {
            Assert.Contains(expected, handler);
        }
    }

    [Fact]
    public async Task Guard_OutOfOrderCompletion_PublishesOnlyLatestAndDropsStaleFallback()
    {
        var alfa = new ProfileContext(1, 1, false);
        var beta = new ProfileContext(2, 2, false);
        var current = alfa;
        var guard = new ProfileUiLoadGuard();
        var alfaGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new List<string>();
        var fallbackCount = 0;
        var state = "initial";
        Task? alfaTask = null;
        Task? betaTask = null;

        Task Run(TaskCompletionSource<string> gate) => guard.RunAsync(
            () => current,
            (_, _) => gate.Task,
            _ => true,
            result =>
            {
                published.Add(result);
                state = result;
            },
            () =>
            {
                fallbackCount++;
                state = "fallback";
            },
            () => false,
            CancellationToken.None);

        try
        {
            alfaTask = Run(alfaGate);
            current = beta;
            betaTask = Run(betaGate);

            betaGate.SetResult("Beta");
            await betaTask;

            Assert.Equal(["Beta"], published);
            Assert.Equal("Beta", state);
            Assert.Equal(0, fallbackCount);

            alfaGate.SetResult("Alfa");
            await alfaTask;

            Assert.Equal(["Beta"], published);
            Assert.Equal("Beta", state);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            alfaGate.TrySetResult("cleanup");
            betaGate.TrySetResult("cleanup");
            await Task.WhenAll(alfaTask ?? Task.CompletedTask, betaTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public async Task Guard_ProfileRoundTrip_OldGenerationStaysStaleDespiteMatchingProfileId()
    {
        var alfaFirst = new ProfileContext(1, 1, false);
        var beta = new ProfileContext(2, 2, false);
        var alfaSecond = new ProfileContext(1, 3, false);
        var current = alfaFirst;
        var guard = new ProfileUiLoadGuard();
        var oldGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new List<string>();
        var fallbackCount = 0;
        var state = "initial";
        Task? oldTask = null;
        Task? newTask = null;

        Task Run(TaskCompletionSource<string> gate) => guard.RunAsync(
            () => current,
            (_, _) => gate.Task,
            _ => true,
            result =>
            {
                published.Add(result);
                state = result;
            },
            () =>
            {
                fallbackCount++;
                state = "fallback";
            },
            () => false,
            CancellationToken.None);

        try
        {
            oldTask = Run(oldGate);
            current = beta;
            current = alfaSecond;
            newTask = Run(newGate);

            Assert.Equal(alfaFirst.ProfileId, alfaSecond.ProfileId);
            Assert.NotEqual(alfaFirst.Version, alfaSecond.Version);

            newGate.SetResult("Alfa-latest");
            await newTask;

            Assert.Equal(["Alfa-latest"], published);
            Assert.Equal("Alfa-latest", state);

            oldGate.SetResult("Alfa-original");
            await oldTask;

            Assert.Equal(["Alfa-latest"], published);
            Assert.Equal("Alfa-latest", state);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            oldGate.TrySetResult("cleanup");
            newGate.TrySetResult("cleanup");
            await Task.WhenAll(oldTask ?? Task.CompletedTask, newTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public async Task Guard_CurrentFailurePublishesFallbackOnceAndStaleFailurePublishesNothing()
    {
        var alfa = new ProfileContext(1, 1, false);
        var beta = new ProfileContext(2, 2, false);
        var gamma = new ProfileContext(3, 3, false);
        var current = alfa;
        var guard = new ProfileUiLoadGuard();
        var favoriteKeys = new HashSet<string>(StringComparer.Ordinal) { "old-favorite" };
        var avatar = "O";
        var publishCount = 0;
        var fallbackCount = 0;
        var currentFailureGate =
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleFailureGate =
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var currentSuccessGate =
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? currentFailureTask = null;
        Task? staleFailureTask = null;
        Task? currentSuccessTask = null;

        Task Run(TaskCompletionSource<string> gate) => guard.RunAsync(
            () => current,
            (_, _) => gate.Task,
            _ => true,
            result =>
            {
                publishCount++;
                favoriteKeys.Clear();
                favoriteKeys.Add(result);
                avatar = result;
            },
            () =>
            {
                fallbackCount++;
                favoriteKeys.Clear();
                avatar = null;
            },
            () => false,
            CancellationToken.None);

        try
        {
            currentFailureTask = Run(currentFailureGate);
            currentFailureGate.SetException(new InvalidOperationException("current failure"));
            await currentFailureTask;

            Assert.Equal(0, publishCount);
            Assert.Equal(1, fallbackCount);
            Assert.Empty(favoriteKeys);
            Assert.Null(avatar);

            current = beta;
            staleFailureTask = Run(staleFailureGate);
            current = gamma;
            currentSuccessTask = Run(currentSuccessGate);
            currentSuccessGate.SetResult("gamma");
            await currentSuccessTask;

            Assert.Equal(1, publishCount);
            Assert.Equal(["gamma"], favoriteKeys);
            Assert.Equal("gamma", avatar);

            staleFailureGate.SetException(new InvalidOperationException("stale failure"));
            await staleFailureTask;

            Assert.Equal(1, publishCount);
            Assert.Equal(1, fallbackCount);
            Assert.Equal(["gamma"], favoriteKeys);
            Assert.Equal("gamma", avatar);
        }
        finally
        {
            currentFailureGate.TrySetResult("cleanup");
            staleFailureGate.TrySetResult("cleanup");
            currentSuccessGate.TrySetResult("cleanup");
            await Task.WhenAll(
                currentFailureTask ?? Task.CompletedTask,
                staleFailureTask ?? Task.CompletedTask,
                currentSuccessTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public async Task Guard_CancelledTokenOrClosedWindow_PublishesNothing()
    {
        var context = new ProfileContext(1, 1, false);
        var current = context;
        var guard = new ProfileUiLoadGuard();
        var publishCount = 0;
        var fallbackCount = 0;
        var closed = false;
        var cancelledGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        Task? cancelledTask = null;
        Task? closedTask = null;

        Task Run(TaskCompletionSource<string> gate, CancellationToken token) => guard.RunAsync(
            () => current,
            (_, _) => gate.Task,
            _ => true,
            _ => publishCount++,
            () => fallbackCount++,
            () => closed,
            token);

        try
        {
            cancelledTask = Run(cancelledGate, cts.Token);
            cts.Cancel();
            cancelledGate.SetResult("late-after-cancel");
            await cancelledTask;

            Assert.Equal(0, publishCount);
            Assert.Equal(0, fallbackCount);

            closedTask = Run(closedGate, CancellationToken.None);
            closed = true;
            closedGate.SetResult("late-after-close");
            await closedTask;

            Assert.Equal(0, publishCount);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            cancelledGate.TrySetResult("cleanup");
            closedGate.TrySetResult("cleanup");
            await Task.WhenAll(cancelledTask ?? Task.CompletedTask, closedTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public async Task Guard_SameContextOverlap_PublishesOnlyNewerGeneration()
    {
        var context = new ProfileContext(1, 5, false);
        var guard = new ProfileUiLoadGuard();
        var olderGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new List<string>();
        var fallbackCount = 0;
        Task? olderTask = null;
        Task? newerTask = null;

        Task Run(TaskCompletionSource<string> gate) => guard.RunAsync(
            () => context,
            (_, _) => gate.Task,
            _ => true,
            result => published.Add(result),
            () => fallbackCount++,
            () => false,
            CancellationToken.None);

        try
        {
            olderTask = Run(olderGate);
            newerTask = Run(newerGate);

            newerGate.SetResult("newer");
            await newerTask;

            Assert.Equal(["newer"], published);

            olderGate.SetResult("older");
            await olderTask;

            Assert.Equal(["newer"], published);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            olderGate.TrySetResult("cleanup");
            newerGate.TrySetResult("cleanup");
            await Task.WhenAll(olderTask ?? Task.CompletedTask, newerTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public void MainWindow_LoadProfileAsync_UsesGuardedAtomicPublication()
    {
        var source = MainWindowSource();
        Assert.Contains("private readonly ProfileUiLoadGuard _profileUiLoadGuard = new();", source);

        var loader = ExtractBetween(source, "private async Task LoadProfileAsync()", "private void OnProfilesChanged");
        Assert.Contains("_profileUiLoadGuard.RunAsync(", loader);
        Assert.Contains("_services.CaptureProfileContext", loader);
        Assert.Contains("_services.Profiles.CurrentAsync(token)", loader);
        Assert.Contains("_services.ChannelFavorites", loader);
        Assert.Contains(".ListAsync(profile?.Id ?? 1, token)", loader);
        Assert.Contains("profile.Id != context.ProfileId", loader);
        Assert.Contains("profile.IsKids != context.KidsOnly", loader);
        Assert.Contains("PublishProfileUi,", loader);
        Assert.Contains("PublishProfileUiFallback,", loader);
        Assert.Contains("() => _isClosed,", loader);
        Assert.DoesNotContain("_favoriteKeys", loader);
        Assert.DoesNotContain("SetAvatarInitial", loader);

        var publish = ExtractBetween(
            source,
            "private void PublishProfileUi(ProfileUiLoadResult result)",
            "private void PublishProfileUiFallback()");
        Assert.Contains("_favoriteKeys.Clear();", publish);
        Assert.Contains("_favoriteKeys.Add(key);", publish);
        Assert.Contains("SetAvatarInitial(result.AvatarInitial);", publish);

        var fallback = ExtractBetween(
            source,
            "private void PublishProfileUiFallback()",
            "private sealed record ProfileUiLoadResult");
        Assert.Contains("_favoriteKeys.Clear();", fallback);
        Assert.Contains("SetAvatarInitial(null);", fallback);

        var onUiThread = ExtractBetween(source, "private void OnUiThread(Action action)", "private void OnProgressChanged");
        Assert.Contains("UiDispatch.Post(Dispatcher, action);", onUiThread);
        var handler = ExtractBetween(source, "private void OnProfilesChanged", "private void SetAvatarInitial");
        Assert.Contains("OnUiThread(() =>", handler);
        Assert.Contains("if (_isClosed)", handler);
        Assert.Contains("_ = LoadProfileAsync();", handler);
    }

    [Fact]
    public async Task LegacyHomeGuard_SameContextOverlap_PublishesOnlyNewerRefresh()
    {
        var context = new ProfileContext(1, 5, false);
        var guard = new ProfileUiLoadGuard();
        var state = new LegacyHomeState();
        var fallbackCount = 0;
        var olderGate = new TaskCompletionSource<LegacyHomeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerGate = new TaskCompletionSource<LegacyHomeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? olderTask = null;
        Task? newerTask = null;

        Task Run(TaskCompletionSource<LegacyHomeResult> gate) => guard.RunAsync(
            () => context,
            (_, _) => gate.Task,
            _ => true,
            state.Publish,
            () => fallbackCount++,
            () => false,
            CancellationToken.None);

        try
        {
            olderTask = Run(olderGate);
            newerTask = Run(newerGate);

            newerGate.SetResult(new LegacyHomeResult("BetaList", "HeroB", ["fav-b"], ["recent-b"]));
            await newerTask;

            Assert.Equal(1, state.PublishCount);
            Assert.Equal("HeroB", state.HeroTitle);

            olderGate.SetResult(new LegacyHomeResult("AlfaList", "HeroA", ["fav-a"], ["recent-a"]));
            await olderTask;

            Assert.Equal(1, state.PublishCount);
            Assert.Equal("BetaList", state.PlaylistTitle);
            Assert.Equal("HeroB", state.HeroTitle);
            Assert.Equal(["fav-b"], state.FavoriteMovies);
            Assert.Equal(["recent-b"], state.Recent);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            olderGate.TrySetResult(new LegacyHomeResult("cleanup", "cleanup", [], []));
            newerGate.TrySetResult(new LegacyHomeResult("cleanup", "cleanup", [], []));
            await Task.WhenAll(olderTask ?? Task.CompletedTask, newerTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public async Task LegacyHomeGuard_ProfileChange_StaleAlfaNeverOverwritesBeta()
    {
        var alfa = new ProfileContext(1, 1, false);
        var beta = new ProfileContext(2, 2, false);
        var current = alfa;
        var guard = new ProfileUiLoadGuard();
        var state = new LegacyHomeState();
        var fallbackCount = 0;
        var alfaGate = new TaskCompletionSource<LegacyHomeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaGate = new TaskCompletionSource<LegacyHomeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? alfaTask = null;
        Task? betaTask = null;

        Task Run(TaskCompletionSource<LegacyHomeResult> gate) => guard.RunAsync(
            () => current,
            (_, _) => gate.Task,
            _ => true,
            state.Publish,
            () => fallbackCount++,
            () => false,
            CancellationToken.None);

        try
        {
            alfaTask = Run(alfaGate);
            current = beta;
            betaTask = Run(betaGate);

            betaGate.SetResult(new LegacyHomeResult("BetaList", "HeroBeta", ["fav-beta"], ["recent-beta"]));
            await betaTask;

            Assert.Equal(1, state.PublishCount);
            Assert.Equal("HeroBeta", state.HeroTitle);
            Assert.Equal(["fav-beta"], state.FavoriteMovies);
            Assert.Equal(["recent-beta"], state.Recent);

            alfaGate.SetResult(new LegacyHomeResult("AlfaList", "HeroAlfa", ["fav-alfa"], ["recent-alfa"]));
            await alfaTask;

            Assert.Equal(1, state.PublishCount);
            Assert.Equal("BetaList", state.PlaylistTitle);
            Assert.Equal("HeroBeta", state.HeroTitle);
            Assert.Equal(["fav-beta"], state.FavoriteMovies);
            Assert.Equal(["recent-beta"], state.Recent);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            alfaGate.TrySetResult(new LegacyHomeResult("cleanup", "cleanup", [], []));
            betaGate.TrySetResult(new LegacyHomeResult("cleanup", "cleanup", [], []));
            await Task.WhenAll(alfaTask ?? Task.CompletedTask, betaTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public async Task LegacyHomeGuard_CapturedContextParametersNeverChangeMidLoad()
    {
        var alfa = new ProfileContext(1, 1, false);
        var betaKids = new ProfileContext(2, 2, true);
        var current = alfa;
        var guard = new ProfileUiLoadGuard();
        var state = new LegacyHomeState();
        var fallbackCount = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long observedProfileId = -1;
        var observedKidsOnly = true;
        Task? loadTask = null;

        try
        {
            loadTask = guard.RunAsync(
                () => current,
                async (context, _) =>
                {
                    observedProfileId = context.ProfileId;
                    observedKidsOnly = context.KidsOnly;
                    await gate.Task;
                    return new LegacyHomeResult(
                        "List" + context.ProfileId, "Hero" + context.ProfileId, [], []);
                },
                _ => true,
                state.Publish,
                () => fallbackCount++,
                () => false,
                CancellationToken.None);

            current = betaKids;
            gate.SetResult();
            await loadTask;

            Assert.Equal(1, observedProfileId);
            Assert.False(observedKidsOnly);
            Assert.Equal(0, state.PublishCount);
            Assert.Equal("initial", state.HeroTitle);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            gate.TrySetResult();
            await (loadTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public async Task LegacyHomeGuard_CancelledToken_PublishesNothingAndCompletes()
    {
        var context = new ProfileContext(1, 1, false);
        var guard = new ProfileUiLoadGuard();
        var state = new LegacyHomeState();
        var fallbackCount = 0;
        var gate = new TaskCompletionSource<LegacyHomeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        Task? loadTask = null;

        try
        {
            loadTask = guard.RunAsync(
                () => context,
                (_, _) => gate.Task,
                _ => true,
                state.Publish,
                () => fallbackCount++,
                () => false,
                cts.Token);

            cts.Cancel();
            gate.SetResult(new LegacyHomeResult("Late", "LateHero", ["fav"], ["recent"]));
            await loadTask;

            Assert.Equal(0, state.PublishCount);
            Assert.Equal("initial", state.HeroTitle);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            gate.TrySetResult(new LegacyHomeResult("cleanup", "cleanup", [], []));
            await (loadTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public async Task LegacyHomeGuard_ClosedWindow_PublishesNothingAndCompletes()
    {
        var context = new ProfileContext(1, 1, false);
        var guard = new ProfileUiLoadGuard();
        var state = new LegacyHomeState();
        var fallbackCount = 0;
        var closed = false;
        var gate = new TaskCompletionSource<LegacyHomeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? loadTask = null;

        try
        {
            loadTask = guard.RunAsync(
                () => context,
                (_, _) => gate.Task,
                _ => true,
                state.Publish,
                () => fallbackCount++,
                () => closed,
                CancellationToken.None);

            closed = true;
            gate.SetResult(new LegacyHomeResult("Late", "LateHero", ["fav"], ["recent"]));
            await loadTask;

            Assert.Equal(0, state.PublishCount);
            Assert.Equal("initial", state.HeroTitle);
            Assert.Equal(0, fallbackCount);
        }
        finally
        {
            gate.TrySetResult(new LegacyHomeResult("cleanup", "cleanup", [], []));
            await (loadTask ?? Task.CompletedTask);
        }
    }

    [Fact]
    public async Task LegacyHomeGuard_CurrentRefresh_PublishesExactlyOnceWithAllFields()
    {
        var context = new ProfileContext(1, 1, false);
        var guard = new ProfileUiLoadGuard();
        var state = new LegacyHomeState();
        var fallbackCount = 0;

        await guard.RunAsync(
            () => context,
            (_, _) => Task.FromResult(new LegacyHomeResult(
                "ProviderOne", "HeroOne", ["fav-1", "fav-2"], ["recent-1"])),
            _ => true,
            state.Publish,
            () => fallbackCount++,
            () => false,
            CancellationToken.None);

        Assert.Equal(1, state.PublishCount);
        Assert.Equal("ProviderOne", state.PlaylistTitle);
        Assert.Equal("HeroOne", state.HeroTitle);
        Assert.Equal(["fav-1", "fav-2"], state.FavoriteMovies);
        Assert.Equal(["recent-1"], state.Recent);
        Assert.Equal(0, fallbackCount);
    }

    [Fact]
    public void MainWindow_RefreshHomeAsync_UsesDedicatedGuardWithCapturedContext()
    {
        var source = MainWindowSource();
        Assert.Contains("private readonly ProfileUiLoadGuard _profileUiLoadGuard = new();", source);
        Assert.Contains("private readonly ProfileUiLoadGuard _legacyHomeRefreshGuard = new();", source);

        var refresh = ExtractBetween(source, "private async Task RefreshHomeAsync", "private void PublishLegacyHome");
        Assert.Contains("_legacyHomeRefreshGuard.RunAsync(", refresh);
        Assert.Contains("_services.CaptureProfileContext", refresh);
        Assert.Contains(".BuildAsync(context.ProfileId, 8, context.KidsOnly, token)", refresh);
        Assert.Contains(".HomeAsync(context.ProfileId, context.KidsOnly, token)", refresh);
        Assert.Contains("PublishLegacyHome,", refresh);
        Assert.Contains("() => _isClosed,", refresh);
        Assert.Contains("ExceptionDispatchInfo.Capture", refresh);
        Assert.Contains("loadFailure?.Throw()", refresh);
        Assert.Contains("ct.ThrowIfCancellationRequested();", refresh);
        Assert.DoesNotContain("_services.VodLibrary.ProfileId", refresh);
        Assert.DoesNotContain("_services.VodLibrary.KidsOnly", refresh);
        Assert.DoesNotContain("PlaylistPillText.Text =", refresh);
        Assert.DoesNotContain("SportsList.ItemsSource =", refresh);
        Assert.DoesNotContain("RecentList.ItemsSource =", refresh);
        Assert.DoesNotContain("_heroes.Clear()", refresh);
        Assert.DoesNotContain("ShowHero()", refresh);
        Assert.DoesNotContain("ApplyHomeSettings()", refresh);
        Assert.DoesNotContain("SetVodRow(", refresh);

        var publish = ExtractBetween(
            source,
            "private void PublishLegacyHome(LegacyHomeRefreshResult result)",
            "private sealed record LegacyHomeRefreshResult");
        var order = new[]
        {
            "PlaylistPillText.Text = result.PlaylistTitle;",
            "AdaptiveShellHost.PlaylistTitle = result.PlaylistTitle;",
            "SportsList.ItemsSource = result.Sports;",
            "RecentList.ItemsSource = result.KeepWatchingRow;",
            "FavoriteMoviesList, result.VodRows.FavoriteMovies",
            "ContinueMoviesList, result.VodRows.ContinueMovies",
            "_heroes.Clear();",
            "ShowHero();",
            "ApplyHomeSettings();"
        };
        var lastIndex = -1;
        foreach (var marker in order)
        {
            var index = publish.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(index > lastIndex, $"Publication order broken at: {marker}");
            lastIndex = index;
        }

        // Existing callers remain intact: ReloadAsync (with its token), the two
        // fire-and-forget event handlers, and OpenChannelAsync awaiting the refresh.
        Assert.Contains("await RefreshHomeAsync(ct);", source);
        Assert.True(
            source.Split("_ = RefreshHomeAsync(CancellationToken.None);").Length >= 3,
            "Expected fire-and-forget RefreshHomeAsync calls in OnProfilesChanged and OnGeneralSettingsChanged.");
        var openChannel = ExtractBetween(source, "private async Task OpenChannelAsync", "private async Task ShowPlayerAsync");
        Assert.Contains("await RefreshHomeAsync(CancellationToken.None);", openChannel);

        // C1 remains on its own guard instance.
        var loader = ExtractBetween(source, "private async Task LoadProfileAsync()", "private void OnProfilesChanged");
        Assert.Contains("_profileUiLoadGuard.RunAsync(", loader);
    }

    private sealed record LegacyHomeResult(
        string PlaylistTitle,
        string HeroTitle,
        string[] FavoriteMovies,
        string[] Recent);

    private sealed class LegacyHomeState
    {
        public string PlaylistTitle = "initial";
        public string HeroTitle = "initial";
        public string[] FavoriteMovies = [];
        public string[] Recent = [];
        public int PublishCount;

        public void Publish(LegacyHomeResult result)
        {
            PublishCount++;
            PlaylistTitle = result.PlaylistTitle;
            HeroTitle = result.HeroTitle;
            FavoriteMovies = result.FavoriteMovies;
            Recent = result.Recent;
        }
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try
                {
                    var dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
                    if (dispatcher is not null && !dispatcher.HasShutdownFinished)
                    {
                        dispatcher.InvokeShutdown();
                    }
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static string MainWindowSource()
    {
        const string relative = "src/OwnTV.Desktop.App/Views/MainWindow.xaml.cs";
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var directory = new DirectoryInfo(start);
            while (directory is not null)
            {
                var candidate = Path.Combine(directory.FullName, relative);
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }

                directory = directory.Parent;
            }
        }

        throw new FileNotFoundException($"Could not locate {relative} above the test host directory.");
    }

    private static string ExtractBetween(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Marker not found in MainWindow.xaml.cs: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after '{startMarker}': {endMarker}");
        return source[start..end];
    }
}
