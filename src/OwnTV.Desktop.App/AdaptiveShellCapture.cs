using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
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
    /// Capture mode for real home capture.
    /// </summary>
    public enum RealHomeCaptureMode
    {
        Populated,
        Empty
    }

    /// <summary>
    /// True when the real-home-integration capture switch is present. Supports:
    /// <c>--real-home-capture --size 1280x720 --out &lt;path&gt;</c> and
    /// <c>--capture-real-home &lt;path&gt; --capture-size 1280x720</c> (including <c>=value</c> forms).
    /// Defaults: 1280x720 DIPs, <c>artifacts/screenshots/real-home-cycle1.png</c> under the working directory.
    /// </summary>
    public static bool TryParseRealHomeCapture(
        string[] args,
        out string outputPath,
        out int widthDip,
        out int heightDip,
        out int heroIndex,
        out RealHomeCaptureMode mode,
        out string? error)
    {
        outputPath = Path.Combine(
            Directory.GetCurrentDirectory(), "artifacts", "screenshots", "real-home-cycle1.png");
        widthDip = 1280;
        heightDip = 720;
        heroIndex = 0;
        mode = RealHomeCaptureMode.Populated;
        error = null;

        var triggered = args.Any(arg =>
            string.Equals(arg, "--real-home-capture", StringComparison.Ordinal) ||
            arg.StartsWith("--real-home-capture=", StringComparison.Ordinal) ||
            string.Equals(arg, "--capture-real-home", StringComparison.Ordinal) ||
            arg.StartsWith("--capture-real-home=", StringComparison.Ordinal));
        if (!triggered)
        {
            return false;
        }

        string? parseError = null;
        var parsedWidthDip = widthDip;
        var parsedHeightDip = heightDip;
        var parsedHeroIndex = heroIndex;
        var parsedMode = mode;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string? inlineValue = arg.Contains("=") ? arg[(arg.IndexOf("=") + 1)..] : null;
            var flag = inlineValue is null ? arg : arg[..arg.IndexOf("=")];

            switch (flag)
            {
                case "--real-home-capture":
                    break;
                case "--capture-real-home":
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
                case "--empty":
                    parsedMode = RealHomeCaptureMode.Empty;
                    break;
                default:
                    if (flag.StartsWith("--", StringComparison.Ordinal))
                    {
                        parseError = $"Unknown real-home-capture switch \'{flag}\'.";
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
        mode = parsedMode;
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

    /// <summary>
    /// Renders the RealHomeIntegrationWindow off-screen at the requested DIP size and saves a PNG.
    /// This window loads REAL data via AppServices, so it requires a database and may take longer.
    /// Creates a temporary isolated test database seeded with representative integration data (Populated mode)
    /// or an empty database with minimal required data (Empty mode).
    /// </summary>
    public static async Task<int> CaptureRealHomeAsync(string outputPath, int widthDip, int heightDip, int heroIndex, RealHomeCaptureMode mode = RealHomeCaptureMode.Populated)
    {
        Console.WriteLine($"real-home-capture: starting capture {widthDip}x{heightDip} DIP heroIndex={heroIndex} mode={mode}");
        
        // Create test database (populated or empty)
        string testDbPath;
        try
        {
            testDbPath = mode == RealHomeCaptureMode.Empty
                ? await CreateEmptyTestDatabaseAsync().ConfigureAwait(false)
                : await CreateAndSeedTestDatabaseAsync().ConfigureAwait(false);
            Console.WriteLine($"real-home-capture: test database created at {testDbPath} (mode={mode})");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"real-home-capture: failed to create test database: {ex}");
            return 1;
        }

        // Apply default theme (GeneralSettings will be loaded by AppServices)
        UiThemeService.Apply(new GeneralSettings());

        RealHomeIntegrationWindow window;
        try
        {
            window = await RealHomeIntegrationWindow.CreateAsync(testDbPath, widthDip, heightDip, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"real-home-capture: window creation failed: {ex}");
            try { if (File.Exists(testDbPath)) File.Delete(testDbPath); } catch { }
            return 1;
        }

        // Extract content and host in a Border for explicit measure/arrange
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
            host.Measure(new System.Windows.Size(widthDip, heightDip));
            host.Arrange(new Rect(new System.Windows.Size(widthDip, heightDip)));
            
            // Wait for the real data load to complete
            Console.WriteLine($"real-home-capture: waiting for data load...");
            if (window.DataLoadTask is { } loadTask)
            {
                await loadTask.ConfigureAwait(true);
                Console.WriteLine($"real-home-capture: data load completed");
            }
            
            window.PrepareForOffScreenCapture(widthDip, heroIndex);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"real-home-capture: measure/arrange/load failed: {ex}");
            window.Close();
            try { if (File.Exists(testDbPath)) File.Delete(testDbPath); } catch { }
            return 1;
        }

        // Bounded stabilization: pump the dispatcher at Render priority
        for (var attempt = 0; attempt < 60; attempt++)
        {
            host.UpdateLayout();
            await WpfApplication.Current.Dispatcher
                .InvokeAsync(static () => { }, DispatcherPriority.Render)
                .Task
                .ConfigureAwait(true);
            host.UpdateLayout();
            
            if (Math.Abs(host.ActualWidth - widthDip) < 0.01 &&
                Math.Abs(host.ActualHeight - heightDip) < 0.01)
            {
                Console.WriteLine($"real-home-capture: layout stabilized on attempt {attempt + 1} (DesiredSize={host.ActualWidth}x{host.ActualHeight})");
                break;
            }
        }

        Console.WriteLine($"real-home-capture: using requested size {widthDip}x{heightDip} DIP for render");

        var target = new RenderTargetBitmap(
            widthDip, heightDip, Dpi, Dpi, PixelFormats.Pbgra32);
        try
        {
            target.Render(host);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"real-home-capture: RenderTargetBitmap.Render failed: {ex}");
            window.Close();
            try { if (File.Exists(testDbPath)) File.Delete(testDbPath); } catch { }
            return 1;
        }
        target.Freeze();

        try
        {
            var (distinctColors, opaqueFraction) = MeasureContent(target);
            Console.WriteLine(
                $"real-home-capture: {widthDip}x{heightDip} DIP @ {Dpi} dpi, distinctColors={distinctColors}, opaque={opaqueFraction:P1}");
            if (distinctColors < 100 || opaqueFraction < 0.5)
            {
                Console.WriteLine("real-home-capture: render validation failed (blank/uniform image), not saving.");
                window.Close();
                try { if (File.Exists(testDbPath)) File.Delete(testDbPath); } catch { }
                return 1;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"real-home-capture: MeasureContent failed: {ex}");
            window.Close();
            try { if (File.Exists(testDbPath)) File.Delete(testDbPath); } catch { }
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

        Console.WriteLine($"real-home-capture: saved {fullPath}");
        
        // Cleanup
        window.Close();
        try 
        { 
            // Give some time for disposal
            await Task.Delay(500).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
            if (File.Exists(testDbPath)) File.Delete(testDbPath); 
        } 
        catch { }
        
        return 0;
    }

    /// <summary>
    /// Creates a temporary SQLite database migrated to the Mobile schema and seeds it with
    /// representative integration test data (movies, series, episodes, favorites, history, progress, trending).
    /// </summary>
    private static async Task<string> CreateAndSeedTestDatabaseAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "owntv-capture");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, $"capture-{Guid.NewGuid():N}-core.db");

        var database = new MobileDatabase(dbPath);
        await database.MigrateAsync(CancellationToken.None).ConfigureAwait(false);

        try
        {
            await SeedTestDatabaseAsync(database).ConfigureAwait(false);
        }
        catch
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
            throw;
        }

        // Clear connection pools to release file locks
        SqliteConnection.ClearAllPools();
        return dbPath;
    }

    /// <summary>
    /// Creates a temporary SQLite database migrated to the Mobile schema with NO seed data (empty state).
    /// </summary>
    private static async Task<string> CreateEmptyTestDatabaseAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "owntv-capture");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, $"capture-empty-{Guid.NewGuid():N}-core.db");

        var database = new MobileDatabase(dbPath);
        await database.MigrateAsync(CancellationToken.None).ConfigureAwait(false);

        // Only add minimal required data: one source, one profile, TMDB key
        await using var connection = await database.OpenAsync(CancellationToken.None).ConfigureAwait(false);

        // Create source
        long sourceId;
        await using var cmdSource = connection.Command("""
            INSERT INTO sources (type, name, url, username, password, syncLive, syncMovies, syncSeries, 
                importPortalEpg, hlsSupported, preferHls, livePrerollSecs, liveLatencyCustomSecs,
                maxConnections, maxConnectionsProbedAt, createdAt, cleanChannelNames, 
                ignoreConnectionLimit, catchupPreferHls)
            VALUES ($type, $name, $url, $user, $pass, $syncLive, $syncMovies, $syncSeries,
                $importPortalEpg, $hlsSupported, $preferHls, $livePrerollSecs, $liveLatencyCustomSecs,
                $maxConnections, $maxConnectionsProbedAt, $created, $cleanChannelNames,
                $ignoreConnectionLimit, $catchupPreferHls);
            SELECT last_insert_rowid();
            """)
            .Bind("$type", "M3U")
            .Bind("$name", "Test IPTV Source")
            .Bind("$url", "http://test.example.com/playlist.m3u")
            .Bind("$user", "user")
            .Bind("$pass", "pass")
            .Bind("$syncLive", 1)
            .Bind("$syncMovies", 1)
            .Bind("$syncSeries", 1)
            .Bind("$importPortalEpg", 1)
            .Bind("$hlsSupported", 1)
            .Bind("$preferHls", 1)
            .Bind("$livePrerollSecs", 0)
            .Bind("$liveLatencyCustomSecs", 0)
            .Bind("$maxConnections", 4)
            .Bind("$maxConnectionsProbedAt", 0)
            .Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$cleanChannelNames", 0)
            .Bind("$ignoreConnectionLimit", 0)
            .Bind("$catchupPreferHls", 0);
        var result = await cmdSource.ExecuteScalarAsync().ConfigureAwait(false);
        sourceId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);

        // Source EPG extensions
        await using var cmdEpg = connection.Command("""
            INSERT INTO windows_source_epg_extensions (sourceId, epgEnabled, epgRefreshHours, epgUseLogos)
            VALUES ($id, $enabled, $hours, $logos);
            """)
            .Bind("$id", sourceId)
            .Bind("$enabled", 1)
            .Bind("$hours", 6)
            .Bind("$logos", 1);
        await cmdEpg.ExecuteNonQueryAsync().ConfigureAwait(false);

        // Create profile
        await using var cmdProfile = connection.Command("""
            INSERT INTO profiles (name, isKids, pinHash, createdAt, avatarColor, avatarId)
            VALUES ($name, $kids, $pin, $created, $avatarColor, $avatarId);
            SELECT last_insert_rowid();
            """)
            .Bind("$name", "Test Profile")
            .Bind("$kids", 0)
            .Bind("$pin", "")
            .Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$avatarColor", 0)
            .Bind("$avatarId", 0);
        await cmdProfile.ExecuteScalarAsync().ConfigureAwait(false);

        // TMDB key
        await using var cmdTmdb = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """)
            .Bind("$key", "vod.tmdbKey")
            .Bind("$value", "test-key");
        await cmdTmdb.ExecuteNonQueryAsync().ConfigureAwait(false);

        SqliteConnection.ClearAllPools();
        return dbPath;
    }

    private static async Task SeedTestDatabaseAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync(CancellationToken.None).ConfigureAwait(false);
        
        // 1. Create source
        long sourceId;
        await using var cmd = connection.Command("""
            INSERT INTO sources (type, name, url, username, password, syncLive, syncMovies, syncSeries, 
                importPortalEpg, hlsSupported, preferHls, livePrerollSecs, liveLatencyCustomSecs,
                maxConnections, maxConnectionsProbedAt, createdAt, cleanChannelNames, 
                ignoreConnectionLimit, catchupPreferHls)
            VALUES ($type, $name, $url, $user, $pass, $syncLive, $syncMovies, $syncSeries,
                $importPortalEpg, $hlsSupported, $preferHls, $livePrerollSecs, $liveLatencyCustomSecs,
                $maxConnections, $maxConnectionsProbedAt, $created, $cleanChannelNames,
                $ignoreConnectionLimit, $catchupPreferHls);
            SELECT last_insert_rowid();
            """)
            .Bind("$type", "M3U")
            .Bind("$name", "Test IPTV Source")
            .Bind("$url", "http://test.example.com/playlist.m3u")
            .Bind("$user", "user")
            .Bind("$pass", "pass")
            .Bind("$syncLive", 1)
            .Bind("$syncMovies", 1)
            .Bind("$syncSeries", 1)
            .Bind("$importPortalEpg", 1)
            .Bind("$hlsSupported", 1)
            .Bind("$preferHls", 1)
            .Bind("$livePrerollSecs", 0)
            .Bind("$liveLatencyCustomSecs", 0)
            .Bind("$maxConnections", 4)
            .Bind("$maxConnectionsProbedAt", 0)
            .Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$cleanChannelNames", 0)
            .Bind("$ignoreConnectionLimit", 0)
            .Bind("$catchupPreferHls", 0);
        var result = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        sourceId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);

        // Source EPG extensions
        await using var cmdEpg = connection.Command("""
            INSERT INTO windows_source_epg_extensions (sourceId, epgEnabled, epgRefreshHours, epgUseLogos)
            VALUES ($id, $enabled, $hours, $logos);
            """)
            .Bind("$id", sourceId)
            .Bind("$enabled", 1)
            .Bind("$hours", 6)
            .Bind("$logos", 1);
        await cmdEpg.ExecuteNonQueryAsync().ConfigureAwait(false);

        // 2. Create profile
        long profileId;
        await using var cmdProfile = connection.Command("""
            INSERT INTO profiles (name, isKids, pinHash, createdAt, avatarColor, avatarId)
            VALUES ($name, $kids, $pin, $created, $avatarColor, $avatarId);
            SELECT last_insert_rowid();
            """)
            .Bind("$name", "Test Profile")
            .Bind("$kids", 0)
            .Bind("$pin", "")
            .Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$avatarColor", 0)
            .Bind("$avatarId", 0);
        result = await cmdProfile.ExecuteScalarAsync().ConfigureAwait(false);
        profileId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);

        // 3. Seed catalog (movies + series with episodes)
        await SeedCatalogAsync(connection, sourceId).ConfigureAwait(false);

        // 4. Seed trending snapshot
        await SeedTrendingSnapshotAsync(connection, sourceId).ConfigureAwait(false);

        // 5. Seed user data (favorites, history, progress)
        await SeedUserDataAsync(connection, profileId, sourceId).ConfigureAwait(false);

        // 6. Seed TMDB key
        await using var cmdTmdb = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """)
            .Bind("$key", "vod.tmdbKey")
            .Bind("$value", "test-key");
        await cmdTmdb.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task SeedCatalogAsync(SqliteConnection connection, long sourceId)
    {
        // Movies
        var movies = new[]
        {
            CreateVodTitle(sourceId, "movie:1", VodKind.Movie, "Action Movie Alpha", "Action",
                "http://test/movie1.mp4", "https://img.test/action1.jpg", "https://img.test/action1_backdrop.jpg",
                2023, 8.5, 7200, "High-octane action thriller."),
            CreateVodTitle(sourceId, "movie:2", VodKind.Movie, "Comedy Movie Beta", "Comedy",
                "http://test/movie2.mp4", "https://img.test/comedy1.jpg", "https://img.test/comedy1_backdrop.jpg",
                2022, 7.2, 5400, "Light-hearted comedy."),
            CreateVodTitle(sourceId, "movie:3", VodKind.Movie, "Drama Movie Gamma", "Drama",
                "http://test/movie3.mp4", "https://img.test/drama1.jpg", "https://img.test/drama1_backdrop.jpg",
                2024, 9.1, 8100, "Emotional drama.")
        };

        // Series
        var series1 = CreateVodTitle(sourceId, "series:1", VodKind.Series, "Sci-Fi Series One", "Sci-Fi",
            "http://test/series1.mp4", "https://img.test/scifi1.jpg", "https://img.test/scifi1_backdrop.jpg",
            2023, 8.8, 0, "Space exploration series.");
        
        var series2 = CreateVodTitle(sourceId, "series:2", VodKind.Series, "Documentary Series Two", "Documentary",
            "http://test/series2.mp4", "https://img.test/doc1.jpg", "https://img.test/doc1_backdrop.jpg",
            2023, 8.2, 0, "Nature documentary.");

        // Episodes for series1
        var episodes1 = new[]
        {
            CreateVodEpisode("ep1", sourceId, "series:1", 1, 1, "Pilot", "http://test/ep1.mp4", "https://img.test/ep1.jpg", 2700),
            CreateVodEpisode("ep2", sourceId, "series:1", 1, 2, "Launch", "http://test/ep2.mp4", "https://img.test/ep2.jpg", 2700),
            CreateVodEpisode("ep3", sourceId, "series:1", 1, 3, "Orbit", "http://test/ep3.mp4", "https://img.test/ep3.jpg", 2700),
            CreateVodEpisode("ep4", sourceId, "series:1", 2, 1, "New Frontier", "http://test/ep4.mp4", "https://img.test/ep4.jpg", 2700),
            CreateVodEpisode("ep5", sourceId, "series:1", 2, 5, "Mid-Season Climax", "http://test/ep5.mp4", "https://img.test/ep5.jpg", 2700)
        };

        // Episodes for series2
        var episodes2 = new[]
        {
            CreateVodEpisode("ep1", sourceId, "series:2", 1, 1, "Oceans", "http://test/ep1.mp4", "https://img.test/oceans.jpg", 3600),
            CreateVodEpisode("ep2", sourceId, "series:2", 1, 2, "Forests", "http://test/ep2.mp4", "https://img.test/forests.jpg", 3600)
        };

        // Create categories for movies and series
        long movieCategoryId, seriesCategoryId;
        await using var cmdCatMovie = connection.Command("""
            INSERT INTO categories (sourceId, mediaType, name, remoteId, sortOrder)
            VALUES ($sourceId, $mediaType, $name, $remoteId, $sortOrder);
            SELECT last_insert_rowid();
            """)
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(MediaType.Movie))
            .Bind("$name", "Action")
            .Bind("$remoteId", "action")
            .Bind("$sortOrder", 0);
        var result = await cmdCatMovie.ExecuteScalarAsync().ConfigureAwait(false);
        movieCategoryId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);

        await using var cmdCatSeries = connection.Command("""
            INSERT INTO categories (sourceId, mediaType, name, remoteId, sortOrder)
            VALUES ($sourceId, $mediaType, $name, $remoteId, $sortOrder);
            SELECT last_insert_rowid();
            """)
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(MediaType.Series))
            .Bind("$name", "Sci-Fi")
            .Bind("$remoteId", "scifi")
            .Bind("$sortOrder", 0);
        result = await cmdCatSeries.ExecuteScalarAsync().ConfigureAwait(false);
        seriesCategoryId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);

        // Insert movies
        foreach (var movie in movies)
        {
            await InsertVodTitleAsync(connection, movie, movieCategoryId).ConfigureAwait(false);
        }

        // Insert series
        await InsertVodTitleAsync(connection, series1, seriesCategoryId).ConfigureAwait(false);
        await InsertVodTitleAsync(connection, series2, seriesCategoryId).ConfigureAwait(false);

        // Insert episodes
        foreach (var ep in episodes1.Concat(episodes2))
        {
            await InsertVodEpisodeAsync(connection, ep).ConfigureAwait(false);
        }
    }

    private static VodTitle CreateVodTitle(long sourceId, string nativeId, VodKind kind, string name, string category,
        string streamUrl, string? posterUrl, string? backdropUrl, int? year, double? rating, int? durationSecs, string? plot)
    {
        return new VodTitle(
            new VodKey(sourceId, nativeId),
            kind,
            name,
            category,
            streamUrl,
            PosterUrl: posterUrl,
            BackdropUrl: backdropUrl,
            Year: year,
            Rating: rating,
            DurationSecs: durationSecs,
            Plot: plot,
            GenresJson: JsonSerializer.Serialize(new[] { category }));
    }

    private static VodEpisode CreateVodEpisode(string nativeId, long sourceId, string seriesNativeId, int season, int episode, string name, string streamUrl, string? stillUrl, int? durationSecs)
    {
        return new VodEpisode(
            nativeId,
            new VodKey(sourceId, seriesNativeId),
            season,
            episode,
            name,
            streamUrl,
            StillUrl: stillUrl,
            DurationSecs: durationSecs);
    }

    private static async Task InsertVodTitleAsync(SqliteConnection connection, VodTitle title, long categoryId)
    {
        var isMovie = title.Kind == VodKind.Movie;
        var table = isMovie ? "movies" : "series";
        var duration = isMovie ? (title.DurationSecs ?? 0) : 0;
        
        if (isMovie)
        {
            await using var cmd = connection.Command("""
                INSERT INTO movies (sourceId, categoryId, name, posterUrl, backdropUrl, year, rating, durationSecs, plot, streamUrl, remoteId, addedAt, sortOrder, canonicalTitle)
                VALUES ($sourceId, $categoryId, $name, $poster, $backdrop, $year, $rating, $duration, $plot, $stream, $remoteId, $addedAt, 0, $canonical);
                """)
                .Bind("$sourceId", title.Key.SourceId)
                .Bind("$categoryId", categoryId)
                .Bind("$name", title.Name)
                .Bind("$poster", title.PosterUrl ?? string.Empty)
                .Bind("$backdrop", title.BackdropUrl ?? string.Empty)
                .Bind("$year", title.Year ?? 0)
                .Bind("$rating", title.Rating ?? 0.0)
                .Bind("$duration", duration)
                .Bind("$plot", title.Plot ?? string.Empty)
                .Bind("$stream", title.StreamUrl)
                .Bind("$remoteId", title.Key.NativeId)
                .Bind("$addedAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                .Bind("$canonical", title.Name);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        else
        {
            await using var cmd = connection.Command("""
                INSERT INTO series (sourceId, categoryId, name, posterUrl, backdropUrl, year, rating, plot, remoteId, addedAt, sortOrder, canonicalTitle)
                VALUES ($sourceId, $categoryId, $name, $poster, $backdrop, $year, $rating, $plot, $remoteId, $addedAt, 0, $canonical);
                """)
                .Bind("$sourceId", title.Key.SourceId)
                .Bind("$categoryId", categoryId)
                .Bind("$name", title.Name)
                .Bind("$poster", title.PosterUrl ?? string.Empty)
                .Bind("$backdrop", title.BackdropUrl ?? string.Empty)
                .Bind("$year", title.Year ?? 0)
                .Bind("$rating", title.Rating ?? 0.0)
                .Bind("$plot", title.Plot ?? string.Empty)
                .Bind("$remoteId", title.Key.NativeId)
                .Bind("$addedAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                .Bind("$canonical", title.Name);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }

    private static async Task InsertVodEpisodeAsync(SqliteConnection connection, VodEpisode episode)
    {
        await using var cmd = connection.Command("""
            INSERT INTO episodes (seriesId, seasonId, seasonNumber, episodeNumber, name, plot, streamUrl, durationSecs, remoteId, imageUrl)
            SELECT s.id, NULL, $season, $episode, $name, $plot, $stream, $duration, $remoteId, $image
            FROM series s WHERE s.sourceId = $sourceId AND s.remoteId = $seriesRemoteId LIMIT 1;
            """)
            .Bind("$sourceId", episode.SeriesKey.SourceId)
            .Bind("$seriesRemoteId", episode.SeriesKey.NativeId)
            .Bind("$season", episode.SeasonNumber)
            .Bind("$episode", episode.EpisodeNumber)
            .Bind("$name", episode.Name)
            .Bind("$plot", episode.Plot ?? string.Empty)
            .Bind("$stream", episode.StreamUrl)
            .Bind("$duration", episode.DurationSecs ?? 0)
            .Bind("$remoteId", episode.NativeId)
            .Bind("$image", episode.StillUrl ?? string.Empty);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task SeedTrendingSnapshotAsync(SqliteConnection connection, long sourceId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        
        var trendingItems = new[]
        {
            new TrendingItem(0, VodKind.Movie, new VodKey(sourceId, "movie:1").Value, 1001, "Action Movie Alpha", 2023,
                "https://img.tmdb.org/t/p/w500/action1.jpg", "https://img.tmdb.org/t/p/w1280/action1_backdrop.jpg",
                "High-octane action thriller from TMDB.", 8.5, "trailer123", "https://img.tmdb.org/t/p/w500/action1_logo.png", 1),
            new TrendingItem(1, VodKind.Movie, new VodKey(sourceId, "movie:2").Value, 1002, "Comedy Movie Beta", 2022,
                "https://img.tmdb.org/t/p/w500/comedy1.jpg", "https://img.tmdb.org/t/p/w1280/comedy1_backdrop.jpg",
                "Light-hearted comedy from TMDB.", 7.2, "trailer456", null, 2),
            new TrendingItem(2, VodKind.Series, new VodKey(sourceId, "series:1").Value, 2001, "Sci-Fi Series One", 2023,
                "https://img.tmdb.org/t/p/w500/scifi1.jpg", "https://img.tmdb.org/t/p/w1280/scifi1_backdrop.jpg",
                "Space exploration series from TMDB.", 8.8, "trailer789", "https://img.tmdb.org/t/p/w500/scifi1_logo.png", 3),
            new TrendingItem(3, VodKind.Series, new VodKey(sourceId, "series:2").Value, 2002, "Documentary Series Two", 2023,
                "https://img.tmdb.org/t/p/w500/doc1.jpg", "https://img.tmdb.org/t/p/w1280/doc1_backdrop.jpg",
                "Nature documentary from TMDB.", 8.2, null, null, 4),
            new TrendingItem(4, VodKind.Movie, new VodKey(sourceId, "movie:3").Value, 1003, "Drama Movie Gamma", 2024,
                "https://img.tmdb.org/t/p/w500/drama1.jpg", "https://img.tmdb.org/t/p/w1280/drama1_backdrop.jpg",
                "Emotional drama from TMDB.", 9.1, "trailer999", null, 5)
        };

        var generationId = Guid.NewGuid().ToString("N", System.Globalization.CultureInfo.InvariantCulture);
        
        // Insert trending snapshot state
        await using var cmdSnap = connection.Command("""
            INSERT INTO trending_snapshots (sourceId, status, metadataLanguage, refreshedAt, candidateFetchedAt, generationId, itemCount, matchedItemCount, lastAttemptAt, lastAttemptStatus)
            VALUES ($sourceId, $status, $lang, $refreshed, $candidate, $genId, $itemCount, $matched, $attempt, $attemptStatus);
            """)
            .Bind("$sourceId", sourceId)
            // Room status column is TEXT (MobileConverters names): Eligible maps to Core Ready (1).
            // Binding the raw int 1 made MobileConverters throw "Unknown TrendingSnapshotStatus '1'."
            // on read, which aborted the whole Home load (VH-02/VH-04).
            .Bind("$status", MobileConverters.ToDb(OwnTV.Infrastructure.Storage.Mobile.TrendingSnapshotStatus.Eligible))
            .Bind("$lang", "en-US")
            .Bind("$refreshed", now)
            .Bind("$candidate", now)
            .Bind("$genId", generationId)
            .Bind("$itemCount", trendingItems.Length)
            .Bind("$matched", trendingItems.Length)
            .Bind("$attempt", now)
            .Bind("$attemptStatus", MobileConverters.ToDb(OwnTV.Infrastructure.Storage.Mobile.TrendingAttemptStatus.Success));
        await cmdSnap.ExecuteNonQueryAsync().ConfigureAwait(false);

        // Insert trending items
        foreach (var item in trendingItems)
        {
            var (providerItemId, providerRemoteId) = await ResolveProviderItemAsync(connection, item.ItemKey, item.Kind).ConfigureAwait(false);
            
            await using var cmdItem = connection.Command("""
                INSERT INTO trending_items (sourceId, position, tmdbId, mediaType, trendingRank, providerItemId, providerRemoteId, providerStableKey, providerRawName, canonicalTitle, localizedTitle, year, overview, posterPath, backdropPath, rating, trailerKey, generationId, refreshedAt)
                VALUES ($sourceId, $position, $tmdbId, $mediaType, $trendingRank, $providerItemId, $providerRemoteId, $providerStableKey, $providerRawName, $canonicalTitle, $localizedTitle, $year, $overview, $posterPath, $backdropPath, $rating, $trailerKey, $generationId, $refreshedAt);
                """)
                .Bind("$sourceId", sourceId)
                .Bind("$position", item.Position)
                .Bind("$tmdbId", item.TmdbId)
                .Bind("$mediaType", MobileConverters.ToDb(item.Kind == VodKind.Series ? MediaType.Series : MediaType.Movie))
                .Bind("$trendingRank", item.TrendingRank)
                .Bind("$providerItemId", providerItemId)
                .Bind("$providerRemoteId", providerRemoteId ?? string.Empty)
                .Bind("$providerStableKey", item.ItemKey)
                .Bind("$providerRawName", item.Title)
                .Bind("$canonicalTitle", item.Title)
                .Bind("$localizedTitle", item.Title)
                .Bind("$year", item.Year ?? 0)
                .Bind("$overview", item.Overview ?? string.Empty)
                .Bind("$posterPath", item.PosterUrl ?? string.Empty)
                .Bind("$backdropPath", item.BackdropUrl ?? string.Empty)
                .Bind("$rating", item.Rating ?? 0.0)
                .Bind("$trailerKey", item.TrailerKey ?? string.Empty)
                .Bind("$generationId", generationId)
                .Bind("$refreshedAt", now);
            await cmdItem.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        // Insert windows_trending_extensions
        var logos = trendingItems
            .Where(i => !string.IsNullOrEmpty(i.LogoUrl))
            .ToDictionary(i => i.ItemKey, i => i.LogoUrl!, StringComparer.Ordinal);
        var logoJson = logos.Count > 0 ? JsonSerializer.Serialize(logos) : null;
        
        await using var cmdExt = connection.Command("""
            INSERT INTO windows_trending_extensions (sourceId, nextRefreshAtMs, logoJson)
            VALUES ($source, $next, $logos);
            """)
            .Bind("$source", sourceId)
            .Bind("$next", now + 24 * 60 * 60 * 1000)
            .Bind("$logos", logoJson ?? (object)DBNull.Value);
        await cmdExt.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task<(long ProviderItemId, string? ProviderRemoteId)> ResolveProviderItemAsync(SqliteConnection connection, string itemKey, VodKind kind)
    {
        if (!VodKey.TryParse(itemKey, out var key))
        {
            return (0, null);
        }

        var table = kind == VodKind.Series ? "series" : "movies";
        await using var cmd = connection.Command($"""
            SELECT id FROM {table} WHERE sourceId = $source AND remoteId = $native LIMIT 1;
            """).Bind("$source", key.SourceId).Bind("$native", key.NativeId);
        var value = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        var id = value is null or DBNull ? 0 : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        return (id, key.NativeId);
    }

    private static async Task SeedUserDataAsync(SqliteConnection connection, long profileId, long sourceId)
    {
        var movieKey1 = new VodKey(sourceId, "movie:1").Value;
        var movieKey2 = new VodKey(sourceId, "movie:2").Value;
        var movieKey3 = new VodKey(sourceId, "movie:3").Value;
        var seriesKey1 = new VodKey(sourceId, "series:1").Value;
        var seriesKey2 = new VodKey(sourceId, "series:2").Value;
        var episodeKey1 = "1:series:1:ep3"; // Season 1, Episode 3
        var episodeKey2 = "1:series:1:ep5"; // Season 2, Episode 5

        // Get item IDs for favorites/history
        var movie1Id = await GetItemIdAsync(connection, sourceId, "movie:1", VodKind.Movie).ConfigureAwait(false);
        var movie2Id = await GetItemIdAsync(connection, sourceId, "movie:2", VodKind.Movie).ConfigureAwait(false);
        var series1Id = await GetItemIdAsync(connection, sourceId, "series:1", VodKind.Series).ConfigureAwait(false);
        var series2Id = await GetItemIdAsync(connection, sourceId, "series:2", VodKind.Series).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Favorites (Room favorites table; mediaType is a TEXT MobileConverters name)
        if (movie1Id > 0) await InsertFavoriteAsync(connection, profileId, MobileConverters.ToDb(MediaType.Movie), movie1Id, now).ConfigureAwait(false);
        if (movie2Id > 0) await InsertFavoriteAsync(connection, profileId, MobileConverters.ToDb(MediaType.Movie), movie2Id, now).ConfigureAwait(false);
        if (series1Id > 0) await InsertFavoriteAsync(connection, profileId, MobileConverters.ToDb(MediaType.Series), series1Id, now).ConfigureAwait(false);
        if (series2Id > 0) await InsertFavoriteAsync(connection, profileId, MobileConverters.ToDb(MediaType.Series), series2Id, now).ConfigureAwait(false);

        // History (Room watch_history table)
        if (movie1Id > 0) await InsertHistoryAsync(connection, profileId, MobileConverters.ToDb(MediaType.Movie), movie1Id, now - 1000).ConfigureAwait(false);
        if (series1Id > 0) await InsertHistoryAsync(connection, profileId, MobileConverters.ToDb(MediaType.Series), series1Id, now - 2000).ConfigureAwait(false);
        if (series2Id > 0) await InsertHistoryAsync(connection, profileId, MobileConverters.ToDb(MediaType.Series), series2Id, now - 3000).ConfigureAwait(false);

        // Progress (windows_vod_progress table)
        await InsertProgressAsync(connection, profileId, movieKey1, 1800000, 7200000, now).ConfigureAwait(false); // 25%
        await InsertProgressAsync(connection, profileId, episodeKey1, 900000, 2700000, now).ConfigureAwait(false); // 33%
        await InsertProgressAsync(connection, profileId, episodeKey2, 2000000, 2700000, now).ConfigureAwait(false); // 74%

        // Hidden/Locked categories (empty for now)
    }

    private static async Task<long> GetItemIdAsync(SqliteConnection connection, long sourceId, string nativeId, VodKind kind)
    {
        var table = kind == VodKind.Series ? "series" : "movies";
        await using var cmd = connection.Command($"""
            SELECT id FROM {table} WHERE sourceId = $source AND remoteId = $native LIMIT 1;
            """).Bind("$source", sourceId).Bind("$native", nativeId);
        var value = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task InsertFavoriteAsync(SqliteConnection connection, long profileId, string mediaType, long itemId, long atMs)
    {
        await using var cmd = connection.Command("""
            INSERT INTO favorites (profileId, mediaType, itemId, addedAt)
            VALUES ($profileId, $mediaType, $itemId, $addedAt);
            """)
            .Bind("$profileId", profileId)
            .Bind("$mediaType", mediaType)
            .Bind("$itemId", itemId)
            .Bind("$addedAt", atMs);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task InsertHistoryAsync(SqliteConnection connection, long profileId, string mediaType, long itemId, long atMs)
    {
        await using var cmd = connection.Command("""
            INSERT INTO watch_history (profileId, mediaType, itemId, watchedAt)
            VALUES ($profileId, $mediaType, $itemId, $watchedAt);
            """)
            .Bind("$profileId", profileId)
            .Bind("$mediaType", mediaType)
            .Bind("$itemId", itemId)
            .Bind("$watchedAt", atMs);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task InsertProgressAsync(SqliteConnection connection, long profileId, string itemKey, long positionMs, long durationMs, long atMs)
    {
        await using var cmd = connection.Command("""
            INSERT INTO windows_vod_progress (profileId, itemKey, positionMs, durationMs, updatedAtMs)
            VALUES ($profileId, $itemKey, $positionMs, $durationMs, $updatedAtMs);
            """)
            .Bind("$profileId", profileId)
            .Bind("$itemKey", itemKey)
            .Bind("$positionMs", positionMs)
            .Bind("$durationMs", durationMs)
            .Bind("$updatedAtMs", atMs);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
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

