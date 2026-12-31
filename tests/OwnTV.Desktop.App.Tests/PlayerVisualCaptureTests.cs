using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real player chrome (the <c>OverlayRoot</c> grid inside <see cref="PlayerView"/>'s
/// popup) off-screen at 1600x1000 in an isolated child process, for visual comparison with the
/// Android Tablet Player. No native playback is initialized: the view is never hosted in a
/// Window (so <c>Loaded</c> never fires, the <see cref="MpvHost"/> HWND is never created and
/// libmpv is never loaded), <c>PlayAsync</c> is never called, and no service or database is
/// touched. The chrome is fed synthetic metadata through the same private <c>ApplyMetadata</c>
/// the shell path uses, and the popup content is reparented into an off-screen host because a
/// closed <see cref="Popup"/> never renders into a <see cref="RenderTargetBitmap"/>.
/// </summary>
public sealed class PlayerVisualCaptureTests
{
    private const int WidthDip = 1600;
    private const int HeightDip = 1000;
    private const string ChildEnvVar = "OWNtv_PLAYER_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Player_RendersChromeOffscreenWithoutNativePlayback()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string RootPath => Path.Combine(CaptureDir, "windows-player.png");
    private static string PausedPath => Path.Combine(CaptureDir, "windows-player-paused.png");
    private static string ErrorPath => Path.Combine(CaptureDir, "windows-player-error.png");
    private static string BufferingPath => Path.Combine(CaptureDir, "windows-player-buffering.png");
    private static string StalledPath => Path.Combine(CaptureDir, "windows-player-stalled.png");
    private static string AudioMenuPath => Path.Combine(CaptureDir, "windows-player-audio-menu.png");
    private static string SubtitleMenuPath => Path.Combine(CaptureDir, "windows-player-subtitle-menu.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        try { File.Delete(RootPath); } catch { /* best effort */ }

        foreach (var path in new[] { RootPath, PausedPath, ErrorPath, BufferingPath, StalledPath, AudioMenuPath, SubtitleMenuPath })
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(PlayerVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(PlayerVisualCaptureTests).Name);
        Directory.CreateDirectory(isolationRoot);
        start.EnvironmentVariables["OWNTV_TEST_MODE"] = "1";
        start.EnvironmentVariables["OWNTV_DATA_ROOT"] = isolationRoot;

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit((int)ChildTimeout.TotalMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            process.WaitForExit(5000);
            Assert.Fail(
                $"Child capture timed out after {ChildTimeout.TotalSeconds}s and was terminated. " +
                $"Stdout tail: {Tail(stdout.Result)} Stderr tail: {Tail(stderr.Result)}");
        }

        Assert.True(process.ExitCode == 0,
            $"Child capture exited {process.ExitCode}. Stdout tail: {Tail(stdout.Result)} Stderr tail: {Tail(stderr.Result)}");
        Assert.True(File.Exists(RootPath), $"Player capture missing: {RootPath}");
        Assert.True(File.Exists(PausedPath), $"Player paused capture missing: {PausedPath}");
        Assert.True(File.Exists(ErrorPath), $"Player error capture missing: {ErrorPath}");
        Assert.True(File.Exists(BufferingPath), $"Player buffering capture missing: {BufferingPath}");
        Assert.True(File.Exists(StalledPath), $"Player stalled capture missing: {StalledPath}");
        Assert.True(File.Exists(AudioMenuPath), $"Player audio menu capture missing: {AudioMenuPath}");
        Assert.True(File.Exists(SubtitleMenuPath), $"Player subtitle menu capture missing: {SubtitleMenuPath}");

        var decoder = new PngBitmapDecoder(new Uri(RootPath), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        Assert.Equal(WidthDip, decoder.Frames[0].PixelWidth);
        Assert.Equal(HeightDip, decoder.Frames[0].PixelHeight);
    }

    private static string Tail(string text) =>
        text.Length <= 800 ? text : text[^800..];

    private static void RunCaptureDirect()
    {
        var errorLog = Path.Combine(CaptureDir, "player-child-unhandled.txt");
        Directory.CreateDirectory(CaptureDir);
        try { File.WriteAllText(errorLog, string.Empty); } catch { /* best effort */ }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(errorLog, "AppDomain: " + e.ExceptionObject + Environment.NewLine); } catch { }
        };

        RunSta(() =>
        {
            EnsureApplicationResources();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
            {
                try { File.AppendAllText(errorLog, "Dispatcher: " + e.Exception + Environment.NewLine); } catch { }
                e.Handled = true;
            };
            UiThemeService.Apply(new GeneralSettings());

            var view = new PlayerView(CreateServicesShell());

            // Synthetic "now playing" metadata through the view's own metadata path. _logoUrl
            // stays null, so the logo shows the in-memory monogram fallback and no cache or
            // network load is started.
            SetPrivateField(view, "_title", "RTP 1 PT");
            SetPrivateField(view, "_channel",
                new Channel(new ChannelId(1, "6185#rtp1"), "RTP 1 PT", 10,
                    "http://example.invalid/rtp1.m3u8", null, false, false, 0));
            typeof(PlayerView)
                .GetMethod("ApplyMetadata", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(view, null);

            Assert.NotNull(FindNamed(view, "PlayPauseButton"));
            Assert.NotNull(FindNamed(view, "TimelineSlider"));
            Assert.NotNull(FindNamed(view, "BackButton"));

            // Live band parity (19.4): no seek bar and no GO LIVE at the live edge
            // (offset 0); the CURRENT TIME plate is shown. In VOD the slider and
            // time caps return and the clock plate hides.
            InvokePrivate(view, "UpdateTimeline");
            Assert.Equal(Visibility.Collapsed, ((UIElement)FindNamed(view, "TimelineSlider")!).Visibility);
            Assert.Equal(Visibility.Collapsed, ((UIElement)FindNamed(view, "GoLiveButton")!).Visibility);
            Assert.Equal(Visibility.Visible, ((UIElement)FindNamed(view, "PlayerClockCard")!).Visibility);

            SetPrivateField(view, "_vodMode", true);
            InvokePrivate(view, "UpdateTimeline");
            Assert.Equal(Visibility.Visible, ((UIElement)FindNamed(view, "TimelineSlider")!).Visibility);
            Assert.Equal(Visibility.Collapsed, ((UIElement)FindNamed(view, "PlayerClockCard")!).Visibility);
            Assert.Equal(Visibility.Collapsed, ((UIElement)FindNamed(view, "GoLiveButton")!).Visibility);

            // Rewound into the catch-up offset: GO LIVE returns (Mobile goLiveAction).
            SetPrivateField(view, "_vodMode", false);
            SetPrivateField(view, "_timeshiftOffsetSeconds", 300);
            InvokePrivate(view, "UpdateTimeline");
            Assert.Equal(Visibility.Visible, ((UIElement)FindNamed(view, "GoLiveButton")!).Visibility);
            SetPrivateField(view, "_timeshiftOffsetSeconds", 0);
            InvokePrivate(view, "UpdateTimeline");

            // Clock plate contents (ShowOverlay sets both in the real shell path;
            // off-screen there is no overlay activity to trigger it).
            ((TextBlock)FindNamed(view, "PlayerClockText")!).Text = "02:31";
            ((TextBlock)FindNamed(view, "PlayerClockDateText")!).Text = "Thu, Dec 31";

            // Safety evidence: the view was never hosted in a Window, so Loaded never fired
            // (no playback start attempt) and the MpvHost HWND was never created.
            Assert.Null(Window.GetWindow(view));
            Assert.False(view.IsLoaded);

            var metrics = (ShellMetrics)view.FindResource("PlayerMetrics");
            metrics.Width = WidthDip;
            metrics.Height = HeightDip;

            // The chrome lives in a closed Popup, which does not render off-screen; reparent
            // the popup content (this test instance only) into the off-screen host instead.
            var popup = (Popup)FindNamed(view, "PlayerOverlay")!;
            var overlay = (Grid)FindNamed(view, "OverlayRoot")!;
            popup.Child = null;

            var host = new Border
            {
                Width = WidthDip,
                Height = HeightDip,
                Background = Brushes.Black,
                Child = overlay,
            };
            host.Measure(new Size(WidthDip, HeightDip));
            host.Arrange(new Rect(0, 0, WidthDip, HeightDip));
            host.UpdateLayout();

            RenderToPng(host, RootPath);

            // Paused state (14.5): transport icon flips to play through the view's own method.
            SetPrivateField(view, "_paused", true);
            typeof(PlayerView)
                .GetMethod("UpdateTransportButton", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(view, null);
            host.UpdateLayout();
            RenderToPng(host, PausedPath);

            // Buffering state (16.5): spinner dock from the engine's IsBuffering state,
            // driven through the view's own RefreshLoadingChrome.
            SetPrivateField(view, "_state", new PlaybackState(
                false, false, TimeSpan.Zero, TimeSpan.Zero, 0, 0, null, IsBuffering: true));
            InvokePrivate(view, "RefreshLoadingChrome");
            Assert.Equal(Visibility.Visible, ((UIElement)FindNamed(view, "BufferingIndicator")!).Visibility);
            host.UpdateLayout();
            RenderToPng(host, BufferingPath);

            // Stalled live state (16.5): spinner plus the reconnecting notice line.
            SetPrivateField(view, "_state", new PlaybackState(
                false, false, TimeSpan.Zero, TimeSpan.Zero, 0, 0, null,
                StalledSinceMs: Environment.TickCount64 - 15_000));
            InvokePrivate(view, "RefreshLoadingChrome");
            Assert.Equal(Visibility.Visible, ((UIElement)FindNamed(view, "BufferingIndicator")!).Visibility);
            Assert.Equal(Visibility.Visible, ((UIElement)FindNamed(view, "ReconnectNotice")!).Visibility);
            host.UpdateLayout();
            RenderToPng(host, StalledPath);

            // Menus (16.5): synthetic track lists through the real panels, current track
            // preselected as the view's own load/preselect paths leave it.
            SetPrivateField(view, "_state", new PlaybackState(false, false, TimeSpan.Zero, TimeSpan.Zero, 0, 0, null));
            InvokePrivate(view, "RefreshLoadingChrome");
            var audioList = (ListBox)FindNamed(view, "AudioList")!;
            audioList.Items.Add(new ListBoxItem { Tag = "1", Content = "English" });
            var germanAudio = new ListBoxItem { Tag = "2", Content = "Deutsch" };
            audioList.Items.Add(germanAudio);
            audioList.SelectedItem = germanAudio;
            InvokePrivate(view, "OpenPanel", FindNamed(view, "AudioPanel"));
            host.UpdateLayout();
            RenderToPng(host, AudioMenuPath);
            InvokePrivate(view, "ClosePanels");

            var subtitleList = (ListBox)FindNamed(view, "SubtitleList")!;
            subtitleList.Items.Add(new ListBoxItem { Tag = "no", Content = "Off" });
            subtitleList.Items.Add(new ListBoxItem { Tag = "1", Content = "English" });
            var germanSub = new ListBoxItem { Tag = "2", Content = "Deutsch" };
            subtitleList.Items.Add(germanSub);
            subtitleList.SelectedItem = germanSub;
            InvokePrivate(view, "OpenPanel", FindNamed(view, "SubtitlePanel"));
            host.UpdateLayout();
            RenderToPng(host, SubtitleMenuPath);
            InvokePrivate(view, "ClosePanels");

            // Error state (14.5): the real error panel with its retry affordance.
            typeof(PlayerView)
                .GetMethod("ShowError", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(view, ["Stream error (synthetic)"]);
            host.UpdateLayout();
            RenderToPng(host, ErrorPath);
        });
    }

    /// <summary>
    /// An <see cref="AppServices"/> shell that never runs its constructor: no database, no
    /// stores, no files. <see cref="PlayerView"/>'s constructor only subscribes to
    /// <c>GeneralSettingsChanged</c> (a null event backing field is fine) and reads
    /// <c>GeneralSettings</c>, so an in-memory settings object is all it needs.
    /// </summary>
    private static AppServices CreateServicesShell()
    {
        var services = (AppServices)RuntimeHelpers.GetUninitializedObject(typeof(AppServices));
        typeof(AppServices).GetProperty(nameof(AppServices.GeneralSettings))!
            .SetValue(services, new GeneralSettings());
        return services;
    }

    private static object? FindNamed(FrameworkElement view, string name)
    {
        object? found = view.FindName(name);
        if (found is not null)
        {
            return found;
        }

        return typeof(PlayerView)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
            ?.GetValue(view);
    }

    private static void InvokePrivate(object target, string name, params object?[] args) =>
        target.GetType()
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(target, args);

    private static void SetPrivateField(object target, string name, object? value) =>
        target.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(target, value);

    private static void RenderToPng(UIElement element, string path)
    {
        var target = new RenderTargetBitmap(WidthDip, HeightDip, 96, 96, PixelFormats.Pbgra32);
        target.Render(element);
        target.Freeze();

        var pixels = new byte[WidthDip * HeightDip * 4];
        target.CopyPixels(pixels, WidthDip * 4, 0);
        var colors = new HashSet<int>();
        var opaque = 0;
        var total = 0;
        for (var i = 0; i < pixels.Length; i += 4 * 16)
        {
            colors.Add(BitConverter.ToInt32(pixels, i));
            if (pixels[i + 3] == 255)
            {
                opaque++;
            }
            total++;
        }

        Assert.True(colors.Count > 100, $"Render looks blank/uniform ({colors.Count} distinct sampled colors).");
        Assert.True(total == 0 || (double)opaque / total > 0.5, "Render is mostly transparent.");

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }

    private static WpfApplication? _application;

    private static void EnsureApplicationResources()
    {
        if (WpfApplication.Current is { } current)
        {
            Assert.True(current.Resources.Contains("SheetTreeButton"),
                "Pre-existing Application lacks app resources (SheetTreeButton); " +
                "capture must run in a clean child process.");
            return;
        }

        // NEVER pump this thread's dispatcher afterwards: constructing App queues its
        // OnStartup operation, and pumping would execute real app startup (production
        // services + MainWindow + modal error dialog in this host). Rendering below is
        // fully synchronous.
        var app = new OwnTV.Desktop.App.App();
        _application = app;
        app.InitializeComponent();
        Assert.True(_application.Resources.Contains("SheetTreeButton"),
            $"App resources missing SheetTreeButton (count={_application.Resources.Count}).");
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
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
