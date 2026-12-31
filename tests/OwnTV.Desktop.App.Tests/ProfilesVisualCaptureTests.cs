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
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real SettingsView profiles leaf off-screen at 1600x1000 in an isolated
/// child process over a synthetic temp database (three profiles: current, kids+PIN,
/// plain). No dispatcher pumping; the async profile load completes synchronously
/// against SQLite (same assumption as the other capture harnesses).
/// </summary>
public sealed class ProfilesVisualCaptureTests
{
    private const int WidthDip = 1600;
    private const int HeightDip = 1000;
    private const string ChildEnvVar = "OWNTV_PROFILES_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Profiles_RendersListAndAddOffscreen()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string ListPath => Path.Combine(CaptureDir, "windows-profiles-list.png");
    private static string AddPath => Path.Combine(CaptureDir, "windows-profiles-add.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var path in new[] { ListPath, AddPath })
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(ProfilesVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(ProfilesVisualCaptureTests).Name);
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
        Assert.True(File.Exists(ListPath), $"Profiles list capture missing: {ListPath}");
        Assert.True(File.Exists(AddPath), $"Profiles add capture missing: {AddPath}");

        var decoder = new PngBitmapDecoder(new Uri(ListPath), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        Assert.Equal(WidthDip, decoder.Frames[0].PixelWidth);
        Assert.Equal(HeightDip, decoder.Frames[0].PixelHeight);
    }

    private static string Tail(string text) =>
        text.Length <= 800 ? text : text[^800..];

    private static void RunCaptureDirect()
    {
        var errorLog = Path.Combine(CaptureDir, "profiles-child-unhandled.txt");
        Directory.CreateDirectory(CaptureDir);
        try { File.WriteAllText(errorLog, string.Empty); } catch { /* best effort */ }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(errorLog, "AppDomain: " + e.ExceptionObject + Environment.NewLine); } catch { }
        };

        var tempDir = Path.Combine(Path.GetTempPath(), "owntv-capture",
            "profiles-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "core.db");

        var db = new MobileDatabase(dbPath);
        db.MigrateAsync(CancellationToken.None).GetAwaiter().GetResult();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var services = AppServices.CreateAsync(dbPath, CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            // Synthetic profiles: the seeded default (current) plus one kids+PIN and one plain.
            services.Profiles.CreateAsync("Bruno", isKids: false, null, CancellationToken.None).GetAwaiter().GetResult();
            services.Profiles.CreateAsync("Carla Kids", isKids: true, "1234", CancellationToken.None).GetAwaiter().GetResult();

            RunSta(() =>
            {
                EnsureApplicationResources();
                UiThemeService.Apply(services.GeneralSettings);

                var view = new SettingsView(services);
                var host = HostOffscreen(view);

                typeof(SettingsView)
                    .GetMethod("OpenRoute", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(view, new object?[] { "leaf:profiles" });
                host.UpdateLayout();

                var sections = (Panel)view.FindName("ProfileSections");
                Assert.True(sections.Children.Count > 0, "Profiles leaf rendered no rows.");
                RenderToPng(host, ListPath);

                // Add-profile form: raise the real Click on the Add button.
                var addButton = FindButton(sections, "Add");
                Assert.NotNull(addButton);
                addButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                host.UpdateLayout();
                RenderToPng(host, AddPath);
            });
        }
        finally
        {
            services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { /* best effort */ }
        }
    }

    private static Button? FindButton(DependencyObject root, string contentFragment)
    {
        Button? found = null;
        void Walk(DependencyObject node)
        {
            if (found is not null)
            {
                return;
            }

            if (node is Button button
                && button.Content is string text
                && text.Contains(contentFragment, StringComparison.OrdinalIgnoreCase))
            {
                found = button;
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
