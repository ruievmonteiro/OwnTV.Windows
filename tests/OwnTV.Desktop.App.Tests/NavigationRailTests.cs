using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 3B.5: Navigation Rail normalized geometry, compact mode and scroll behavior.
/// Runs on an STA thread and forces a layout pass so template parts materialize.
/// </summary>
public sealed class NavigationRailTests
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
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static void Arrange(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    private static NavigationRail CreateRail(double width, double height)
    {
        var rail = new NavigationRail();
        Arrange(rail, width, height);
        return rail;
    }

    private static T? FindPart<T>(NavigationRail rail, string name) where T : DependencyObject
    {
        return rail.FindName(name) as T;
    }

    [Fact]
    public void StageMetrics_NormalizedGeometry_UsesZeroSixFactor()
    {
        // 1 Android dp = 0.6 WPF DIP.
        Assert.Equal(34.8, StageMetrics.RailWidthDip, 4);        // 58 dp
        Assert.Equal(50.4, StageMetrics.RailRoomDip, 4);         // 84 dp
        Assert.Equal(42.0, StageMetrics.RailCompactRoomDip, 4);  // 70 dp
        Assert.Equal(24.0, StageMetrics.RailItemSizeDip, 4);     // 40 dp
        Assert.Equal(8.4, StageMetrics.RailItemRadiusDip, 4);    // 14 dp
        Assert.Equal(11.4, StageMetrics.RailIconDip, 4);         // 19 dp
        Assert.Equal(1.8, StageMetrics.RailItemGapDip, 4);       // 3 dp
        Assert.Equal(18.0, StageMetrics.BrandMarkDip, 4);        // 30 dp
        Assert.Equal(19.2, StageMetrics.AvatarDip, 4);           // 32 dp
        Assert.Equal(17.4, StageMetrics.RailGlassRadiusDip, 4);  // 29 dp
        Assert.Equal(360.0, NavigationRail.CompactThresholdDip, 4); // 600 dp
    }

    [Fact]
    public void NavigationRail_AllNineItemsPresentAndRaisable() => RunSta(() =>
    {
        var rail = CreateRail(300, 800);
        var expected = new[]
        {
            ("Search", NavigationItem.Search),
            ("Home", NavigationItem.Home),
            ("Live TV", NavigationItem.LiveTV),
            ("Sports", NavigationItem.Sports),
            ("TV Guide", NavigationItem.TVGuide),
            ("Movies", NavigationItem.Movies),
            ("Series", NavigationItem.Series),
            ("Downloads", NavigationItem.Downloads),
            ("More", NavigationItem.More),
        };

        var received = new List<NavigationItem>();
        rail.NavigationRequested += (_, item) => received.Add(item);

        foreach (var (toolTip, item) in expected)
        {
            var partName = toolTip switch
            {
                "Search" => "SearchButton",
                "Home" => "HomeButton",
                "Live TV" => "LiveTvButton",
                "Sports" => "SportsButton",
                "TV Guide" => "TvGuideButton",
                "Movies" => "MoviesButton",
                "Series" => "SeriesButton",
                "Downloads" => "DownloadsButton",
                _ => "MoreButton",
            };
            var button = FindPart<Button>(rail, partName);
            Assert.NotNull(button);
            Assert.Equal(Visibility.Visible, button.Visibility);
            Assert.Equal(toolTip, button.ToolTip as string);

            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }

        Assert.Equal(expected.Select(e => e.Item2), received);
    });

    [Fact]
    public void NavigationRail_CompactMode_HidesBrandAndAvatar_KeepsSearchVisible() => RunSta(() =>
    {
        // Available height < 360 DIP (600 dp) -> compact mode.
        var rail = CreateRail(300, 300);
        Assert.True(rail.IsCompact);

        var brandMark = FindPart<Border>(rail, "BrandMarkBorder");
        var searchButton = FindPart<Button>(rail, "SearchButton");
        var avatar = FindPart<Border>(rail, "ProfileAvatarBorder");

        Assert.NotNull(brandMark);
        Assert.NotNull(searchButton);
        Assert.NotNull(avatar);

        // BrandMark and avatar are hidden to reduce vertical occupation.
        Assert.Equal(Visibility.Collapsed, brandMark.Visibility);
        Assert.Equal(Visibility.Collapsed, avatar.Visibility);

        // Search stays visible: reachable via mouse/keyboard, scroll makes it accessible
        // when it does not fit in the available height.
        Assert.Equal(Visibility.Visible, searchButton.Visibility);

        // All navigation items remain visible and reachable.
        var home = FindPart<Button>(rail, "HomeButton");
        var more = FindPart<Button>(rail, "MoreButton");
        Assert.NotNull(home);
        Assert.NotNull(more);
        Assert.Equal(Visibility.Visible, home.Visibility);
        Assert.Equal(Visibility.Visible, more.Visibility);
    });

    [Fact]
    public void NavigationRail_Button_VisualElementIs24Dip_InteractiveTargetIs40Dip() => RunSta(() =>
    {
        var rail = CreateRail(300, 800);

        var homeButton = FindPart<Button>(rail, "HomeButton");
        Assert.NotNull(homeButton);

        // The Button itself (interactive hit target) must be >= 40 DIP.
        Assert.True(homeButton.ActualWidth >= 40 - 0.5, $"Button width={homeButton.ActualWidth}");
        Assert.True(homeButton.ActualHeight >= 40 - 0.5, $"Button height={homeButton.ActualHeight}");

        // The inner drawn visual (RailBorder) must be 24 DIP, not expanded to 40 DIP.
        var railBorder = Descendants(homeButton).OfType<Border>().FirstOrDefault();
        Assert.NotNull(railBorder);
        Assert.Equal(24, railBorder.ActualWidth, 1);
        Assert.Equal(24, railBorder.ActualHeight, 1);
    });

    [Fact]
    public void NavigationRail_ButtonsDoNotOverlap() => RunSta(() =>
    {
        var rail = CreateRail(300, 800);

        var buttons = Descendants(rail).OfType<Button>().ToList();
        // 9 navigation buttons.
        Assert.Equal(9, buttons.Count);

        foreach (var b in buttons)
        {
            Assert.NotNull(b);
            Assert.True(b.ActualWidth > 0);
            Assert.True(b.ActualHeight > 0);
        }

        // Adjacent buttons are vertically separated by their margins (>= 1.8 DIP gap).
        var ordered = buttons.OrderBy(b => b.TranslatePoint(new Point(0, 0), rail).Y).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            var prev = ordered[i - 1];
            var curr = ordered[i];
            var prevBottom = prev.TranslatePoint(new Point(0, 0), rail).Y + prev.ActualHeight;
            var currTop = curr.TranslatePoint(new Point(0, 0), rail).Y;
            // Hit targets must not overlap: each button's bottom must be <= next button's top.
            Assert.True(prevBottom <= currTop + 0.5,
                $"Overlap: prev bottom={prevBottom}, curr top={currTop}");
        }
    });

    [Fact]
    public void NavigationRail_CompactMode_NotActiveAboveThreshold() => RunSta(() =>
    {
        // Available height >= 360 DIP -> not compact.
        var rail = CreateRail(300, 400);
        Assert.False(rail.IsCompact);

        var brandMark = FindPart<Border>(rail, "BrandMarkBorder");
        var searchButton = FindPart<Button>(rail, "SearchButton");
        var avatar = FindPart<Border>(rail, "ProfileAvatarBorder");

        Assert.NotNull(brandMark);
        Assert.NotNull(searchButton);
        Assert.NotNull(avatar);

        Assert.Equal(Visibility.Visible, brandMark.Visibility);
        Assert.Equal(Visibility.Visible, searchButton.Visibility);
        Assert.Equal(Visibility.Visible, avatar.Visibility);
    });

    [Fact]
    public void NavigationRail_ScrollViewerPresent() => RunSta(() =>
    {
        var rail = CreateRail(300, 800);
        var scroll = Descendants(rail).OfType<ScrollViewer>().FirstOrDefault();
        Assert.NotNull(scroll);
        Assert.Equal(ScrollBarVisibility.Auto, scroll.VerticalScrollBarVisibility);
        Assert.Equal(ScrollBarVisibility.Disabled, scroll.HorizontalScrollBarVisibility);
    });

    // Helpers mirroring NavigationIntegrationTests.
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
