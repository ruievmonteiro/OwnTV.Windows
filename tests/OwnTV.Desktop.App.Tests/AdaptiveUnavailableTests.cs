using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Focused tests for the adaptive unavailable fallback shown instead of a blank
/// content region (Step 3B.1). MainWindow itself cannot be instantiated in this
/// host (full AppServices graph + native PlayerView), so the fallback view is
/// exercised for real on an STA thread and the MainWindow routing is pinned with
/// source contracts, the same seam pattern as <see cref="NavigationIntegrationTests"/>.
/// </summary>
public sealed class AdaptiveUnavailableTests
{
    [Fact]
    public void DestinationTitle_IsShownAsHeadingWithAccessibleName() =>
        RunSta(() =>
        {
            var view = new AdaptiveUnavailableView { DestinationTitle = "Movies" };
            Arrange(view);

            // The heading text and its accessible name both carry the destination.
            var heading = Descendants(view).OfType<TextBlock>()
                .First(candidate => candidate.Text == "Movies");
            Assert.Equal("Movies", AutomationProperties.GetName(heading));
            Assert.Contains(
                Descendants(view).OfType<TextBlock>(),
                candidate => candidate.Text.Contains("not yet available", StringComparison.Ordinal));
        });

    [Fact]
    public void GoHomeButton_RaisesRequestOnceAndHasAccessibleName() =>
        RunSta(() =>
        {
            var view = new AdaptiveUnavailableView { DestinationTitle = "Search" };
            Arrange(view);
            var clicks = 0;
            view.GoHomeRequested += (_, _) => clicks++;

            var button = Descendants(view).OfType<Button>().First();
            Assert.Equal("Go to Home", AutomationProperties.GetName(button));
            Assert.True(button.Focusable);
            Assert.True(button.IsTabStop);

            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(1, clicks);
        });

    [Fact]
    public void DestinationTitle_CanBeRetitledForAnotherDestination() =>
        RunSta(() =>
        {
            var view = new AdaptiveUnavailableView { DestinationTitle = "Movies" };
            Arrange(view);

            view.DestinationTitle = "Downloads";

            Assert.Contains(
                Descendants(view).OfType<TextBlock>(),
                candidate => candidate.Text == "Downloads");
        });

    [Fact]
    public void Navigate_AdaptiveNonSettingsShowsFallbackInsteadOfBlankContent()
    {
        var navigate = ExtractBetween("private void Navigate(ShellView view)", "private void SetActive");
        Assert.Contains("AdaptiveShellHost.Content = EnsureAdaptiveUnavailableView(view);", navigate);
        Assert.DoesNotContain("AdaptiveShellHost.Content = null;", navigate);
        // Home and Settings keep their real content paths untouched.
        Assert.Contains("AdaptiveShellHost.Content = _adaptiveHomeView;", navigate);
        Assert.Contains("view != ShellView.Settings", navigate);
    }

    [Fact]
    public void Navigate_AdaptiveMoviesAndSeriesHostRealViewsInsteadOfFallback()
    {
        var navigate = ExtractBetween("private void Navigate(ShellView view)", "private void SetActive");
        // Movies/Series have real legacy views backed by services; in adaptive mode they
        // are reparented into the shell content host (same pattern as Settings) instead
        // of showing the unavailable fallback.
        Assert.Contains("AttachAdaptiveVodView(_moviesView, MoviesPanel);", navigate);
        Assert.Contains("AttachAdaptiveVodView(_seriesView, SeriesPanel);", navigate);
        Assert.Contains("AttachAdaptiveContent(_liveView, LivePanel);", navigate);
        Assert.Contains("AttachAdaptiveContent(_guideView, GuidePanel);", navigate);
        Assert.Contains("AttachAdaptiveContent(_sportsView, SportsPanel);", navigate);
        Assert.Contains("AttachAdaptiveContent(_moreView, MorePanel);", navigate);
        // The fallback remains for the destinations without an adaptive page.
        Assert.Contains("AdaptiveShellHost.Content = EnsureAdaptiveUnavailableView(view);", navigate);

        var attach = ExtractFrom("private void AttachAdaptiveVodView(MoviesView view, System.Windows.Controls.Panel legacyPanel)");
        Assert.Contains("legacyPanel.Children.Remove(view)", attach);
        Assert.Contains("AdaptiveShellHost.Content = view;", attach);
    }

    [Fact]
    public void DownloadsCase_RenamesFallbackToDownloads()
    {
        var handler = ExtractBetween(
            "private void OnAdaptiveNavigationRequested",
            "// TopBar actions reuse the legacy shell handlers");
        Assert.Contains("DestinationTitleFor(NavigationItem.Downloads)", handler);
        Assert.Contains("ReferenceEquals(AdaptiveShellHost.Content, _adaptiveUnavailableView)", handler);
    }

    [Fact]
    public void OnClosed_UnsubscribesFallbackGoHome()
    {
        var onClosed = ExtractFrom("private void OnClosed");
        Assert.Contains(
            "_adaptiveUnavailableView.GoHomeRequested -= OnAdaptiveUnavailableGoHomeRequested;",
            onClosed);
    }

    // ---- Helpers (same STA/visual-tree pattern as NavigationIntegrationTests) ----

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
