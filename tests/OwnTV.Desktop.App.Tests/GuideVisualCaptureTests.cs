using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real GuideView off-screen at 1600x1000 in an isolated child process over a
/// synthetic temp database (8 channels, programmes around "now", one selected cell).
/// Seeding goes through the real M3U importer + EpgStore; no dispatcher pumping happens
/// (see LiveVisualCaptureTests for why), and the minute width is set through the same
/// clamp the view's SizeChanged applies in the running app.
/// </summary>
public sealed class GuideVisualCaptureTests
{
    private const int WidthDip = 1600;
    private const int HeightDip = 1000;
    private const string ChildEnvVar = "OWNTV_GUIDE_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Guide_RendersGridAndSelectionOffscreen()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string GridPath => Path.Combine(CaptureDir, "windows-guide-grid.png");
    private static string SelectedPath => Path.Combine(CaptureDir, "windows-guide-selected.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var path in new[] { GridPath, SelectedPath })
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(GuideVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(GuideVisualCaptureTests).Name);
        Directory.CreateDirectory(isolationRoot);
        start.EnvironmentVariables["OWNTV_TEST_MODE"] = "1";
        start.EnvironmentVariables["OWNTV_DATA_ROOT"] = isolationRoot;

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);

        var exited = process.WaitForExit((int)ChildTimeout.TotalMilliseconds);
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            process.WaitForExit(5000);
            Assert.Fail($"Child capture timed out. Stdout: {Tail(stdout.Result)} Stderr: {Tail(stderr.Result)}");
        }

        Assert.True(process.ExitCode == 0,
            $"Child capture exited {process.ExitCode}. Stdout tail: {Tail(stdout.Result)} Stderr tail: {Tail(stderr.Result)}");
        Assert.True(File.Exists(GridPath), $"Guide grid capture missing: {GridPath}");
        Assert.True(File.Exists(SelectedPath), $"Guide selected capture missing: {SelectedPath}");

        var decoder = new PngBitmapDecoder(new Uri(GridPath), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        Assert.Equal(WidthDip, decoder.Frames[0].PixelWidth);
        Assert.Equal(HeightDip, decoder.Frames[0].PixelHeight);
    }

    private static string Tail(string text) =>
        text.Length <= 800 ? text : text[^800..];

    private static void RunCaptureDirect()
    {
        Directory.CreateDirectory(CaptureDir);
        RunSta(() =>
        {
            EnsureApplicationResources();

            var dbPath = Path.Combine(Path.GetTempPath(), "owntv-capture-data", nameof(GuideVisualCaptureTests), "guide-capture.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }

            var ct = CancellationToken.None;
            var seedDb = new MobileDatabase(dbPath);
            seedDb.MigrateAsync(ct).GetAwaiter().GetResult();
            var sourceId = SeedCatalogAsync(seedDb, ct);

            var services = AppServices.CreateAsync(dbPath, ct).GetAwaiter().GetResult();
            UiThemeService.Apply(services.GeneralSettings);
            try
            {
                var view = new GuideView(services);
                var host = HostOf(view);

                // The running app sets _minuteWidth from the viewport on SizeChanged
                // (GuideView.OnSizeChanged); off-screen there is no Loaded/SizeChanged
                // pump, so apply the same clamp directly before refreshing.
                var timeScroll = (ScrollViewer)view.FindName("TimeScroll");
                var minuteWidth = Math.Clamp(timeScroll.ViewportWidth / 120.0, 2.0, 20.0);
                typeof(GuideView)
                    .GetField("_minuteWidth", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(view, minuteWidth);

                view.RefreshAsync().GetAwaiter().GetResult();
                host.UpdateLayout();

                // Structural parity facts (18.1/19.1): 120-minute visible span at the
                // default density, 74-wide Mobile channel column, cell padding 8x5.
                var appliedMinuteWidth = (double)typeof(GuideView)
                    .GetField("_minuteWidth", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(view)!;
                Assert.True(Math.Abs(appliedMinuteWidth - timeScroll.ViewportWidth / 120.0) < 0.6,
                    $"minuteWidth {appliedMinuteWidth} != viewport/120 {timeScroll.ViewportWidth / 120.0} (visible span must be ~120 min)");
                var channelList = (ListBox)view.FindName("ChannelList");
                var outerGrid = (Grid)((Grid)channelList.Parent!).Parent!;
                Assert.Equal(74, outerGrid.ColumnDefinitions[0].Width.Value);

                RenderToPng(host, GridPath);

                // Selected state: raise the real MouseLeftButtonUp routed event on the
                // current ("on now") cell of the first channel row.
                var cellBorder = FindCellBorder(view, cell => cell.Programme is not null && cell.IsNow);
                Assert.NotNull(cellBorder);
                Assert.Equal(new Thickness(8, 5, 8, 5), cellBorder!.Padding);
                cellBorder.RaiseEvent(new MouseButtonEventArgs(
                    Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                    Source = cellBorder,
                });
                host.UpdateLayout();

                // Persistent Mobile top block replaces the floating details card.
                var topBlock = (FrameworkElement)view.FindName("GuideTopBlock");
                Assert.NotNull(topBlock);
                Assert.Equal(Visibility.Visible, topBlock!.Visibility);
                Assert.True(topBlock.ActualHeight >= 88, $"top block collapsed: {topBlock.ActualHeight}");
                Assert.NotNull(view.FindName("TopTitle"));
                Assert.NotNull(view.FindName("WatchButton"));

                RenderToPng(host, SelectedPath);
            }
            finally
            {
                services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    private static long SeedCatalogAsync(MobileDatabase db, CancellationToken ct)
    {
        var playlist = BuildPlaylist();
        var importer = new MobileM3uPlaylistImporter(db);
        var result = importer.ImportAllAsync(
            new PlaylistImportRequest(
                "GuideCapture",
                SourceUrl: "http://127.0.0.1/guide.m3u",
                Content: new MemoryStream(Encoding.UTF8.GetBytes(playlist))),
            null, ct).GetAwaiter().GetResult();
        var sourceId = result.Channels.SourceId;

        var now = DateTimeOffset.UtcNow;
        var programmes = new List<Programme>();
        var keys = new[] { "alpha1", "beta2", "gamma3", "delta4", "epsilon5", "zeta6", "eta7", "theta8" };
        for (var c = 0; c < keys.Length; c++)
        {
            var key = keys[c];
            if (c == keys.Length - 1)
            {
                // Last channel: programmes only later in the window -> left gap cell.
                programmes.Add(new Programme(key, now.AddHours(1), now.AddHours(2), $"Late Show {c + 1}", "Starts later.", null, sourceId));
                programmes.Add(new Programme(key, now.AddHours(2), now.AddHours(3), $"Night Show {c + 1}", null, null, sourceId));
                continue;
            }

            programmes.Add(new Programme(key, now.AddMinutes(-180), now.AddMinutes(-75), $"Morning Magazine {c + 1}", "Past programme for the guide capture.", null, sourceId));
            programmes.Add(new Programme(key, now.AddMinutes(-75), now.AddMinutes(-20), $"News Bulletin {c + 1}", null, null, sourceId));
            programmes.Add(new Programme(key, now.AddMinutes(-20), now.AddMinutes(35), $"Live Now Show {c + 1}", "The programme on now, for the now-line and selection captures.", null, sourceId));
            programmes.Add(new Programme(key, now.AddMinutes(35), now.AddMinutes(105), $"Prime Drama Number {c + 1} With A Rather Long Title For Truncation", "Prime-time drama.", null, sourceId));
            programmes.Add(new Programme(key, now.AddMinutes(105), now.AddMinutes(190), $"Late Movie {c + 1}", null, null, sourceId));
        }

        new MobileEpgStore(db).ApplyAsync(sourceId, new EpgBatch(programmes, now), ct).GetAwaiter().GetResult();
        return sourceId;
    }

    private static string BuildPlaylist()
    {
        var builder = new StringBuilder("#EXTM3U\n");
        builder.Append("#EXTINF:-1 tvg-id=\"alpha1\" group-title=\"News\",Alpha One HD\nhttp://127.0.0.1/alpha1.m3u8\n");
        builder.Append("#EXTINF:-1 tvg-id=\"alpha1\" group-title=\"News\",Alpha One\nhttp://127.0.0.1/alpha1b.m3u8\n");
        builder.Append("#EXTINF:-1 tvg-id=\"beta2\" group-title=\"News\",Beta Two\nhttp://127.0.0.1/beta2.m3u8\n");
        builder.Append("#EXTINF:-1 tvg-id=\"gamma3\" group-title=\"Docs\",Gamma Three\nhttp://127.0.0.1/gamma3.m3u8\n");
        builder.Append("#EXTINF:-1 tvg-id=\"delta4\" group-title=\"Docs\",Delta Four\nhttp://127.0.0.1/delta4.m3u8\n");
        builder.Append("#EXTINF:-1 tvg-id=\"epsilon5\" group-title=\"Sport\",Epsilon Five\nhttp://127.0.0.1/epsilon5.m3u8\n");
        builder.Append("#EXTINF:-1 tvg-id=\"zeta6\" group-title=\"Sport\",Zeta Six\nhttp://127.0.0.1/zeta6.m3u8\n");
        builder.Append("#EXTINF:-1 tvg-id=\"eta7\" group-title=\"Music\",Eta Seven\nhttp://127.0.0.1/eta7.m3u8\n");
        builder.Append("#EXTINF:-1 tvg-id=\"theta8\" group-title=\"Music\",Theta Eight\nhttp://127.0.0.1/theta8.m3u8\n");
        return builder.ToString();
    }

    private static Border? FindCellBorder(DependencyObject root, Func<GuideCell, bool> predicate)
    {
        Border? found = null;
        void Walk(DependencyObject node)
        {
            if (found is not null)
            {
                return;
            }

            if (node is Border border && border.DataContext is GuideCell cell && predicate(cell))
            {
                found = border;
                return;
            }

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                Walk(VisualTreeHelper.GetChild(node, i));
                if (found is not null)
                {
                    return;
                }
            }
        }

        Walk(root);
        return found;
    }

    private static Border HostOf(GuideView view)
    {
        var pageBrush = new SolidColorBrush(Color.FromRgb(0x05, 0x08, 0x0A));
        pageBrush.Freeze();
        var host = new Border
        {
            Width = WidthDip,
            Height = HeightDip,
            Background = pageBrush,
            Child = view,
        };
        host.Measure(new Size(WidthDip, HeightDip));
        host.Arrange(new Rect(0, 0, WidthDip, HeightDip));
        host.UpdateLayout();
        return host;
    }

    private static void RenderToPng(UIElement element, string path)
    {
        var target = new RenderTargetBitmap(WidthDip, HeightDip, 96, 96, PixelFormats.Pbgra32);
        target.Render(element);
        target.Freeze();

        var pixels = new byte[WidthDip * HeightDip * 4];
        target.CopyPixels(pixels, WidthDip * 4, 0);
        var colors = new HashSet<int>();
        for (var i = 0; i < pixels.Length; i += 4 * 16)
        {
            colors.Add(BitConverter.ToInt32(pixels, i));
        }

        Assert.True(colors.Count > 20, $"Render looks blank/uniform ({colors.Count} distinct sampled colors).");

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

        // NEVER pump this thread's dispatcher afterwards (see LiveVisualCaptureTests).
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
