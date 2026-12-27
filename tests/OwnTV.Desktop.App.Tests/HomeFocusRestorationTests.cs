using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Views;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 7: focus identification/restoration for hero actions and content cards using real
/// Keyboard.Focus on a shown offscreen Window (STA). Focus is restored only to the same
/// hero action of the same hero, or the same card within the same content section.
/// </summary>
public sealed class HomeFocusRestorationTests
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

    private static HomeContentItem Item(string nativeId, VodKind kind = VodKind.Movie) =>
        new(new VodKey(1, nativeId), "Item " + nativeId, "Sub", null, 0, 0,
            false, "", false, kind, false, null, null);

    private static HomeContentRows Rows(
        IReadOnlyList<HomeContentItem>? kw = null,
        IReadOnlyList<HomeContentItem>? fm = null,
        IReadOnlyList<HomeContentItem>? fs = null,
        IReadOnlyList<HomeContentItem>? cm = null,
        IReadOnlyList<HomeContentItem>? cs = null) =>
        new(
            kw ?? Enumerable.Range(0, 8).Select(i => Item("kw" + i)).ToArray(),
            fm ?? Enumerable.Range(0, 8).Select(i => Item("fm" + i)).ToArray(),
            fs ?? Enumerable.Range(0, 8).Select(i => Item("fs" + i, VodKind.Series)).ToArray(),
            cm ?? Enumerable.Range(0, 8).Select(i => Item("cm" + i)).ToArray(),
            cs ?? Enumerable.Range(0, 8).Select(i => Item("cs" + i, VodKind.Series)).ToArray());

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

    private static void Pump() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
            System.Windows.Threading.DispatcherPriority.Loaded, () => { });

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var descendant in FindVisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static FrameworkElement? FindCard(DependencyObject scope, string keyValue) =>
        FindVisualChildren<FrameworkElement>(scope)
            .FirstOrDefault(fe => fe.Tag is HomeContentItem c && c.ItemKey.Value == keyValue);

    private static ScrollViewer? AncestorViewer(DependencyObject? element, params ScrollViewer[] viewers)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (viewers.Any(v => ReferenceEquals(v, current)))
            {
                return (ScrollViewer)current;
            }
        }

        return null;
    }

    private static void FocusAndAssert(IInputElement element)
    {
        var focused = element switch
        {
            Button button => button.Focus(),
            FrameworkElement fe => fe.Focus(),
            _ => false,
        };
        Pump();
        Assert.True(focused, "element reported it could not take focus");
        Assert.Same(element, Keyboard.FocusedElement);
    }

    // ---- Hero actions ----

    [Fact]
    public void Capture_FocusedHeroPlay_RecordsActionAndHeroKey() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b")], Rows());
        try
        {
            FocusAndAssert(view.HeroPlayButton);

            var captured = view.CaptureNavigationState();

            Assert.True(captured.FocusIsOnHero);
            Assert.Equal(HomeView.HeroActionPlay, captured.FocusedHeroAction);
            Assert.Equal("1:a", captured.FocusedElementVodKey);
            Assert.Equal("1:a", captured.HeroVodKey);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Capture_EachRemainingHeroAction_RecordsItsIdentifier() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b")], Rows());
        try
        {
            var cases = new (Button Button, string Action)[]
            {
                (view.HeroTrailerButton, HomeView.HeroActionTrailer),
                (view.HeroVersionsButton, HomeView.HeroActionVersions),
                (view.HeroDetailsButton, HomeView.HeroActionDetails),
                (view.HeroFavoriteButton, HomeView.HeroActionFavorite),
            };
            foreach (var (button, action) in cases)
            {
                FocusAndAssert(button);
                var captured = view.CaptureNavigationState();
                Assert.Equal(action, captured.FocusedHeroAction);
                Assert.True(captured.FocusIsOnHero);
                Assert.Equal("1:a", captured.FocusedElementVodKey);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Restore_ReturnsFocusToSameHeroAction() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b")], Rows());
        try
        {
            FocusAndAssert(view.HeroTrailerButton);
            var captured = view.CaptureNavigationState();

            view.Heroes = [Hero("b"), Hero("a")]; // reload reorders; a is now index 1
            view.RestoreNavigationState(captured);

            Assert.Same(view.HeroTrailerButton, Keyboard.FocusedElement);
            Assert.Equal("1:a", view.ActiveHero?.ItemKey.Value);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Restore_HeroReordered_PreservesActionAndHeroIdentity() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b"), Hero("c")], Rows());
        try
        {
            view.ActiveHeroIndex = 1; // b
            FocusAndAssert(view.HeroPlayButton);
            var captured = view.CaptureNavigationState();
            Assert.Equal("1:b", captured.FocusedElementVodKey);

            view.Heroes = [Hero("b"), Hero("c"), Hero("a")];
            view.RestoreNavigationState(captured);

            Assert.Same(view.HeroPlayButton, Keyboard.FocusedElement);
            Assert.Equal("1:b", view.ActiveHero?.ItemKey.Value);
            Assert.Equal(0, view.ActiveHeroIndex);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Restore_HeroActionUnavailableAfterReload_NoFocusFallback() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b")], Rows());
        try
        {
            FocusAndAssert(view.HeroPlayButton);
            var captured = view.CaptureNavigationState(); // Play for hero a

            view.Heroes = [Hero("b"), Hero("c")]; // a removed
            FocusAndAssert(view.HeroVersionsButton); // sentinel focus
            view.RestoreNavigationState(captured);

            Assert.Same(view.HeroVersionsButton, Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    // ---- Content cards per section ----

    private static string FirstCardKey(ScrollViewer viewer)
    {
        var card = FindVisualChildren<FrameworkElement>(viewer)
            .First(fe => fe.Tag is HomeContentItem);
        return ((HomeContentItem)card.Tag).ItemKey.Value;
    }

    [Fact]
    public void FocusedCard_KeepWatching_CapturedAndRestoredInSameSection() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows());
        try
        {
            var viewer = view.KeepWatchingScrollViewer;
            var key = FirstCardKey(viewer);
            FocusAndAssert(FindCard(viewer, key)!);

            var captured = view.CaptureNavigationState();
            Assert.Equal(HomeView.ContentSectionKeepWatching, captured.FocusedContentSection);
            Assert.Equal(key, captured.FocusedElementVodKey);

            view.ContentRows = Rows();
            FocusAndAssert(view.HeroPlayButton);
            view.RestoreNavigationState(captured);

            Assert.Same(FindCard(viewer, key), Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    private void SectionTest(
        Func<HomeView, ScrollViewer> viewerOf,
        string expectedSection,
        HomeContentRows initialRows,
        HomeContentRows reloadedRows)
    {
        RunSta(() =>
        {
            var (window, view) = ShowView([Hero("a")], initialRows);
            try
            {
                var viewer = viewerOf(view);
                var key = FirstCardKey(viewer);
                FocusAndAssert(FindCard(viewer, key)!);

                var captured = view.CaptureNavigationState();
                Assert.Equal(expectedSection, captured.FocusedContentSection);
                Assert.Equal(key, captured.FocusedElementVodKey);
                Assert.False(captured.FocusIsOnHero);

                view.ContentRows = reloadedRows;
                Pump();
                FocusAndAssert(view.HeroPlayButton);
                view.RestoreNavigationState(captured);

                Assert.Same(FindCard(viewerOf(view), key), Keyboard.FocusedElement);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void FocusedCard_FavoriteMovies_RestoredInSameSection() =>
        SectionTest(v => v.FavoriteMoviesScrollViewer, HomeView.ContentSectionFavoriteMovies, Rows(), Rows());

    [Fact]
    public void FocusedCard_FavoriteSeries_RestoredInSameSection() =>
        SectionTest(v => v.FavoriteSeriesScrollViewer, HomeView.ContentSectionFavoriteSeries, Rows(), Rows());

    [Fact]
    public void FocusedCard_ContinueMovies_RestoredInSameSection() =>
        SectionTest(v => v.ContinueMoviesScrollViewer, HomeView.ContentSectionContinueMovies, Rows(), Rows());

    [Fact]
    public void FocusedCard_ContinueSeries_RestoredInSameSection() =>
        SectionTest(v => v.ContinueSeriesScrollViewer, HomeView.ContentSectionContinueSeries, Rows(), Rows());

    [Fact]
    public void SameVodKeyInMultipleSections_RestoresOnlyWithinOriginatingSection() => RunSta(() =>
    {
        var sharedKw = Item("shared");
        var sharedFm = Item("shared");
        var (window, view) = ShowView([Hero("a")], Rows(
            kw: [sharedKw, Item("kwx")],
            fm: [Item("fmx"), sharedFm]));
        try
        {
            var fmViewer = view.FavoriteMoviesScrollViewer;
            var fmCard = FindCard(fmViewer, "1:shared");
            Assert.NotNull(fmCard);
            FocusAndAssert(fmCard!);

            var captured = view.CaptureNavigationState();
            Assert.Equal(HomeView.ContentSectionFavoriteMovies, captured.FocusedContentSection);

            // Reload: shared remains in both sections but at different positions.
            view.ContentRows = Rows(
                kw: [Item("kwx"), Item("shared")],
                fm: [Item("shared"), Item("fmx")]);
            Pump();
            FocusAndAssert(view.HeroPlayButton);
            view.RestoreNavigationState(captured);

            var focused = Keyboard.FocusedElement as FrameworkElement;
            Assert.Same(FindCard(fmViewer, "1:shared"), focused);
            Assert.Same(fmViewer, AncestorViewer(focused, view.KeepWatchingScrollViewer, fmViewer));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void SameVodKeyOnlyInOtherSectionAfterReload_NoFocusRedirect() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows(
            fm: [Item("shared"), Item("fmx")], kw: [Item("kwx")]));
        try
        {
            FocusAndAssert(FindCard(view.FavoriteMoviesScrollViewer, "1:shared")!);
            var captured = view.CaptureNavigationState();
            Assert.Equal(HomeView.ContentSectionFavoriteMovies, captured.FocusedContentSection);

            // shared disappears from FavoriteMovies but remains in KeepWatching.
            view.ContentRows = Rows(fm: [Item("fmx")], kw: [Item("kwx"), Item("shared")]);
            Pump();
            FocusAndAssert(view.HeroVersionsButton); // sentinel
            view.RestoreNavigationState(captured);

            Assert.Same(view.HeroVersionsButton, Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void OriginalCardRemovedAfterReload_FocusStaysPut() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows());
        try
        {
            var key = FirstCardKey(view.KeepWatchingScrollViewer);
            FocusAndAssert(FindCard(view.KeepWatchingScrollViewer, key)!);
            var captured = view.CaptureNavigationState();

            view.ContentRows = Rows(kw: Enumerable.Range(100, 8).Select(i => Item("kw" + i)).ToArray());
            Pump();
            FocusAndAssert(view.HeroDetailsButton);
            view.RestoreNavigationState(captured);

            Assert.Same(view.HeroDetailsButton, Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void OriginalSectionCollapsed_FocusNotRestored() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows());
        try
        {
            var key = FirstCardKey(view.FavoriteMoviesScrollViewer);
            FocusAndAssert(FindCard(view.FavoriteMoviesScrollViewer, key)!);
            var captured = view.CaptureNavigationState();

            view.ContentRows = Rows(fm: []);
            Pump();
            Assert.False(view.FavoriteMoviesScrollViewer.IsVisible);
            FocusAndAssert(view.HeroPlayButton);
            view.RestoreNavigationState(captured);

            Assert.Same(view.HeroPlayButton, Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void MouseClick_StillRaisesSelectForCard() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows());
        try
        {
            HomeContentActionEventArgs? received = null;
            view.ContentActionRequested += (_, e) => received = e;

            var card = FindCard(view.KeepWatchingScrollViewer, FirstCardKey(view.KeepWatchingScrollViewer))!;
            card.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                Source = card,
            });

            Assert.NotNull(received);
            Assert.Equal(ContentAction.Select, received!.Action);
            Assert.Equal(((HomeContentItem)card.Tag).ItemKey.Value, received.Item.ItemKey.Value);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void KeyboardActivation_EnterAndSpace_RaiseSelectForFocusedCard() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows());
        try
        {
            var received = new List<HomeContentActionEventArgs>();
            view.ContentActionRequested += (_, e) => received.Add(e);

            var card = FindCard(view.KeepWatchingScrollViewer, FirstCardKey(view.KeepWatchingScrollViewer))!;
            FocusAndAssert(card);

            card.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(view)!, 0, Key.Return)
            {
                RoutedEvent = UIElement.KeyDownEvent,
                Source = card,
            });
            card.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(view)!, 0, Key.Space)
            {
                RoutedEvent = UIElement.KeyDownEvent,
                Source = card,
            });

            Assert.Equal(2, received.Count);
            Assert.All(received, e => Assert.Equal(ContentAction.Select, e.Action));
            Assert.All(received, e => Assert.Equal(((HomeContentItem)card.Tag).ItemKey.Value, e.Item.ItemKey.Value));
        }
        finally { window.Close(); }
    });

    // ---- Deferred guards (generation/profile/window) with real focus ----

    private sealed class CoordinatorHarness(HomeView view)
    {
        public ProfileContext Current { get; set; } = new(1, 0, false);

        public List<TaskCompletionSource<string>> Loads { get; } = [];

        public bool HomeActive { get; set; } = true;

        public HomeLoadCoordinator<HomeNavigationState, string> Coordinator { get; private set; } = null!;

        public CoordinatorHarness Init()
        {
            HomeLoadCoordinator<HomeNavigationState, string>? self = null;
            var coordinator = new HomeLoadCoordinator<HomeNavigationState, string>(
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
                        if (pending is not null)
                        {
                            var gen = pending.Generation;
                            var ctx = pending.Context;
                            view.RestoreNavigationStateAfterLayout(
                                pending.Navigation,
                                canRestore: () => self is not null && self.IsCurrent(gen, ctx) && HomeActive);
                        }
                    }));
            self = coordinator;
            Coordinator = coordinator;
            return this;
        }

        public PendingHomeNavigationRequest<HomeNavigationState> Pending(HomeNavigationState state) =>
            new(Current, state);

        public void CompleteLoad(int index) => Loads[index].TrySetResult("home");
    }

    [Fact]
    public void Deferred_HomeInactive_FocusNotRestored() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b")], Rows());
        try
        {
            FocusAndAssert(view.HeroPlayButton);
            var captured = view.CaptureNavigationState();

            var harness = new CoordinatorHarness(view).Init();
            harness.Coordinator.BeginLoad(harness.Pending(captured));
            var task = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(0);
            task.GetAwaiter().GetResult();

            harness.HomeActive = false;
            FocusAndAssert(view.HeroTrailerButton); // sentinel
            Pump();

            Assert.Same(view.HeroTrailerButton, Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_WindowMinimized_FocusNotRestoredButScrollRestored() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows());
        try
        {
            FocusAndAssert(view.HeroPlayButton);
            var captured = view.CaptureNavigationState() with
            {
                KeepWatchingHorizontalOffset = 80,
            };

            var harness = new CoordinatorHarness(view).Init();
            harness.Coordinator.BeginLoad(harness.Pending(captured));
            var task = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(0);
            task.GetAwaiter().GetResult();

            Assert.True(view.HeroDetailsButton.Focus()); // sentinel without pumping
            window.WindowState = WindowState.Minimized;
            Pump();

            // Restoration target (Play) must not receive focus while minimized.
            // WPF itself clears keyboard focus on minimize, so the correct observable
            // outcome is no focused element at all (and certainly not the Play button).
            Assert.Null(Keyboard.FocusedElement);
            Assert.Equal(
                Math.Clamp(80, 0, view.KeepWatchingScrollViewer.ScrollableWidth),
                view.KeepWatchingScrollViewer.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_ProfileChange_FocusNotRestored() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b")], Rows());
        try
        {
            FocusAndAssert(view.HeroPlayButton);
            var captured = view.CaptureNavigationState();

            var harness = new CoordinatorHarness(view).Init();
            harness.Coordinator.BeginLoad(harness.Pending(captured));
            var task = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(0);
            task.GetAwaiter().GetResult();

            harness.Current = new ProfileContext(2, 1, false);
            harness.Coordinator.InvalidateForProfileChange();
            FocusAndAssert(view.HeroVersionsButton);
            Pump();

            Assert.Same(view.HeroVersionsButton, Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_NewGeneration_FocusNotRestoredForStaleLoad() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a"), Hero("b")], Rows());
        try
        {
            FocusAndAssert(view.HeroPlayButton);
            var captured = view.CaptureNavigationState();

            var harness = new CoordinatorHarness(view).Init();
            harness.Coordinator.BeginLoad(harness.Pending(captured));
            var task1 = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(0);
            task1.GetAwaiter().GetResult();

            harness.Coordinator.BeginLoad(); // newer generation, no pending
            var task2 = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(1);
            task2.GetAwaiter().GetResult();

            FocusAndAssert(view.HeroFavoriteButton); // sentinel
            Pump();

            Assert.Same(view.HeroFavoriteButton, Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Deferred_ValidContext_FocusRestoredToCapturedCard() => RunSta(() =>
    {
        var (window, view) = ShowView([Hero("a")], Rows());
        try
        {
            var key = FirstCardKey(view.ContinueSeriesScrollViewer);
            FocusAndAssert(FindCard(view.ContinueSeriesScrollViewer, key)!);
            var captured = view.CaptureNavigationState();
            Assert.Equal(HomeView.ContentSectionContinueSeries, captured.FocusedContentSection);

            var harness = new CoordinatorHarness(view).Init();
            view.ContentRows = Rows(); // reload replaces card instances
            Pump();
            harness.Coordinator.BeginLoad(harness.Pending(captured));
            var task = harness.Coordinator.CurrentTask!;
            harness.CompleteLoad(0);
            task.GetAwaiter().GetResult();

            // Sentinel without pumping (pumping would execute the deferred restoration).
            Assert.True(view.HeroPlayButton.Focus());
            Pump();

            Assert.Same(FindCard(view.ContinueSeriesScrollViewer, key), Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });
}
