using System;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 3B.4: the adaptive shell TopBar hides on Settings so the Settings page's
/// own back/title header is the single coherent hierarchy; everywhere else the
/// bar (overlay on Home, opaque elsewhere) is unchanged.
/// </summary>
public sealed class SettingsTopBarTests
{
    [Fact]
    public void Default_TopBarIsVisibleWithAutoHeaderRow() =>
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();
                Assert.Equal(Visibility.Visible, topBar.Visibility);
                Assert.True(shell.IsTopBarVisible);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });

    [Fact]
    public void Hidden_TopBarCollapsesAndHeaderRowIsZero() =>
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                shell.IsTopBarVisible = false;

                var topBar = Descendants(shell).OfType<TopBar>().First();
                Assert.Equal(Visibility.Collapsed, topBar.Visibility);
                var grid = Descendants(shell).OfType<Grid>().First();
                Assert.Equal(0, grid.RowDefinitions[0].Height.Value);

                shell.IsTopBarVisible = true;
                Assert.Equal(Visibility.Visible, topBar.Visibility);
                Assert.Equal(GridUnitType.Auto, grid.RowDefinitions[0].Height.GridUnitType);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });

    [Fact]
    public void OverlaidAndVisible_KeepsOverlayLayout() =>
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                shell.IsTopBarOverlaid = true;

                var topBar = Descendants(shell).OfType<TopBar>().First();
                Assert.Equal(Visibility.Visible, topBar.Visibility);
                Assert.Equal(2, Grid.GetRowSpan(topBar));
                Assert.True(topBar.IsChromeTransparent);

                // Hiding wins over overlay; restoring visibility restores the overlay.
                shell.IsTopBarVisible = false;
                Assert.Equal(Visibility.Collapsed, topBar.Visibility);
                shell.IsTopBarVisible = true;
                Assert.Equal(Visibility.Visible, topBar.Visibility);
                Assert.Equal(2, Grid.GetRowSpan(topBar));
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });

    [Fact]
    public void BrowseDestination_ShowsPlaylistAndProfileHidesCastAndNotifications() =>
        RunSta(() =>
        {
            var topBar = new TopBar { Destination = TopBarContext.Browse };
            Arrange(topBar);

            Assert.Equal(Visibility.Visible, ((FrameworkElement)topBar.FindName("PlaylistButton")).Visibility);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)topBar.FindName("PlaylistPickerButton")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)topBar.FindName("CastButton")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)topBar.FindName("NotificationsButton")).Visibility);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)topBar.FindName("MoreButton")).Visibility);
        });

    [Fact]
    public void MainWindow_MapsMoviesAndSeriesToBrowseContext()
    {
        var source = MainWindowSource();
        Assert.Contains("TopBarContext.Browse", source);
        Assert.Contains("ShellView.Movies or ShellView.Series or ShellView.Live or ShellView.Guide or ShellView.Sports or ShellView.Files or ShellView.Servers => TopBarContext.Browse", source);
    }

    [Fact]
    public void MainWindow_HidesTopBarOnlyForSettings()
    {
        var source = MainWindowSource();
        Assert.Contains("AdaptiveShellHost.IsTopBarVisible = view != ShellView.Settings;", source);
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

    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(1280, 800));
        element.Arrange(new Rect(0, 0, 1280, 800));
        element.UpdateLayout();
    }

    private static System.Collections.Generic.IEnumerable<DependencyObject> Descendants(DependencyObject root)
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
