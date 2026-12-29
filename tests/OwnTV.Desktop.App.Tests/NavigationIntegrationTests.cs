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

    // Android player chrome tokens (PlayerChrome.kt, verified on the emulator):
    // black glass at 55% alpha (#8C000000) with a 10% white rim (#1AFFFFFF), top scrim
    // 72% -> 68% at midpoint -> transparent, bottom scrim 68% at 45% -> 78%.
    [Fact]
    public void PlayerChrome_UsesAndroidDockAndScrimTokens()
    {
        var xaml = PlayerViewSource();

        var topScrim = ExtractBetween(xaml, "Scrims behind the chrome", "Bottom dock:");
        Assert.Contains("Color=\"#B8000000\" Offset=\"0\"", topScrim);
        Assert.Contains("Color=\"#AD000000\" Offset=\"0.5\"", topScrim);
        Assert.Contains("Color=\"#AD000000\" Offset=\"0.45\"", topScrim);
        Assert.Contains("Color=\"#C7000000\" Offset=\"1\"", topScrim);

        var transport = ExtractBetween(xaml, "Center transport (Android TransportCapsule:", "Bottom dock:");
        Assert.Contains("Background=\"#8C000000\"", transport);
        Assert.Contains("BorderBrush=\"#1AFFFFFF\"", transport);

        var dock = ExtractBetween(xaml, "Bottom dock:", "Band A:");
        Assert.Contains("Background=\"#8C000000\"", dock);
        Assert.Contains("BorderBrush=\"#1AFFFFFF\"", dock);
    }

    // Android TopRow (PlayerControls.kt): title with the engine + quality detail line under it
    // ("MPV · 360p"), OnVideo white at 78%; the header pane is the same DockFill/DockRim material.
    [Fact]
    public void PlayerHeader_ShowsEngineQualitySubtitleWithDockTokens()
    {
        var xaml = PlayerViewSource();
        var codeBehind = PlayerViewCodeBehindSource();

        var header = ExtractBetween(xaml, "<!-- Header:", "<!-- Now/next");
        Assert.Contains("x:Name=\"ChannelSubtitleText\"", header);
        Assert.Contains("Foreground=\"#C7FFFFFF\"", header);
        Assert.Contains("Background=\"#8C000000\"", header);
        Assert.Contains("BorderBrush=\"#1AFFFFFF\"", header);

        var subtitle = ExtractBetween(codeBehind, "private void UpdateHeaderSubtitle", "private void UpdateStreamInfo");
        Assert.Contains("ToUpperInvariant()", subtitle);
        Assert.Contains("· {height}p", subtitle);
        Assert.Contains("UpdateHeaderSubtitle(state.Engine, state.Height)", codeBehind);
    }

    // Android TransportCapsule (PlayerChrome.kt) + RoundControl (PlayerControls.kt), converted at
    // 1 dp = 0.6 DIP on the 1920x1080 design canvas: padding h10dp/v8dp, spacing 10dp, squircle
    // 44dp radius, 48dp side controls with 24dp glyphs, 68dp play/pause.
    [Fact]
    public void PlayerTransportCapsule_UsesAndroidCapsuleTokens()
    {
        var xaml = PlayerViewSource();

        var transportStyle = ExtractBetween(xaml, "PlayerTransportButton\" TargetType", "PlayerPanelClose");
        Assert.Contains("ConverterParameter=0.0266667", transportStyle);
        Assert.Contains("right:0.003125", transportStyle);
        Assert.Contains("ConverterParameter=0.0133333", transportStyle);

        var capsule = ExtractBetween(xaml, "Center transport (Android TransportCapsule:", "Band A:");
        Assert.Contains("ConverterParameter=0.06375", capsule);
        Assert.Contains("ConverterParameter=0.0466667", capsule);
        Assert.Contains("ConverterParameter=0.0233333", capsule);
        Assert.Contains("left:0.003125,right:0.003125,top:0.0044444,bottom:0.0044444", capsule);
        Assert.Contains("ConverterParameter=0.0377778", capsule);
    }

    // Android SeekBar (PlayerControls.kt): elapsed cap left, remaining cap right ("-1:55:52")
    // via player_time_remaining; formatTimestamp never zero-pads the leading unit. Live keeps
    // the total/"LIVE". Dock padding h12dp/v10dp and squircle 22dp (1 dp = 0.6 DIP).
    [Fact]
    public void PlayerDock_ShowsRemainingTimeInVodWithAndroidFormat()
    {
        var xaml = PlayerViewSource();
        var codeBehind = PlayerViewCodeBehindSource();

        var format = ExtractBetween(codeBehind, "private static string FormatTime", "private void UpdateTransportButton");
        Assert.Contains("{hours}:{minutes:00}:{seconds:00}", format);
        Assert.Contains("{minutes}:{seconds:00}", format);

        var timeline = ExtractBetween(codeBehind, "private void UpdateTimeline()", "private static string FormatTime");
        Assert.Contains("\"-\" + FormatTime", timeline);
        Assert.Contains("_vodMode", timeline);

        var dock = ExtractBetween(xaml, "Bottom dock:", "Band A:");
        Assert.Contains("Padding=\"7.2,6\"", dock);
        Assert.Contains("CornerRadius=\"13.2\"", dock);
    }

    // Android MobileSeekBar (PlayerSeekBar.kt), 1 dp = 0.6 DIP: idle track 4dp white 22%,
    // played accent fill, playhead = 30dp accent-22% halo over a 16dp accent core.
    [Fact]
    public void PlayerSeekBar_UsesAndroidTrackAndThumbTokens()
    {
        var xaml = PlayerViewSource();

        var seekBar = ExtractBetween(xaml, "PlayerSeekBar\" TargetType", "<Grid x:Name=\"Root\"");
        Assert.Contains("Height=\"2.4\" CornerRadius=\"1.2\"", seekBar);
        Assert.Contains("Background=\"#38FFFFFF\"", seekBar);
        Assert.Contains("<Thumb Width=\"18\" Height=\"18\">", seekBar);
        Assert.Contains("Opacity=\"0.22\"", seekBar);
        Assert.Contains("<Ellipse Width=\"9.6\" Height=\"9.6\"", seekBar);
    }

    // Android CtrlButton states (PlayerChrome.kt): idle OnVideo white 78%, held white, active
    // accent. Adapted for desktop: hover = accent fill (kept), focus = accent rim (kept),
    // pressed = white 20% wash (#33FFFFFF) — previously missing on every dock/transport button.
    [Fact]
    public void PlayerButtons_HaveAndroidStateTokens()
    {
        var xaml = PlayerViewSource();
        var appXaml = AppXamlSource();

        var iconButton = ExtractBetween(xaml, "PlayerIconButton\" TargetType", "PlayerHeaderIconButton\" TargetType");
        Assert.Contains("<Setter Property=\"Foreground\" Value=\"#C7FFFFFF\" />", iconButton);

        var headerButton = ExtractBetween(xaml, "PlayerHeaderIconButton\" TargetType", "PlayerFilledIconButton\" TargetType");
        Assert.Contains("<Setter Property=\"Foreground\" Value=\"White\" />", headerButton);

        var transportStyle = ExtractBetween(xaml, "PlayerTransportButton\" TargetType", "PlayerPanelClose");
        Assert.Contains("Property=\"IsPressed\"", transportStyle);
        Assert.Contains("Value=\"#33FFFFFF\"", transportStyle);

        var speedButton = ExtractBetween(xaml, "x:Name=\"SpeedButton\"", "x:Name=\"SpeedText\"");
        Assert.Contains("Property=\"IsMouseOver\"", speedButton);
        Assert.Contains("Property=\"IsPressed\"", speedButton);
        Assert.Contains("Property=\"IsKeyboardFocused\"", speedButton);

        var circle = ExtractBetween(appXaml, "x:Key=\"CircleGeometryButton\"", "x:Key=\"FilledCircleGeometryButton\"");
        Assert.Contains("Property=\"IsPressed\"", circle);
        var filledCircle = ExtractBetween(appXaml, "x:Key=\"FilledCircleGeometryButton\"", "Stage settings:");
        Assert.Contains("Property=\"IsPressed\"", filledCircle);
    }

    private static string AppXamlSource()
    {
        const string relative = "src/OwnTV.Desktop.App/App.xaml";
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

    private static string PlayerViewCodeBehindSource()
    {
        const string relative = "src/OwnTV.Desktop.App/Views/PlayerView.xaml.cs";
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

    private static string PlayerViewSource()
    {
        const string relative = "src/OwnTV.Desktop.App/Views/PlayerView.xaml";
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
        Assert.True(start >= 0, $"Marker not found: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after '{startMarker}': {endMarker}");
        return source[start..end];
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
