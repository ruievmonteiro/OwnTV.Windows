using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real <see cref="LiveView"/> off-screen (STA + RenderTargetBitmap) in an isolated
/// child process, fed synthetic provider nodes through the same public SetProviders contract the
/// shell uses. No services and no database are involved, and the dispatcher is never pumped
/// (see SettingsVisualCaptureTests for why pumping must be avoided: it would run App.OnStartup).
/// PNGs land under %TEMP%\owntv-capture for visual comparison with the Android Live screen.
/// </summary>
public sealed class LiveVisualCaptureTests
{
    private const int WidthDip = 1280;
    private const int HeightDip = 800;
    private const string ChildEnvVar = "OWNtv_LIVE_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Live_RendersOffscreenWithSyntheticProviders()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string RootPath => Path.Combine(CaptureDir, "windows-live-before.png");
    private static string PreviewPath => Path.Combine(CaptureDir, "windows-live-preview.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var stale in new[] { RootPath, PreviewPath })
        {
            try { File.Delete(stale); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(LiveVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(LiveVisualCaptureTests).Name);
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
        Assert.True(File.Exists(RootPath), $"Live capture missing: {RootPath}");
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
        var errorLog = Path.Combine(CaptureDir, "live-child-unhandled.txt");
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

            var view = new LiveView();
            view.SetProviders(SyntheticProviders());

            // Channels visible (depth 3), mirroring a user who expanded the tree. No pumping:
            // the tree was built synchronously by SetProviders from the synthetic nodes.
            typeof(LiveView)
                .GetMethod("SetDepth", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(view, new object[] { 3 });

            var host = HostOffscreen(view);
            var treeHost = (Panel)view.FindName("TreeHost");
            Assert.True(treeHost.Children.Count > 0, "Live tree was not built.");
            RenderToPng(host, RootPath);

            // Selected-channel presentation (S2 preview pane): invoke the private presenter
            // with the first synthetic channel node, then render again. Before S2 this method
            // does not exist; the reflection lookup is best-effort for the before capture.
            var presenter = typeof(LiveView)
                .GetMethod("ShowPreview", BindingFlags.NonPublic | BindingFlags.Instance);
            // Fase 6.2: synthetic EPG delegate (no DB) so the preview capture proves the
            // now/next line rendering; a completed task applies inline without pumping.
            var epgNow = DateTimeOffset.UtcNow;
            view.EpgNowNextProvider = (channel, ct) => Task.FromResult<(Programme? Now, Programme? Next)>((
                new Programme("6185", epgNow.AddMinutes(-30), epgNow.AddMinutes(30), "Synthetic Programme", null, null),
                new Programme("6185", epgNow.AddMinutes(30), epgNow.AddMinutes(90), "Synthetic Next", null, null)));
            var firstLeaf = SyntheticProviders()[0].Categories[0].Channels[0];
            if (presenter is not null)
            {
                presenter.Invoke(view, new object[] { firstLeaf });
                host.UpdateLayout();
                RenderToPng(host, PreviewPath);
            }
        });
    }

    private static IReadOnlyList<ProviderNode> SyntheticProviders()
    {
        Channel Make(string nativeId, string name, string url, bool catchup, int catchupDays = 0) =>
            new(new ChannelId(1, nativeId), name, 10, url, null, false, catchup, catchupDays);

        var portugal = new CategoryNode(10, "Portugal");
        portugal.Channels.Add(new ChannelNode(Make("6185#rtp1", "RTP 1 PT", "http://example.invalid/rtp1.m3u8", false), "Portugal"));
        portugal.Channels.Add(new ChannelNode(Make("6186#rtp1hd", "RTP 1 HD PT", "https://example.invalid/rtp1hd.m3u8", true, 3), "Portugal"));
        portugal.Channels.Add(new ChannelNode(Make("6187#rtp2", "RTP 2 PT", "http://example.invalid/rtp2.m3u8", false), "Portugal"));
        portugal.Channels.Add(new ChannelNode(Make("semnum#rtpint", "RTP Internacional PT", "http://example.invalid/rtpi.m3u8", true, 7), "Portugal"));

        var desporto = new CategoryNode(11, "Desporto");
        desporto.Channels.Add(new ChannelNode(Make("7001#sport1", "Sport TV 1", "http://example.invalid/sport1.m3u8", false), "Desporto"));
        desporto.Channels.Add(new ChannelNode(Make("7002#sport2", "Sport TV 2", "rtmp://example.invalid/sport2", false), "Desporto"));

        var provider = new ProviderNode(1, "Test Provider");
        provider.Categories.Add(portugal);
        provider.Categories.Add(desporto);
        provider.ChannelCount = portugal.Channels.Count + desporto.Channels.Count;
        return [provider];
    }

    private static Border HostOffscreen(LiveView view)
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
        // fully synchronous; SetProviders builds the tree synchronously too.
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
