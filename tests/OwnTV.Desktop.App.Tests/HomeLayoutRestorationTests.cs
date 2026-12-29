using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Views;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 6: layout-aware deferred restoration in a real shown Window on an STA thread.
/// Restoration is scheduled at DispatcherPriority.Loaded (with a forced layout pass) and
/// revalidates generation/profile/view/home-active at execution time; focus permission is
/// separate from scroll permission.
/// </summary>
public sealed class HomeLayoutRestorationTests
{
    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
            finally
            {
                try
                {
                    var dispatcher = System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread);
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
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static HomeHeroItem Hero(string nativeId) =>
        new("E", "Title " + nativeId, "M", "S", null, null, null, null,
            false, false, VodKind.Movie, 0, new VodKey(1, nativeId));

    private static HomeContentItem Item(string nativeId, VodKind kind) =>
        new(new VodKey(1, nativeId), "Item " + nativeId, "Sub", null, 0, 0,
            false, "", false, kind, false, null, null);

    private static HomeContentRows Rows(
        int keepWatching = 8, int favoriteMovies = 8, int favoriteSeries = 8,
        int continueMovies = 8, int continueSeries = 8) =>
        new(
            Enumerable.Range(0, keepWatching).Select(i => Item("kw" + i, VodKind.Movie)).ToArray(),
            Enumerable.Range(0, favoriteMovies).Select(i => Item("fm" + i, VodKind.Movie)).ToArray(),
            Enumerable.Range(0, favoriteSeries).Select(i => Item("fs" + i, VodKind.Series)).ToArray(),
            Enumerable.Range(0, continueMovies).Select(i => Item("cm" + i, VodKind.Movie)).ToArray(),
            Enumerable.Range(0, continueSeries).Select(i => Item("cs" + i, VodKind.Series)).ToArray());

    private static HomeNavigationState State(
        double outer = 0, double kw = 0, double fm = 0, double fs = 0, double cm = 0, double cs = 0,
        int heroIndex = 0, string? heroKey = null, string? focusedKey = null, bool focusOnHero = false) =>
        new(outer, kw, fm, fs, cm, cs, heroIndex, focusedKey, focusOnHero, heroKey);

    /// <summary>Shows the view in an offscreen window and pumps the dispatcher past Loaded.</summary>
    private static (Window Window, HomeView View) ShowView(
        IReadOnlyList<HomeHeroItem> heroes, HomeContentRows rows)
    {
        var view = new HomeView { ShowMockChrome = false };
        view.Heroes = heroes;
        view.ContentRows = rows;
        var window = new Window
        {
            Content = view,
            Width = 520,
            Height = 420,
            Left = 10000,
            Top = 10000,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
        };
        window.Show();
        Pump();
        return (window, view);
    }

    private static void Pump()
    {
        // A frame at Loaded priority processes Loaded-and-above queued work (including
        // render/layout items), which is exactly the deferred restoration queue.
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
            System.Windows.Threading.DispatcherPriority.Loaded, () => { });
    }

    private static double Clamped(double captured, double extent) => Math.Clamp(captured, 0, extent);

