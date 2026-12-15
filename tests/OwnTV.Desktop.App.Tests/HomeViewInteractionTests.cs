using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Tests for the HomeView interaction events (hero actions, content-card selection and hero
/// index changes). WPF elements must be created on an STA thread (see BackNavigationTests).
/// Hero buttons and content cards are exercised through their real XAML wiring (Click /
/// MouseLeftButtonUp raised on the rendered elements), not only through the raise seams.
/// </summary>
public sealed class HomeViewInteractionTests
{
    [Theory]
    [InlineData("Play", HeroAction.Play)]
    [InlineData("Trailer", HeroAction.Trailer)]
    [InlineData("Versions", HeroAction.Versions)]
    [InlineData("More details", HeroAction.Details)]
    [InlineData("Favorite", HeroAction.FavoriteToggle)]
    public void HeroActionRequested_RaisedWithCorrectHeroAndAction(string toolTipPrefix, HeroAction expected) =>
        RunSta(() =>
        {
            var heroes = new[] { Hero("hero-1"), Hero("hero-2") };
            var view = new HomeView { Heroes = heroes };
            var raised = new List<(object? Sender, HomeHeroActionEventArgs Args)>();
            view.HeroActionRequested += (sender, args) => raised.Add((sender, args));

            Arrange(view);
            var button = FindHeroButton(view, toolTipPrefix);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

            var (_, args) = Assert.Single(raised);
            Assert.Same(view, raised[0].Sender);
            Assert.Same(heroes[0], args.Hero);
            Assert.Equal(expected, args.Action);
        });

    [Fact]
    public void HeroActionRequested_UsesCurrentlyShownHeroAfterIndexChange() =>
        RunSta(() =>
        {
            var heroes = new[] { Hero("hero-1"), Hero("hero-2") };
            var view = new HomeView { Heroes = heroes };
            var raised = new List<HomeHeroActionEventArgs>();
            view.HeroActionRequested += (_, args) => raised.Add(args);

            view.ActiveHeroIndex = 1;
            Arrange(view);
            var button = FindHeroButton(view, "Play");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

            var args = Assert.Single(raised);
            Assert.Same(heroes[1], args.Hero);
            Assert.Equal(HeroAction.Play, args.Action);
        });

    [Fact]
    public void HeroActionRequested_NotRaisedWhenNoActiveHero() =>
        RunSta(() =>
        {
            var view = new HomeView();
            var raised = new List<HomeHeroActionEventArgs>();
            view.HeroActionRequested += (_, args) => raised.Add(args);

            Arrange(view);
            var button = FindHeroButton(view, "Play");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            view.RaiseHeroAction(HeroAction.Play);

            Assert.Empty(raised);
        });

    [Fact]
    public void ContentActionRequested_RaisedWithCorrectItemOnCardClick() =>
        RunSta(() =>
        {
            var item = Content("keep-1");
            var view = new HomeView
            {
                ContentRows = new HomeContentRows(
                    KeepWatching: [item],
                    FavoriteMovies: [],
                    FavoriteSeries: [],
                    ContinueWatchingMovies: [],
                    ContinueWatchingSeries: []),
            };
            var raised = new List<(object? Sender, HomeContentActionEventArgs Args)>();
            view.ContentActionRequested += (sender, args) => raised.Add((sender, args));

            // Arrange so the ItemsControl generates the card containers, then raise the same
            // MouseLeftButtonUp the template wires on the tagged card StackPanel.
            Arrange(view);

            var card = Descendants(view)
                .OfType<StackPanel>()
                .FirstOrDefault(panel => ReferenceEquals(panel.Tag, item));
            Assert.NotNull(card);
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                Source = card,
            };
            card.RaiseEvent(args);

            var (_, raisedArgs) = Assert.Single(raised);
            Assert.Same(view, raised[0].Sender);
            Assert.Same(item, raisedArgs.Item);
            Assert.Equal(ContentAction.Select, raisedArgs.Action);
        });

    [Fact]
    public void ContentActionRequested_NotRaisedForNullItem_AndRaisedForExplicitAction() =>
        RunSta(() =>
        {
            var view = new HomeView();
            var item = Content("keep-1");
            var raised = new List<HomeContentActionEventArgs>();
            view.ContentActionRequested += (_, args) => raised.Add(args);

            view.RaiseContentAction(null, ContentAction.Select);
            Assert.Empty(raised);

            view.RaiseContentAction(item, ContentAction.Play);
            var args = Assert.Single(raised);
            Assert.Same(item, args.Item);
            Assert.Equal(ContentAction.Play, args.Action);
        });

    [Fact]
    public void HeroIndexChanged_RaisedWithCorrectPreviousAndNewIndices() =>
        RunSta(() =>
        {
            var view = new HomeView { Heroes = [Hero("hero-1"), Hero("hero-2"), Hero("hero-3")] };
            var raised = new List<(object? Sender, HomeHeroIndexChangedEventArgs Args)>();
            view.HeroIndexChanged += (sender, args) => raised.Add((sender, args));

            view.ActiveHeroIndex = 1;
            view.ActiveHeroIndex = 2;

            Assert.Equal(2, raised.Count);
            Assert.Same(view, raised[0].Sender);
            Assert.Equal(0, raised[0].Args.PreviousIndex);
            Assert.Equal(1, raised[0].Args.NewIndex);
            Assert.Equal(1, raised[1].Args.PreviousIndex);
            Assert.Equal(2, raised[1].Args.NewIndex);
        });

    [Fact]
    public void HeroIndexChanged_NotRaisedAgainWhenIndexIsUnchanged() =>
        RunSta(() =>
        {
            var view = new HomeView { Heroes = [Hero("hero-1"), Hero("hero-2")] };
            var raised = new List<HomeHeroIndexChangedEventArgs>();
            view.HeroIndexChanged += (_, args) => raised.Add(args);

            // Already at 0 from construction; setting it again must not raise.
            view.ActiveHeroIndex = 0;
            Assert.Empty(raised);

            view.ActiveHeroIndex = 1;
            view.ActiveHeroIndex = 1;
            view.ActiveHeroIndex = 1;

            var args = Assert.Single(raised);
            Assert.Equal(0, args.PreviousIndex);
            Assert.Equal(1, args.NewIndex);
        });

    // The AdaptiveShellPreviewWindow no-op subscriptions are exercised by the off-screen
    // capture run (the preview window loads pack-URI artwork that needs a real Application,
    // which this STA test host does not provide).

    private static void Arrange(HomeView view)
    {
        var host = new Border { Width = 1280, Height = 800, Child = view };
        host.Measure(new Size(1280, 800));
        host.Arrange(new Rect(0, 0, 1280, 800));
        host.UpdateLayout();
    }

    private static Button FindHeroButton(HomeView view, string toolTipPrefix)
    {
        var button = Descendants(view)
            .OfType<Button>()
            .FirstOrDefault(candidate => (candidate.ToolTip as string)?.StartsWith(toolTipPrefix, StringComparison.Ordinal) == true);
        Assert.NotNull(button);
        return button;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    private static HomeHeroItem Hero(string nativeId) =>
        new(
            Eyebrow: "#1 in Trending · Movies",
            Title: "Hero Title",
            Metadata: "2026 · Drama · 90 min",
            Synopsis: "Synopsis",
            BackdropUrl: null,
            LogoUrl: null,
            TrailerKey: null,
            TrailerUrl: null,
            HasTrailer: true,
            Favorite: false,
            Kind: VodKind.Movie,
            TrendingRank: 1,
            ItemKey: new VodKey(0, nativeId),
            RatingText: "7.7");

    private static HomeContentItem Content(string nativeId) =>
        new(
            ItemKey: new VodKey(0, nativeId),
            Name: "Example",
            Subtitle: "54 min left",
            ImageUrl: null,
            Progress: 40,
            ResumeSeconds: 0,
            HasRating: false,
            RatingText: "",
            Favorite: false,
            Kind: VodKind.Movie,
            IsEpisode: false,
            SeasonNumber: null,
            EpisodeNumber: null);

    private static void RunSta(Action action) =>
        RunSta(() =>
        {
            action();
            return true;
        });

    private static T RunSta<T>(Func<T> action)
    {
        T? result = default;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return result!;
    }
}
