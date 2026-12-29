using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Image = System.Windows.Controls.Image;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 3B.3: real-mode (ShowMockChrome=false) Home recomposition. Verifies the
/// greeting block is hidden, the hero is full-bleed at the normalized backdrop
/// height and card metric resources switch to StageMetrics DIP values, and that
/// mock mode restores the approved preview geometry exactly.
/// </summary>
public sealed class HomeRealLayoutTests
{
    [Fact]
    public void RealMode_HidesGreetingAndUsesNormalizedHeroAndCards() =>
        RunSta(() =>
        {
            var view = new HomeView { ShowMockChrome = false };
            Arrange(view);

            var greeting = Assert.IsType<Grid>(view.FindName("GreetingHeader"));
            Assert.Equal(Visibility.Collapsed, greeting.Visibility);

            var hero = Assert.IsType<Grid>(view.FindName("HeroGrid"));
            Assert.Equal(StageMetrics.HeroBackdropHeightDip, hero.Height, precision: 3);

            var panel = Assert.IsType<StackPanel>(view.FindName("HomeContentPanel"));
            Assert.Equal(new Thickness(0), panel.Margin);

            Assert.Equal(StageMetrics.StillWidthDip, view.StillCardWidthDip, precision: 3);
            Assert.Equal(StageMetrics.PosterWidthDip, view.PosterCardWidthDip, precision: 3);
            Assert.Equal(StageMetrics.StillWidthDip * 9d / 16d, view.StillCardHeightDip, precision: 3);
            Assert.Equal(StageMetrics.PosterWidthDip * 3d / 2d, view.PosterCardHeightDip, precision: 3);
            Assert.Equal(StageMetrics.CardGapDip, ((Thickness)view.Resources["HomeCardGapMargin"]!).Right, precision: 3);
        });

    [Fact]
    public void MockMode_RestoresApprovedPreviewGeometry() =>
        RunSta(() =>
        {
            var view = new HomeView { ShowMockChrome = false };
            Arrange(view);

            view.ShowMockChrome = true;

            var greeting = Assert.IsType<Grid>(view.FindName("GreetingHeader"));
            Assert.Equal(Visibility.Visible, greeting.Visibility);

            var hero = Assert.IsType<Grid>(view.FindName("HeroGrid"));
            Assert.Equal(470, hero.Height);

            var panel = Assert.IsType<StackPanel>(view.FindName("HomeContentPanel"));
            Assert.Equal(new Thickness(16), panel.Margin);

            Assert.Equal(190d, view.StillCardWidthDip);
            Assert.Equal(104d, view.PosterCardWidthDip);
        });

    [Fact]
    public void MockMode_IsDefault() =>
        RunSta(() =>
        {
            var view = new HomeView();
            Assert.True(view.ShowMockChrome);
        });

    // Overnight IMP1: Android TrendingHero vertical rhythm (Spacer 10 dp between eyebrow,
    // title/logo, meta and synopsis; 14 dp before the pager) and text weights
    // (StageEyebrow 12.5/700, StageButton text 14/700). Hero copy margins are XAML
    // constants in DIPs (dp == DIP convention of the extracted hero), mode-independent.
    [Fact]
    public void HeroCopy_RhythmAndWeightsMatchAndroidTrendingHero() => RunSta(() =>
    {
        var view = new HomeView();
        Arrange(view);

        var logo = Assert.IsType<Image>(view.FindName("HeroTitleLogo"));
        Assert.Equal(10d, logo.Margin.Top);

        var copyTexts = FindVisualChildren<TextBlock>(view).ToList();

        var title = Assert.Single(copyTexts, t => t.FontSize == 40d);
        Assert.Equal(10d, title.Margin.Top);

        var synopsis = Assert.Single(copyTexts, t => t.FontSize == 13d && t.LineHeight == 19.5d);
        Assert.Equal(10d, synopsis.Margin.Top);

        var heroCopy = Assert.IsType<StackPanel>(view.FindName("HeroCopyPanel"));
        var metaRows = heroCopy.Children.OfType<StackPanel>()
            .Where(p => p.Children.OfType<TextBlock>().Any(t => t.FontSize == 13d))
            .ToList();
        Assert.Equal(10d, Assert.Single(metaRows).Margin.Top);

        var eyebrow = Assert.Single(copyTexts, t => t.FontSize == 12.5d);
        Assert.Equal(FontWeights.Bold, eyebrow.FontWeight);

        var dots = FindVisualChildren<StackPanel>(view)
            .Where(p => p.Children.OfType<Border>().Any(b => b.Name.StartsWith("HeroPagerDot")))
            .ToList();
        var pager = Assert.Single(dots);
        Assert.Equal(14d, pager.Margin.Top);

        foreach (var key in new[] { "HeroPrimaryButton", "HeroOverlayButton" })
        {
            var style = Assert.IsType<Style>(view.TryFindResource(key));
            var weight = style.Setters.OfType<Setter>()
                .FirstOrDefault(s => s.Property == TextBlock.FontWeightProperty);
            Assert.NotNull(weight);
            Assert.Equal(FontWeights.Bold, weight.Value);
            var size = style.Setters.OfType<Setter>()
                .FirstOrDefault(s => s.Property == TextBlock.FontSizeProperty);
            Assert.NotNull(size);
            Assert.Equal(14d, size.Value);
        }
    });

