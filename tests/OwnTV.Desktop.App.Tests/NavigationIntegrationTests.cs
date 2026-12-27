using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Tests for the AdaptiveShell NavigationRail integration in MainWindow.
///
/// MainWindow itself cannot be instantiated in this test host: its constructor needs the
/// full AppServices graph and builds the live PlayerView (native mpv host), which is the
/// same constraint documented in HomeViewInteractionTests for window-level surfaces. The
/// integration is therefore covered at the seams that can run for real:
/// the pure ShellView -> NavigationItem mapping (invoked on the production code via
/// reflection, production visibility unchanged), the AdaptiveShell <-> NavigationRail
/// two-way active-state sync and TopBar event forwarding on an STA thread, the exact
/// settings/flag predicates MainWindow branches on, Back-button resolution inside the
/// adaptive content tree, and source-contract tests pinning the MainWindow wiring that
/// needs the full app (constructor subscriptions, OnClosed cleanup, LiveTV/Downloads/
/// Sports routing, player-active shell collapse).
/// </summary>
public sealed class NavigationIntegrationTests
{
    // ---- ShellView -> NavigationItem mapping (production code, via reflection) ----

    [Theory]
    [InlineData("Home", NavigationItem.Home)]
    [InlineData("Search", NavigationItem.Search)]
    [InlineData("Live", NavigationItem.LiveTV)]
    [InlineData("Sports", NavigationItem.Sports)]
    [InlineData("Guide", NavigationItem.TVGuide)]
    [InlineData("Movies", NavigationItem.Movies)]
    [InlineData("Series", NavigationItem.Series)]
    [InlineData("Settings", NavigationItem.More)]
    [InlineData("More", NavigationItem.More)]
    [InlineData("LocalSync", NavigationItem.More)]
    [InlineData("MoreLeaf", NavigationItem.More)]
    public void ToNavigationItem_MapsEveryShellView(string shellView, NavigationItem expected) =>
        Assert.Equal(expected, MapShellView(shellView));

    [Fact]
    public void Mapping_CoversEveryRailItemExceptDownloads()
    {
        // Downloads has no ShellView of its own: it is the Movies view plus ShowDownloads()
        // plus a restored rail highlight (pinned by source contract below).
        var shellViewType = typeof(MainWindow).GetNestedType("ShellView", BindingFlags.NonPublic);
        Assert.NotNull(shellViewType);
        var mapped = Enum.GetNames(shellViewType!)
            .Select(MapShellView)
            .ToHashSet();
        var expected = Enum.GetValues<NavigationItem>().ToHashSet();
        expected.Remove(NavigationItem.Downloads);
        Assert.Equal(expected, mapped);
    }

    // ---- Exact predicates MainWindow branches on ----

    [Theory]
    [InlineData("guide", true)]
    [InlineData("list", false)]
    [InlineData("", false)]
    public void LiveOpensIn_IsGuideOnlyWhenSettingSaysGuide(string value, bool expected) =>
        Assert.Equal(expected, new GeneralSettings().With("live_opens_in", value).Get("live_opens_in") == "guide");

    [Fact]
    public void LiveOpensIn_DefaultIsList()
    {
        var settings = new GeneralSettings();
        Assert.Equal("list", settings.Get("live_opens_in"));
        Assert.False(settings.Get("live_opens_in") == "guide");
    }

    [Fact]
    public void SportsF7_EnabledByDefault_DisabledBySetting()
    {
        Assert.True(FeatureVisibility.Enabled(RolloutFeature.F7, new GeneralSettings()));
        var disabled = new GeneralSettings().With(FeatureFlags.Key(RolloutFeature.F7), "false");
        Assert.False(FeatureVisibility.Enabled(RolloutFeature.F7, disabled));
    }

    // ---- AdaptiveShell <-> NavigationRail behavior (STA) ----

    [Fact]
    public void AdaptiveShell_SetActiveNavigationItem_SyncsToNavigationRail() =>
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                var rail = Descendants(shell).OfType<NavigationRail>().First();

