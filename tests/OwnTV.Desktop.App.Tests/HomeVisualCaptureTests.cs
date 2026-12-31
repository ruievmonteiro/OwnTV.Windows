using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real HomeView off-screen at 1600x1000 in an isolated child process,
/// fed synthetic presentation models (hero carousel + content rows) through the same
/// dependency properties the shell binds. No services, database or dispatcher pumping;
/// artwork is either a synthetic temp PNG over file:// or absent (placeholder path).
/// </summary>
public sealed class HomeVisualCaptureTests
{
    private const int WidthDip = 1600;
    private const int HeightDip = 1000;
    private const string ChildEnvVar = "OWNTV_HOME_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Home_RendersLoadedAndEmptyOffscreen()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string LoadedPath => Path.Combine(CaptureDir, "windows-home-loaded.png");
    private static string EmptyPath => Path.Combine(CaptureDir, "windows-home-empty.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var path in new[] { LoadedPath, EmptyPath })
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(HomeVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(HomeVisualCaptureTests).Name);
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
        Assert.True(File.Exists(LoadedPath), $"Home loaded capture missing: {LoadedPath}");
        Assert.True(File.Exists(EmptyPath), $"Home empty capture missing: {EmptyPath}");

        var decoder = new PngBitmapDecoder(new Uri(LoadedPath), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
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
            UiThemeService.Apply(new OwnTV.Core.Ports.GeneralSettings());

            var artDir = Path.Combine(Path.GetTempPath(), "owntv-capture-data", nameof(HomeVisualCaptureTests), "art");
            Directory.CreateDirectory(artDir);
            var backdropUri = WriteSyntheticPng(Path.Combine(artDir, "backdrop.png"), 0x2A, 0x4A, 0x5E);
            var stillUri = WriteSyntheticPng(Path.Combine(artDir, "still.png"), 0x5E, 0x3A, 0x2A);
            var posterUri = WriteSyntheticPng(Path.Combine(artDir, "poster.png"), 0x2A, 0x5E, 0x46);

            // Loaded state: hero carousel + keep-watching stills + continue-watching posters,
            // mirroring the Android Home rows (missing artwork stays null = placeholder path).
            var loaded = new HomeView { ShowMockChrome = false, Width = WidthDip, Height = HeightDip, AvailableWidthDip = WidthDip };
            loaded.Heroes =
            [
                new HomeHeroItem("TRENDING #1", "Alpha Movie", "2024 · Drama · ★ 8.7", "A synthetic hero synopsis for the Home capture harness, long enough to wrap over two lines in the hero copy block.",
                    backdropUri, null, null, null, false, false, VodKind.Movie, 1, new VodKey(1, "hero-1"), "8.7"),
                new HomeHeroItem("TRENDING #2", "Beta Series", "2025 · Comedy · ★ 9.1", "Second synthetic hero.",
                    null, null, null, null, false, true, VodKind.Series, 2, new VodKey(1, "hero-2"), "9.1"),
            ];
            loaded.ActiveHeroIndex = 0;
            loaded.HeroLoadingState = HomeLoadingState.Loaded;
            loaded.RowsLoadingState = HomeLoadingState.Loaded;
            loaded.ContentRows = new HomeContentRows(
                KeepWatching:
                [
                    new HomeContentItem(new VodKey(1, "kw-1"), "Continue Film One", "1 h 56 min left", stillUri, 0.35, 2100, true, "8.2", false, VodKind.Movie, false, null, null),
                    new HomeContentItem(new VodKey(1, "kw-2"), "Live Channel Two", "Last watched 4 days ago", null, 0, 0, false, "", false, VodKind.Movie, false, null, null),
                    new HomeContentItem(new VodKey(1, "kw-3"), "Series Three", "S1 E4 · 22 min left", null, 0.6, 1320, false, "", false, VodKind.Series, true, 1, 4),
                ],
                FavoriteMovies: [],
                FavoriteSeries: [],
                ContinueWatchingMovies:
                [
                    new HomeContentItem(new VodKey(1, "cw-1"), "Poster Movie One", "", posterUri, 0.35, 2100, true, "8.7", false, VodKind.Movie, false, null, null),
                    new HomeContentItem(new VodKey(1, "cw-2"), "Poster Movie Two", "", null, 0.8, 4800, false, "", false, VodKind.Movie, false, null, null),
                ],
                ContinueWatchingSeries: []);
            var loadedHost = HostOf(loaded);
            var heroGrid = (Grid)loaded.FindName("HeroGrid");
            Assert.True(loaded.ActualWidth > 0 && loaded.ActualHeight > 0,
                $"loaded view size {loaded.ActualWidth}x{loaded.ActualHeight}, heroVis={heroGrid?.Visibility}, heroH={heroGrid?.ActualHeight}");
            Assert.NotNull(heroGrid);
            Assert.Equal(Visibility.Visible, heroGrid!.Visibility);
            Assert.True(heroGrid.ActualHeight > 100, $"hero grid collapsed: {heroGrid.ActualHeight}");
            RenderToPng(loadedHost, LoadedPath);

            // Empty state: no heroes, no rows, idle (hero collapses, rows area shows its empty treatment).
            var empty = new HomeView { ShowMockChrome = false, Width = WidthDip, Height = HeightDip, AvailableWidthDip = WidthDip };
            empty.Heroes = [];
            empty.HeroLoadingState = HomeLoadingState.Idle;
            empty.RowsLoadingState = HomeLoadingState.Loaded;
            empty.ContentRows = new HomeContentRows([], [], [], [], []);
            RenderToPng(HostOf(empty), EmptyPath);
        });
    }

    private static string WriteSyntheticPng(string path, byte r, byte g, byte b)
    {
        const int w = 320, h = 180;
        var pixels = new byte[w * h * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }

        var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
        return new Uri(path).AbsoluteUri;
    }

    private static Border HostOf(HomeView view)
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

        // Artwork (file:// bitmaps) decodes asynchronously and cannot arrive without
        // pumping the dispatcher (forbidden in this harness), so loaded renders are
        // mostly the dark stage palette + text: a small colour count is expected.
        // Structural presence is asserted by the caller instead.
        Assert.True(colors.Count > 3, $"Render looks blank/uniform ({colors.Count} distinct sampled colors).");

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