    // Overnight IMP2: Android KeepWatchingRow still title is stageText(12.5f, 700) in the
    // text palette colour (HomeScreen.kt KeepWatchingRow); the subtitle line below it
    // (11/500 dim) already matches StillCardCaption and is left unchanged.
    [Fact]
    public void StillCardTitle_MatchesAndroidKeepWatchingTitle() => RunSta(() =>
    {
        var view = new HomeView();
        var style = Assert.IsType<Style>(view.TryFindResource("StillCardTitle"));

        var size = style.Setters.OfType<Setter>()
            .FirstOrDefault(s => s.Property == TextBlock.FontSizeProperty);
        Assert.NotNull(size);
        Assert.Equal(12.5d, size.Value);

        var weight = style.Setters.OfType<Setter>()
            .FirstOrDefault(s => s.Property == TextBlock.FontWeightProperty);
        Assert.NotNull(weight);
        Assert.Equal(FontWeights.Bold, weight.Value);

        var foreground = style.Setters.OfType<Setter>()
            .FirstOrDefault(s => s.Property == TextBlock.ForegroundProperty);
        Assert.NotNull(foreground);
        Assert.Equal("TextBrush",
            Assert.IsType<System.Windows.DynamicResourceExtension>(foreground.Value).ResourceKey);
    });

    // Android parity (HomeScreen hasContent): a trending row with no items is not drawn
    // at all. The Windows hero reserves its full height today even when Heroes is empty;
    // it must collapse when empty and idle, stay visible while loading (existing loading
    // text lives inside it) and whenever heroes exist.
    [Fact]
    public void HeroGrid_CollapsesWhenEmptyAndIdle_ShowsWhenLoadingOrHeroesExist() => RunSta(() =>
    {
        var view = new HomeView();
        var hero = Assert.IsType<Grid>(view.FindName("HeroGrid"));
        HomeHeroItem[] WithHero() => [new("E", "Hero", "M", "S", null, null, null, null,
            false, false, VodKind.Movie, 0, new VodKey(1, "hero-empty-test"))];

        view.Heroes = WithHero();
        Assert.Equal(Visibility.Visible, hero.Visibility);

        view.Heroes = Array.Empty<HomeHeroItem>();
        Assert.Equal(Visibility.Collapsed, hero.Visibility);

        view.HeroLoadingState = HomeLoadingState.Loading;
        Assert.Equal(Visibility.Visible, hero.Visibility);

        view.HeroLoadingState = HomeLoadingState.Idle;
        Assert.Equal(Visibility.Collapsed, hero.Visibility);

        view.Heroes = WithHero();
        Assert.Equal(Visibility.Visible, hero.Visibility);
    });

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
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

    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(1280, 800));
        element.Arrange(new Rect(0, 0, 1280, 800));
        element.UpdateLayout();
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
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
