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
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real Servers section off-screen at 1600x1000 in an isolated child process
/// (populated / empty / auth-error status states) over a synthetic temp database. Configs are
/// seeded straight into the config store — the credential vault is never touched and no real
/// server is contacted; the view-model load runs to completion before rendering, so no
/// dispatcher pumping (and no app startup) happens.
/// </summary>
public sealed class ServersVisualCaptureTests
{
    private const int WidthDip = 1600;
    private const int HeightDip = 1000;
    private const string ChildEnvVar = "OWNTV_SERVERS_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Servers_RendersStatesOffscreen()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string PopulatedPath => Path.Combine(CaptureDir, "windows-servers-populated.png");
    private static string EmptyPath => Path.Combine(CaptureDir, "windows-servers-empty.png");
    private static string ErrorPath => Path.Combine(CaptureDir, "windows-servers-error.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var path in new[] { PopulatedPath, EmptyPath, ErrorPath })
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(ServersVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(ServersVisualCaptureTests).Name);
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
        Assert.True(File.Exists(PopulatedPath), $"Servers populated capture missing: {PopulatedPath}");
        Assert.True(File.Exists(EmptyPath), $"Servers empty capture missing: {EmptyPath}");
        Assert.True(File.Exists(ErrorPath), $"Servers error capture missing: {ErrorPath}");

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

            var dbPath = Path.Combine(Path.GetTempPath(), "owntv-capture-data", nameof(ServersVisualCaptureTests), "servers-capture.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }

            var seedDb = new MobileDatabase(dbPath);
            seedDb.MigrateAsync(CancellationToken.None).GetAwaiter().GetResult();
            var seedStore = new MobileRemoteServerConfigStore(seedDb);
            var smb = new RemoteServerConfig("cfg-smb-1", 1, RemoteServerKind.Smb,
                Host: "nas.local", Share: "media", BaseSegments: ["Films"], Username: "alice");
            var jellyfin = new RemoteServerConfig("cfg-jelly-1", 1, RemoteServerKind.Jellyfin,
                ServerUrl: "http://nas.local:8096", Username: "alice", UserId: "user-1", DeviceId: "device-1");
            seedStore.SaveAsync(smb, CancellationToken.None).GetAwaiter().GetResult();
            seedStore.SaveAsync(jellyfin, CancellationToken.None).GetAwaiter().GetResult();

            var services = AppServices.CreateAsync(dbPath, CancellationToken.None).GetAwaiter().GetResult();
            UiThemeService.Apply(services.GeneralSettings);
            try
            {
                RenderPopulated(services);
                RenderEmpty(seedStore, smb, jellyfin, services);
            }
            finally
            {
                services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    private static void RenderPopulated(AppServices services)
    {
        var view = new ServersView(services);
        var vm = GetViewModel(view);
        var load = (Task)typeof(ServersViewModel)
            .GetMethod(nameof(ServersViewModel.LoadAsync))!
            .Invoke(vm, [services.VodLibrary.ProfileId, CancellationToken.None])!;
        load.GetAwaiter().GetResult();

        InvokePrivate(view, "RenderServers");
        if (vm.Selected is { } selected)
        {
            InvokePrivate(view, "FillForm", selected);
        }

        InvokePrivate(view, "SetStatus", TranslationSource.Instance.Get("Servers.Empty").Length > 0 ? "Connected — content loaded." : null, false, true);
        var host = HostOf(view);
        RenderToPng(host, PopulatedPath);

        // Error state: same populated list with the authentication-failed status line
        // in the danger colour (Mobile server-sheet answer line parity).
        InvokePrivate(view, "SetStatus", TranslationSource.Instance.Get("Servers.AuthFailed"), true, false);
        var statusText = (TextBlock)view.FindName("StatusText");
        Assert.Equal((Brush)view.FindResource("StageDangerBrush"), statusText.Foreground);
        host.UpdateLayout();
        RenderToPng(host, ErrorPath);
    }

    private static void RenderEmpty(IRemoteServerConfigStore store, RemoteServerConfig smb, RemoteServerConfig jellyfin, AppServices services)
    {
        store.DeleteAsync(smb.ProfileId, smb.Id, CancellationToken.None).GetAwaiter().GetResult();
        store.DeleteAsync(jellyfin.ProfileId, jellyfin.Id, CancellationToken.None).GetAwaiter().GetResult();

        var view = new ServersView(services);
        var vm = GetViewModel(view);
        var load = (Task)typeof(ServersViewModel)
            .GetMethod(nameof(ServersViewModel.LoadAsync))!
            .Invoke(vm, [services.VodLibrary.ProfileId, CancellationToken.None])!;
        load.GetAwaiter().GetResult();

        InvokePrivate(view, "RenderServers");
        InvokePrivate(view, "SetStatus", TranslationSource.Instance.Get("Servers.Empty"), false, false);
        RenderToPng(HostOf(view), EmptyPath);
    }

    private static ServersViewModel GetViewModel(ServersView view) =>
        (ServersViewModel)typeof(ServersView)
            .GetField("_vm", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(view)!;

    private static Border HostOf(ServersView view)
    {
        var host = new Border
        {
            Width = WidthDip,
            Height = HeightDip,
            Background = Brushes.Black,
            Child = view,
        };
        host.Measure(new Size(WidthDip, HeightDip));
        host.Arrange(new Rect(0, 0, WidthDip, HeightDip));
        host.UpdateLayout();
        return host;
    }

    private static void InvokePrivate(object target, string name, params object?[] args) =>
        target.GetType()
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(method => method.Name == name && method.GetParameters().Length == args.Length)
            .Invoke(target, args);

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
