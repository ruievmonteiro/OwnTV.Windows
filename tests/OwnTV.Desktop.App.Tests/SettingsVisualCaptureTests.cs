using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using OwnTV.Infrastructure.Storage.Mobile;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real <see cref="SettingsView"/> off-screen (STA + RenderTargetBitmap, the
/// established capture pattern) against an isolated temporary database, and writes PNGs under
/// %TEMP%\owntv-capture for manual visual comparison with the Android Settings screens.
/// Asserts only that the render is non-blank (distinct-colour smoke check, same threshold idea
/// as AdaptiveShellCapture); the PNGs are the evidence, inspected by a human/agent.
///
/// The render runs in a child process (this test exe re-invoked on itself with
/// OWNtv_SETTINGS_CAPTURE_CHILD=1): SettingsView needs the real Application resources, and a
/// WPF Application/dispatcher created in the suite process poisons later STA tests
/// ("The Application object is being shut down" / unresolved SettingsRow resource). The child
/// is bounded by a timeout and only our own child tree is ever terminated.
/// </summary>
public sealed class SettingsVisualCaptureTests
{
    private const int WidthDip = 1280;
    private const int HeightDip = 800;
    private const string ChildEnvVar = "OWNtv_SETTINGS_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Settings_RendersOffscreenWithIsolatedDatabase()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string RootPath => Path.Combine(CaptureDir, "windows-settings-root.png");
    private static string GroupPath => Path.Combine(CaptureDir, "windows-settings-group.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var stale in new[] { RootPath, GroupPath })
        {
            try { File.Delete(stale); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(SettingsVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(SettingsVisualCaptureTests).Name);
        Directory.CreateDirectory(isolationRoot);
        start.EnvironmentVariables["OWNTV_TEST_MODE"] = "1";
        start.EnvironmentVariables["OWNTV_DATA_ROOT"] = isolationRoot;

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit((int)ChildTimeout.TotalMilliseconds))
        {
            var windows = EnumerateOwnWindows(process.Id);
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            process.WaitForExit(5000);
            Assert.Fail(
                $"Child capture timed out after {ChildTimeout.TotalSeconds}s and was terminated. " +
                $"Child windows at timeout: [{string.Join(" | ", windows)}]. " +
                $"Stdout tail: {Tail(stdout.Result)} Stderr tail: {Tail(stderr.Result)}");
        }

        Assert.True(process.ExitCode == 0,
            $"Child capture exited {process.ExitCode}. Stdout tail: {Tail(stdout.Result)} Stderr tail: {Tail(stderr.Result)}");
        Assert.True(File.Exists(RootPath), $"Root capture missing: {RootPath}");
        Assert.True(File.Exists(GroupPath), $"Group capture missing: {GroupPath}");
    }

    private static string Tail(string text) =>
        text.Length <= 800 ? text : text[^800..];

    private static List<string> EnumerateOwnWindows(int processId)
    {
        var found = new List<string>();
        try
        {
            var root = AutomationElement.RootElement;
            var condition = new PropertyCondition(AutomationElement.ProcessIdProperty, processId);
            foreach (AutomationElement element in root.FindAll(TreeScope.Children, condition))
            {
                try
                {
                    found.Add($"class={element.Current.ClassName} name='{element.Current.Name}'");
                    CollectTexts(element, found);
                }
                catch
                {
                    // Window closing during enumeration; ignore.
                }
            }
        }
        catch
        {
            // Enumeration is best-effort evidence only.
        }

        return found;
    }

    private static void CollectTexts(AutomationElement element, List<string> into)
    {
        try
        {
            var descendants = element.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition);
            foreach (AutomationElement descendant in descendants)
            {
                try
                {
                    var name = descendant.Current.Name;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        into.Add($"text[{descendant.Current.ClassName}]: {name}");
                    }
                }
                catch
                {
                    // Element gone mid-enumeration; ignore.
                }
            }
        }
        catch
        {
            // Best-effort evidence only.
        }
    }

    private static void RunCaptureDirect()
    {
        // Diagnostic: record any unhandled exception instead of letting a modal error
        // dialog (App's DispatcherUnhandledException handler shows a MessageBox) block us.
        var errorLog = Path.Combine(CaptureDir, "child-unhandled.txt");
        Directory.CreateDirectory(CaptureDir);
        try { File.WriteAllText(errorLog, string.Empty); } catch { /* best effort */ }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(errorLog, "AppDomain: " + e.ExceptionObject + Environment.NewLine); } catch { }
        };

        var tempDir = Path.Combine(Path.GetTempPath(), "owntv-capture",
            "settings-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "core.db");

        var services = CreateIsolatedServices(dbPath);
        Directory.CreateDirectory(CaptureDir);

        try
        {
            RunSta(() =>
            {
                EnsureApplicationResources();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
                {
                    try { File.AppendAllText(errorLog, "Dispatcher: " + e.Exception + Environment.NewLine); } catch { }
                    e.Handled = true;
                };
                UiThemeService.Apply(new GeneralSettings());

                var view = new SettingsView(services);

                // Detached host like the other STA view tests (no Window.Show): explicit
                // Measure/Arrange at the capture size, page colour behind the view.
                // Deliberately NO dispatcher pumping anywhere in this capture (see
                // EnsureApplicationResources): render is synchronous and uses catalog data.
                var host = HostOffscreen(view);

                var groupCards = (Panel)view.FindName("GroupCards");
                Assert.True(groupCards.Children.Count > 0, "Settings root group cards were not created.");
                RenderToPng(host, RootPath);

                // Navigate to a group page with switches/stepper/segmented rows (test-only reflection;
                // OpenRoute is private navigation, no production change).
                typeof(SettingsView)
                    .GetMethod("OpenRoute", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(view, new object?[] { "group:appearance" });
                host.UpdateLayout();

                var groupSections = (Panel)view.FindName("GroupSections");
                Assert.True(groupSections.Children.Count > 0, "Settings group sections were not created.");
                RenderToPng(host, GroupPath);
            });
        }
        finally
        {
            DisposeQuietly(services);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { /* best effort */ }
        }
    }

    private static AppServices CreateIsolatedServices(string dbPath)
    {
        var db = new MobileDatabase(dbPath);
        db.MigrateAsync(CancellationToken.None).GetAwaiter().GetResult();
        SqliteConnection.ClearAllPools();
        return AppServices.CreateAsync(dbPath, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void DisposeQuietly(AppServices services) =>
        services.DisposeAsync().GetAwaiter().GetResult();

    private static Border HostOffscreen(SettingsView view)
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

        // Non-blank smoke check: sample pixels and require real colour variety.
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
            // A pre-existing bare Application (some hosts) has no app resources: fail loudly
            // here instead of letting SettingsView hit an unresolved 'SettingsRow' later.
            Assert.True(current.Resources.Contains("SettingsRow"),
                "Pre-existing Application lacks Settings resources (SettingsRow); " +
                "capture must run in a clean child process.");
            return;
        }

        // The app's own Application subclass loads App.xaml into Application.Current.Resources
        // from its generated InitializeComponent. (Merging App.xaml into a bare Application
        // instead makes the BAML loader instantiate App and throw "more than one instance".)
        // NOTE: constructing App also queues its OnStartup operation on this thread's
        // dispatcher. The capture below must therefore NEVER pump the dispatcher: without a
        // pump the operation never runs (no production-database services, no MainWindow,
        // no modal error dialog). Rendering is fully synchronous (Measure/Arrange/Render).
        var app = new OwnTV.Desktop.App.App();
        _application = app;
        // The generated Main() calls InitializeComponent explicitly; the ctor alone loads nothing.
        app.InitializeComponent();
        Assert.True(_application.Resources.Contains("GeometryButton"),
            $"App resources missing GeometryButton (count={_application.Resources.Count}).");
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
            // No InvokeShutdown: this runs in the disposable child process, and shutting the
            // dispatcher down would poison Application.Current for any later in-process use.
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
