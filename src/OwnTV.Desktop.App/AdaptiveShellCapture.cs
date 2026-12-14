using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App;

/// <summary>
/// Opt-in, off-screen screenshot mode for the isolated adaptive-shell preview
/// (<c>--adaptive-shell-capture</c>, alias <c>--capture-screenshot</c>). The preview window is
/// deliberately never shown: it is measured and arranged explicitly at the requested DIP size,
/// its <c>Loaded</c> handler is raised in-process (artwork is decoded synchronously with
/// <c>BitmapCacheOption.OnLoad</c> and frozen, fonts render on demand), and the arranged visual
/// is rendered into a <see cref="RenderTargetBitmap"/> at 96 dpi, so 1280x720 DIPs always
/// produce a 1280x720 PNG regardless of desktop scaling. No window is activated or brought to
/// the foreground and no screen pixels are read (<c>CopyFromScreen</c>/<c>PrintWindow</c> are
/// not used). Existing <c>--adaptive-shell-preview</c> and normal startup are unchanged; no
/// service, database or network is touched, mirroring the preview branch in <see cref="App"/>.
/// </summary>
internal static class AdaptiveShellCapture
{
    private const double Dpi = 96;
    private const int MaxSizeDip = 8192;

    private static readonly string DefaultOutputPath = Path.Combine(
        Directory.GetCurrentDirectory(), "artifacts", "screenshots", "wpf-home-cycle1.png");