    [Fact]
    public void Deferred_VerticalOffset_RestoredAfterLayout() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b")], Rows());
        try
        {
            var extent = view.OuterScrollViewer.ScrollableHeight;
            Assert.True(extent > 120, $"expected scrollable outer content, extent={extent}");

            view.RestoreNavigationStateAfterLayout(State(outer: 120));
            Pump();

            Assert.Equal(Clamped(120, extent), view.OuterScrollViewer.VerticalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_HorizontalOffsets_AllFiveRowsRestored() => RunSta(() =>
    {
        // 16 items per row: at the normalized card widths (Step 3B.3) the default
        // 8 posters fit the 520 DIP test window and would not scroll at all.
        var (window, view) = ShowView([Hero("a")], Rows(16, 16, 16, 16, 16));
        try
        {
            var viewers = new[]
            {
                view.KeepWatchingScrollViewer,
                view.FavoriteMoviesScrollViewer,
                view.FavoriteSeriesScrollViewer,
                view.ContinueMoviesScrollViewer,
                view.ContinueSeriesScrollViewer,
            };
            foreach (var viewer in viewers)
            {
                Assert.True(viewer.ScrollableWidth > 200,
                    $"expected scrollable row content, width={viewer.ScrollableWidth}");
            }

            view.RestoreNavigationStateAfterLayout(State(kw: 40, fm: 80, fs: 120, cm: 160, cs: 200));
            Pump();

            Assert.Equal(Clamped(40, viewers[0].ScrollableWidth), viewers[0].HorizontalOffset, 1);
            Assert.Equal(Clamped(80, viewers[1].ScrollableWidth), viewers[1].HorizontalOffset, 1);
            Assert.Equal(Clamped(120, viewers[2].ScrollableWidth), viewers[2].HorizontalOffset, 1);
            Assert.Equal(Clamped(160, viewers[3].ScrollableWidth), viewers[3].HorizontalOffset, 1);
            Assert.Equal(Clamped(200, viewers[4].ScrollableWidth), viewers[4].HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_OffsetsClamped_AfterContentShrinks() => RunSta(() =>
    {
        // 16 -> 8 items: at the normalized card widths (Step 3B.3) the row must
        // stay scrollable after shrinking, which 8 -> 3 no longer does.
        var (window, view) = ShowView([Hero("a")], Rows(16, 16, 16, 16, 16));
        try
        {
            var wideExtent = view.KeepWatchingScrollViewer.ScrollableWidth;
            Assert.True(wideExtent > 300);

            // Reload with fewer items: extent shrinks but row remains scrollable.
            view.ContentRows = Rows(keepWatching: 8, favoriteMovies: 8, favoriteSeries: 8,
                continueMovies: 8, continueSeries: 8);
            Pump();
            view.UpdateLayout();
            var shrunkExtent = view.KeepWatchingScrollViewer.ScrollableWidth;
            Assert.True(shrunkExtent > 0 && shrunkExtent < wideExtent,
                $"expected shrunk extent, wide={wideExtent} shrunk={shrunkExtent}");

            view.RestoreNavigationStateAfterLayout(State(outer: 100000, kw: 100000, fm: 100000));
            Pump();

            Assert.Equal(view.KeepWatchingScrollViewer.ScrollableWidth,
                view.KeepWatchingScrollViewer.HorizontalOffset, 1);
            Assert.Equal(view.OuterScrollViewer.ScrollableHeight,
                view.OuterScrollViewer.VerticalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_EmptyRows_RestoreSafelyAtZero() => RunSta(() =>
    {
        var (window, view) = ShowView([], Rows(0, 0, 0, 0, 0));
        try
        {
            // Outer content (hero area) may still be scrollable; rows are all collapsed.
            var outerExtent = view.OuterScrollViewer.ScrollableHeight;
            view.RestoreNavigationStateAfterLayout(State(outer: 300, kw: 300, fm: 300));
            Pump();

            Assert.Equal(Clamped(300, outerExtent), view.OuterScrollViewer.VerticalOffset, 1);
            Assert.Equal(0, view.KeepWatchingScrollViewer.HorizontalOffset, 1);
            Assert.Equal(0, view.ActiveHeroIndex);
            Assert.Null(view.ActiveHero);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_CollapsedRows_SkippedVisibleRowsRestored() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows(keepWatching: 8, favoriteMovies: 0, favoriteSeries: 8));
        try
        {
            Assert.False(view.FavoriteMoviesScrollViewer.IsVisible);

            view.RestoreNavigationStateAfterLayout(State(kw: 60, fm: 300, fs: 60));
            Pump();

            Assert.Equal(Clamped(60, view.KeepWatchingScrollViewer.ScrollableWidth),
                view.KeepWatchingScrollViewer.HorizontalOffset, 1);
            Assert.Equal(Clamped(60, view.FavoriteSeriesScrollViewer.ScrollableWidth),
                view.FavoriteSeriesScrollViewer.HorizontalOffset, 1);
            Assert.Equal(0, view.FavoriteMoviesScrollViewer.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_FavoriteRowDisappears_NoDelayedRestoreWhenItReturns() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows(favoriteMovies: 8));
        try
        {
            // Favorite row disappears after reload (e.g. unfavorited): collapsed, not restored.
            view.ContentRows = Rows(favoriteMovies: 0);
            Pump();
            Assert.False(view.FavoriteMoviesScrollViewer.IsVisible);

            view.RestoreNavigationStateAfterLayout(State(fm: 300));
            Pump();
            Assert.Equal(0, view.FavoriteMoviesScrollViewer.HorizontalOffset, 1);

            // When it reappears in a later load captured without an offset, normal position.
            view.ContentRows = Rows(favoriteMovies: 8);
            Pump();
            Assert.True(view.FavoriteMoviesScrollViewer.IsVisible);
            Assert.Equal(0, view.FavoriteMoviesScrollViewer.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_HeroRestoration_UsesStep5VodKeyPrecedence() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var c = Hero("c");
        var (window, view) = ShowView([a, b, c], Rows());
        try
        {
            view.RestoreNavigationStateAfterLayout(State(heroIndex: 0, heroKey: c.ItemKey.Value));

            // Not yet executed: scheduling alone must not change selection.
            Assert.Equal(0, view.ActiveHeroIndex);

            Pump();

            Assert.Equal(2, view.ActiveHeroIndex);
            Assert.Equal(c.ItemKey, view.ActiveHero?.ItemKey);
            Assert.Equal(2, view.HeroIndex);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_RepeatedScheduling_OnlyLatestAppliesOnce() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var c = Hero("c");
        var (window, view) = ShowView([a, b, c], Rows());
        try
        {
            var changes = new List<int>();
            view.HeroIndexChanged += (_, e) => changes.Add(e.NewIndex);

            view.RestoreNavigationStateAfterLayout(State(heroIndex: 0, heroKey: c.ItemKey.Value, kw: 150));
            view.RestoreNavigationStateAfterLayout(State(heroIndex: 0, heroKey: b.ItemKey.Value, kw: 0));
            Pump();

            Assert.Equal(b.ItemKey, view.ActiveHero?.ItemKey);
            Assert.Equal(1, view.ActiveHeroIndex);
            Assert.Equal(0, view.KeepWatchingScrollViewer.HorizontalOffset, 1);
            Assert.Equal([1], changes);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_HomeInactive_SkipsAllRestoration() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b"), Hero("c")], Rows());
        try
        {
            var homeActive = true;
            view.RestoreNavigationStateAfterLayout(
                State(heroIndex: 0, heroKey: "1:c", kw: 100),
                canRestore: () => homeActive);
            homeActive = false;
            Pump();

            Assert.Equal(0, view.ActiveHeroIndex);
            Assert.Equal(0, view.KeepWatchingScrollViewer.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_WindowInactiveFocusDenied_ScrollStillRestoredNoFocusSteal() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows());
        try
        {
            var targetKey = Rows().KeepWatching[2].ItemKey.Value;
            view.RestoreNavigationStateAfterLayout(
                State(kw: 80, focusedKey: targetKey, focusOnHero: false),
                canRestoreFocus: () => false);
            Pump();

            // Scroll permission is independent: offset restored...
            Assert.Equal(Clamped(80, view.KeepWatchingScrollViewer.ScrollableWidth),
                view.KeepWatchingScrollViewer.HorizontalOffset, 1);
            // ...but focus was not stolen to the captured card.
            var focused = System.Windows.Input.Keyboard.FocusedElement;
            var focusedKey = (focused as FrameworkElement)?.Tag is HomeContentItem c ? c.ItemKey.Value : null;
            Assert.NotEqual(targetKey, focusedKey);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_ViewInstanceReplaced_StaleViewNotRestored() => RunSta(() =>
    {
        var (window, view1) = ShowView([Hero("a"), Hero("b"), Hero("c")], Rows());
        try
        {
            HomeView current = view1;
            view1.RestoreNavigationStateAfterLayout(
                State(heroIndex: 0, heroKey: "1:c", kw: 100),
                canRestore: () => ReferenceEquals(current, view1));

            var view2 = new HomeView { ShowMockChrome = false };
            view2.Heroes = [Hero("a"), Hero("b"), Hero("c")];
            view2.ContentRows = Rows();
            window.Content = view2;
            current = view2;
            Pump();

            Assert.Equal(0, view1.ActiveHeroIndex);
            Assert.Equal(0, view1.KeepWatchingScrollViewer.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    // ---- Coordinator integration: generation/profile guards around the deferred callback ----

    private sealed class CoordinatorHarness
    {
        public ProfileContext Current { get; set; } = new(1, 0, false);

        public List<TaskCompletionSource<string>> Loads { get; } = [];

        public HomeView? CurrentView { get; set; }

        public bool HomeActive { get; set; } = true;

        public PendingHomeNavigation<HomeNavigationState>? PendingAtSchedule { get; set; }

        public HomeLoadCoordinator<HomeNavigationState, string> Coordinator { get; }

        public CoordinatorHarness(HomeView view)
        {
            CurrentView = view;
            HomeLoadCoordinator<HomeNavigationState, string>? self = null;
            Coordinator = new HomeLoadCoordinator<HomeNavigationState, string>(
                () => Current,
                (ct, generation) =>
                {
                    var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Loads.Add(tcs);
                    return tcs.Task;
                },
                new HomeLoadCallbacks<HomeNavigationState, string>(
                    OnSuccess: (result, pending) =>
                    {
                        PendingAtSchedule = self?.PendingNavigation;
                        if (pending is not null)
                        {
                            var gen = pending.Generation;
                            var ctx = pending.Context;
                            var scheduledView = view;
                            view.RestoreNavigationStateAfterLayout(
                                pending.Navigation,
                                canRestore: () => self is not null &&
                                                  self.IsCurrent(gen, ctx) &&
                                                  ReferenceEquals(CurrentView, scheduledView) &&
                                                  HomeActive);
                        }
                    }));
            self = Coordinator;
        }

        public PendingHomeNavigationRequest<HomeNavigationState> Pending(HomeNavigationState state) =>
            new(Current, state);

        public void CompleteLoad(int index) => Loads[index].TrySetResult("home");
    }

    [Fact]
    public void Coordinator_PendingClearedBeforeCallback_DeferredStillRestores() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b"), Hero("c")], Rows());
        try
        {
            var harness = new CoordinatorHarness(view);
            harness.Coordinator.BeginLoad(harness.Pending(State(heroIndex: 0, heroKey: "1:c", kw: 100)));
            var task = harness.Coordinator.CurrentTask!;

            harness.CompleteLoad(0);
            task.GetAwaiter().GetResult();

            // Coordinator ownership already released, but the locally captured snapshot
            // is scheduled and restores after layout.
            Assert.Null(harness.Coordinator.PendingNavigation);
            Assert.NotNull(harness.PendingAtSchedule);
            Assert.Equal(0, view.ActiveHeroIndex);

            Pump();
            Assert.Equal(2, view.ActiveHeroIndex);
            Assert.True(view.KeepWatchingScrollViewer.HorizontalOffset > 0);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Coordinator_NewGeneration_InvalidatesOlderScheduledCallback() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b"), Hero("c")], Rows());
        try
        {
            var harness = new CoordinatorHarness(view);
            harness.Coordinator.BeginLoad(harness.Pending(State(heroIndex: 0, heroKey: "1:c", kw: 150)));
            var task1 = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(0);
            task1.GetAwaiter().GetResult(); // gen1 restoration scheduled, not yet pumped

            harness.Coordinator.BeginLoad(harness.Pending(State(heroIndex: 0, heroKey: "1:b", kw: 0)));
            var task2 = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(1);
            task2.GetAwaiter().GetResult();

            Pump();

            Assert.Equal("b", view.ActiveHero?.ItemKey.NativeId);
            Assert.Equal(1, view.ActiveHeroIndex);
            Assert.Equal(0, view.KeepWatchingScrollViewer.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Coordinator_ProfileChange_InvalidatesScheduledCallback() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b"), Hero("c")], Rows());
        try
        {
            var harness = new CoordinatorHarness(view);
            harness.Coordinator.BeginLoad(harness.Pending(State(heroIndex: 0, heroKey: "1:c", kw: 150)));
            var task = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(0);
            task.GetAwaiter().GetResult();

            harness.Current = new ProfileContext(2, 1, false);
            harness.Coordinator.InvalidateForProfileChange();
            Pump();

            Assert.Equal(0, view.ActiveHeroIndex);
            Assert.Equal("a", view.ActiveHero?.ItemKey.NativeId);
            Assert.Equal(0, view.KeepWatchingScrollViewer.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Coordinator_ProfileRoundTripABackToA_InvalidatesCallback() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b"), Hero("c")], Rows());
        try
        {
            var harness = new CoordinatorHarness(view);
            harness.Coordinator.BeginLoad(harness.Pending(State(heroIndex: 0, heroKey: "1:c", kw: 150)));
            var task1 = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(0);
            task1.GetAwaiter().GetResult();

            harness.Current = new ProfileContext(2, 1, false);
            harness.Coordinator.InvalidateForProfileChange();
            harness.Current = new ProfileContext(1, 2, false);
            harness.Coordinator.InvalidateForProfileChange();
            harness.Coordinator.BeginLoad(harness.Pending(State(heroIndex: 0, heroKey: "1:b", kw: 0)));
            var task3 = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(1);
            task3.GetAwaiter().GetResult();

            Pump();

            Assert.Equal("b", view.ActiveHero?.ItemKey.NativeId);
            Assert.Equal(0, view.KeepWatchingScrollViewer.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Coordinator_HomeInactiveAtExecution_SkipsRestoration() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b"), Hero("c")], Rows());
        try
        {
            var harness = new CoordinatorHarness(view);
            harness.Coordinator.BeginLoad(harness.Pending(State(heroIndex: 0, heroKey: "1:c", kw: 150)));
            var task = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(0);
            task.GetAwaiter().GetResult();

            harness.HomeActive = false;
            Pump();

            Assert.Equal(0, view.ActiveHeroIndex);
            Assert.Equal(0, view.KeepWatchingScrollViewer.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });
}
