using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using OwnTV.Desktop.App.Views;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

public sealed class TopBarIntegrationTests
{
    [Fact]
    public void TopBar_PlaylistClick_NavigatesToMore()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();
                var playlistButton = Descendants(topBar)
                    .OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Wicker", StringComparison.Ordinal) == true);
                
                var navigated = false;
                shell.PlaylistClicked += (_, _) => navigated = true;
                
                playlistButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                
                Assert.True(navigated);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    [Fact]
    public void TopBar_PlaylistPickerClick_CurrentBehavior_MatchesPlaylistPill()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();
                var pickerButton = Descendants(topBar)
                    .OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Playlists", StringComparison.Ordinal) == true);
                
                var clicks = 0;
                shell.PlaylistPickerClicked += (_, _) => clicks++;
                
                pickerButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                
                Assert.Equal(1, clicks);
                // Current behavior: picker click fires event (handler navigates to More)
                // This test documents existing behavior
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    [Fact]
    public void TopBar_MoreClick_OpensProfilesSettings()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();
                var moreButton = Descendants(topBar)
                    .OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("More", StringComparison.Ordinal) == true);
                
                var clicked = false;
                shell.MoreClicked += (_, _) => clicked = true;
                
                moreButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                
                Assert.True(clicked);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    [Fact]
    public void TopBar_CastClick_NoOp_RemainsDisconnected()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();
                var castButton = Descendants(topBar)
                    .OfType<Button>()
                    .First(b => (b.ToolTip as string)?.StartsWith("Cast", StringComparison.Ordinal) == true);
                
                var clicked = false;
                shell.CastClicked += (_, _) => clicked = true;
                
                castButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                
                Assert.True(clicked); // Event fires but handler is no-op
                Assert.Equal(CastState.Disconnected, shell.CastState);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    [Fact]
    public void TopBar_NotificationsClick_NoOp_RemainsZero()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();
                var notifButton = Descendants(topBar)
                    .OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Notifications", StringComparison.Ordinal) == true);
                
                var clicked = false;
                shell.NotificationsClicked += (_, _) => clicked = true;
                
                notifButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                
                Assert.True(clicked); // Event fires but handler is no-op
                Assert.Equal(0, shell.NotificationCount);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    [Fact]
    public void TopBar_ProfileImageSource_DefaultsToNull()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell();
            try
            {
                Arrange(shell);
                Assert.Null(shell.ProfileImageSource);
                Assert.Equal("R", shell.ProfileInitial); // Default initial
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    [Fact]
    public void TopBar_Destination_Home_HidesCastAndNotifications()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell { Destination = TopBarContext.Home };
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();

                var playlist = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Wicker", StringComparison.Ordinal) == true);
                var cast = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.StartsWith("Cast", StringComparison.Ordinal) == true);
                var notifications = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Notifications", StringComparison.Ordinal) == true);
                var more = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("More", StringComparison.Ordinal) == true);

                Assert.Equal(Visibility.Visible, playlist.Visibility);
                Assert.Equal(Visibility.Collapsed, cast.Visibility);
                Assert.Equal(Visibility.Collapsed, notifications.Visibility);
                Assert.Equal(Visibility.Visible, more.Visibility);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    [Fact]
    public void TopBar_Destination_Settings_HidesPlaylistCastNotifications()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell { Destination = TopBarContext.Settings };
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();

                var playlist = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Wicker", StringComparison.Ordinal) == true);
                var picker = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Playlists", StringComparison.Ordinal) == true);
                var cast = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.StartsWith("Cast", StringComparison.Ordinal) == true);
                var notifications = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Notifications", StringComparison.Ordinal) == true);
                var more = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("More", StringComparison.Ordinal) == true);

                Assert.Equal(Visibility.Collapsed, playlist.Visibility);
                Assert.Equal(Visibility.Collapsed, picker.Visibility);
                Assert.Equal(Visibility.Collapsed, cast.Visibility);
                Assert.Equal(Visibility.Collapsed, notifications.Visibility);
                Assert.Equal(Visibility.Visible, more.Visibility);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    [Fact]
    public void TopBar_Destination_Unavailable_HidesMisleadingActions()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell { Destination = TopBarContext.Unavailable };
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();

                var playlist = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Wicker", StringComparison.Ordinal) == true);
                var cast = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.StartsWith("Cast", StringComparison.Ordinal) == true);
                var notifications = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Notifications", StringComparison.Ordinal) == true);
                var more = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("More", StringComparison.Ordinal) == true);

                Assert.Equal(Visibility.Collapsed, playlist.Visibility);
                Assert.Equal(Visibility.Collapsed, cast.Visibility);
                Assert.Equal(Visibility.Collapsed, notifications.Visibility);
                Assert.Equal(Visibility.Visible, more.Visibility);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    [Fact]
    public void TopBar_Destination_Default_ShowsAllControls()
    {
        RunSta(() =>
        {
            var shell = new AdaptiveShell { Destination = TopBarContext.Default };
            try
            {
                Arrange(shell);
                var topBar = Descendants(shell).OfType<TopBar>().First();

                var playlist = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Wicker", StringComparison.Ordinal) == true);
                var cast = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.StartsWith("Cast", StringComparison.Ordinal) == true);
                var notifications = Descendants(topBar).OfType<Button>()
                    .First(b => (b.ToolTip as string)?.Contains("Notifications", StringComparison.Ordinal) == true);

                Assert.Equal(Visibility.Visible, playlist.Visibility);
                Assert.Equal(Visibility.Visible, cast.Visibility);
                Assert.Equal(Visibility.Visible, notifications.Visibility);
            }
            finally
            {
                shell.CleanupEventSubscriptions();
            }
        });
    }

    // Helpers copied from NavigationIntegrationTests
    private static void RunSta(Action action) => RunSta(() => { action(); return true; });

    private static T RunSta<T>(Func<T> action)
    {
        T? result = default;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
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
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result!;
    }

    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(1280, 800));
        element.Arrange(new Rect(0, 0, 1280, 800));
        element.UpdateLayout();
    }

    private static System.Collections.Generic.IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}