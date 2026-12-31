using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using OwnTV.Infrastructure.Storage.Mobile;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real ProfilePickerView off-screen at 1600x1000 in an isolated child
/// process over a synthetic temp database (seeded default current, plain "Bruno",
/// kids+PIN "Carla Kids"), and exercises the picker seam: tile activation, PIN
/// gating via ProfileManager.SwitchAsync (wrong PIN stays, right PIN enters),
/// Add tile event, and Esc dismiss only when dismissible (switch overlay).
/// </summary>
public sealed class ProfilePickerCaptureTests
{
    private const int WidthDip = 1600;
    private const int HeightDip = 1000;
    private const string ChildEnvVar = "OWNTV_PICKER_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    // Mobile profileGateRequired (Core ProfileManager.kt:147): >1 profile, or a
    // single profile with a PIN. One unlocked profile enters immediately.
    [Fact]
    public void GateRequired_MatchesMobileRule()
    {
        Assert.False(ProfilePickerView.GateRequired([]));
        Assert.False(ProfilePickerView.GateRequired([new Profile(1, "Solo", false, null)]));
        Assert.True(ProfilePickerView.GateRequired([new Profile(1, "Solo", false, "hash")]));
        Assert.True(ProfilePickerView.GateRequired(
        [
            new Profile(1, "A", false, null),
            new Profile(2, "B", true, null),
        ]));
    }

    [Fact]
    public void Picker_RendersStatesAndGatesPinOffscreen()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string LoadedPath => Path.Combine(CaptureDir, "windows-picker-loaded.png");
    private static string PinPath => Path.Combine(CaptureDir, "windows-picker-pin.png");
    private static string SwitchedPath => Path.Combine(CaptureDir, "windows-picker-switched.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var path in new[] { LoadedPath, PinPath, SwitchedPath })
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(ProfilePickerCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(ProfilePickerCaptureTests).Name);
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
        foreach (var path in new[] { LoadedPath, PinPath, SwitchedPath })
        {
            Assert.True(File.Exists(path), $"Picker capture missing: {path}");
        }

        var decoder = new PngBitmapDecoder(new Uri(LoadedPath), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        Assert.Equal(WidthDip, decoder.Frames[0].PixelWidth);
        Assert.Equal(HeightDip, decoder.Frames[0].PixelHeight);
    }

    private static string Tail(string text) =>
        text.Length <= 800 ? text : text[^800..];

    private static void RunCaptureDirect()
    {
        var errorLog = Path.Combine(CaptureDir, "picker-child-unhandled.txt");
        Directory.CreateDirectory(CaptureDir);
        try { File.WriteAllText(errorLog, string.Empty); } catch { /* best effort */ }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(errorLog, "AppDomain: " + e.ExceptionObject + Environment.NewLine); } catch { }
        };

        var tempDir = Path.Combine(Path.GetTempPath(), "owntv-capture",
            "picker-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "core.db");

        var db = new MobileDatabase(dbPath);
        db.MigrateAsync(CancellationToken.None).GetAwaiter().GetResult();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var services = AppServices.CreateAsync(dbPath, CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            services.Profiles.CreateAsync("Bruno", isKids: false, null, CancellationToken.None).GetAwaiter().GetResult();
            services.Profiles.CreateAsync("Carla Kids", isKids: true, "1234", CancellationToken.None).GetAwaiter().GetResult();
            var defaultProfile = services.Profiles.CurrentAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert.NotNull(defaultProfile);

            RunSta(() =>
            {
                EnsureApplicationResources();
                UiThemeService.Apply(services.GeneralSettings);

                // Hidden 0x0 source solely to construct KeyEventArgs off-screen
                // (the ctor rejects a null PresentationSource; no window is shown).
                using var pickerSource = new HwndSource(new HwndSourceParameters("owntv-picker-test")
                {
                    Width = 0,
                    Height = 0,
                    WindowStyle = 0,
                });
                KeyEventArgs EscapeArgs() =>
                    new(Keyboard.PrimaryDevice, pickerSource, 0, Key.Escape) { RoutedEvent = UIElement.PreviewKeyDownEvent };

                var picker = new ProfilePickerView(services);
                Profile? chosen = null;
                var addRequested = false;
                var closed = false;
                picker.ProfileChosen += (_, p) => chosen = p;
                picker.AddProfileRequested += (_, _) => addRequested = true;
                picker.Closed += (_, _) => closed = true;
                var host = HostOffscreen(picker);

                picker.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
                host.UpdateLayout();

                var tilesPanel = (Panel)picker.FindName("TilesPanel");
                var tiles = FindVisualChildren<Button>(tilesPanel).ToArray();

                // 3 profiles (seeded default + Bruno + Carla Kids) + Add tile.
                Assert.Equal(4, tiles.Length);
                Assert.Contains(tiles, t => AutomationProperties.GetName(t) == "Bruno");
                Assert.Contains(tiles, t => AutomationProperties.GetName(t) == "Carla Kids");
                // Best-effort keyboard focus for the capture (off-screen focus is
                // not guaranteed; the tile template keys its ring off
                // IsKeyboardFocused either way).
                tiles[1].Focus();
                host.UpdateLayout();
                RenderToPng(host, LoadedPath);

                // Esc at the startup gate (not dismissible): nothing happens.
                picker.RaiseEvent(EscapeArgs());
                Assert.False(closed);

                // Locked profile: activating the tile opens the inline PIN sheet;
                // a wrong PIN keeps the picker open with the error (SwitchAsync false).
                var carla = tiles.Single(t => AutomationProperties.GetName(t) == "Carla Kids");
                carla.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                host.UpdateLayout();
                var pinPanel = (StackPanel)picker.FindName("PinPanel");
                Assert.Equal(Visibility.Visible, pinPanel.Visibility);
                var pinBox = (PasswordBox)picker.FindName("PinBox");
                var pinError = (TextBlock)picker.FindName("PinErrorText");
                pinBox.Password = "9999";
                ((Button)picker.FindName("PinConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, pinError.Visibility);
                Assert.Null(chosen);
                host.UpdateLayout();
                RenderToPng(host, PinPath);

                // Right PIN enters via the same SwitchAsync seam; current changes.
                pinBox.Password = "1234";
                ((Button)picker.FindName("PinConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.NotNull(chosen);
                Assert.Equal("Carla Kids", chosen!.Name);
                var nowCurrent = services.Profiles.CurrentAsync(CancellationToken.None).GetAwaiter().GetResult();
                Assert.Equal(chosen.Id, nowCurrent!.Id);

                // Add tile only signals; CRUD stays in the Settings leaf.
                var addTile = tiles.Last();
                addTile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(addRequested);

                // Switch overlay: Esc dismisses.
                picker.AllowDismiss = true;
                picker.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
                host.UpdateLayout();
                picker.RaiseEvent(EscapeArgs());
                Assert.True(closed);

                // After-switch state: current ring follows the active profile.
                RenderToPng(host, SwitchedPath);
            });
        }
        finally
        {
            services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { /* best effort */ }
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var descendant in FindVisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static Border HostOffscreen(ProfilePickerView view)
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