    /// <summary>
    /// True when the adaptive-shell capture switch is present. Supports both spellings:
    /// <c>--adaptive-shell-capture --size 1280x720 --out &lt;path&gt;</c> and
    /// <c>--capture-screenshot &lt;path&gt; --capture-size 1280x720</c> (including <c>=value</c> forms).
    /// Defaults: 1280x720 DIPs, <c>artifacts/screenshots/wpf-home-cycle1.png</c> under the working directory.
    /// </summary>
    public static bool TryParse(
        string[] args,
        out string outputPath,
        out int widthDip,
        out int heightDip,
        out int heroIndex,
        out string? error)
    {
        outputPath = DefaultOutputPath;
        widthDip = 1280;
        heightDip = 720;
        heroIndex = 0;
        error = null;

        var triggered = args.Any(arg =>
            string.Equals(arg, "--adaptive-shell-capture", StringComparison.Ordinal) ||
            arg.StartsWith("--adaptive-shell-capture=", StringComparison.Ordinal) ||
            string.Equals(arg, "--capture-screenshot", StringComparison.Ordinal) ||
            arg.StartsWith("--capture-screenshot=", StringComparison.Ordinal));
        if (!triggered)
        {
            return false;
        }

        string? parseError = null;
        var parsedWidthDip = widthDip;
        var parsedHeightDip = heightDip;
        var parsedHeroIndex = heroIndex;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string? inlineValue = arg.Contains("=") ? arg[(arg.IndexOf("=") + 1)..] : null;
            var flag = inlineValue is null ? arg : arg[..arg.IndexOf("=")];

            switch (flag)
            {
                case "--adaptive-shell-capture":
                    break;
                case "--capture-screenshot":
                    {
                        var value = inlineValue;
                        if (value is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        {
                            value = args[++i];
                        }
                        outputPath = value ?? outputPath;
                        break;
                    }
                case "--out":
                    {
                        var value = inlineValue;
                        if (value is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        {
                            value = args[++i];
                        }
                        outputPath = value ?? outputPath;
                        break;
                    }
                case "--size":
                case "--capture-size":
                    {
                        var value = inlineValue;
                        if (value is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        {
                            value = args[++i];
                        }
                        if (value is not null)
                        {
                            var parts = value.Split(new char[] { (char)120, (char)88 });
                            if (parts.Length == 2 &&
                                int.TryParse(parts[0], out var width) &&
                                int.TryParse(parts[1], out var height) &&
                                width is > 0 and <= MaxSizeDip &&
                                height is > 0 and <= MaxSizeDip)
                            {
                                parsedWidthDip = width;
                                parsedHeightDip = height;
                            }
                            else
                            {
                                parseError = $"{flag} value \'{value}\' is not a valid WxH size (1..{MaxSizeDip} DIPs).";
                            }
                        }
                        break;
                    }
                case "--hero-index":
                    {
                        var value = inlineValue;
                        if (value is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        {
                            value = args[++i];
                        }
                        if (value is not null)
                        {
                            if (int.TryParse(value, out var parsedHero) && parsedHero >= 0)
                            {
                                parsedHeroIndex = parsedHero;
                            }
                            else
                            {
                                parseError = $"{flag} value '{value}' is not a valid hero index (>= 0).";
                            }
                        }
                        break;
                    }
                default:
                    if (flag.StartsWith("--", StringComparison.Ordinal))
                    {
                        parseError = $"Unknown capture switch \'{flag}\'.";
                    }
                    break;
            }

            if (parseError is not null)
            {
                error = parseError;
                widthDip = parsedWidthDip;
                heightDip = parsedHeightDip;
                heroIndex = parsedHeroIndex;
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            parseError = "Capture output path must not be empty.";
        }

        error = parseError;
        widthDip = parsedWidthDip;
        heightDip = parsedHeightDip;
        heroIndex = parsedHeroIndex;
        return true;
    }

    /// <summary>
    /// Renders the preview off-screen at the requested DIP size and saves a PNG. Returns 0 only
    /// when the rendered bitmap passes basic content validation (opaque, non-uniform pixels);
    /// a blank/clipped render fails instead of overwriting the target with a bad image.
    /// </summary>
    public static async Task<int> CaptureAsync(string outputPath, int widthDip, int heightDip, int heroIndex)
    {
        Console.WriteLine($"adaptive-shell-capture: starting capture {widthDip}x{heightDip} DIP heroIndex={heroIndex}");
        UiThemeService.Apply(new GeneralSettings());

        AdaptiveShellPreviewWindow window;
        try
        {
            window = new AdaptiveShellPreviewWindow
            {
                Width = widthDip,
                Height = heightDip,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000,
                ShowInTaskbar = false,
            };
        }
        catch (Exception ex)
        {
            Console.WriteLine($"adaptive-shell-capture: window creation failed: {ex}");
            return 1;
        }

        // Never shown (no HWND, no activation, no foreground steal): measure/arrange explicitly
        // at the requested DIP size: the preview content is hosted in a Border (see below),
        // artwork is loaded and the responsive layout applied via the preview capture hook.
        var content = (UIElement)window.Content!;
        window.Content = null;
        var host = new Border
        {
            Width = widthDip,
            Height = heightDip,
            Background = window.Background,
            Child = content,
        };

        var size = new System.Windows.Size(widthDip, heightDip);
        try
        {
            host.Measure(size);
            host.Arrange(new Rect(size));
            window.PrepareForOffScreenCapture(widthDip, heroIndex);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"adaptive-shell-capture: measure/arrange/loaded failed: {ex}");
            return 1;
        }

        // Bounded stabilization: pump the dispatcher at Render priority and re-run layout until
        // the arranged size matches the request. Artwork/fonts are ready synchronously, so this
        // converges immediately; 30 iterations is a safety bound, not a sleep-based guess.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            host.UpdateLayout();
            await WpfApplication.Current.Dispatcher
                .InvokeAsync(static () => { }, DispatcherPriority.Render)
                .Task
                .ConfigureAwait(true);
            host.UpdateLayout();
            // Host is arranged explicitly, so ActualWidth/Height reflect the requested size.
            if (Math.Abs(host.ActualWidth - widthDip) < 0.01 &&
                Math.Abs(host.ActualHeight - heightDip) < 0.01)
            {
                Console.WriteLine($"adaptive-shell-capture: layout stabilized on attempt {attempt + 1} (DesiredSize={host.ActualWidth}x{host.ActualHeight})");
                break;
            }
        }

        // Host arranged at the requested size above.
        //
        Console.WriteLine($"adaptive-shell-capture: using requested size {widthDip}x{heightDip} DIP for render");

        var target = new RenderTargetBitmap(
            widthDip, heightDip, Dpi, Dpi, PixelFormats.Pbgra32);
        try
        {
            target.Render(host);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"adaptive-shell-capture: RenderTargetBitmap.Render failed: {ex}");
            return 1;
        }
        target.Freeze();

        try
        {
            var (distinctColors, opaqueFraction) = MeasureContent(target);
            Console.WriteLine(
                $"adaptive-shell-capture: {widthDip}x{heightDip} DIP @ {Dpi} dpi, distinctColors={distinctColors}, opaque={opaqueFraction:P1}");
            if (distinctColors < 100 || opaqueFraction < 0.5)
            {
                Console.WriteLine("adaptive-shell-capture: render validation failed (blank/uniform image), not saving.");
                return 1;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"adaptive-shell-capture: MeasureContent failed: {ex}");
            return 1;
        }

        var fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N") + ".png";
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        Console.WriteLine($"adaptive-shell-capture: saved {fullPath}");
        return 0;
    }

    private static (int DistinctColors, double OpaqueFraction) MeasureContent(RenderTargetBitmap target)
    {
        var stride = target.PixelWidth * 4;
        var pixels = new byte[stride * target.PixelHeight];
        target.CopyPixels(pixels, stride, 0);

        var colors = new HashSet<int>();
        var opaque = 0;
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            if (pixels[i + 3] != 0)
            {
                opaque++;
            }

            colors.Add(BitConverter.ToInt32(pixels, i));
        }

        return (colors.Count, (double)opaque / (target.PixelWidth * target.PixelHeight));
    }
}