                Assert.Equal(NavigationItem.Home, rail.ActiveItem);

                shell.ActiveNavigationItem = NavigationItem.Series;
                Assert.Equal(NavigationItem.Series, rail.ActiveItem);

                shell.ActiveNavigationItem = NavigationItem.More;
                Assert.Equal(NavigationItem.More, rail.ActiveItem);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });

    [Fact]
    public void NavigationRail_ButtonClick_RaisesShellRequestOnceAndSetsActive() =>
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                var received = new List<NavigationItem>();
                shell.NavigationRequested += (_, item) => received.Add(item);
                var rail = Descendants(shell).OfType<NavigationRail>().First();
                var seriesButton = Descendants(rail)
                    .OfType<Button>()
                    .First(button => (button.ToolTip as string) == "Series");

                seriesButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                Assert.Equal([NavigationItem.Series], received);
                Assert.Equal(NavigationItem.Series, shell.ActiveNavigationItem);
                Assert.Equal(NavigationItem.Series, rail.ActiveItem);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });

    [Theory]
    [InlineData("Search", NavigationItem.Search)]
    [InlineData("Home", NavigationItem.Home)]
    [InlineData("Live TV", NavigationItem.LiveTV)]
    [InlineData("Sports", NavigationItem.Sports)]
    [InlineData("TV Guide", NavigationItem.TVGuide)]
    [InlineData("Movies", NavigationItem.Movies)]
    [InlineData("Downloads", NavigationItem.Downloads)]
    [InlineData("More", NavigationItem.More)]
    public void NavigationRail_EveryButton_RaisesItsOwnItem(string toolTip, NavigationItem expected) =>
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                NavigationItem? received = null;
                shell.NavigationRequested += (_, item) => received = item;
                var rail = Descendants(shell).OfType<NavigationRail>().First();
                var button = Descendants(rail)
                    .OfType<Button>()
                    .First(candidate => (candidate.ToolTip as string) == toolTip);

                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                Assert.Equal(expected, received);
                Assert.Equal(expected, shell.ActiveNavigationItem);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });

    [Fact]
    public void AdaptiveShell_TopBarClick_ForwardsOnce_AndStopsAfterUnsubscribe() =>
        RunSta(() =>
        {
            // Exercises the same event surface MainWindow subscribes to in its constructor
            // (CastClicked): forwarding works while subscribed and stops after "-=", which
            // is the cleanup OnClosed now performs for all six handlers.
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                var clicks = 0;
                EventHandler handler = (_, _) => clicks++;
                shell.CastClicked += handler;
                var topBar = Descendants(shell).OfType<TopBar>().First();
                var castButton = Descendants(topBar)
                    .OfType<Button>()
                    .First(button => (button.ToolTip as string)?.StartsWith("Cast", StringComparison.Ordinal) == true);

                castButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(1, clicks);

                shell.CastClicked -= handler;
                castButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(1, clicks);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });

    [Fact]
    public void BackNavigation_InsideAdaptiveContent_ResolvesMarkedButton() =>
        RunSta(() =>
        {
            // The adaptive shell hosts content in the same visual tree, so the existing
            // BackNavigation resolution keeps working unchanged inside it.
            var clicks = 0;
            var back = new Button { Content = "Back" };
            BackNavigation.SetIsBackButton(back, true);
            BackNavigation.SetPriority(back, BackNavigation.SectionPriority);
            back.Click += (_, _) => clicks++;
            var shell = new AdaptiveShell { Content = new StackPanel { Children = { back } } };
            try
            {
                Arrange(shell);

                Assert.Same(back, BackNavigation.ResolveBackButton(back));
                Assert.True(BackNavigation.TryHandleBack(shell));
                Assert.Equal(1, clicks);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });

    // ---- MainWindow wiring (source contract; see class doc) ----

    [Fact]
    public void Constructor_SubscribesEachAdaptiveEventExactlyOnce()
    {
        var source = MainWindowSource();
        Assert.Equal(1, CountOccurrences(source, "AdaptiveShellHost.NavigationRequested += OnAdaptiveNavigationRequested;"));
        Assert.Equal(1, CountOccurrences(source, "AdaptiveShellHost.PlaylistClicked += OnAdaptivePlaylistClicked;"));
        Assert.Equal(1, CountOccurrences(source, "AdaptiveShellHost.CastClicked += OnAdaptiveTopBarUnsupported;"));
        Assert.Equal(1, CountOccurrences(source, "AdaptiveShellHost.PlaylistPickerClicked += OnAdaptivePlaylistPickerClicked;"));
        Assert.Equal(1, CountOccurrences(source, "AdaptiveShellHost.NotificationsClicked += OnAdaptiveTopBarUnsupported;"));
        Assert.Equal(1, CountOccurrences(source, "AdaptiveShellHost.MoreClicked += OnAdaptiveMoreClicked;"));
    }

    [Fact]
    public void TopBarHandlers_DelegateToLegacyShellHandlers()
    {
        // Supported TopBar actions must reuse the legacy handlers, not duplicate them:
        // playlist pill/picker -> legacy playlist pill click, avatar -> legacy profile click.
        var playlist = ExtractBetween(
            "private void OnAdaptivePlaylistClicked",
            "private void OnAdaptivePlaylistPickerClicked");
        Assert.Contains("OnPlaylistPillClick(this, new RoutedEventArgs())", playlist);

        var picker = ExtractBetween(
            "private void OnAdaptivePlaylistPickerClicked",
            "private void OnAdaptiveMoreClicked");
        Assert.Contains("OnPlaylistPillClick(this, new RoutedEventArgs())", picker);

        var more = ExtractBetween(
            "private void OnAdaptiveMoreClicked",
            "private void OnAdaptiveTopBarUnsupported");
        Assert.Contains("OnProfileClick(this, new RoutedEventArgs())", more);

        // Cast/notifications have no production equivalent yet: deliberate no-op.
        var unsupported = ExtractBetween(
            "private void OnAdaptiveTopBarUnsupported",
            "private void Navigate(ShellView view)");
        Assert.Contains("private void OnAdaptiveTopBarUnsupported(object? sender, EventArgs e) { }", unsupported);
    }

    [Fact]
    public void OnClosed_UnsubscribesAllSixAdaptiveHandlers()
    {
        var onClosed = ExtractFrom("private void OnClosed");
        Assert.Contains("AdaptiveShellHost.NavigationRequested -= OnAdaptiveNavigationRequested;", onClosed);
        Assert.Contains("AdaptiveShellHost.PlaylistClicked -= OnAdaptivePlaylistClicked;", onClosed);
        Assert.Contains("AdaptiveShellHost.CastClicked -= OnAdaptiveTopBarUnsupported;", onClosed);
        Assert.Contains("AdaptiveShellHost.PlaylistPickerClicked -= OnAdaptivePlaylistPickerClicked;", onClosed);
        Assert.Contains("AdaptiveShellHost.NotificationsClicked -= OnAdaptiveTopBarUnsupported;", onClosed);
        Assert.Contains("AdaptiveShellHost.MoreClicked -= OnAdaptiveMoreClicked;", onClosed);
    }

    [Fact]
    public void AdaptiveNavigation_CoversAllNineRailItems()
    {
        var handler = ExtractBetween(
            "private void OnAdaptiveNavigationRequested",
            "private void OnAdaptivePlaylistClicked");
        foreach (var item in Enum.GetValues<NavigationItem>())
        {
            Assert.Contains($"case NavigationItem.{item}:", handler);
        }
    }

    [Fact]
    public void AdaptiveLiveTv_UsesSameLiveOpensInSettingAsLegacy()
    {
        var source = MainWindowSource();
        // Legacy rail button (OnNavigateLive) and the adaptive handler share the branch.
        Assert.True(
            CountOccurrences(source, "GeneralSettings.Get(\"live_opens_in\") == \"guide\"") >= 2,
            "Expected the live_opens_in guide check in both the legacy and adaptive LiveTV paths.");
        var handler = ExtractBetween(
            "private void OnAdaptiveNavigationRequested",
            "private void OnAdaptivePlaylistClicked");
        Assert.Contains("ShellView.Guide", handler);
        Assert.Contains("ShellView.Live", handler);
    }

    [Fact]
    public void AdaptiveDownloads_GoesToMoviesShowsDownloadsAndRestoresRailHighlight()
    {
        var handler = ExtractBetween(
            "private void OnAdaptiveNavigationRequested",
            "private void OnAdaptivePlaylistClicked");
        var downloadsCase = handler.IndexOf("case NavigationItem.Downloads:", StringComparison.Ordinal);
        Assert.True(downloadsCase >= 0);
        var caseBody = handler[downloadsCase..];
        Assert.Contains("Navigate(ShellView.Movies);", caseBody);
        Assert.Contains("_moviesView.ShowDownloads();", caseBody);
        Assert.Contains("AdaptiveShellHost.ActiveNavigationItem = NavigationItem.Downloads;", caseBody);
    }

    [Fact]
    public void Navigate_SportsRedirectsHomeWhenF7Disabled()
    {
        var navigate = ExtractBetween("private void Navigate(ShellView view)", "private void SetActive");
        Assert.Contains("view == ShellView.Sports", navigate);
        Assert.Contains("!FeatureVisibility.Enabled(RolloutFeature.F7, _services.GeneralSettings)", navigate);
        Assert.Contains("view = ShellView.Home;", navigate);
    }

    [Fact]
    public void Navigate_SyncsAdaptiveActiveItemOnlyInAdaptiveMode()
    {
        var navigate = ExtractBetween("private void Navigate(ShellView view)", "private void SetActive");
        Assert.Contains("if (UseAdaptiveShell)", navigate);
        Assert.Contains("AdaptiveShellHost.ActiveNavigationItem = ToNavigationItem(view);", navigate);
    }

    [Fact]
    public void ApplyShellVisibility_PlayerActiveCollapsesBothShells()
    {
        var apply = ExtractBetween("private void ApplyShellVisibility(bool playerActive)", "private static NavigationItem ToNavigationItem");
        Assert.Contains("UseAdaptiveShell && !playerActive", apply);
        Assert.Contains("ShellViewbox.Visibility = playerActive || UseAdaptiveShell", apply);
    }

    // ---- Helpers ----

    private static NavigationItem MapShellView(string shellViewName)
    {
        var shellViewType = typeof(MainWindow).GetNestedType("ShellView", BindingFlags.NonPublic);
        Assert.NotNull(shellViewType);
        var method = typeof(MainWindow).GetMethod(
            "ToNavigationItem",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var view = Enum.Parse(shellViewType!, shellViewName);
        return Assert.IsType<NavigationItem>(method!.Invoke(null, [view]));
    }

    private static readonly Lazy<string> MainWindowSourceCache = new(LoadMainWindowSource);

    private static string MainWindowSource() => MainWindowSourceCache.Value;

    private static string LoadMainWindowSource()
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

    private static string ExtractFrom(string startMarker)
    {
        var source = MainWindowSource();
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Marker not found in MainWindow.xaml.cs: {startMarker}");
        return source[start..];
    }

    private static string ExtractBetween(string startMarker, string endMarker)
    {
        var source = MainWindowSource();
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Marker not found in MainWindow.xaml.cs: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after '{startMarker}': {endMarker}");
        return source[start..end];
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    // A UserControl's template tree only materializes once layout runs, which is what
    // the visual-tree searches below need (same pattern as HomeViewInteractionTests).
    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(1280, 800));
        element.Arrange(new Rect(0, 0, 1280, 800));
        element.UpdateLayout();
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

        return result!;
    }
}
