using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real Files browser off-screen at 1600x1000 in an isolated child process
/// (populated / empty / error states), for visual comparison with Mobile's FilesScreen.
/// No window is hosted, no load is started (<c>Show()</c> is never called) and no database is
/// touched: rows are fed through the view's own render methods with synthetic entries.
/// </summary>
public sealed class FilesVisualCaptureTests
{
    private const int WidthDip = 1600;
    private const int HeightDip = 1000;
    private const string ChildEnvVar = "OWNTV_FILES_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Files_RendersStatesOffscreen()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string PopulatedPath => Path.Combine(CaptureDir, "windows-files-populated.png");
    private static string EmptyPath => Path.Combine(CaptureDir, "windows-files-empty.png");
    private static string ErrorPath => Path.Combine(CaptureDir, "windows-files-error.png");
    private static string LoadingPath => Path.Combine(CaptureDir, "windows-files-loading.png");
    private static string SmallPath => Path.Combine(CaptureDir, "windows-files-small.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var path in new[] { PopulatedPath, EmptyPath, ErrorPath, LoadingPath, SmallPath })
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(FilesVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(FilesVisualCaptureTests).Name);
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
        Assert.True(File.Exists(PopulatedPath), $"Files populated capture missing: {PopulatedPath}");
        Assert.True(File.Exists(EmptyPath), $"Files empty capture missing: {EmptyPath}");
        Assert.True(File.Exists(ErrorPath), $"Files error capture missing: {ErrorPath}");
        Assert.True(File.Exists(LoadingPath), $"Files loading capture missing: {LoadingPath}");
        Assert.True(File.Exists(SmallPath), $"Files small capture missing: {SmallPath}");

        var decoder = new PngBitmapDecoder(new Uri(PopulatedPath), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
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
            UiThemeService.Apply(new GeneralSettings());

            RenderState(PopulatedPath, populated: true, empty: false, error: false);
            RenderState(EmptyPath, populated: false, empty: true, error: false);
            RenderState(ErrorPath, populated: false, empty: false, error: true);
            RenderState(LoadingPath, populated: false, empty: false, error: false, loading: true);
            RenderState(SmallPath, populated: true, empty: false, error: false, widthDip: 960, heightDip: 600);
        });
    }

    private static void RenderState(
        string path, bool populated, bool empty, bool error,
        bool loading = false, int widthDip = WidthDip, int heightDip = HeightDip)
    {
        var view = new FilesView(CreateServicesShell());
        var root = Path.Combine(Path.GetTempPath(), "owntv-files-capture-root");
        var films = Path.Combine(root, "Films");
        var state = new FilesNavigationState(root);
        if (populated)
        {
            state.Enter(films);
        }

        SetPrivateField(view, "_state", state);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entries = populated
            ? new List<LocalFile>
            {
                new(Path.Combine(films, "2024"), "2024", LocalFileKind.Folder, null, now - 86_400_000),
                new(Path.Combine(films, "b.mkv"), "b.mkv", LocalFileKind.Video, 200, now - 3_600_000),
                new(Path.Combine(films, "A.mp4"), "A.mp4", LocalFileKind.Video, 100, now),
                new(Path.Combine(films, "song.mp3"), "song.mp3", LocalFileKind.Audio, 50, now),
            }
            : [];
        SetPrivateField(view, "_listing", error ? null : new FileListing(entries));

        InvokePrivate(view, "RenderBreadcrumbs");
        if (!error)
        {
            var progress = populated && entries.Count > 0
                ? new Dictionary<string, LocalFileProgress>
                {
                    [entries[1].Location] = new LocalFileProgress(
                        1, entries[1].Location, 200, 123_000, 600_000, now),
                }
                : new Dictionary<string, LocalFileProgress>();
            InvokePrivate(view, "RenderRows", progress);
        }

        var t = TranslationSource.Instance;
        InvokePrivate(view, "SetStatus",
            error ? t.Get("Common.Error", "Access to the path is denied (synthetic)")
                : empty ? t.Get("Files.Empty")
                : loading ? t.Get("Files.Loading")
                : null,
            error);
        InvokePrivate(view, "UpdateSortChrome", false);

        var host = new Border
        {
            Width = widthDip,
            Height = heightDip,
            Background = Brushes.Black,
            Child = view,
        };
        host.Measure(new Size(widthDip, heightDip));
        host.Arrange(new Rect(0, 0, widthDip, heightDip));
        host.UpdateLayout();
        RenderToPng(host, path, widthDip, heightDip);
    }

    private static AppServices CreateServicesShell()
    {
        var services = (AppServices)RuntimeHelpers.GetUninitializedObject(typeof(AppServices));
        typeof(AppServices).GetProperty(nameof(AppServices.GeneralSettings))!
            .SetValue(services, new GeneralSettings());
        return services;
    }

    private static void SetPrivateField(object target, string name, object? value) =>
        target.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(target, value);

    private static void InvokePrivate(object target, string name, params object?[] args) =>
        target.GetType()
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(method => method.Name == name && method.GetParameters().Length == args.Length)
            .Invoke(target, args);

    private static void RenderToPng(UIElement element, string path, int widthDip = WidthDip, int heightDip = HeightDip)
    {
        var target = new RenderTargetBitmap(widthDip, heightDip, 96, 96, PixelFormats.Pbgra32);
        target.Render(element);
        target.Freeze();

        var pixels = new byte[widthDip * heightDip * 4];
        target.CopyPixels(pixels, widthDip * 4, 0);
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
