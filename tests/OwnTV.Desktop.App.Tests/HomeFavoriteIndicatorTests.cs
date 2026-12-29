using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Views;
using Path = System.Windows.Shapes.Path;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 8: OFF outline indicator in the three content-card templates, validated against the
/// rendered HomeView tree (real bindings): filled and outline are mutually exclusive and
/// follow the bound Favorite state in every section.
/// </summary>
public sealed class HomeFavoriteIndicatorTests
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

    private static HomeHeroItem Hero(bool favorite) =>
        new("E", "Hero", "M", "S", null, null, null, null,
            false, favorite, VodKind.Movie, 0, new VodKey(1, "hero"));

    private static HomeContentItem Item(string nativeId, bool favorite, VodKind kind = VodKind.Movie, bool rated = false) =>
        new(new VodKey(1, nativeId), "Item " + nativeId, "Sub", null, 0, 0,
            rated, rated ? "★ 8.5" : "", favorite, kind, false, null, null);

    private static HomeContentRows Rows() =>
        new(
            [Item("kw-fav", true), Item("kw-not", false)],
            [Item("fm-fav", true), Item("fm-not", false)],
            [Item("fs-not", false, VodKind.Series), Item("fs-fav", true, VodKind.Series)],
            [Item("cm-not", false), Item("cm-fav", true)],
            [Item("cs-not", false, VodKind.Series), Item("cs-fav", true, VodKind.Series)]);

    private static (Window Window, HomeView View) ShowView(bool heroFavorite)
    {
        var view = new HomeView { ShowMockChrome = false };
        view.Heroes = [Hero(heroFavorite)];
        view.ContentRows = Rows();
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

    private static FrameworkElement Card(DependencyObject scope, string nativeId) =>
        FindVisualChildren<FrameworkElement>(scope)
            .First(fe => fe.Tag is HomeContentItem c && c.ItemKey.NativeId == nativeId);

    /// <summary>Asserts exactly one filled and one outline path, visibility following Favorite.</summary>
    private static void AssertIndicator(FrameworkElement card, bool favorite, string context)
    {
        var paths = FindVisualChildren<Path>(card).ToArray();
        var filled = Assert.Single(paths, p => ReferenceEquals(p.Data, OwnTVIcons.FavoriteFilled));
        var outline = Assert.Single(paths, p => ReferenceEquals(p.Data, OwnTVIcons.FavoriteOutline));

        Assert.Equal(favorite ? Visibility.Visible : Visibility.Collapsed, filled.Visibility);
        Assert.Equal(favorite ? Visibility.Collapsed : Visibility.Visible, outline.Visibility);
        Assert.NotEqual(filled.Visibility, outline.Visibility);

        // Outline presentation mirrors the Hero reference presentation.
        Assert.Equal(16, outline.Width);
        Assert.Equal(16, outline.Height);
        Assert.Equal(1.8, outline.StrokeThickness);
        Assert.Equal(Brushes.Transparent, outline.Fill);
        Assert.Equal(HorizontalAlignment.Right, outline.HorizontalAlignment);
        Assert.Equal(filled.Margin, outline.Margin);
        Assert.Equal(filled.HorizontalAlignment, outline.HorizontalAlignment);

        _ = context;
    }

    [Fact]
    public void KeepWatchingStillTemplate_FilledAndOutlineFollowFavoriteState() => RunSta(() =>
    {
        var (window, view) = ShowView(heroFavorite: false);
        try
        {
            AssertIndicator(Card(view.KeepWatchingScrollViewer, "kw-fav"), favorite: true, "kw-fav");
            AssertIndicator(Card(view.KeepWatchingScrollViewer, "kw-not"), favorite: false, "kw-not");
        }
        finally { window.Close(); }
    });

    [Fact]
    public void FavoritePosterTemplate_FollowsBoundStateNotSection() => RunSta(() =>
    {
        var (window, view) = ShowView(heroFavorite: false);
        try
        {
            // FavoriteMovies section (FavoritePosterTemplate).
            AssertIndicator(Card(view.FavoriteMoviesScrollViewer, "fm-fav"), favorite: true, "fm-fav");
            AssertIndicator(Card(view.FavoriteMoviesScrollViewer, "fm-not"), favorite: false, "fm-not");

            // FavoriteSeries section uses the same template; bound state decides, not the section.
            AssertIndicator(Card(view.FavoriteSeriesScrollViewer, "fs-not"), favorite: false, "fs-not");
            AssertIndicator(Card(view.FavoriteSeriesScrollViewer, "fs-fav"), favorite: true, "fs-fav");
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ContinuePosterTemplate_FilledAndOutlineFollowFavoriteState() => RunSta(() =>
    {
        var (window, view) = ShowView(heroFavorite: false);
        try
        {
            AssertIndicator(Card(view.ContinueMoviesScrollViewer, "cm-not"), favorite: false, "cm-not");
            AssertIndicator(Card(view.ContinueMoviesScrollViewer, "cm-fav"), favorite: true, "cm-fav");
            AssertIndicator(Card(view.ContinueSeriesScrollViewer, "cs-not"), favorite: false, "cs-not");
            AssertIndicator(Card(view.ContinueSeriesScrollViewer, "cs-fav"), favorite: true, "cs-fav");
        }
        finally { window.Close(); }
    });

    [Fact]
    public void HeroIndicator_UnchangedByStep8() => RunSta(() =>
    {
        var (window, view) = ShowView(heroFavorite: false);
        try
        {
            var paths = FindVisualChildren<Path>(view.HeroFavoriteButton).ToArray();
            var filled = Assert.Single(paths, p => ReferenceEquals(p.Data, OwnTVIcons.FavoriteFilled));
            var outline = Assert.Single(paths, p => ReferenceEquals(p.Data, OwnTVIcons.FavoriteOutline));
            Assert.Equal(Visibility.Collapsed, filled.Visibility);
            Assert.Equal(Visibility.Visible, outline.Visibility);

            view.Heroes = [Hero(true)];
            Pump();
            Assert.Equal(Visibility.Visible, filled.Visibility);
            Assert.Equal(Visibility.Collapsed, outline.Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void CardInteractions_Unchanged_MouseClickAndKeyboardActivation() => RunSta(() =>
    {
        var (window, view) = ShowView(heroFavorite: false);
        try
        {
            var received = new List<HomeContentActionEventArgs>();
            view.ContentActionRequested += (_, e) => received.Add(e);

            var card = Card(view.ContinueMoviesScrollViewer, "cm-not");
            card.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                Source = card,
            });
            Assert.Single(received);
            Assert.Equal("cm-not", received[0].Item.ItemKey.NativeId);

            Assert.True(card.Focus());
            Assert.Same(card, Keyboard.FocusedElement);
            card.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(view)!, 0, Key.Return)
            {
                RoutedEvent = UIElement.KeyDownEvent,
                Source = card,
            });
            Assert.Equal(2, received.Count);
            Assert.All(received, e => Assert.Equal(ContentAction.Select, e.Action));
        }
        finally { window.Close(); }
    });

    // 24h TASK3: desktop contextual menu on content cards (equivalent of the Android
    // card long-press menu). The adaptive MainWindow host already handles Play and
    // FavoriteToggle; the menu raises them through the same ContentActionRequested
    // seam as click/Enter (Select). The menu DataContext is the card item, inherited
    // from the PlacementTarget when the menu opens.
    // Step 3B.7: at the normalized real-mode poster width (62.4 DIP) the rating chip
    // and the favorite mark overlap (verified in the real-home capture). Android
    // omits the right mark when chip + mark would touch (StageMedia Layout rule);
    // at mock width (104 DIP) both fit and the indicator stays.
    [Fact]
    public void RatedPoster_FavoriteIndicatorHiddenAtRealWidthShownAtMockWidth() => RunSta(() =>
    {
        var (window, view) = ShowView(heroFavorite: false);
        try
        {
            view.ContentRows = new HomeContentRows(
                [],
                [Item("fm-rated", true, rated: true)],
                [], [], []);
            Pump();

            var card = Card(view.FavoriteMoviesScrollViewer, "fm-rated");
            var paths = FindVisualChildren<Path>(card).ToArray();
            var filled = Assert.Single(paths, p => ReferenceEquals(p.Data, OwnTVIcons.FavoriteFilled));
            var outline = Assert.Single(paths, p => ReferenceEquals(p.Data, OwnTVIcons.FavoriteOutline));

            // Real mode (ShowMockChrome=false): poster 62.4 DIP, chip + mark collide.
            Assert.Equal(Visibility.Collapsed, filled.Visibility);
            Assert.Equal(Visibility.Collapsed, outline.Visibility);

            // Mock mode: poster 104 DIP, both fit.
            view.ShowMockChrome = true;
            Pump();

            Assert.Equal(Visibility.Visible, filled.Visibility);
            Assert.Equal(Visibility.Collapsed, outline.Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void CardContextMenu_RaisesPlayFavoriteToggleAndSelect() => RunSta(() =>
    {
        var (window, view) = ShowView(heroFavorite: false);
        try
        {
            var received = new List<HomeContentActionEventArgs>();
            view.ContentActionRequested += (_, e) => received.Add(e);

            // Every card template (still, favorite poster, continue poster) carries the menu.
            Assert.NotNull(Card(view.KeepWatchingScrollViewer, "kw-fav").ContextMenu);
            Assert.NotNull(Card(view.FavoriteMoviesScrollViewer, "fm-fav").ContextMenu);

            var card = Card(view.ContinueMoviesScrollViewer, "cm-not");
            var menu = Assert.IsType<System.Windows.Controls.ContextMenu>(card.ContextMenu);
            var items = menu.Items.OfType<System.Windows.Controls.MenuItem>().ToArray();
            Assert.Equal(3, items.Length);
            menu.DataContext = card.DataContext;

            foreach (var (item, action) in new[]
            {
                (items[0], ContentAction.Play),
                (items[1], ContentAction.FavoriteToggle),
                (items[2], ContentAction.Select),
            })
            {
                received.Clear();
                item.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                var raised = Assert.Single(received);
                Assert.Equal(action, raised.Action);
                Assert.Equal("cm-not", raised.Item.ItemKey.NativeId);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void CardContextMenu_FavoriteHeaderFollowsFavoriteState() => RunSta(() =>
    {
        var (window, view) = ShowView(heroFavorite: false);
        try
        {
            System.Windows.Controls.MenuItem FavoriteItem(FrameworkElement card)
            {
                var menu = Assert.IsType<System.Windows.Controls.ContextMenu>(card.ContextMenu);
                menu.DataContext = card.DataContext;
                return menu.Items.OfType<System.Windows.Controls.MenuItem>().ElementAt(1);
            }

            Assert.Equal("Add to favorites", FavoriteItem(Card(view.ContinueMoviesScrollViewer, "cm-not")).Header as string);
            Assert.Equal("Remove from favorites", FavoriteItem(Card(view.ContinueMoviesScrollViewer, "cm-fav")).Header as string);
        }
        finally { window.Close(); }
    });
}
