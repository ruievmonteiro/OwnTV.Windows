using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Data.Sqlite;
using OwnTV.Application.Profiles;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

// Step 11B.1 external harness: stages an isolated portable copy of OwnTV.Desktop.App,
// launches the REAL MainWindow with --adaptive-shell-integration, captures actual
// screen pixels of the visible window, shuts it down gracefully, and cleans up.
// Independent of production projects; intentionally not added to the solution.

Native.SetProcessDpiAwarenessContext(new IntPtr(-4) /* DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 */);
var options = ParseArgs(args);
var evidenceDir = options.EvidenceDir
    ?? Path.Combine(Path.GetTempPath(), "opencode", "owntv-step11b1-evidence", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
Directory.CreateDirectory(evidenceDir);

var result = new RunResult
{
    Step = "11B.1",
    StartedAtUtc = DateTimeOffset.UtcNow,
    EvidenceDir = evidenceDir,
    KeepTemp = options.KeepTemp,
    SimulateBlockedDesktop = options.SimulateBlockedDesktop,
    Scenario = options.Scenario,
};

var checks = new ConcurrentDictionary<string, string>();
void Check(string name, bool ok, string detail = "", string blockedDetail = "")
{
    checks[name] = ok ? "PASS" : (blockedDetail.Length > 0 && result.DesktopBlocked ? "BLOCKED" : "FAIL");
    Console.WriteLine($"[{(ok ? "PASS" : checks[name])}] {name}{(detail.Length > 0 ? " - " + detail : "")}");
    if (!ok && blockedDetail.Length > 0 && !result.DesktopBlocked)
    {
        Console.WriteLine($"       {blockedDetail}");
    }
    lock (checks) { result.Checks = new Dictionary<string, string>(checks); }
}

string? stageDir = null;
Process? process = null;
var launchedProcesses = new List<Process>();
string? screenshotPath = null;
string? screenshotSha256 = null;
rect_ windowRect = default;
rect_ clientRectScreen = default;
uint dpi = 0;
int screenshotWidth = 0, screenshotHeight = 0;
bool screenshotNonUniform = false;
int screenshotSampledDistinctColors = 0;
string gitHead = ResolveGitHead(options.AppBuildDir);
result.GitHead = gitHead;

try
{
    result.DesktopCheck = CheckDesktop(options.SimulateBlockedDesktop, out var desktopDetail);
    result.DesktopBlocked = !result.DesktopCheck;
    Console.WriteLine($"desktop: {(result.DesktopCheck ? "AVAILABLE" : "BLOCKED")} - {desktopDetail}");
    if (!result.DesktopCheck)
    {
        result.Status = "BLOCKED";
        result.BlockReason = desktopDetail;
        Check("interactive-desktop", false, desktopDetail ?? "", desktopDetail ?? "");
        WriteResult();
        return 3;
    }
    Check("interactive-desktop", true, desktopDetail ?? "");

    // ---- Resolve application build output ----
    var appBuildDir = ResolveAppBuildDir(options.AppBuildDir);
    if (appBuildDir is null || !File.Exists(Path.Combine(appBuildDir, "OwnTV.Desktop.App.exe")))
    {
        Check("app-build-found", false, options.AppBuildDir ?? "auto-discover failed");
        throw new InvalidOperationException("OwnTV.Desktop.App build output not found. Pass --app-build <dir>.");
    }
    result.AppBuildDir = appBuildDir;
    Check("app-build-found", true, appBuildDir);

    // ---- Stage isolated portable copy ----
    stageDir = Path.Combine(Path.GetTempPath(), "opencode", "owntv-real-mainwindow-stage", Guid.NewGuid().ToString("N"));
    var stagedAppDir = Path.Combine(stageDir, "app");
    Directory.CreateDirectory(stagedAppDir);
    CopyDirectory(appBuildDir, stagedAppDir);
    result.StageDir = stageDir;
    result.StagedExePath = Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe");

    var portableMarker = Path.Combine(stagedAppDir, "portable.txt");
    File.WriteAllText(portableMarker, "OwnTV real MainWindow harness (Step 11B.1) - isolated staging copy.\n");
    var stagedDataDir = Path.Combine(stagedAppDir, "data");
    Directory.CreateDirectory(stagedDataDir);
    var stagedDbPath = Path.Combine(stagedDataDir, "owntv-core.db");
    result.StagedDbPath = stagedDbPath;

    // Isolation: AppDataPaths.DataRoot(appDir) == appDir/data when portable.txt sits next to the exe.
    var dataRootStaysInsideStage = Path.GetFullPath(stagedDataDir).StartsWith(Path.GetFullPath(stageDir), StringComparison.OrdinalIgnoreCase)
        && File.Exists(portableMarker);
    Check("portable-isolation", dataRootStaysInsideStage, $"portable.txt={portableMarker}; data={stagedDataDir}");
    if (!dataRootStaysInsideStage)
    {
        throw new InvalidOperationException("Staged data root escapes isolation; refusing to launch.");
    }

    // Native dependencies must be present in the staged copy before launch.
    var mpvPresent = File.Exists(Path.Combine(stagedAppDir, "mpv-2.dll"));
    var ytdlpPresent = File.Exists(Path.Combine(stagedAppDir, "yt-dlp.exe"));
    Check("native-mpv-present", mpvPresent, Path.Combine(stagedAppDir, "mpv-2.dll"));
    Check("native-yt-dlp-present", ytdlpPresent, Path.Combine(stagedAppDir, "yt-dlp.exe"));
    if (!mpvPresent || !ytdlpPresent)
    {
        throw new InvalidOperationException("Staged copy is missing native dependencies (mpv-2.dll / yt-dlp.exe).");
    }
    result.NativeDeps = new() { ["mpv-2.dll"] = mpvPresent, ["yt-dlp.exe"] = ytdlpPresent };

    if (options.DryRun && options.Scenario == "hero-favorite")
    {
        var seeded = await SeedHeroFixtureAsync(stagedDbPath);
        result.FixtureProfileId = seeded.ProfileId;
        result.FixtureSourceId = seeded.SourceId;
        result.FixtureMovieId = seeded.Movies[0].MovieId;
        var verifyOk = VerifySeededFixture(stagedDbPath, seeded, out var verifyDetail);
        Check("fixture-seeded-and-verified", verifyOk, verifyDetail);
        result.Status = verifyOk ? "PASS" : "FAILED";
        result.Notes.Add("Dry-run hero-favorite: fixture seeded via production stores and verified read-only; launch skipped.");
        WriteResult();
        return verifyOk ? 0 : 2;
    }

    if (options.Scenario == "hero-favorite")
    {
        var scenarioOk = await RunHeroFavoriteScenarioAsync(stagedAppDir, stagedDataDir, stagedDbPath);
        result.Status = scenarioOk && !checks.Values.Any(v => v == "FAIL") ? "PASS" : "FAILED";
        WriteResult();
        return result.Status == "PASS" ? 0 : 2;
    }

    if (options.Scenario == "navigation-preservation" && options.DryRun)
    {
        var seededNav = await SeedHeroFixtureAsync(stagedDbPath, extraFavorites: true);
        result.FixtureProfileId = seededNav.ProfileId;
        result.FixtureSourceId = seededNav.SourceId;
        result.FixtureMovieId = seededNav.Movies[1].MovieId;
        var navOk = VerifySeededFixture(stagedDbPath, seededNav, out var navDetail, expectedMovies: 17, expectedFavorites: 13);
        Check("fixture-seeded-and-verified", navOk, navDetail);
        result.Status = navOk ? "PASS" : "FAILED";
        result.Notes.Add("Dry-run navigation-preservation: fixture with extra favorites seeded and verified; launch skipped.");
        WriteResult();
        return navOk ? 0 : 2;
    }

    if (options.Scenario == "navigation-preservation")
    {
        var scenarioOk = await RunNavigationPreservationScenarioAsync(stagedAppDir, stagedDataDir, stagedDbPath);
        result.Status = scenarioOk && !checks.Values.Any(v => v == "FAIL") ? "PASS" : "FAILED";
        WriteResult();
        return result.Status == "PASS" ? 0 : 2;
    }

    if (options.Scenario == "profile-isolation" && options.DryRun)
    {
        var seededProfile = await SeedProfileIsolationFixtureAsync(stagedDbPath);
        result.FixtureProfileId = seededProfile.AlfaProfileId;
        result.FixtureSourceId = seededProfile.SourceId;
        result.FixtureMovieId = seededProfile.TargetMovieId;
        result.FixtureTargetTitle = seededProfile.TargetTitle;
        result.FixtureTargetRemoteId = seededProfile.TargetRemoteId;
        var profileVerifyOk = VerifyProfileIsolationFixture(stagedDbPath, seededProfile, out var profileVerifyDetail);
        Check("fixture-seeded-and-verified", profileVerifyOk, profileVerifyDetail);
        result.Status = profileVerifyOk ? "PASS" : "FAILED";
        result.Notes.Add("Dry-run profile-isolation: two-profile fixture seeded via production APIs and verified read-only; launch skipped.");
        WriteResult();
        return profileVerifyOk ? 0 : 2;
    }

    if (options.Scenario == "profile-isolation")
    {
        result.Step = "11B.5";
        var scenarioOk = await RunProfileIsolationScenarioAsync(stagedAppDir, stagedDataDir, stagedDbPath);
        var allPass = scenarioOk
            && result.Checkpoints.Count(c => c.Id.StartsWith("PROFILE-0", StringComparison.Ordinal)) >= 4
            && result.Checkpoints.Where(c => c.Id.StartsWith("PROFILE-0", StringComparison.Ordinal)).All(c => c.Status == "PASS")
            && !checks.Values.Any(v => v == "FAIL");
        result.Status = allPass ? "PASS" : "FAILED";
        WriteResult();
        return result.Status == "PASS" ? 0 : 2;
    }

    if (options.Scenario == "profile-05" && options.DryRun)
    {
        var seededP5 = await SeedProfileIsolationFixtureAsync(stagedDbPath);
        result.FixtureProfileId = seededP5.AlfaProfileId;
        result.FixtureSourceId = seededP5.SourceId;
        result.FixtureMovieId = seededP5.TargetMovieId;
        result.FixtureTargetTitle = seededP5.TargetTitle;
        result.FixtureTargetRemoteId = seededP5.TargetRemoteId;
        var p5VerifyOk = VerifyProfileIsolationFixture(stagedDbPath, seededP5, out var p5VerifyDetail);
        Check("fixture-seeded-and-verified", p5VerifyOk, p5VerifyDetail);
        result.Status = p5VerifyOk ? "PASS" : "FAILED";
        result.Notes.Add("Dry-run profile-05: two-profile fixture seeded via production APIs and verified read-only; launch skipped.");
        WriteResult();
        return p5VerifyOk ? 0 : 2;
    }

    if (options.Scenario == "profile-05")
    {
        result.Step = "11B.6E-B";
        var scenarioOkP5 = await RunProfile05ScenarioAsync(stagedAppDir, stagedDataDir, stagedDbPath);
        var p5Checkpoints = result.Checkpoints.Where(c => c.Id.StartsWith("PROFILE-05", StringComparison.Ordinal)).ToList();
        var allPassP5 = scenarioOkP5
            && p5Checkpoints.Count >= 5
            && p5Checkpoints.All(c => c.Status == "PASS")
            && !checks.Values.Any(v => v == "FAIL");
        result.Status = allPassP5 ? "PASS" : "FAILED";
        WriteResult();
        return result.Status == "PASS" ? 0 : 2;
    }

    if (options.Scenario == "shutdown-01")
    {
        result.Step = "11B.7C";
        var scenarioOkS01 = await RunShutdown01ScenarioAsync(stagedAppDir, stagedDataDir, stagedDbPath);
        var s01Checkpoints = result.Checkpoints.Where(c => c.Id.StartsWith("SHUTDOWN-01", StringComparison.Ordinal)).ToList();
        var allPassS01 = scenarioOkS01
            && s01Checkpoints.Count >= 3
            && s01Checkpoints.All(c => c.Status == "PASS")
            && !checks.Values.Any(v => v == "FAIL");
        result.Status = allPassS01 ? "PASS" : "FAILED";
        WriteResult();
        return result.Status == "PASS" ? 0 : 2;
    }

    if (options.Scenario == "shutdown-04" && options.DryRun)
    {
        var seededS04 = await SeedProfileIsolationFixtureAsync(stagedDbPath);
        result.FixtureProfileId = seededS04.AlfaProfileId;
        result.FixtureSourceId = seededS04.SourceId;
        result.FixtureMovieId = seededS04.TargetMovieId;
        result.FixtureTargetTitle = seededS04.TargetTitle;
        result.FixtureTargetRemoteId = seededS04.TargetRemoteId;
        var s04VerifyOk = VerifyProfileIsolationFixture(stagedDbPath, seededS04, out var s04VerifyDetail);
        Check("fixture-seeded-and-verified", s04VerifyOk, s04VerifyDetail);
        result.Status = s04VerifyOk ? "PASS" : "FAILED";
        result.Notes.Add("Dry-run shutdown-04: two-profile fixture seeded via production APIs and verified read-only; launch skipped.");
        WriteResult();
        return s04VerifyOk ? 0 : 2;
    }

    if (options.Scenario == "shutdown-04")
    {
        result.Step = "11B.7E";
        var scenarioOkS04 = await RunShutdown04ScenarioAsync(stagedAppDir, stagedDataDir, stagedDbPath);
        var s04Checkpoints = result.Checkpoints.Where(c => c.Id.StartsWith("SHUTDOWN-04", StringComparison.Ordinal)).ToList();
        var allPassS04 = scenarioOkS04
            && s04Checkpoints.Count >= 3
            && s04Checkpoints.All(c => c.Status == "PASS")
            && !checks.Values.Any(v => v == "FAIL");
        result.Status = allPassS04 ? "PASS" : "FAILED";
        WriteResult();
        return result.Status == "PASS" ? 0 : 2;
    }

    if (options.DryRun)
    {
        result.Status = "PASS";
        result.Notes.Add("Dry-run: staging + isolation verified; launch skipped by --dry-run.");
        WriteResult();
        return 0;
    }

    // ---- Launch the REAL application ----
    var psi = new ProcessStartInfo(result.StagedExePath)
    {
        Arguments = "--adaptive-shell-integration",
        WorkingDirectory = stagedAppDir,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = false,
    };
    process = Process.Start(psi)
        ?? throw new InvalidOperationException("Failed to start staged OwnTV.Desktop.App.exe.");
    process.EnableRaisingEvents = true;
    var stdoutLines = new ConcurrentQueue<string>();
    var stderrLines = new ConcurrentQueue<string>();
    _ = Task.Run(async () =>
    {
        string? line;
        while ((line = await process.StandardOutput.ReadLineAsync()) is not null) stdoutLines.Enqueue(line);
    });
    _ = Task.Run(async () =>
    {
        string? line;
        while ((line = await process.StandardError.ReadLineAsync()) is not null) stderrLines.Enqueue(line);
    });

    result.ProcessId = process.Id;
    var exePathOk = false;
    try
    {
        var mainModulePath = process.MainModule?.FileName;
        exePathOk = string.Equals(Path.GetFullPath(mainModulePath ?? ""), Path.GetFullPath(result.StagedExePath), StringComparison.OrdinalIgnoreCase);
        result.ProcessMainModulePath = mainModulePath;
    }
    catch (Exception ex) { result.ProcessMainModulePath = $"unavailable: {ex.Message}"; }
    Check("process-executable-path", exePathOk, $"pid={process.Id} module={result.ProcessMainModulePath}");

    // Bounded wait for a real, visible MainWindow (observable conditions only, no fixed sleep).
    var hwnd = IntPtr.Zero;
    var windowTitle = "";
    var windowClass = "";
    var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
    while (DateTime.UtcNow < deadline)
    {
        process.Refresh();
        if (process.HasExited) break;
        hwnd = process.MainWindowHandle;
        if (hwnd != IntPtr.Zero && Native.IsWindowVisible(hwnd))
        {
            windowTitle = Native.GetWindowText(hwnd);
            windowClass = Native.GetClassName(hwnd);
            if (Native.TryGetWindowRect(hwnd, out var wr) && wr.Width > 100 && wr.Height > 100
                && windowClass.StartsWith("HwndWrapper[OwnTV.Desktop.App", StringComparison.OrdinalIgnoreCase)
                && string.Equals(windowTitle, "OwnTV", StringComparison.Ordinal))
            {
                break;
            }
        }
        Thread.Sleep(100);
    }

    var windowReady = hwnd != IntPtr.Zero && !process.HasExited && Native.IsWindow(hwnd) && Native.IsWindowVisible(hwnd);
    windowClass = hwnd != IntPtr.Zero ? Native.GetClassName(hwnd) : "";
    windowTitle = hwnd != IntPtr.Zero ? Native.GetWindowText(hwnd) : "";
    Check("mainwindow-hwnd-valid", windowReady
        && windowClass.StartsWith("HwndWrapper[OwnTV.Desktop.App", StringComparison.OrdinalIgnoreCase)
        && string.Equals(windowTitle, "OwnTV", StringComparison.Ordinal),
        $"hwnd=0x{hwnd.ToInt64():X} class='{windowClass}' title='{windowTitle}'");
    Check("mainwindow-visible", windowReady && Native.IsWindowVisible(hwnd), $"visible={windowReady && Native.IsWindowVisible(hwnd)}");

    if (!windowReady)
    {
        result.StdOutTail = string.Join("\n", stdoutLines.TakeLast(50));
        result.StdErrTail = string.Join("\n", stderrLines.TakeLast(50));
        result.ErrosLogTail = ReadTail(Path.Combine(stagedDataDir, "erros.log"), 50);
        throw new InvalidOperationException(
            $"MainWindow did not become visible within {options.TimeoutSeconds}s. exited={process.HasExited} exitCode={(process.HasExited ? process.ExitCode : (int?)null)}");
    }

    result.WindowHandle = $"0x{hwnd.ToInt64():X}";
    result.WindowTitle = windowTitle;
    result.WindowClass = windowClass;
    _ = Native.TryGetWindowRect(hwnd, out windowRect);
    dpi = Native.GetDpiForWindow(hwnd);
    result.WindowRect = RectInfo.Of(windowRect);
    result.Dpi = dpi;

    // Bring to foreground so the capture reads actual screen pixels of THIS window.
    // Bounded poll on the observable foreground condition (no fixed sleep as success criteria).
    Native.BringToForeground(hwnd);
    var fgDeadline = DateTime.UtcNow.AddSeconds(5);
    while (DateTime.UtcNow < fgDeadline && Native.GetForegroundWindow() != hwnd)
    {
        Native.BringToForeground(hwnd);
        Thread.Sleep(100);
    }
    var foregroundOk = Native.GetForegroundWindow() == hwnd;
    Check("window-foreground", foregroundOk, $"foreground=0x{Native.GetForegroundWindow().ToInt64():X}");

    // ---- Adaptive shell verification (flag + UIA visibility of the adaptive host) ----
    var adaptiveViaUia = false;
    string adaptiveDetail;
    try
    {
        var rootEl = AutomationElement.FromHandle(hwnd);
        var byId = new PropertyCondition(AutomationElement.AutomationIdProperty, "AdaptiveShellHost");
        var hostEl = rootEl.FindFirst(TreeScope.Descendants, byId);
        if (hostEl is not null)
        {
            var rect = hostEl.Current.BoundingRectangle;
            var offscreen = hostEl.Current.IsOffscreen;
            adaptiveViaUia = !offscreen && rect.Width > 100 && rect.Height > 100;
            adaptiveDetail = $"AdaptiveShellHost found: offscreen={offscreen} rect={rect.Width:F0}x{rect.Height:F0}";
        }
        else
        {
            adaptiveDetail = "AdaptiveShellHost element not found via UIA";
        }
    }
    catch (Exception ex)
    {
        adaptiveDetail = $"UIA check unavailable: {ex.Message}";
    }
    result.AdaptiveShellViaUia = adaptiveViaUia;
    result.AdaptiveShellDetail = adaptiveDetail;
    Check("adaptive-shell-active", adaptiveViaUia, "--adaptive-shell-integration passed; " + adaptiveDetail);

    // ---- Capture actual screen pixels of the client area ----
    if (Native.TryGetClientRect(hwnd, out var clientDipRect) && Native.ClientToScreen(hwnd, 0, 0, out var clientOrigin))
    {
        var w = clientDipRect.Width;
        var h = clientDipRect.Height;
        if (w > 0 && h > 0)
        {
            using var bitmap = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.CopyFromScreen(clientOrigin.X, clientOrigin.Y, 0, 0, new Size(w, h));
            }
            screenshotPath = Path.Combine(evidenceDir, "mainwindow-11b1.png");
            bitmap.Save(screenshotPath, System.Drawing.Imaging.ImageFormat.Png);
            screenshotWidth = w;
            screenshotHeight = h;
            clientRectScreen = new rect_(clientOrigin.X, clientOrigin.Y, clientOrigin.X + w, clientOrigin.Y + h);
        }
    }

    if (screenshotPath is not null && File.Exists(screenshotPath))
    {
        using var loaded = new Bitmap(screenshotPath!);
        screenshotNonUniform = AnalyzeNonUniform(loaded, out screenshotSampledDistinctColors);
        var dimsOk = loaded.Width == clientRectScreen.Width && loaded.Height == clientRectScreen.Height && loaded.Width > 0;
        Check("screenshot-size", dimsOk, $"{loaded.Width}x{loaded.Height} client={clientRectScreen.Width}x{clientRectScreen.Height}");
        Check("screenshot-nonuniform", screenshotNonUniform, $"distinct sampled colors={screenshotSampledDistinctColors}");
        screenshotSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(screenshotPath))).ToLowerInvariant();
    }
    else
    {
        Check("screenshot-size", false, "capture produced no file");
    }
    result.ScreenshotPath = screenshotPath;
    result.ScreenshotSha256 = screenshotSha256;
    result.ScreenshotWidth = screenshotWidth;
    result.ScreenshotHeight = screenshotHeight;
    result.ScreenshotNonUniform = screenshotNonUniform;
    result.ClientRectScreen = RectInfo.Of(clientRectScreen);

    // Database must have been created+migrated inside the isolated stage by the real app.
    var dbOk = File.Exists(stagedDbPath) && new FileInfo(stagedDbPath).Length > 0 && HasSqliteHeader(stagedDbPath);
    Check("database-isolated-created", dbOk, stagedDbPath);

    // ---- Graceful shutdown of the window created by this harness only ----
    var shutdownOk = false;
    string shutdownDetail;
    try
    {
        Native.PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        shutdownOk = process.WaitForExit(Math.Min(30000, options.TimeoutSeconds * 1000));
        if (!shutdownOk)
        {
            _ = process.CloseMainWindow();
            shutdownOk = process.WaitForExit(10000);
        }
        if (!shutdownOk && !process.HasExited)
        {
            process.Kill(entireProcessTree: false);
            shutdownOk = process.WaitForExit(10000);
            shutdownDetail = "graceful close timed out; terminated only the harness-created process";
        }
        else
        {
            shutdownDetail = "WM_CLOSE accepted";
        }
        process.Refresh();
        result.ProcessExitCode = process.HasExited ? process.ExitCode : null;
    }
    catch (Exception ex)
    {
        shutdownDetail = $"shutdown error: {ex.Message}";
        result.ProcessExitCode = process.HasExited ? process.ExitCode : null;
    }
    var hwndGone = hwnd == IntPtr.Zero || !Native.IsWindow(hwnd);
    var orphanLeft = false;
    try
    {
        var survivors = Process.GetProcessesByName("OwnTV.Desktop.App");
        orphanLeft = survivors.Any(p => p.Id == process.Id && !p.HasExited);
        foreach (var s in survivors) s.Dispose();
    }
    catch { /* process enumeration best-effort */ }
    result.ShutdownDetail = shutdownDetail;
    Check("graceful-shutdown", shutdownOk && hwndGone, $"{shutdownDetail}; exitCode={result.ProcessExitCode}");
    Check("no-orphaned-harness-process", !orphanLeft, $"pid={process.Id}");
    Native.RemoveTopmost(hwnd);
    result.DataDirListing = ListStageDataFiles(stageDir);
    result.ErrosLogTail = ReadTail(Path.Combine(stagedDataDir, "erros.log"), 50);
    result.StdOutTail = string.Join("\n", stdoutLines.TakeLast(50));
    result.StdErrTail = string.Join("\n", stderrLines.TakeLast(50));

    var failed = checks.Values.Any(v => v == "FAIL");
    result.Status = failed ? "FAILED" : "PASS";
    WriteResult();
    return failed ? 2 : 0;
}
catch (Exception ex)
{
    result.Status = result.DesktopBlocked ? "BLOCKED" : "FAILED";
    result.Error = ex.ToString();
    Console.WriteLine($"[FAIL] harness-error - {ex.GetType().Name}: {ex.Message}");
    // The process may already have been disposed by a shutdown helper; a disposed
    // Process throws on HasExited. Guard it so WriteResult below always runs.
    bool processAlive = false;
    try { processAlive = process is not null && !process.HasExited; } catch { processAlive = false; }
    if (processAlive && process is not null)
    {
        try
        {
            process.Kill(entireProcessTree: false);
            _ = process.WaitForExit(10000);
        }
        catch { /* best-effort cleanup of own process only */ }
    }
    WriteResult();
    return result.Status == "BLOCKED" ? 3 : 2;
}
finally
{
    try { foreach (var launched in launchedProcesses) { try { launched.Dispose(); } catch { } } } catch { }
    try { process?.Dispose(); } catch { }
    // 11B.3 cleanup root cause (11B.2 leftover): the harness's pooled SQLite connections
    // (seed + read-only polls) keep owntv-core.db{,-wal,-shm} locked after app exit - exactly
    // the 3 files that survived. Release pools before deleting the harness-owned stage.
    try { SqliteConnection.ClearAllPools(); } catch { }
    if (stageDir is not null && !options.KeepTemp && !options.DryRun)
    {
        TryDeleteDirectory(stageDir);
    }
    else if (stageDir is not null && options.DryRun)
    {
        TryDeleteDirectory(stageDir);
    }
    // --keep-temp preserves the stage for diagnosis; evidence is always outside the stage.
}

// ---------------- Step 11B.2: real Hero favorite-toggle scenario ----------------

async Task<bool> RunHeroFavoriteScenarioAsync(string stagedAppDir, string stagedDataDir, string stagedDbPath)
{
    var dbLog = new List<string>();
    void LogDb(string entry) { lock (dbLog) { dbLog.Add($"{DateTimeOffset.UtcNow:HH:mm:ss} {entry}"); result.DbQueryLog = string.Join("\n", dbLog); } }
    void Checkpoint(string id, bool ok, Process proc, IntPtr h, long profileId, string hero, string expected, string observed, string dbResult, (string Path, string Sha)? shot)
    {
        result.Checkpoints.Add(new Checkpoint
        {
            Id = id,
            TimestampUtc = DateTimeOffset.UtcNow,
            ProcessId = proc.Id,
            WindowHandle = $"0x{h.ToInt64():X}",
            ProfileId = profileId,
            HeroIdentity = hero,
            FavoriteExpected = expected,
            FavoriteObserved = observed,
            SqliteResult = dbResult,
            ScreenshotPath = shot?.Path,
            ScreenshotSha256 = shot?.Sha,
            Status = ok ? "PASS" : "FAIL",
        });
        Check(id, ok, $"{hero} expected={expected} observed={observed} db=[{dbResult}]");
    }

    (Process Proc, IntPtr Hwnd, ConcurrentQueue<string> Out, ConcurrentQueue<string> Err, AutomationElement? Root) Launch(string tag)
    {
        var psi = new ProcessStartInfo(Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe"))
        {
            Arguments = "--adaptive-shell-integration",
            WorkingDirectory = stagedAppDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = false,
        };
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start staged app.");
        process = proc;
        proc.EnableRaisingEvents = true;
        var so = new ConcurrentQueue<string>();
        var se = new ConcurrentQueue<string>();
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardOutput.ReadLineAsync()) is not null) so.Enqueue(l); });
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardError.ReadLineAsync()) is not null) se.Enqueue(l); });
        string? module = null;
        var moduleDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < moduleDeadline)
        {
            try { module = proc.MainModule?.FileName; } catch { module = null; }
            if (!string.IsNullOrWhiteSpace(module)) break;
            Thread.Sleep(100);
        }
        Check($"{tag}-process-executable-path",
            !string.IsNullOrWhiteSpace(module)
            && string.Equals(Path.GetFullPath(module), Path.GetFullPath(Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe")), StringComparison.OrdinalIgnoreCase),
            $"pid={proc.Id} module={module}");
        var h = IntPtr.Zero;
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            proc.Refresh();
            if (proc.HasExited) break;
            h = proc.MainWindowHandle;
            if (h != IntPtr.Zero && Native.IsWindowVisible(h)
                && Native.TryGetWindowRect(h, out var wr) && wr.Width > 100 && wr.Height > 100
                && Native.GetClassName(h).StartsWith("HwndWrapper[OwnTV.Desktop.App", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Native.GetWindowText(h), "OwnTV", StringComparison.Ordinal))
            {
                break;
            }
            Thread.Sleep(100);
        }
        var ready = h != IntPtr.Zero && !proc.HasExited && Native.IsWindow(h) && Native.IsWindowVisible(h);
        Check($"{tag}-mainwindow-hwnd-valid", ready, $"hwnd=0x{h.ToInt64():X} title='{(h == IntPtr.Zero ? "" : Native.GetWindowText(h))}'");
        if (!ready) throw new InvalidOperationException($"{tag}: MainWindow did not become visible. exited={proc.HasExited}");
        result.ProcessId = proc.Id;
        result.WindowHandle = $"0x{h.ToInt64():X}";
        result.WindowTitle = Native.GetWindowText(h);
        result.WindowClass = Native.GetClassName(h);
        result.ProcessMainModulePath = module;
        _ = Native.TryGetWindowRect(h, out var wrect);
        result.WindowRect = RectInfo.Of(wrect);
        result.Dpi = Native.GetDpiForWindow(h);
        TryDismissFirewallPrompt(h);
        Native.BringToForeground(h);
        var fgDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < fgDeadline && Native.GetForegroundWindow() != h)
        {
            Native.BringToForeground(h);
            Thread.Sleep(100);
        }
        Check($"{tag}-window-foreground", Native.GetForegroundWindow() == h, $"foreground=0x{Native.GetForegroundWindow().ToInt64():X}");
        AutomationElement? root = null;
        try { root = AutomationElement.FromHandle(h); } catch { }
        var host = root is null ? null : FindByAutomationId(root, "AdaptiveShellHost");
        var adaptiveOk = host is not null && !host.Current.IsOffscreen && host.Current.BoundingRectangle.Width > 100;
        result.AdaptiveShellViaUia = adaptiveOk;
        result.AdaptiveShellDetail = host is null ? "AdaptiveShellHost not found" : $"offscreen={host.Current.IsOffscreen} rect={host.Current.BoundingRectangle.Width:F0}x{host.Current.BoundingRectangle.Height:F0}";
        Check($"{tag}-adaptive-shell-active", adaptiveOk, result.AdaptiveShellDetail);
        return (proc, h, so, se, root);
    }

    int Shutdown(Process proc, IntPtr h, string tag)
    {
        Native.PostMessage(h, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        var ok = proc.WaitForExit(30000);
        if (!ok) { _ = proc.CloseMainWindow(); ok = proc.WaitForExit(10000); }
        if (!ok && !proc.HasExited) { proc.Kill(entireProcessTree: false); ok = proc.WaitForExit(10000); }
        proc.Refresh();
        var code = proc.HasExited ? proc.ExitCode : -1;
        var gone = h == IntPtr.Zero || !Native.IsWindow(h);
        var orphan = false;
        try
        {
            var survivors = Process.GetProcessesByName("OwnTV.Desktop.App");
            orphan = survivors.Any(p => p.Id == proc.Id && !p.HasExited);
            foreach (var s in survivors) s.Dispose();
        }
        catch { }
        Check($"{tag}-graceful-shutdown", ok && gone && !orphan, $"exitCode={code} hwndGone={gone} orphan={orphan}");
        Native.RemoveTopmost(h);
        result.ProcessExitCode = code;
        return code;
    }

    (string Path, string Sha) CaptureShot(IntPtr h, string fileName)
    {
        TryDismissFirewallPrompt(h);
        Native.BringToForeground(h);
        Thread.Sleep(120);
        var path = Path.Combine(evidenceDir, fileName);
        using var bmp = CaptureClientBitmap(h, out var origin, out var size);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        _ = origin; _ = size;
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        return (path, sha);
    }

    Bitmap CaptureProbe(IntPtr h) => CaptureClientBitmap(h, out _, out _);

    static Bitmap CaptureClientBitmap(IntPtr h, out Native.POINT origin, out Size size)
    {
        if (!Native.TryGetClientRect(h, out var cr) || cr.Width <= 0 || cr.Height <= 0
            || !Native.ClientToScreen(h, 0, 0, out origin))
        {
            throw new InvalidOperationException("Could not resolve client rect/origin for capture.");
        }
        size = new Size(cr.Width, cr.Height);
        var bmp = new Bitmap(size.Width, size.Height);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(origin.X, origin.Y, 0, 0, size);
        return bmp;
    }

    static double RegionMeanAbsDiff(Bitmap a, Bitmap b, Rectangle rel)
    {
        var x0 = Math.Max(0, rel.X); var y0 = Math.Max(0, rel.Y);
        var x1 = Math.Min(Math.Min(a.Width, b.Width), rel.Right);
        var y1 = Math.Min(Math.Min(a.Height, b.Height), rel.Bottom);
        if (x1 <= x0 || y1 <= y0) return -1;
        double sum = 0; long n = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var ca = a.GetPixel(x, y); var cb = b.GetPixel(x, y);
                sum += Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B);
                n++;
            }
        }
        return n == 0 ? -1 : sum / (3.0 * n);
    }

    static double RegionMeanAbsDiffTwoRects(Bitmap a, Rectangle ra, Bitmap b, Rectangle rb)
    {
        var w = Math.Min(ra.Width, rb.Width);
        var h = Math.Min(ra.Height, rb.Height);
        if (w <= 0 || h <= 0) return -1;
        double sum = 0; long n = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var ax = ra.X + x; var ay = ra.Y + y;
                var bx = rb.X + x; var by = rb.Y + y;
                if (ax < 0 || ay < 0 || ax >= a.Width || ay >= a.Height || bx < 0 || by < 0 || bx >= b.Width || by >= b.Height) continue;
                var ca = a.GetPixel(ax, ay); var cb = b.GetPixel(bx, by);
                sum += Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B);
                n++;
            }
        }
        return n == 0 ? -1 : sum / (3.0 * n);
    }

    static AutomationElement? FindByAutomationId(AutomationElement root, string id)
    {
        try { return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)); }
        catch { return null; }
    }

    static List<string> TextNames(AutomationElement root)
    {
        var names = new List<string>();
        try
        {
            var texts = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in texts)
            {
                if (!string.IsNullOrWhiteSpace(t.Current.Name)) names.Add(t.Current.Name);
            }
        }
        catch { }
        return names;
    }

    // NOTE: mouse_event dx/dy are RELATIVE mickeys unless MOUSEEVENTF_ABSOLUTE is set;
    // position the cursor with SetCursorPos and pass 0,0 so the press lands under the cursor.
    void RealClickAt(int x, int y)
    {
        Native.SetCursorPos(x, y);
        Native.mouse_event(0x0002 /* LEFTDOWN */, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
    }

    void RealReleaseAt(int x, int y)
    {
        Native.SetCursorPos(x, y);
        Native.mouse_event(0x0004 /* LEFTUP */, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
    }

    // ---- Fixture (production stores/migrations; isolated staged DB only) ----
    var seeded = await SeedHeroFixtureAsync(stagedDbPath);
    result.FixtureProfileId = seeded.ProfileId;
    result.FixtureSourceId = seeded.SourceId;
    var verify = VerifySeededFixture(stagedDbPath, seeded, out var verifyLog);
    LogDb("seed-verify: " + verifyLog);
    Check("fixture-seed-verified", verify, verifyLog);
    if (!verify) { return false; }

    var titles = seeded.Movies.Select(m => m.Title).ToList();
    var favQuery = QueryFavorites(stagedDbPath, seeded.ProfileId, seeded.Movies[0].RemoteId);
    LogDb("initial: " + favQuery.Log);
    Check("fixture-favorite-initially-off", favQuery.Total == 0 && !favQuery.TargetPresent, favQuery.Log);
    if (favQuery.Total != 0) { return false; }

    // ================= Launch 1: OFF -> ON =================
    var (proc1, hwnd1, out1, err1, _) = Launch("launch1");
    var root1 = AutomationElement.FromHandle(hwnd1);

    // Bounded wait for Home load: a seeded hero title visible and no loading text.
    string? loadedTitle = null;
    var loadDeadline = DateTime.UtcNow.AddSeconds(60);
    while (DateTime.UtcNow < loadDeadline)
    {
        TryDismissFirewallPrompt(hwnd1);
        var texts = TextNames(root1);
        loadedTitle = titles.FirstOrDefault(t => texts.Contains(t));
        if (loadedTitle is not null && !texts.Any(t => t.Contains("Loading trending"))) break;
        if (proc1.HasExited) break;
        Thread.Sleep(250);
    }
    Check("launch1-home-loaded-hero-visible", loadedTitle is not null, $"hero='{loadedTitle}' textsSample={string.Join(" | ", TextNames(root1).Take(12))}");
    if (loadedTitle is null)
    {
        result.StdOutTail = string.Join("\n", out1.TakeLast(30));
        result.StdErrTail = string.Join("\n", err1.TakeLast(30));
        Shutdown(proc1, hwnd1, "launch1-fail");
        return false;
    }

    // Optional index-1 selection via a real horizontal swipe on the hero (dots are not clickable).
    var swipeNote = "not-attempted";
    var heroGrid = FindByAutomationId(root1, "HeroGrid");
    if (heroGrid is not null)
    {
        var hr = heroGrid.Current.BoundingRectangle;
        var startX = (int)(hr.X + hr.Width * 0.6);
        var startY = (int)(hr.Y + hr.Height * 0.5);
        Native.SetCursorPos(startX, startY);
        Native.mouse_event(0x0002, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
        for (var i = 1; i <= 10; i++)
        {
            Native.SetCursorPos(startX - i * 30, startY);
            Thread.Sleep(30);
        }
        Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
        var swipeDeadline = DateTime.UtcNow.AddSeconds(6);
        string? afterSwipe = null;
        while (DateTime.UtcNow < swipeDeadline)
        {
            var texts = TextNames(root1);
            afterSwipe = titles.FirstOrDefault(t => texts.Contains(t));
            if (afterSwipe is not null && afterSwipe != loadedTitle) break;
            Thread.Sleep(200);
        }
        swipeNote = afterSwipe is not null && afterSwipe != loadedTitle
            ? $"swipe selected non-zero hero '{afterSwipe}'"
            : $"swipe did not change hero (still '{afterSwipe ?? loadedTitle}'); proceeding with visible hero";
        result.Notes.Add("Hero index selection: " + swipeNote);
    }

    var favButton = FindByAutomationId(root1, "HeroFavoriteButton");
    Check("launch1-hero-favorite-button-found", favButton is not null,
        favButton is null ? "AutomationId HeroFavoriteButton not found" : $"rect={favButton.Current.BoundingRectangle} name='{favButton.Current.Name}' help='{favButton.Current.HelpText}'");
    if (favButton is null) { Shutdown(proc1, hwnd1, "launch1-fail"); return false; }
    var btnRect = favButton.Current.BoundingRectangle;
    var btnCenterX = (int)(btnRect.X + btnRect.Width / 2);
    var btnCenterY = (int)(btnRect.Y + btnRect.Height / 2);
    _ = Native.ClientToScreen(hwnd1, 0, 0, out var origin1);
    // Compare only the heart-icon core: the full button rect also contains the focus border
    // (dotted outline appears once the button is clicked/focused) and hover/tooltip chrome.
    static Rectangle InnerIconRect(Rectangle r) => new(r.X + 14, r.Y + 14, Math.Max(8, r.Width - 28), Math.Max(8, r.Height - 28));
    var btnRel = InnerIconRect(new Rectangle(
        (int)Math.Round(btnRect.X - origin1.X), (int)Math.Round(btnRect.Y - origin1.Y),
        (int)Math.Round(btnRect.Width), (int)Math.Round(btnRect.Height)));

    string? TitleAtClick()
    {
        try
        {
            var texts = TextNames(AutomationElement.FromHandle(hwnd1));
            return titles.FirstOrDefault(t => texts.Contains(t));
        }
        catch { return null; }
    }

    // OFF checkpoint (screenshot before toggle).
    var shotOff = CaptureShot(hwnd1, "hero-favorite-OFF-before.png");
    using var bmpOff = CaptureProbe(hwnd1);
    var pagerBefore = ActivePagerIndex(root1);
    var titleBefore = TitleAtClick();
    var favBefore = QueryFavorites(stagedDbPath, seeded.ProfileId, titleBefore is null ? seeded.Movies[0].RemoteId : seeded.Movies.First(m => m.Title == titleBefore).RemoteId);
    LogDb("before-toggle: " + favBefore.Log);
    Checkpoint("CP0-favorite-off", favBefore.Total == 0 && !favBefore.TargetPresent && titleBefore is not null,
        proc1, hwnd1, seeded.ProfileId, titleBefore ?? "?", "OFF",
        favBefore.TargetPresent ? "ON" : "OFF", favBefore.Log, shotOff);

    // Real press: mouse-down over the hero pauses auto-advance; read title while held; release = click.
    TryDismissFirewallPrompt(hwnd1);
    Native.BringToForeground(hwnd1);
    RealClickAt(btnCenterX, btnCenterY);
    Thread.Sleep(250);
    var titleAtClick = TitleAtClick();
    result.HeroTitleAtClick = titleAtClick;
    RealReleaseAt(btnCenterX, btnCenterY);
    Native.SetCursorPos(origin1.X + 40, origin1.Y + 40); // park mouse away: no tooltip/hover in probes
    var target = seeded.Movies.FirstOrDefault(m => m.Title == titleAtClick) ?? seeded.Movies[0];
    result.FixtureTargetTitle = target.Title;
    result.FixtureTargetRemoteId = target.RemoteId;
    result.FixtureMovieId = target.MovieId;
    Console.WriteLine($"clicked HeroFavoriteButton at ({btnCenterX},{btnCenterY}); titleAtClick='{titleAtClick}' targetRemote={target.RemoteId}");

    // Bounded poll: SQLite persistence (observable completion, read-only queries).
    var dbDeadline = DateTime.UtcNow.AddSeconds(30);
    FavoriteQuery favOn;
    while (true)
    {
        favOn = QueryFavorites(stagedDbPath, seeded.ProfileId, target.RemoteId);
        LogDb("poll-on: " + favOn.Log);
        if (favOn.TargetPresent || proc1.HasExited || DateTime.UtcNow >= dbDeadline) break;
        Thread.Sleep(250);
    }
    Check("hero-toggle-on-sqlite-persisted", favOn.TargetPresent && favOn.Total == 1,
        $"profile={seeded.ProfileId} mediaType=MOVIE item(remote={target.RemoteId},movieId={target.MovieId}) log={favOn.Log}");

    // Status toast (supporting observable; not the sole persistence proof).
    var toastOn = PollForText(hwnd1, ["Added to favourites", "Adicionado aos favoritos"], 6);
    result.Notes.Add(toastOn ? "Status toast 'favorite on' observed via UIA." : "Status toast for ON not observed in UIA within 6s (supporting evidence only).");

    // Bounded poll: reload applied (hero favorite region changes + same hero title remains).
    var regionDeadline = DateTime.UtcNow.AddSeconds(20);
    double diffOn = -1;
    while (DateTime.UtcNow < regionDeadline)
    {
        TryDismissFirewallPrompt(hwnd1);
        using var probe = CaptureProbe(hwnd1);
        diffOn = RegionMeanAbsDiff(bmpOff, probe, btnRel);
        if (diffOn > 1.0) break;
        Thread.Sleep(300);
    }
    var titleAfterOn = TitleAtClick();
    var pagerAfterOn = ActivePagerIndex(AutomationElement.FromHandle(hwnd1));
    var textsAfterOn = TextNames(AutomationElement.FromHandle(hwnd1));
    var cardCountOn = textsAfterOn.Count(t => t == target.Title);
    var shotOn = CaptureShot(hwnd1, "hero-favorite-ON-after.png");
    Check("hero-on-indicator-region-changed", diffOn > 1.0, $"meanAbsDiff(buttonRegion)={diffOn:F2} threshold=>1.0");
    Check("hero-restored-after-reload-on", titleAfterOn == target.Title,
        $"titleBefore='{titleBefore}' titleAtClick='{titleAtClick}' titleAfter='{titleAfterOn}' pagerDots(before={pagerBefore},after={pagerAfterOn}; -1=not exposed via UIA) cardTitleOccurrences={cardCountOn}");
    Check("favorite-movies-row-reflects-on", cardCountOn >= 2, $"favorite card title occurrences={cardCountOn} (hero + card expected >=2)");
    Checkpoint("CP1-favorite-on", favOn.TargetPresent && diffOn > 1.0 && titleAfterOn == target.Title,
        proc1, hwnd1, seeded.ProfileId, target.Title, "ON", favOn.TargetPresent ? "ON" : "OFF", favOn.Log, shotOn);

    // ================= Restart persistence (same stage/DB) =================
    var exit1 = Shutdown(proc1, hwnd1, "launch1");
    if (exit1 != 0) { return false; }
    var favAfterClose = QueryFavorites(stagedDbPath, seeded.ProfileId, target.RemoteId);
    LogDb("after-launch1-close: " + favAfterClose.Log);
    Check("restart-db-still-on-after-close", favAfterClose.TargetPresent && favAfterClose.Total == 1, favAfterClose.Log);

    var (proc2, hwnd2, out2, err2, _) = Launch("launch2");
    var root2 = AutomationElement.FromHandle(hwnd2);
    string? titleRestart = null;
    var restartDeadline = DateTime.UtcNow.AddSeconds(60);
    while (DateTime.UtcNow < restartDeadline)
    {
        TryDismissFirewallPrompt(hwnd2);
        var texts = TextNames(root2);
        titleRestart = titles.FirstOrDefault(t => texts.Contains(t));
        if (titleRestart is not null && !texts.Any(t => t.Contains("Loading trending"))) break;
        if (proc2.HasExited) break;
        Thread.Sleep(250);
    }
    var favBtn2 = FindByAutomationId(root2, "HeroFavoriteButton");
    _ = Native.ClientToScreen(hwnd2, 0, 0, out var origin2);
    var btnRel2 = btnRel;
    if (favBtn2 is not null)
    {
        var r2 = favBtn2.Current.BoundingRectangle;
        btnRel2 = InnerIconRect(new Rectangle((int)Math.Round(r2.X - origin2.X), (int)Math.Round(r2.Y - origin2.Y), (int)Math.Round(r2.Width), (int)Math.Round(r2.Height)));
    }
    using var bmpRestart = CaptureProbe(hwnd2);
    var diffRestartVsOff = RegionMeanAbsDiffTwoRects(bmpOff, btnRel, bmpRestart, btnRel2);
    var shotRestart = CaptureShot(hwnd2, "hero-favorite-ON-after-restart.png");
    var favRestart = QueryFavorites(stagedDbPath, seeded.ProfileId, target.RemoteId);
    LogDb("restart: " + favRestart.Log);
    Check("restart-favorite-remains-on", favRestart.TargetPresent && titleRestart == target.Title && diffRestartVsOff > 1.0,
        $"titleRestart='{titleRestart}' diffVsOff={diffRestartVsOff:F2} db={favRestart.Log}");
    Checkpoint("CP2-restart-persistence-on", favRestart.TargetPresent && titleRestart == target.Title,
        proc2, hwnd2, seeded.ProfileId, target.Title, "ON", favRestart.TargetPresent ? "ON" : "OFF", favRestart.Log, shotRestart);

    // ================= Launch 2: ON -> OFF =================
    if (favBtn2 is null)
    {
        Check("launch2-hero-favorite-button-found", false, "AutomationId HeroFavoriteButton not found after restart");
        Shutdown(proc2, hwnd2, "launch2-fail");
        return false;
    }
    var br2 = favBtn2.Current.BoundingRectangle;
    var cx2 = (int)(br2.X + br2.Width / 2);
    var cy2 = (int)(br2.Y + br2.Height / 2);
    TryDismissFirewallPrompt(hwnd2);
    Native.BringToForeground(hwnd2);
    RealClickAt(cx2, cy2);
    Thread.Sleep(250);
    var titleAtClick2 = TitleAtClick2();
    string? TitleAtClick2()
    {
        try
        {
            var texts = TextNames(AutomationElement.FromHandle(hwnd2));
            return titles.FirstOrDefault(t => texts.Contains(t));
        }
        catch { return null; }
    }
    RealReleaseAt(cx2, cy2);
    Native.SetCursorPos(origin2.X + 40, origin2.Y + 40); // park mouse away: no tooltip/hover in probes
    Console.WriteLine($"second click at ({cx2},{cy2}); titleAtClick2='{titleAtClick2}'");

    var dbDeadline2 = DateTime.UtcNow.AddSeconds(30);
    FavoriteQuery favOff;
    while (true)
    {
        favOff = QueryFavorites(stagedDbPath, seeded.ProfileId, target.RemoteId);
        LogDb("poll-off: " + favOff.Log);
        if ((!favOff.TargetPresent && favOff.Total == 0) || proc2.HasExited || DateTime.UtcNow >= dbDeadline2) break;
        Thread.Sleep(250);
    }
    Check("hero-toggle-off-sqlite-removed", !favOff.TargetPresent && favOff.Total == 0, favOff.Log);
    var toastOff = PollForText(hwnd2, ["Removed from favourites", "Removido dos favoritos"], 6);
    result.Notes.Add(toastOff ? "Status toast 'favorite off' observed via UIA." : "Status toast for OFF not observed in UIA within 6s (supporting evidence only).");

    // Combined bounded poll: fresh button rect each iteration (window may have moved between
    // launches), dismiss any firewall prompt, and require BOTH outline restored and hero title
    // preserved in the same iteration (auto-advance would otherwise race a long poll).
    var regionDeadline2 = DateTime.UtcNow.AddSeconds(15);
    double diffBack = -1;
    string? titleAfterOff = null;
    while (DateTime.UtcNow < regionDeadline2)
    {
        TryDismissFirewallPrompt(hwnd2);
        AutomationElement? freshBtn = null;
        try { freshBtn = FindByAutomationId(AutomationElement.FromHandle(hwnd2), "HeroFavoriteButton"); } catch { }
        var freshRel = btnRel2;
        if (freshBtn is not null)
        {
            var fr = freshBtn.Current.BoundingRectangle;
            _ = Native.ClientToScreen(hwnd2, 0, 0, out var forigin);
            freshRel = InnerIconRect(new Rectangle((int)Math.Round(fr.X - forigin.X), (int)Math.Round(fr.Y - forigin.Y), (int)Math.Round(fr.Width), (int)Math.Round(fr.Height)));
        }
        using var probe = CaptureProbe(hwnd2);
        diffBack = RegionMeanAbsDiffTwoRects(bmpOff, btnRel, probe, freshRel);
        titleAfterOff = TitleAtClick2();
        // Restored-to-OFF means the region is far closer to the OFF capture than the ON capture
        // was (51.55 in the reference run; residual ~4 comes from 1-2px layout shift + focus chrome).
        var offThreshold = Math.Max(1.0, diffOn * 0.2);
        if (diffBack >= 0 && diffBack <= offThreshold && titleAfterOff == target.Title) break;
        Thread.Sleep(300);
    }
    var textsAfterOff = TextNames(AutomationElement.FromHandle(hwnd2));
    var cardCountOff = textsAfterOff.Count(t => t == target.Title);
    var shotOff2 = CaptureShot(hwnd2, "hero-favorite-OFF-after.png");
    Check("hero-off-indicator-restored", diffBack >= 0 && diffBack <= Math.Max(1.0, diffOn * 0.2),
        $"meanAbsDiff(vs OFF capture)={diffBack:F2} threshold<={Math.Max(1.0, diffOn * 0.2):F2} (ON diff was {diffOn:F2})");
    Check("hero-restored-after-reload-off", titleAfterOff == target.Title && cardCountOff == 1,
        $"titleAfterOff='{titleAfterOff}' cardTitleOccurrences={cardCountOff} (hero only expected)");
    Checkpoint("CP3-favorite-off-again", !favOff.TargetPresent && favOff.Total == 0 && titleAfterOff == target.Title,
        proc2, hwnd2, seeded.ProfileId, target.Title, "OFF", favOff.TargetPresent ? "ON" : "OFF", favOff.Log, shotOff2);

    var exit2 = Shutdown(proc2, hwnd2, "launch2");
    result.StdOutTail = string.Join("\n", err2.TakeLast(30));
    result.StdErrTail = string.Join("\n", out2.TakeLast(30));
    result.ErrosLogTail = ReadTail(Path.Combine(stagedDataDir, "erros.log"), 50);
    result.DataDirListing = ListStageDataFiles(Path.GetDirectoryName(stagedDbPath) ?? stagedDataDir);
    return exit1 == 0 && exit2 == 0;

    // The app unconditionally starts its LAN sync listener (App.OnStartup -> StartSyncAsync),
    // so Windows Firewall prompts once per staged exe path and would cover/intercept the hero
    // button. Dismiss it via UIA "Cancel" (blocks only the sync listener; app otherwise soft-fails).
    bool TryDismissFirewallPrompt(IntPtr ownHwnd)
    {
        // Require the prompt's distinctive phrase only: bare "Windows Security" also matches
        // unrelated notifications/action-center windows and caused harmless false dismissals.
        static bool IsFirewallText(string s) =>
            s.Contains("allow public and private networks", StringComparison.OrdinalIgnoreCase);

        bool ClickCancel(AutomationElement windowRoot, string how)
        {
            AutomationElement? cancel = null;
            try
            {
                var buttons = windowRoot.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                foreach (AutomationElement b in buttons)
                {
                    if (string.Equals(b.Current.Name, "Cancel", StringComparison.OrdinalIgnoreCase)) { cancel = b; break; }
                }
            }
            catch { }
            if (cancel is not null)
            {
                try
                {
                    if (cancel.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                    {
                        ((InvokePattern)pattern).Invoke();
                        Console.WriteLine($"dismissed Windows Firewall prompt via UIA Cancel ({how})");
                        return true;
                    }
                }
                catch { }
                var r = cancel.Current.BoundingRectangle;
                Native.SetCursorPos((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
                Native.mouse_event(0x0002, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
                Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
                Console.WriteLine($"dismissed Windows Firewall prompt via mouse click on Cancel button ({how})");
                return true;
            }
            // Fallback: Cancel sits bottom-right of the prompt; click relative to the dialog rect.
            try
            {
                var wr = windowRoot.Current.BoundingRectangle;
                if (wr.Width > 200 && wr.Height > 200)
                {
                    var cx = (int)(wr.X + wr.Width * 0.674);
                    var cy = (int)(wr.Y + wr.Height * 0.908);
                    Native.SetCursorPos(cx, cy);
                    Native.mouse_event(0x0002, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
                    Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
                    Console.WriteLine($"dismissed Windows Firewall prompt via dialog-rect relative click at ({cx},{cy}) ({how})");
                    return true;
                }
            }
            catch { }
            Console.WriteLine("Windows Firewall prompt detected but Cancel button could not be located/invoked.");
            return false;
        }

        // Primary: search the UIA desktop root for a firewall prompt window.
        try
        {
            var desktop = AutomationElement.RootElement;
            var windows = desktop.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
            foreach (AutomationElement w in windows)
            {
                IntPtr handle = IntPtr.Zero;
                try { handle = new IntPtr(w.Current.NativeWindowHandle); } catch { }
                if (handle == ownHwnd) continue;
                try
                {
                    var wr = w.Current.BoundingRectangle;
                    // The desktop/program-manager window also contains the prompt text in its
                    // subtree; only dialog-sized windows are real candidates.
                    if (wr.Width > 900 || wr.Height > 900 || wr.Width < 200 || wr.Height < 200) continue;
                }
                catch { continue; }
                string wname = "";
                try { wname = w.Current.Name ?? ""; } catch { }
                var texts = TextNames(w);
                if (IsFirewallText(wname) || texts.Any(IsFirewallText))
                {
                    return ClickCancel(w, "uia-desktop-root");
                }
            }
        }
        catch { }

        // Fallback: enumerate top-level windows and inspect by title/UIA handle.
        var dismissed = false;
        Native.EnumWindows((h, _) =>
        {
            if (h == ownHwnd || dismissed || !Native.IsWindowVisible(h)) return true;
            try
            {
                if (!Native.TryGetWindowRect(h, out var wr) || wr.Width > 900 || wr.Height > 900 || wr.Width < 200 || wr.Height < 200) return true;
                var title = Native.GetWindowText(h);
                AutomationElement? root = null;
                try { root = AutomationElement.FromHandle(h); } catch { }
                var texts = root is null ? new List<string>() : TextNames(root);
                if (!IsFirewallText(title) && !texts.Any(IsFirewallText)) return true;
                Console.WriteLine($"firewall candidate hwnd=0x{h.ToInt64():X} class='{Native.GetClassName(h)}' title='{title}' rect={wr.Width}x{wr.Height}@({wr.Left},{wr.Top})");
                if (root is not null && ClickCancel(root, "enumwindows"))
                {
                    dismissed = true;
                    return false;
                }
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return dismissed;
    }

    bool PollForText(IntPtr h, string[] needles, int seconds)
    {
        var dl = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < dl)
        {
            try
            {
                var texts = TextNames(AutomationElement.FromHandle(h));
                if (needles.Any(n => texts.Contains(n))) return true;
            }
            catch { }
            Thread.Sleep(250);
        }
        return false;
    }

    static int ActivePagerIndex(AutomationElement root)
    {
        var widths = new double[3];
        for (var i = 0; i < 3; i++)
        {
            var dot = FindByAutomationId(root, $"HeroPagerDot{i + 1}");
            widths[i] = dot?.Current.BoundingRectangle.Width ?? 0;
        }
        if (widths.All(w => w <= 0)) return -1;
        var max = widths.Max();
        return widths[0] >= max ? 0 : widths[1] >= max ? 1 : 2;
    }
}

// ---------------- Step 11B.3: navigation preservation scenario ----------------

async Task<bool> RunNavigationPreservationScenarioAsync(string stagedAppDir, string stagedDataDir, string stagedDbPath)
{
    var dbLog = new List<string>();
    void LogDb(string entry) { lock (dbLog) { dbLog.Add($"{DateTimeOffset.UtcNow:HH:mm:ss} {entry}"); result.DbQueryLog = string.Join("\n", dbLog); } }
    void Checkpoint(string id, string status, Process proc, IntPtr h, long profileId, string hero, string expected, string observed, string dbResult, (string Path, string Sha)? shot)
    {
        result.Checkpoints.Add(new Checkpoint
        {
            Id = id, TimestampUtc = DateTimeOffset.UtcNow, ProcessId = proc.Id,
            WindowHandle = $"0x{h.ToInt64():X}", ProfileId = profileId, HeroIdentity = hero,
            FavoriteExpected = expected, FavoriteObserved = observed, SqliteResult = dbResult,
            ScreenshotPath = shot?.Path, ScreenshotSha256 = shot?.Sha, Status = status,
        });
        Console.WriteLine($"[{status}] {id} hero={hero} expected={expected} observed={observed} db=[{dbResult}]");
    }

    static AutomationElement? FindById(AutomationElement? root, string id)
    {
        if (root is null) return null;
        try { return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)); }
        catch { return null; }
    }

    static List<string> Texts(AutomationElement? root)
    {
        var names = new List<string>();
        if (root is null) return names;
        try
        {
            var texts = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in texts)
            {
                try { if (!string.IsNullOrWhiteSpace(t.Current.Name)) names.Add(t.Current.Name); } catch { }
            }
        }
        catch { }
        return names;
    }

    static AutomationElement? RootOf(IntPtr h)
    {
        try { return AutomationElement.FromHandle(h); } catch { return null; }
    }

    static bool TryScroll(AutomationElement? el, out ScrollPattern? sp)
    {
        sp = null;
        if (el is null) return false;
        try { return el.TryGetCurrentPattern(ScrollPattern.Pattern, out var p) && (sp = (ScrollPattern)p) is not null; }
        catch { return false; }
    }

    static double? VPercent(AutomationElement? el) => TryScroll(el, out var sp) ? sp!.Current.VerticalScrollPercent : null;

    // SetScrollPercent with the NoAmount sentinel proved unreliable here (axis not scrollable
    // rejects the call). Increment with Scroll(SmallIncrement) instead and poll the percent.
    bool ScrollToPercent(AutomationElement? el, bool vertical, double target, out double observed)
    {
        observed = -1;
        if (!TryScroll(el, out var sp)) { result.Notes.Add($"scroll: no ScrollPattern target={target}"); return false; }
        try
        {
            for (var i = 0; i < 16; i++)
            {
                var cur = vertical ? sp!.Current.VerticalScrollPercent : sp!.Current.HorizontalScrollPercent;
                observed = cur;
                if (cur >= target) return true;
                if (vertical) sp.Scroll(ScrollAmount.NoAmount, ScrollAmount.SmallIncrement);
                else sp.Scroll(ScrollAmount.SmallIncrement, ScrollAmount.NoAmount);
                Thread.Sleep(120);
            }
            observed = vertical ? sp!.Current.VerticalScrollPercent : sp!.Current.HorizontalScrollPercent;
            return observed >= target;
        }
        catch (Exception ex)
        {
            result.Notes.Add($"scroll to {(vertical ? "V" : "H")} {target}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    bool SetVPercent(AutomationElement? el, double v) => ScrollToPercent(el, true, v, out _);

    (Process Proc, IntPtr Hwnd) LaunchNav(string tag)
    {
        var psi = new ProcessStartInfo(Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe"))
        {
            Arguments = "--adaptive-shell-integration", WorkingDirectory = stagedAppDir,
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = false,
        };
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start staged app.");
        process = proc;
        proc.EnableRaisingEvents = true;
        _ = Task.Run(async () => { try { while (await proc.StandardOutput.ReadLineAsync() is not null) { } } catch { } });
        _ = Task.Run(async () => { try { while (await proc.StandardError.ReadLineAsync() is not null) { } } catch { } });
        string? module = null;
        var modDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < modDeadline)
        {
            try { module = proc.MainModule?.FileName; } catch { module = null; }
            if (!string.IsNullOrWhiteSpace(module)) break;
            Thread.Sleep(100);
        }
        Check($"{tag}-process-executable-path",
            !string.IsNullOrWhiteSpace(module) && string.Equals(Path.GetFullPath(module), Path.GetFullPath(Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe")), StringComparison.OrdinalIgnoreCase),
            $"pid={proc.Id} module={module}");
        var h = IntPtr.Zero;
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            proc.Refresh();
            if (proc.HasExited) break;
            h = proc.MainWindowHandle;
            if (h != IntPtr.Zero && Native.IsWindowVisible(h)
                && Native.TryGetWindowRect(h, out var wr) && wr.Width > 100
                && Native.GetClassName(h).StartsWith("HwndWrapper[OwnTV.Desktop.App", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Native.GetWindowText(h), "OwnTV", StringComparison.Ordinal)) break;
            Thread.Sleep(100);
        }
        var ready = h != IntPtr.Zero && !proc.HasExited && Native.IsWindow(h) && Native.IsWindowVisible(h);
        Check($"{tag}-mainwindow-hwnd-valid", ready, $"hwnd=0x{h.ToInt64():X}");
        if (!ready) throw new InvalidOperationException($"{tag}: MainWindow not visible");
        result.ProcessId = proc.Id;
        result.WindowHandle = $"0x{h.ToInt64():X}";
        result.WindowTitle = Native.GetWindowText(h);
        result.WindowClass = Native.GetClassName(h);
        result.ProcessMainModulePath = module;
        _ = Native.TryGetWindowRect(h, out var wrect);
        result.WindowRect = RectInfo.Of(wrect);
        result.Dpi = Native.GetDpiForWindow(h);
        Native.BringToForeground(h);
        var fgDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < fgDeadline && Native.GetForegroundWindow() != h)
        {
            Native.BringToForeground(h);
            Thread.Sleep(100);
        }
        Check($"{tag}-window-foreground", Native.GetForegroundWindow() == h, $"foreground=0x{Native.GetForegroundWindow().ToInt64():X}");
        var host = FindById(RootOf(h), "AdaptiveShellHost");
        var adaptiveOk = host is not null && !host.Current.IsOffscreen && host.Current.BoundingRectangle.Width > 100;
        result.AdaptiveShellViaUia = adaptiveOk;
        result.AdaptiveShellDetail = host is null ? "AdaptiveShellHost not found" : $"offscreen={host.Current.IsOffscreen} rect={host.Current.BoundingRectangle.Width:F0}x{host.Current.BoundingRectangle.Height:F0}";
        Check($"{tag}-adaptive-shell-active", adaptiveOk, result.AdaptiveShellDetail);
        return (proc, h);
    }

    int ShutdownNav(Process proc, IntPtr h, string tag)
    {
        Native.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
        var ok = proc.WaitForExit(30000);
        if (!ok) { _ = proc.CloseMainWindow(); ok = proc.WaitForExit(10000); }
        if (!ok && !proc.HasExited) { proc.Kill(entireProcessTree: false); ok = proc.WaitForExit(10000); }
        proc.Refresh();
        var code = proc.HasExited ? proc.ExitCode : -1;
        var gone = h == IntPtr.Zero || !Native.IsWindow(h);
        var orphan = false;
        try
        {
            var survivors = Process.GetProcessesByName("OwnTV.Desktop.App");
            orphan = survivors.Any(p => p.Id == proc.Id && !p.HasExited);
            foreach (var s in survivors) s.Dispose();
        }
        catch { }
        Check($"{tag}-graceful-shutdown", ok && gone && !orphan, $"exitCode={code} hwndGone={gone} orphan={orphan}");
        Native.RemoveTopmost(h);
        result.ProcessExitCode = code;
        try { proc.Dispose(); } catch { }
        return code;
    }

    static Bitmap CaptureBitmapNav(IntPtr h)
    {
        if (!Native.TryGetClientRect(h, out var cr) || cr.Width <= 0 || !Native.ClientToScreen(h, 0, 0, out var origin))
            throw new InvalidOperationException("client rect unavailable");
        var bmp = new Bitmap(cr.Width, cr.Height);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(origin.X, origin.Y, 0, 0, new Size(cr.Width, cr.Height));
        return bmp;
    }

    (string Path, string Sha) CaptureShotNav(IntPtr h, string fileName)
    {
        Native.BringToForeground(h);
        Thread.Sleep(120);
        var path = Path.Combine(evidenceDir, fileName);
        using var bmp = CaptureBitmapNav(h);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        return (path, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant());
    }

    string? TitleNow(IntPtr h, IReadOnlyList<string> titles)
    {
        var texts = Texts(RootOf(h));
        return titles.FirstOrDefault(t => texts.Contains(t));
    }

    string? WaitTitle(IntPtr h, string expected, IReadOnlyList<string> titles, int seconds)
    {
        var dl = DateTime.UtcNow.AddSeconds(seconds);
        string? t = null;
        while (DateTime.UtcNow < dl)
        {
            t = TitleNow(h, titles);
            if (t == expected) return t;
            Thread.Sleep(250);
        }
        return t;
    }

    bool InvokeHeroFavorite(IntPtr h)
    {
        var btn = FindById(RootOf(h), "HeroFavoriteButton");
        if (btn is null) return false;
        try
        {
            if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out var p))
            {
                ((InvokePattern)p).Invoke();
                return true;
            }
        }
        catch { }
        return false;
    }

    bool PollDb(IntPtr h, Process proc, string dbPath, long profileId, string remoteId, Func<FavoriteQuery, bool> done, int seconds, string label)
    {
        var dl = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var q = QueryFavorites(dbPath, profileId, remoteId);
            LogDb($"{label}: {q.Log}");
            if (done(q)) return true;
            if (proc.HasExited || DateTime.UtcNow >= dl) return done(q);
            Thread.Sleep(250);
        }
    }

    // ---- Fixture with extra favorites for horizontal overflow ----
    var seeded = await SeedHeroFixtureAsync(stagedDbPath, extraFavorites: true);
    result.FixtureProfileId = seeded.ProfileId;
    result.FixtureSourceId = seeded.SourceId;
    var alpha = seeded.Movies[0];
    var beta = seeded.Movies[1];
    result.FixtureTargetTitle = beta.Title;
    result.FixtureTargetRemoteId = beta.RemoteId;
    result.FixtureMovieId = beta.MovieId;
    var verify = VerifySeededFixture(stagedDbPath, seeded, out var verifyLog, expectedMovies: 17, expectedFavorites: 13);
    LogDb("seed-verify: " + verifyLog);
    Check("fixture-seed-verified", verify, verifyLog);
    if (!verify) return false;
    var beta0 = QueryFavorites(stagedDbPath, seeded.ProfileId, beta.RemoteId);
    LogDb("initial: " + beta0.Log);
    Check("fixture-beta-initially-off", !beta0.TargetPresent && beta0.Total == 13, beta0.Log);
    if (beta0.TargetPresent) return false;

    var titles = seeded.Movies.Take(4).Select(m => m.Title).ToList();
    var (proc, hwnd) = LaunchNav("nav1");
    result.Scenario = "navigation-preservation";

    // Wait for Home load (Alpha first).
    var loaded = WaitTitle(hwnd, alpha.Title, titles, 60);
    Check("nav-home-loaded", loaded == alpha.Title, $"hero='{loaded}'");
    if (loaded != alpha.Title) { ShutdownNav(proc, hwnd, "nav1-fail"); return false; }

    // ---- NAV1: select Beta (index 1) via real swipe drag on the hero (bounded retries) ----
    // Slow cursor drag: down -> settle -> many small moves -> up (the batched SendInput form
    // proved unreliable for WPF MouseMove drag accumulation in exploratory runs).
    void SlowDragHero(int sx, int sy, int dxTotal)
    {
        Native.SetCursorPos(sx, sy);
        Thread.Sleep(200);
        // Verify the cursor actually arrived before pressing: a press at the previous
        // (stale) position misses HeroGrid entirely and the drag never begins.
        if (Native.GetCursorPos(out var confirm) && (Math.Abs(confirm.X - sx) > 3 || Math.Abs(confirm.Y - sy) > 3))
        {
            Console.WriteLine($"drag start cursor mismatch: wanted ({sx},{sy}) at ({confirm.X},{confirm.Y}); repositioning");
            Native.SetCursorPos(sx, sy);
            Thread.Sleep(200);
        }
        Native.mouse_event(0x0002, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
        Thread.Sleep(200);
        for (var i = 1; i <= 40; i++)
        {
            Native.SetCursorPos(sx + dxTotal * i / 40, sy);
            Thread.Sleep(40);
        }
        Thread.Sleep(80);
        Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
    }
    string? betaSeen = TitleNow(hwnd, titles);
    if (betaSeen != beta.Title)
    {
        Native.BringToForeground(hwnd);
        Thread.Sleep(200);
        var heroGrid = FindById(RootOf(hwnd), "HeroGrid");
        if (heroGrid is not null)
        {
            var hr = heroGrid.Current.BoundingRectangle;
            var startX = (int)(hr.X + hr.Width * 0.6);
            var startY = (int)(hr.Y + hr.Height * 0.5);
            SlowDragHero(startX, startY, -400);
            betaSeen = WaitTitle(hwnd, beta.Title, titles, 3);
            result.Notes.Add($"swipe drag attempt: hero='{betaSeen}'");
        }
    }
    if (betaSeen != beta.Title)
    {
        // Exploratory 11B.2 runs showed synthetic drags do not reliably accumulate in the WPF
        // carousel (BeginTouch/EndTouch), while the production 10s auto-advance timer does
        // select the next hero. Wait idle (bounded) for Beta via that production behavior;
        // repeated drags would keep restarting the timer and never advance.
        betaSeen = WaitTitle(hwnd, beta.Title, titles, 25);
        result.Notes.Add($"idle auto-advance wait: hero='{betaSeen}' (production 10s carousel timer)");
    }
    var shotBetaBefore = CaptureShotNav(hwnd, "nav-beta-before-toggle.png");
    Check("hero-beta-selected-before-toggle", betaSeen == beta.Title,
        $"visible hero='{betaSeen}' expected='{beta.Title}' (index 1, VodKey {seeded.SourceId}:{beta.RemoteId})");
    if (betaSeen != beta.Title)
    {
        Checkpoint("NAV1-hero-nonzero", "FAIL", proc, hwnd, seeded.ProfileId, beta.Title, "Beta", betaSeen ?? "none", beta0.Log, shotBetaBefore);
        ShutdownNav(proc, hwnd, "nav1-fail");
        return false;
    }

    // ---- NAV2 (vertical): scroll outer to ~35%, toggle Beta ON via UI Invoke, verify restore ----
    var outer = FindById(RootOf(hwnd), "OuterScrollViewer");
    var outerScrollable = TryScroll(outer, out var outerSp) && outerSp!.Current.VerticallyScrollable;
    Check("vertical-outer-scrollable", outerScrollable, $"verticalPercent={(VPercent(outer)?.ToString("F1") ?? "n/a")}");
    var vSet = SetVPercent(outer, 35);
    double v1 = -1;
    var vDl = DateTime.UtcNow.AddSeconds(5);
    while (DateTime.UtcNow < vDl)
    {
        var v = VPercent(FindById(RootOf(hwnd), "OuterScrollViewer"));
        if (v is not null && v.Value > 20) { v1 = v.Value; break; }
        Thread.Sleep(200);
    }
    var shotVBefore = CaptureShotNav(hwnd, "nav-vertical-before-toggle.png");
    Check("vertical-scrolled-nonzero", vSet && v1 > 20, $"V1={v1:F1}% (target 35%, tolerance for restore <=2.0 pts)");
    var invokedOn = InvokeHeroFavorite(hwnd);
    var dbOn = PollDb(hwnd, proc, stagedDbPath, seeded.ProfileId, beta.RemoteId, q => q.TargetPresent && q.Total == 14, 30, "poll-beta-on");
    var alphaQ = QueryFavorites(stagedDbPath, seeded.ProfileId, alpha.RemoteId);
    LogDb("alpha-after-beta-on: " + alphaQ.Log);
    // Reload poll: Beta still active hero.
    var titleAfterOn = WaitTitle(hwnd, beta.Title, titles, 15);
    var outer2 = FindById(RootOf(hwnd), "OuterScrollViewer");
    var v2 = VPercent(outer2) ?? -1;
    var shotVAfter = CaptureShotNav(hwnd, "nav-vertical-after-reload.png");
    Check("vertical-toggle-on-persisted-beta-only", invokedOn && dbOn && !alphaQ.TargetPresent,
        $"invoked={invokedOn} betaOn={dbOn} alphaTarget={alphaQ.TargetPresent} log={alphaQ.Log}");
    Check("vertical-scroll-restored", v1 > 0 && Math.Abs(v2 - v1) <= 2.0 && titleAfterOn == beta.Title,
        $"V1={v1:F1}% V2={v2:F1}% tolerance<=2.0pts titleAfter='{titleAfterOn}'");
    Checkpoint("NAV1-hero-nonzero+vertical", (invokedOn && dbOn && titleAfterOn == beta.Title && Math.Abs(v2 - v1) <= 2.0) ? "PASS" : "FAIL",
        proc, hwnd, seeded.ProfileId, $"{beta.Title} ({seeded.SourceId}:{beta.RemoteId})", "Beta ON, V restored",
        $"title={titleAfterOn} V1={v1:F1} V2={v2:F1}", alphaQ.Log, shotVAfter);

    // ---- NAV2-horizontal (corrected 11B.3B): real overflow; ScrollPattern position; toggle Beta OFF; verify DIP restoration ----
    // Horizontal scroll availability depends on actual overflow (ExtentWidth > ViewportWidth),
    // NOT on HorizontalScrollBarVisibility=Hidden: the WPF ScrollViewerAutomationPeer derives
    // HorizontallyScrollable from extent vs viewport, so Hidden rows are scrollable (and report
    // ScrollPattern) whenever the content actually overflows. The 11B.3 fixture (9 cards =
    // 1026 DIP) fit the ~1157.6 DIP viewport, so HorizontallyScrollable=false was legitimate.
    // The 11B.3B fixture holds 14 DB movie favorites while Beta is favorited (13 after removal),
    // but production caps the rendered FavoriteMovies row at 8 cards (912 DIP; HomeDataLoader
    // limit=8). That cap is why the blocked first 11B.3B run showed viewSize=100 at the default
    // 1600px window (viewport 1157.6 DIP > 912 DIP). The block below therefore first resizes the
    // REAL MainWindow to a 920 DIP outer width (above the production MinWidth=900) so the
    // FavoriteMovies viewport drops below 912 DIP and the capped row genuinely overflows in
    // both favorite states (8 cards before and after the toggle; extent unchanged).
    // Cards have no AutomationPeer, so their absence from the UIA tree does not prove keyboard
    // navigation cannot reach them (see NAV4 feasibility in the 11B.3B report); horizontal
    // position is measured with ScrollPattern percentages/view sizes converted back to DIP
    // offsets, corroborated by real screenshot pixel diffs of the row.
    // Production caps the FavoriteMovies row at 8 cards = 912 DIP, so at the default window
    // size (viewport ~1157.6 DIP) the row can never overflow. Resize the REAL MainWindow to a
    // 920 DIP outer width (above production MinWidth=900) so its FavoriteMovies viewport falls
    // below 912 DIP and the capped row genuinely overflows. No production change involved.
    var dpiScale = result.Dpi is > 0 ? result.Dpi.Value / 96.0 : 1.0;
    if (Native.TryGetWindowRect(hwnd, out var wrNav2))
    {
        var targetWpx = (int)Math.Round(920 * dpiScale);
        Native.SetWindowPos(hwnd, IntPtr.Zero, wrNav2.Left, wrNav2.Top, targetWpx, wrNav2.Height, 0x0004 /* SWP_NOZORDER */ | 0x0040 /* SWP_SHOWWINDOW */);
        Thread.Sleep(800);
        Native.BringToForeground(hwnd);
        Thread.Sleep(300);
        result.Notes.Add($"NAV2 window resized for genuine overflow: outer width px {wrNav2.Width}->{targetWpx} (920 DIP target, production MinWidth=900 DIP); row capped at 8 cards/912 DIP by HomeDataLoader limit=8");
    }
    var outer3 = FindById(RootOf(hwnd), "OuterScrollViewer");
    SetVPercent(outer3, 60);
    Thread.Sleep(400);
    var fm = FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer");
    System.Windows.Rect? fmRect = null;
    try { fmRect = fm?.Current.BoundingRectangle; } catch { }
    _ = Native.ClientToScreen(hwnd, 0, 0, out var clientOriginNav);
    Rectangle RowTopRel()
    {
        if (fmRect is null) return new Rectangle(0, 0, 10, 10);
        var r = fmRect.Value;
        return new Rectangle(
            Math.Max(0, (int)(r.X - clientOriginNav.X) + 8),
            Math.Max(0, (int)(r.Y - clientOriginNav.Y) + 4),
            Math.Max(10, (int)r.Width - 16),
            56);
    }
    double RowDiff(Bitmap a, Bitmap b)
    {
        var rel = RowTopRel();
        double sum = 0; long n = 0;
        for (var y = rel.Y; y < Math.Min(rel.Bottom, Math.Min(a.Height, b.Height)); y++)
        {
            for (var x = rel.X; x < Math.Min(rel.Right, Math.Min(a.Width, b.Width)); x++)
            {
                var ca = a.GetPixel(x, y); var cb = b.GetPixel(x, y);
                sum += Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B);
                n++;
            }
        }
        return n == 0 ? -1 : sum / (3.0 * n);
    }
    // Derived DIP measurement from ScrollPattern: HorizontalScrollPercent and
    // HorizontalViewSize are percentages of the *current* scrollable extent, so they are
    // converted with the measured viewport (BoundingRectangle physical px / DPI scale):
    // extent = viewport * 100 / viewSize; scrollable = extent - viewport;
    // offset = percent/100 * scrollable. This is an equivalent reliable measurement: with the
    // production 8-card row cap the extent is in fact unchanged across the toggle (8 cards in
    // both states), so percentages are comparable directly AND the derived DIP offsets must
    // match. Percents alone are never claimed as DIP offsets without this conversion.
    bool TryFmHorizontal(out double percent, out double viewSize, out double viewportDip, out double scrollableDip, out double offsetDip)
    {
        percent = -1; viewSize = -1; viewportDip = -1; scrollableDip = -1; offsetDip = -1;
        var el = FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer");
        if (el is null || !TryScroll(el, out var sp) || sp is null) return false;
        try
        {
            percent = sp.Current.HorizontalScrollPercent;
            viewSize = sp.Current.HorizontalViewSize;
            var r = el.Current.BoundingRectangle;
            viewportDip = r.Width / dpiScale;
            if (!(viewSize > 0 && viewSize < 100)) return false;
            var extentDip = viewportDip * 100.0 / viewSize;
            scrollableDip = extentDip - viewportDip;
            if (percent < 0 || scrollableDip <= 0) return false;
            offsetDip = percent / 100.0 * scrollableDip;
            return true;
        }
        catch { return false; }
    }

    var heroBeforeScroll = TitleNow(hwnd, titles);
    double pct0 = -1, vs0 = -1, vp0 = -1, sc0 = -1, off0 = -1;
    var preOk = fm is not null && TryFmHorizontal(out pct0, out vs0, out vp0, out sc0, out off0);
    var prePatternOk = false;
    if (preOk)
    {
        try { prePatternOk = TryScroll(fm, out var sp0) && sp0!.Current.HorizontallyScrollable && sp0.Current.HorizontalScrollPercent >= 0; } catch { }
    }
    var nav2BlockedDetail = $"fmFound={fm is not null} patternDerivedOk={preOk} horizontallyScrollable={prePatternOk} pct0={pct0:F2} viewSize0={vs0:F2} viewportDip={vp0:F1} scrollableDip={sc0:F1} offset0Dip={off0:F1} hero='{heroBeforeScroll}'";
    if (!preOk || !prePatternOk)
    {
        var shotBlocked = CaptureShotNav(hwnd, "nav-horizontal-blocked.png");
        Checkpoint("NAV2-horizontal", "BLOCKED", proc, hwnd, seeded.ProfileId,
            $"{beta.Title} ({seeded.SourceId}:{beta.RemoteId})", "overflow + ScrollPattern available",
            nav2BlockedDetail, "precondition failed; toggle not attempted", shotBlocked);
        result.Notes.Add("NAV2-horizontal BLOCKED before scrolling: " + nav2BlockedDetail);
        ShutdownNav(proc, hwnd, "nav2-blocked");
        return false;
    }
    Check("horizontal-precondition-overflow", true, nav2BlockedDetail);
    using var bmpH0 = CaptureBitmapNav(hwnd);
    var shotHInitial = CaptureShotNav(hwnd, "nav-horizontal-initial.png");

    // Establish a nonzero horizontal position near 50% via ScrollPattern (no Shift+wheel:
    // the WPF ScrollViewer never turns Shift+wheel into horizontal scrolling).
    double pctScrolled = pct0;
    var scrollSet = false;
    try
    {
        if (TryScroll(fm, out var spSet) && spSet is not null)
        {
            spSet.SetScrollPercent(50.0, ScrollPatternIdentifiers.NoScroll);
            scrollSet = true;
        }
    }
    catch (Exception ex) { result.Notes.Add($"ScrollPattern.SetScrollPercent(H=50) failed: {ex.GetType().Name}: {ex.Message}; falling back to Scroll increments"); }
    if (!scrollSet)
    {
        scrollSet = ScrollToPercent(fm, false, 40.0, out _);
    }
    var pctDl = DateTime.UtcNow.AddSeconds(10);
    while (DateTime.UtcNow < pctDl)
    {
        if (TryFmHorizontal(out var pctNow, out _, out _, out _, out _))
        {
            pctScrolled = pctNow;
            if (pctNow is >= 40.0 and <= 60.0) break;
        }
        Thread.Sleep(250);
    }
    TryFmHorizontal(out pctScrolled, out var vsB, out var vpB, out var scB, out var offB);
    using var bmpScrolled = CaptureBitmapNav(hwnd);
    var rowDiffScrolled = RowDiff(bmpH0, bmpScrolled);
    var shotHScrolled = CaptureShotNav(hwnd, "nav-horizontal-scrolled.png");
    var heroAtToggle = TitleNow(hwnd, titles);
    var scrollOk = pctScrolled is >= 40.0 and <= 60.0 && offB > 0 && rowDiffScrolled > 5.0 && heroAtToggle == beta.Title;
    Check("horizontal-scrolled-nonzero", scrollOk,
        $"pctAfterScroll={pctScrolled:F2}% (target 40-60) offsetDip={offB:F1} scrollableDip={scB:F1} viewSize={vsB:F2} viewportDip={vpB:F1} rowPixelDiff={rowDiffScrolled:F2} hero='{heroAtToggle}' shotInitial={shotHInitial.Path}({shotHInitial.Sha}) shotScrolled={shotHScrolled.Path}({shotHScrolled.Sha})");
    if (!scrollOk)
    {
        Checkpoint("NAV2-horizontal", "BLOCKED", proc, hwnd, seeded.ProfileId,
            $"{beta.Title} ({seeded.SourceId}:{beta.RemoteId})", "nonzero horizontal position established",
            $"pct={pctScrolled:F2} offsetDip={offB:F1} rowPixelDiff={rowDiffScrolled:F2} hero='{heroAtToggle}'", "toggle not attempted", shotHScrolled);
        result.Notes.Add("NAV2-horizontal BLOCKED: nonzero horizontal scroll could not be established/observed.");
        ShutdownNav(proc, hwnd, "nav2-blocked");
        return false;
    }
    var cardsBefore = QueryFavorites(stagedDbPath, seeded.ProfileId, beta.RemoteId);
    LogDb("nav2-before-toggle: " + cardsBefore.Log);
    var favBeforeToggle = cardsBefore.TargetPresent && cardsBefore.Total == 14;

    var invokedOff = InvokeHeroFavorite(hwnd);
    var dbOff = PollDb(hwnd, proc, stagedDbPath, seeded.ProfileId, beta.RemoteId, q => !q.TargetPresent && q.Total == 13, 30, "poll-beta-off");
    var titleAfterOff = WaitTitle(hwnd, beta.Title, titles, 15);
    var fm2Ok = TryFmHorizontal(out var pctAfter, out var vsA, out var vpA, out var scA, out var offA);
    var fm2Scrollable = false;
    if (fm2Ok)
    {
        try { fm2Scrollable = TryScroll(FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer"), out var spA) && spA!.Current.HorizontallyScrollable; } catch { }
    }
    var expectedOff = Math.Clamp(offB, 0, Math.Max(0, scA));
    var offDiff = fm2Ok ? Math.Abs(offA - expectedOff) : -1;
    using var bmpAfter = CaptureBitmapNav(hwnd);
    var diffVsScrolled = RowDiff(bmpScrolled, bmpAfter);
    var cardsAfter = QueryFavorites(stagedDbPath, seeded.ProfileId, beta.RemoteId);
    LogDb("nav2-after-toggle: " + cardsAfter.Log);
    var shotHAfter = CaptureShotNav(hwnd, "nav-horizontal-after-reload.png");
    var horizOk = favBeforeToggle && invokedOff && dbOff && !cardsAfter.TargetPresent && cardsAfter.Total == 13
        && titleAfterOff == beta.Title && fm2Ok && fm2Scrollable && offDiff >= 0 && offDiff <= 1.0;
    result.Notes.Add($"NAV2-horizontal measurement: before pct={pctScrolled:F2} viewSize={vsB:F2} viewportDip={vpB:F1} scrollableDip={scB:F1} offsetDip={offB:F1}; after pct={pctAfter:F2} viewSize={vsA:F2} viewportDip={vpA:F1} scrollableDip={scA:F1} offsetDip={offA:F1} expectedDip={expectedOff:F1} offDiffDip={offDiff:F2} rowPixelDiffVsScrolled={diffVsScrolled:F2} (pixel diff is supporting only: the removed Beta card legitimately changes row pixels) cardsBeforeTotal=14 cardsAfterTotal=13 shotAfter={shotHAfter.Path}({shotHAfter.Sha})");
    Check("horizontal-scroll-restored", horizOk,
        $"pctBefore={pctScrolled:F2}% pctAfter={pctAfter:F2}% offsetBeforeDip={offB:F1} offsetAfterDip={offA:F1} expectedDip={expectedOff:F1} diffDip={offDiff:F2} (tolerance 1 DIP) scrollableBeforeDip={scB:F1} scrollableAfterDip={scA:F1} dbOff={dbOff} titleAfter='{titleAfterOff}'");
    Checkpoint("NAV2-horizontal", horizOk ? "PASS" : "FAIL", proc, hwnd, seeded.ProfileId,
        $"{beta.Title} ({seeded.SourceId}:{beta.RemoteId})", "Beta OFF, H offset restored (DIP)",
        $"title={titleAfterOff} pctBefore={pctScrolled:F2} pctAfter={pctAfter:F2} offBeforeDip={offB:F1} offAfterDip={offA:F1} diffDip={offDiff:F2}", dbOff ? "beta removed,total=13" : "beta still present", shotHAfter);

    // ---- NAV3 (focus hero button): SetFocus + real Space toggle ON; expect focus restored ----
    Native.BringToForeground(hwnd);
    var titlePreFocus = TitleNow(hwnd, titles);
    if (titlePreFocus != beta.Title)
    {
        // Swipe back right (previous hero) once, bounded.
        var hg = FindById(RootOf(hwnd), "HeroGrid");
        if (hg is not null)
        {
            var hr = hg.Current.BoundingRectangle;
            var sx = (int)(hr.X + hr.Width * 0.4);
            var sy = (int)(hr.Y + hr.Height * 0.5);
            SlowDragHero(sx, sy, 400);
        }
        titlePreFocus = WaitTitle(hwnd, beta.Title, titles, 6);
    }
    var btn = FindById(RootOf(hwnd), "HeroFavoriteButton");
    bool focusHeroSet = false;
    if (btn is not null)
    {
        // Require the focused element to BE the button (HasKeyboardFocus alone proved flaky:
        // it was observed true while FocusedElement reported SystemMenuBar after BringToForeground).
        for (var attempt = 0; attempt < 5 && !focusHeroSet; attempt++)
        {
            Native.BringToForeground(hwnd);
            try { btn.SetFocus(); } catch { }
            var fDl = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < fDl)
            {
                try
                {
                    var focused = AutomationElement.FocusedElement;
                    if (focused is not null && string.Equals(focused.Current.AutomationId, "HeroFavoriteButton", StringComparison.Ordinal)) { focusHeroSet = true; break; }
                }
                catch { }
                Thread.Sleep(200);
            }
        }
    }
    Check("focus-hero-established", focusHeroSet && titlePreFocus == beta.Title,
        $"titleBeforeSpace='{titlePreFocus}' focusedAutomationId={(SafeFocusedId())}");
    string SafeFocusedId()
    {
        try { return AutomationElement.FocusedElement?.Current.AutomationId ?? "<null>"; } catch { return "<unavailable>"; }
    }
    // Real keyboard Space activates the focused button.
    Native.keybd_event(0x20, 0, 0, UIntPtr.Zero);
    Thread.Sleep(80);
    Native.keybd_event(0x20, 0, 0x0002, UIntPtr.Zero);
    var dbOn2 = PollDb(hwnd, proc, stagedDbPath, seeded.ProfileId, beta.RemoteId, q => q.TargetPresent && q.Total == 14, 30, "poll-beta-on-focus");
    bool focusHeroRestored = false;
    var frDl = DateTime.UtcNow.AddSeconds(15);
    while (DateTime.UtcNow < frDl)
    {
        var t = TitleNow(hwnd, titles);
        var fid = SafeFocusedId();
        if (t == beta.Title && fid == "HeroFavoriteButton") { focusHeroRestored = true; break; }
        if (t == beta.Title && btn is not null)
        {
            try { if (btn.Current.HasKeyboardFocus) { focusHeroRestored = true; break; } } catch { }
        }
        Thread.Sleep(250);
    }
    var shotFocusHero = CaptureShotNav(hwnd, "nav-focus-hero-after-reload.png");
    Check("focus-hero-restored", focusHeroSet && dbOn2 && focusHeroRestored,
        $"betaOn={dbOn2} focusedAfter='{SafeFocusedId()}' title='{TitleNow(hwnd, titles)}'");
    Checkpoint("NAV3-focus-hero", (focusHeroSet && dbOn2 && focusHeroRestored) ? "PASS" : "FAIL",
        proc, hwnd, seeded.ProfileId, $"{beta.Title} ({seeded.SourceId}:{beta.RemoteId})", "focus=HeroFavoriteButton, Beta ON",
        $"focused={SafeFocusedId()}", dbOn2 ? "beta present,total=14" : "beta absent", shotFocusHero);

    // ---- NAV4 (focus content card) [11B.4B]: Gate-1 peer enumeration, real UIA card focus,
    // focus-transition sampling around the HeroFavoriteButton Invoke (A=before invoke,
    // B=immediately after invoke, C~=sampled at the SQLite transition that precedes the
    // production CaptureNavigationState, D=after reload), then SQLite/reload verification.
    // Production captures navigation state AFTER ToggleAsync completes (MainWindow), so the
    // sampled focus at the DB transition is the externally observable proxy for the capture
    // moment; a restored card focus after reload is the independent confirmation. ----
    var extraOneTitle = seeded.Movies.First(m => m.RemoteId == "harness-extra-1").Title;
    var extraOneKey = $"{seeded.SourceId}:harness-extra-1";
    string CardHash(string vodKey) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(vodKey))).ToLowerInvariant();
    var extraOneCardId = $"HomeContentCard|FavoriteMovies|{CardHash(extraOneKey)}";
    var betaCardId = $"HomeContentCard|FavoriteMovies|{CardHash($"{seeded.SourceId}:{beta.RemoteId}")}";
    var knownSections = new[] { "KeepWatching", "FavoriteMovies", "FavoriteSeries", "ContinueMovies", "ContinueSeries" };

    List<AutomationElement> AllCards()
    {
        var list = new List<AutomationElement>();
        var root = RootOf(hwnd);
        if (root is null) return list;
        try
        {
            var found = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "HomeContentCard"));
            foreach (AutomationElement c in found) list.Add(c);
        }
        catch { }
        if (list.Count == 0)
        {
            try
            {
                var found = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
                foreach (AutomationElement c in found)
                {
                    try { if (c.Current.AutomationId.StartsWith("HomeContentCard|", StringComparison.Ordinal)) list.Add(c); } catch { }
                }
            }
            catch { }
        }
        return list;
    }
    AutomationElement? FindCardById(string id) => AllCards().FirstOrDefault(c => { try { return string.Equals(c.Current.AutomationId, id, StringComparison.Ordinal); } catch { return false; } });
    bool CardHasKeyboardFocus(AutomationElement? el)
    {
        try { return el is not null && el.Current.HasKeyboardFocus; } catch { return false; }
    }
    bool CardVisible(AutomationElement? card, System.Windows.Rect fmViewRect, out string detail)
    {
        detail = "";
        if (card is null) { detail = "card=null"; return false; }
        try
        {
            var r = card.Current.BoundingRectangle;
            var cx = r.X + r.Width / 2.0;
            var cy = r.Y + r.Height / 2.0;
            var centerInView = cx >= fmViewRect.X && cx <= fmViewRect.X + fmViewRect.Width && cy >= fmViewRect.Y && cy <= fmViewRect.Y + fmViewRect.Height;
            detail = $"offscreen={card.Current.IsOffscreen} rect={r.X:F0},{r.Y:F0} {r.Width:F0}x{r.Height:F0}px centerInFm={centerInView} fmRect={fmViewRect.X:F0},{fmViewRect.Y:F0} {fmViewRect.Width:F0}x{fmViewRect.Height:F0}";
            return !card.Current.IsOffscreen && centerInView && r.Width > 0 && r.Height > 0;
        }
        catch (Exception ex) { detail = $"visible-check failed: {ex.GetType().Name}"; return false; }
    }
    bool TryEstablishCardFocus()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Native.BringToForeground(hwnd);
            Thread.Sleep(150);
            var cardNow = FindCardById(extraOneCardId);
            if (cardNow is null) { Thread.Sleep(300); continue; }
            try { cardNow.SetFocus(); } catch { }
            var fDl = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < fDl)
            {
                try
                {
                    var focused = AutomationElement.FocusedElement;
                    if (focused is not null
                        && string.Equals(focused.Current.AutomationId, extraOneCardId, StringComparison.Ordinal)
                        && focused.Current.HasKeyboardFocus)
                    {
                        return true;
                    }
                }
                catch { }
                Thread.Sleep(200);
            }
        }
        return false;
    }

    var cardProbeUsable = true;
    try { _ = AutomationElement.FocusedElement; } catch { cardProbeUsable = false; }

    // Ensure Beta is the active hero before touching the card (production auto-advance may have moved on).
    Native.BringToForeground(hwnd);
    var titleNav4Start = TitleNow(hwnd, titles);
    if (titleNav4Start != beta.Title)
    {
        var hg4 = FindById(RootOf(hwnd), "HeroGrid");
        if (hg4 is not null)
        {
            var hr4 = hg4.Current.BoundingRectangle;
            SlowDragHero((int)(hr4.X + hr4.Width * 0.4), (int)(hr4.Y + hr4.Height * 0.5), 400);
        }
        titleNav4Start = WaitTitle(hwnd, beta.Title, titles, 6);
    }
    if (titleNav4Start != beta.Title) titleNav4Start = WaitTitle(hwnd, beta.Title, titles, 25);

    // Position FavoriteMovies deterministically: outer ~60%, row horizontal 0%.
    var outerNav4 = FindById(RootOf(hwnd), "OuterScrollViewer");
    SetVPercent(outerNav4, 60);
    Thread.Sleep(500);
    var fmNav4 = FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer");
    try { if (TryScroll(fmNav4, out var spNav4) && spNav4 is not null) spNav4.SetScrollPercent(0.0, ScrollPatternIdentifiers.NoScroll); } catch { }
    var hZeroDl = DateTime.UtcNow.AddSeconds(5);
    while (DateTime.UtcNow < hZeroDl)
    {
        if (TryFmHorizontal(out _, out _, out _, out _, out var offZero) && offZero <= 1.0) break;
        Thread.Sleep(250);
    }
    Thread.Sleep(400);

    var shotCardBefore = CaptureShotNav(hwnd, "nav-focus-card-before.png");

    // Gate-1 enumeration over the real UIA tree at H=0 (all sections; fixture populates FavoriteMovies only).
    var fmViewRect0 = default(System.Windows.Rect);
    try { fmViewRect0 = FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer")?.Current.BoundingRectangle ?? default; } catch { }
    var gateCards = AllCards();
    // Diagnostic dump of the FavoriteMovies subtree (bounded) for evidence when enumeration is incomplete.
    var fmDump = new List<string>();
    try
    {
        var fmElDump = FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer");
        var allDump = fmElDump?.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        if (allDump is not null)
        {
            foreach (AutomationElement d in allDump)
            {
                if (fmDump.Count >= 90) break;
                try { fmDump.Add($"{d.Current.ClassName}|{d.Current.ControlType.ProgrammaticName}|aid={d.Current.AutomationId}|name={d.Current.Name}|off={d.Current.IsOffscreen}"); }
                catch { }
            }
        }
    }
    catch { }
    result.Notes.Add($"NAV4 UIA dump FavoriteMovies subtree ({fmDump.Count} shown): " + string.Join(" ; ", fmDump));
    // If the target rendered card is missing/offscreen at H=0, step the row deterministically until found visible.
    var stepLoopUsed = 0;
    for (var step = 0; step < 16 && fmNav4 is not null; step++)
    {
        var cur = FindCardById(extraOneCardId);
        if (cur is not null && CardVisible(cur, fmViewRect0, out _)) break;
        stepLoopUsed = step + 1;
        try { if (TryScroll(fmNav4, out var spStep) && spStep is not null) spStep.Scroll(ScrollAmount.SmallIncrement, ScrollAmount.NoAmount); } catch { }
        Thread.Sleep(250);
        try { fmViewRect0 = FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer")?.Current.BoundingRectangle ?? fmViewRect0; } catch { }
        fmNav4 = FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer");
    }
    result.Notes.Add($"NAV4 H-step search stepsUsed={stepLoopUsed}");
    if (stepLoopUsed > 0) gateCards = AllCards();
    var sectionCounts = new Dictionary<string, int>();
    var idGroups = new Dictionary<string, int>();
    var malformed = 0;
    foreach (var c in gateCards)
    {
        string aid = "";
        try { aid = c.Current.AutomationId ?? ""; } catch { }
        var parts = aid.Split('|');
        if (parts.Length != 3 || parts[0] != "HomeContentCard" || !knownSections.Contains(parts[1]) || parts[2].Length != 64)
        {
            malformed++;
            continue;
        }
        sectionCounts[parts[1]] = sectionCounts.TryGetValue(parts[1], out var n) ? n + 1 : 1;
        idGroups[aid] = idGroups.TryGetValue(aid, out var m) ? m + 1 : 1;
    }
    var duplicateIds = idGroups.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToList();
    var targetCard = FindCardById(extraOneCardId);
    var targetCount = gateCards.Count(c => { try { return c.Current.AutomationId == extraOneCardId; } catch { return false; } });
    var betaCardBeforeCount = gateCards.Count(c => { try { return c.Current.AutomationId == betaCardId; } catch { return false; } });
    var sectionsDetail = string.Join(", ", knownSections.Select(s => $"{s}={(sectionCounts.TryGetValue(s, out var n) ? n : 0)}"));
    var targetVisibleBefore = CardVisible(targetCard, fmViewRect0, out var targetVisibleDetail);
    var targetRectDip = "";
    try
    {
        var tr = targetCard!.Current.BoundingRectangle;
        targetRectDip = $"{tr.Width / dpiScale:F1}x{tr.Height / dpiScale:F1} DIP";
    }
    catch { }
    var gate1Detail = $"cardsTotal={gateCards.Count} sections[{sectionsDetail}] duplicates={duplicateIds.Count} malformed={malformed} targetCount={targetCount} betaCardBeforeCount={betaCardBeforeCount} targetId={extraOneCardId} targetVisible={targetVisibleBefore} ({targetVisibleDetail}) targetRect={targetRectDip}";
    Check("gate1-card-peers-enumerated", targetCard is not null && targetCount == 1 && duplicateIds.Count == 0 && malformed == 0, gate1Detail);
    Check("nav4-card-visible-before", targetVisibleBefore, gate1Detail + $" fmH0Shot={shotCardBefore.Path}({shotCardBefore.Sha})");
    result.Notes.Add("NAV4 Gate-1: " + gate1Detail + $"; shotBefore={shotCardBefore.Path}({shotCardBefore.Sha})");

    var focusCardSet = false;
    var focusAId = "<not sampled>";
    var focusAHasKbd = false;
    if (cardProbeUsable && targetCard is not null)
    {
        focusCardSet = TryEstablishCardFocus();
        focusAId = SafeFocusedId();
        var focusedNow = FindCardById(extraOneCardId);
        focusAHasKbd = CardHasKeyboardFocus(focusedNow);
        // The 10s production hero auto-advance may have fired during retries: never toggle the wrong hero.
        if (focusCardSet && TitleNow(hwnd, titles) != beta.Title)
        {
            var tFix = WaitTitle(hwnd, beta.Title, titles, 25);
            if (tFix == beta.Title)
            {
                focusCardSet = TryEstablishCardFocus();
                focusAId = SafeFocusedId();
                focusAHasKbd = CardHasKeyboardFocus(FindCardById(extraOneCardId));
            }
            else
            {
                focusCardSet = false;
                focusAId = $"hero-not-beta-after-focus (title='{TitleNow(hwnd, titles)}')";
            }
        }
    }
    Check("nav4-focus-established-A", focusCardSet && focusAId == extraOneCardId && focusAHasKbd,
        $"A(focused before invoke) id='{focusAId}' hasKeyboardFocus={focusAHasKbd} expectedId={extraOneCardId}");

    var dbBeforeNav4 = QueryFavorites(stagedDbPath, seeded.ProfileId, beta.RemoteId);
    LogDb("nav4-before-toggle: " + dbBeforeNav4.Log);
    var dbBeforeOk = dbBeforeNav4.TargetPresent && dbBeforeNav4.Total == 14;

    var invokedNav4 = false;
    var dbOffNav4 = false;
    var focusBId = "<not sampled>";
    var focusCApproxId = "<not sampled>";
    var focusSamples = new List<string>();
    string? titleAfterNav4 = null;
    if (focusCardSet && dbBeforeOk)
    {
        invokedNav4 = InvokeHeroFavorite(hwnd);
        focusBId = SafeFocusedId(); // B: immediately after Invoke returns (click handler is async after this point)
        var pollDl = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var sample = SafeFocusedId();
            if (focusSamples.Count == 0 || focusSamples[^1] != sample) focusSamples.Add(sample);
            var q = QueryFavorites(stagedDbPath, seeded.ProfileId, beta.RemoteId);
            if (!q.TargetPresent && q.Total == 13)
            {
                dbOffNav4 = true;
                focusCApproxId = sample; // C~: focus sampled in the same iteration the persisted transition is first observed
                break;
            }
            if (proc.HasExited || DateTime.UtcNow >= pollDl) { focusCApproxId = SafeFocusedId(); break; }
            Thread.Sleep(150);
        }
        LogDb($"nav4-after-toggle: {QueryFavorites(stagedDbPath, seeded.ProfileId, beta.RemoteId).Log}");
        titleAfterNav4 = WaitTitle(hwnd, beta.Title, titles, 15);
    }
    Check("nav4-focus-after-invoke-B", focusBId == extraOneCardId,
        $"B(id immediately after Invoke)='{focusBId}' C~(id at DB transition)='{focusCApproxId}' samples[{string.Join(" -> ", focusSamples)}]");
    Check("nav4-db-transition", dbBeforeOk && invokedNav4 && dbOffNav4,
        $"beforeOk={dbBeforeOk} ({dbBeforeNav4.Log}) invoked={invokedNav4} betaOffTotal13={dbOffNav4}");

    var focusCardRestored = false;
    var focusDId = "<not sampled>";
    var focusDHasKbd = false;
    var cardVisibleAfter = false;
    var visibleAfterDetail = "";
    var betaCardAfterCount = -1;
    (string Path, string Sha) shotCardAfter;
    if (invokedNav4)
    {
        var rDl = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < rDl && !focusCardRestored)
        {
            var t = TitleNow(hwnd, titles);
            var fid = SafeFocusedId();
            var freshCard = FindCardById(extraOneCardId);
            var fmFresh = FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer");
            System.Windows.Rect fmFreshRect = default;
            try { fmFreshRect = fmFresh?.Current.BoundingRectangle ?? default; } catch { }
            var vis = CardVisible(freshCard, fmFreshRect, out var vDetail);
            if (t == beta.Title && fid == extraOneCardId && CardHasKeyboardFocus(freshCard) && vis)
            {
                focusCardRestored = true;
                visibleAfterDetail = vDetail;
                break;
            }
            Thread.Sleep(250);
        }
        var finalCard = FindCardById(extraOneCardId);
        focusDId = SafeFocusedId();
        focusDHasKbd = CardHasKeyboardFocus(finalCard);
        System.Windows.Rect fmFinalRect = default;
        try { fmFinalRect = FindById(RootOf(hwnd), "FavoriteMoviesScrollViewer")?.Current.BoundingRectangle ?? default; } catch { }
        cardVisibleAfter = CardVisible(finalCard, fmFinalRect, out visibleAfterDetail);
        betaCardAfterCount = AllCards().Count(c => { try { return c.Current.AutomationId == betaCardId; } catch { return false; } });
        if (focusDId == extraOneCardId && focusDHasKbd && cardVisibleAfter) focusCardRestored = true;
        shotCardAfter = CaptureShotNav(hwnd, "nav-focus-card-after-reload.png");
    }
    else
    {
        shotCardAfter = CaptureShotNav(hwnd, "nav-focus-card-not-established.png");
    }
    Check("nav4-focus-restored-D", focusCardRestored && focusDId == extraOneCardId && focusDHasKbd,
        $"D(focused after reload) id='{focusDId}' hasKeyboardFocus={focusDHasKbd} heroTitle='{titleAfterNav4}'");
    Check("nav4-card-visible-after", cardVisibleAfter, visibleAfterDetail);
    result.Notes.Add($"NAV4 focus transition: A='{focusAId}'(kbd={focusAHasKbd}) B='{focusBId}' C~='{focusCApproxId}' samples[{string.Join(" -> ", focusSamples)}] D='{focusDId}'(kbd={focusDHasKbd}) restored={focusCardRestored} heroAfter='{titleAfterNav4}' betaCardBeforeCount={betaCardBeforeCount} betaCardAfterCount={betaCardAfterCount} visibleAfter={cardVisibleAfter} ({visibleAfterDetail}) shotBefore={shotCardBefore.Path}({shotCardBefore.Sha}) shotAfter={shotCardAfter.Path}({shotCardAfter.Sha})");

    string nav4Status;
    string nav4Detail;
    if (!cardProbeUsable)
    {
        nav4Status = "NOT VERIFIED";
        nav4Detail = "UIA FocusedElement unavailable in this session; toggle not triggered";
    }
    else if (targetCard is null || targetCount != 1 || duplicateIds.Count > 0 || malformed > 0)
    {
        nav4Status = "FAIL";
        nav4Detail = "Gate-1 peer/identity check failed: " + gate1Detail;
    }
    else if (!focusCardSet)
    {
        nav4Status = "FAIL";
        nav4Detail = $"card peer present but UIA SetFocus did not establish card keyboard focus (A='{focusAId}' kbd={focusAHasKbd}); toggle not triggered";
    }
    else if (focusBId != extraOneCardId || focusCApproxId != extraOneCardId)
    {
        // The interaction itself moved keyboard focus before production capture: report the
        // observed transition honestly instead of forcing a card-focus claim.
        nav4Status = "NOT VERIFIED";
        nav4Detail = $"focus changed before production capture: B='{focusBId}' C~='{focusCApproxId}' D='{focusDId}' samples[{string.Join(" -> ", focusSamples)}] dbOff={dbOffNav4}";
    }
    else if (!(dbBeforeOk && invokedNav4 && dbOffNav4 && titleAfterNav4 == beta.Title))
    {
        nav4Status = "FAIL";
        nav4Detail = $"favorite/reload chain failed: beforeOk={dbBeforeOk} invoked={invokedNav4} dbOff={dbOffNav4} heroAfter='{titleAfterNav4}'";
    }
    else if (!focusCardRestored || !cardVisibleAfter)
    {
        nav4Status = "FAIL";
        nav4Detail = $"card focus/visibility not restored after reload: D='{focusDId}' kbd={focusDHasKbd} visible={cardVisibleAfter} ({visibleAfterDetail})";
    }
    else
    {
        nav4Status = "PASS";
        nav4Detail = $"A/B/C~/D all identify the card, Beta OFF persisted (14->13), Hero Beta preserved, card visible; betaCardCounts before={betaCardBeforeCount} after={betaCardAfterCount}";
    }
    Checkpoint("NAV4-focus-card", nav4Status, proc, hwnd, seeded.ProfileId,
        $"card:{extraOneTitle} ({extraOneKey}) hero:{beta.Title} ({seeded.SourceId}:{beta.RemoteId})",
        "focus=card preserves through toggle, Beta OFF",
        nav4Detail, dbOffNav4 ? "beta removed,total=13" : "beta present/other", shotCardAfter);

    var exit = ShutdownNav(proc, hwnd, "nav1");
    try { SqliteConnection.ClearAllPools(); } catch { }
    result.ErrosLogTail = ReadTail(Path.Combine(stagedDataDir, "erros.log"), 50);
    result.DataDirListing = ListStageDataFiles(Path.GetDirectoryName(stagedDbPath) ?? stagedDataDir);
    // NOT VERIFIED checkpoints mean required behavior was not observed: not a PASS.
    return exit == 0 && !result.Checkpoints.Any(c => c.Status == "NOT VERIFIED");
}

// ---------------- Step 11B.5B: real profile-isolation scenario (PROFILE-01..04) ----------------

async Task<bool> RunProfileIsolationScenarioAsync(string stagedAppDir, string stagedDataDir, string stagedDbPath)
{
    var dbLog = new List<string>();
    void LogDb(string entry) { lock (dbLog) { dbLog.Add($"{DateTimeOffset.UtcNow:HH:mm:ss} {entry}"); result.DbQueryLog = string.Join("\n", dbLog); } }

    ProfileIsolationFixture fx = null!;
    var titles = new List<string>();
    Bitmap? onRef = null;
    Bitmap? offRef = null;

    void ProfileCheckpoint(string id, string status, Process proc, IntPtr h, long expActive, long? obsActive,
        string favExpected, string favObserved, string uiObs, string dbResult,
        (bool Ok, bool ReadOk, string Log, long Active, int AlfaTotal, int AlfaTarget, int BetaTotal, int BetaTarget) db,
        (string Path, string Sha)? shot)
    {
        // Capture the PID while the Process is valid; fall back to the PID recorded at
        // launch (result.ProcessId) if this Process has already been disposed.
        int? checkpointPid;
        try { checkpointPid = proc.Id; } catch { checkpointPid = result.ProcessId; }
        result.Checkpoints.Add(new Checkpoint
        {
            Id = id, TimestampUtc = DateTimeOffset.UtcNow, ProcessId = checkpointPid,
            WindowHandle = $"0x{h.ToInt64():X}", ProfileId = obsActive, HeroIdentity = $"{fx.TargetTitle} ({fx.TargetVodKey})",
            FavoriteExpected = favExpected, FavoriteObserved = favObserved, SqliteResult = dbResult,
            ActiveProfileExpected = expActive, ActiveProfileObserved = obsActive,
            AlfaFavoriteTotal = db.AlfaTotal, AlfaTargetCount = db.AlfaTarget,
            BetaFavoriteTotal = db.BetaTotal, BetaTargetCount = db.BetaTarget,
            UiObservation = uiObs,
            ScreenshotPath = shot?.Path, ScreenshotSha256 = shot?.Sha, Status = status,
        });
        Console.WriteLine($"[{status}] {id} activeExp={expActive} activeObs={obsActive} favExp={favExpected} favObs={favObserved} db=[{dbResult}] ui=[{uiObs}] shot={shot?.Path}");
        if (status == "PASS") Check(id, true, $"{id} status=PASS fav({favExpected}->{favObserved}) db=[{dbResult}]");
        else if (status == "FAIL") Check(id, false, $"{id} status=FAIL fav({favExpected}->{favObserved}) db=[{dbResult}] ui=[{uiObs}]");
    }

    static AutomationElement? RootOfP(IntPtr h)
    {
        try { return AutomationElement.FromHandle(h); } catch { return null; }
    }

    static AutomationElement? FindByIdIn(AutomationElement? scope, string id)
    {
        if (scope is null) return null;
        try { return scope.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)); }
        catch { return null; }
    }

    static List<AutomationElement> AllByIdIn(AutomationElement? scope, string id)
    {
        var list = new List<AutomationElement>();
        if (scope is null) return list;
        try
        {
            var found = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
            foreach (AutomationElement el in found) list.Add(el);
        }
        catch { }
        return list;
    }

    static bool IsVisibleEl(AutomationElement el)
    {
        try
        {
            var r = el.Current.BoundingRectangle;
            return !el.Current.IsOffscreen && r.Width > 2 && r.Height > 2;
        }
        catch { return false; }
    }

    static List<string> TextsOf(AutomationElement? scope)
    {
        var names = new List<string>();
        if (scope is null) return names;
        try
        {
            var texts = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in texts)
            {
                try { if (!string.IsNullOrWhiteSpace(t.Current.Name)) names.Add(t.Current.Name); } catch { }
            }
        }
        catch { }
        return names;
    }

    static void RealClickCenter(AutomationElement el)
    {
        var r = el.Current.BoundingRectangle;
        var cx = (int)(r.X + r.Width / 2);
        var cy = (int)(r.Y + r.Height / 2);
        Native.SetCursorPos(cx, cy);
        Thread.Sleep(60);
        Native.mouse_event(0x0002, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
        Thread.Sleep(90);
        Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
    }

    static AutomationElement? SingleVisibleById(IntPtr h, string id, out int visibleCount)
    {
        var root = RootOfP(h);
        var all = AllByIdIn(root, id).Where(IsVisibleEl).ToList();
        visibleCount = all.Count;
        return all.Count == 1 ? all[0] : null;
    }

    (string? Hero, int AlphaCards, bool Loading, string Detail) ObserveHome(IntPtr h)
    {
        var root = RootOfP(h);
        if (root is null) return (null, -1, true, "UIA root unavailable");
        // Single pass: collect every Text element whose Name is a catalogue title, together
        // with its screen rectangle. Used both for hero detection and for the favorite-card
        // occurrence count (alphaCards).
        var titleEls = new List<(string Name, int Top, int Left, int Bottom, int Right, int Cx, int Cy)>();
        try
        {
            var allTextsEl = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in allTextsEl)
            {
                try
                {
                    var name = t.Current.Name;
                    if (!titles.Contains(name)) continue;
                    var tr = t.Current.BoundingRectangle;
                    titleEls.Add((name,
                        (int)Math.Round(tr.Top), (int)Math.Round(tr.Left),
                        (int)Math.Round(tr.Bottom), (int)Math.Round(tr.Right),
                        (int)Math.Round(tr.X + tr.Width / 2), (int)Math.Round(tr.Y + tr.Height / 2)));
                }
                catch { }
            }
        }
        catch { }
        var namesOnly = titleEls.Select(e => e.Name).ToList();
        var alphaOccurrences = namesOnly.Count(t => t == fx.TargetTitle);

        string? hero = null;
        var heroCandCount = 0;

        // 1) Geometry-scoped detection under HeroGrid (when the element is exposed via
        //    AutomationId and the title renders inside its rectangle).
        var heroGrid = FindByIdIn(root, "HeroGrid");
        if (heroGrid is not null)
        {
            try
            {
                var gr = heroGrid.Current.BoundingRectangle;
                var cands = titleEls.Where(e => e.Cx >= gr.Left && e.Cx <= gr.Right && e.Cy >= gr.Top && e.Cy <= gr.Bottom).Select(e => e.Name).ToList();
                heroCandCount = cands.Count;
                var distinct = cands.Distinct().ToList();
                if (distinct.Count == 1) hero = distinct[0];
            }
            catch { }
        }

        // 2) Whole-tree fallback: HeroGrid is declared with x:Name only (no AutomationId),
        //    so it may not be exposed via UIA, and the hero title TextBlock can render
        //    outside the HeroGrid rectangle. The hero band sits at the top of the screen,
        //    above any FavoriteMovies card titles, so the topmost target-title text is the
        //    hero title.
        if (hero is null && titleEls.Count > 0)
        {
            var minTop = titleEls.Min(e => e.Top);
            var topCluster = titleEls.Where(e => Math.Abs(e.Top - minTop) <= 4).Select(e => e.Name).Distinct().ToList();
            if (topCluster.Count == 1) hero = topCluster[0];
            heroCandCount = Math.Max(heroCandCount, titleEls.Count);
        }

        var alphaCards = alphaOccurrences - (hero == fx.TargetTitle ? 1 : 0);
        var loading = namesOnly.Any(t => t.Contains("Loading trending") || t.Contains("Loading your rows"));
        return (hero, alphaCards, loading, $"hero='{hero}' heroGeomCandidates={heroCandCount} alphaFavoriteCards={alphaCards} alphaTextOccurrences={alphaOccurrences} loading={loading}");
    }

    (bool Ok, string Detail) WaitAlphaStable(IntPtr h, Process proc, bool expectOn, int timeoutSeconds)
    {
        var dl = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var stable = 0;
        var lastCards = int.MinValue;
        string? lastHero = null;
        var detail = "no observation";
        while (DateTime.UtcNow < dl)
        {
            if (proc.HasExited) break;
            var obs = ObserveHome(h);
            detail = obs.Detail;
            var stateOk = obs.Hero == fx.TargetTitle && !obs.Loading && (expectOn ? obs.AlphaCards >= 1 : obs.AlphaCards == 0);
            if (stateOk && stable >= 1 && obs.AlphaCards == lastCards && obs.Hero == lastHero)
            {
                return (true, detail + " stableTwoConsecutive=true");
            }
            stable = stateOk ? 1 : 0;
            lastCards = obs.AlphaCards;
            lastHero = obs.Hero;
            Thread.Sleep(400);
        }
        return (false, detail + $" stableTwoConsecutive=false expectOn={expectOn}");
    }

    static Bitmap CaptureClientBitmapP(IntPtr h)
    {
        if (!Native.TryGetClientRect(h, out var cr) || cr.Width <= 0 || cr.Height <= 0
            || !Native.ClientToScreen(h, 0, 0, out var origin))
        {
            throw new InvalidOperationException("client rect unavailable");
        }
        var bmp = new Bitmap(cr.Width, cr.Height);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(origin.X, origin.Y, 0, 0, new Size(cr.Width, cr.Height));
        return bmp;
    }

    static double? ImgDiff(Bitmap? a, Bitmap? b)
    {
        if (a is null || b is null || a.Width != b.Width || a.Height != b.Height) return null;
        double sum = 0;
        long n = 0;
        for (var y = 0; y < a.Height; y += 2)
        {
            for (var x = 0; x < a.Width; x += 2)
            {
                var ca = a.GetPixel(x, y);
                var cb = b.GetPixel(x, y);
                sum += Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B);
                n++;
            }
        }
        return n == 0 ? null : sum / (3.0 * n);
    }

    (bool Consistent, string Detail) PixelCheck(bool expectOn, Bitmap? current)
    {
        if (current is null) return (false, "heart crop unavailable");
        var dOn = ImgDiff(current, onRef);
        var dOff = ImgDiff(current, offRef);
        var dOnText = dOn is null ? "n/a" : dOn.Value.ToString("F2");
        var dOffText = dOff is null ? "n/a" : dOff.Value.ToString("F2");
        if (expectOn)
        {
            var inconsistent = (dOff is not null && dOff.Value <= 10 && (dOn is null || dOff.Value < dOn.Value))
                || (dOn is not null && dOn.Value > 12 && dOff is not null && dOff.Value < dOn.Value);
            return (!inconsistent, $"expectOn diffVsOnRef={dOnText} diffVsOffRef={dOffText}");
        }
        var inconsistentOff = dOn is not null && dOn.Value <= 10;
        return (!inconsistentOff, $"expectOff diffVsOnRef={dOnText} diffVsOffRef={dOffText}");
    }

    bool DismissFirewallP(IntPtr ownHwnd)
    {
        try
        {
            var desktop = AutomationElement.RootElement;
            var windows = desktop.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
            foreach (AutomationElement w in windows)
            {
                IntPtr handle = IntPtr.Zero;
                try { handle = new IntPtr(w.Current.NativeWindowHandle); } catch { }
                if (handle == ownHwnd || handle == IntPtr.Zero) continue;
                try
                {
                    var wr = w.Current.BoundingRectangle;
                    if (wr.Width > 900 || wr.Height > 900 || wr.Width < 200 || wr.Height < 200) continue;
                }
                catch { continue; }
                var wname = "";
                try { wname = w.Current.Name ?? ""; } catch { }
                var texts = TextsOf(w);
                var phrase = "allow public and private networks";
                if (!(wname.Contains(phrase, StringComparison.OrdinalIgnoreCase) || texts.Any(t => t.Contains(phrase, StringComparison.OrdinalIgnoreCase)))) continue;
                var buttons = w.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                foreach (AutomationElement b in buttons)
                {
                    string bname = "";
                    try { bname = b.Current.Name ?? ""; } catch { }
                    if (!string.Equals(bname, "Cancel", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        if (b.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                        {
                            ((InvokePattern)pattern).Invoke();
                            Console.WriteLine("dismissed Windows Firewall prompt via UIA Cancel (profile scenario)");
                            return true;
                        }
                    }
                    catch { }
                    try
                    {
                        var r = b.Current.BoundingRectangle;
                        Native.SetCursorPos((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
                        Native.mouse_event(0x0002, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
                        Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
                        Console.WriteLine("dismissed Windows Firewall prompt via mouse click (profile scenario)");
                        return true;
                    }
                    catch { }
                }
            }
        }
        catch { }
        return false;
    }

    (Process Proc, IntPtr Hwnd, ConcurrentQueue<string> Out, ConcurrentQueue<string> Err) LaunchP(string tag)
    {
        var psi = new ProcessStartInfo(Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe"))
        {
            Arguments = "--adaptive-shell-integration", WorkingDirectory = stagedAppDir,
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = false,
        };
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start staged app.");
        process = proc;
        launchedProcesses.Add(proc);
        proc.EnableRaisingEvents = true;
        var so = new ConcurrentQueue<string>();
        var se = new ConcurrentQueue<string>();
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardOutput.ReadLineAsync()) is not null) so.Enqueue(l); });
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardError.ReadLineAsync()) is not null) se.Enqueue(l); });
        string? module = null;
        var modDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < modDeadline)
        {
            try { module = proc.MainModule?.FileName; } catch { module = null; }
            if (!string.IsNullOrWhiteSpace(module)) break;
            Thread.Sleep(100);
        }
        Check($"{tag}-process-executable-path",
            !string.IsNullOrWhiteSpace(module) && string.Equals(Path.GetFullPath(module), Path.GetFullPath(Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe")), StringComparison.OrdinalIgnoreCase),
            $"pid={proc.Id} module={module}");
        var h = IntPtr.Zero;
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            proc.Refresh();
            if (proc.HasExited) break;
            h = proc.MainWindowHandle;
            if (h != IntPtr.Zero && Native.IsWindowVisible(h)
                && Native.TryGetWindowRect(h, out var wr) && wr.Width > 100
                && Native.GetClassName(h).StartsWith("HwndWrapper[OwnTV.Desktop.App", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Native.GetWindowText(h), "OwnTV", StringComparison.Ordinal)) break;
            Thread.Sleep(100);
        }
        var ready = h != IntPtr.Zero && !proc.HasExited && Native.IsWindow(h) && Native.IsWindowVisible(h);
        Check($"{tag}-mainwindow-hwnd-valid", ready, $"hwnd=0x{h.ToInt64():X}");
        if (!ready) throw new InvalidOperationException($"{tag}: MainWindow not visible");
        result.ProcessId = proc.Id;
        result.WindowHandle = $"0x{h.ToInt64():X}";
        result.WindowTitle = Native.GetWindowText(h);
        result.WindowClass = Native.GetClassName(h);
        result.ProcessMainModulePath = module;
        _ = Native.TryGetWindowRect(h, out var wrect);
        result.WindowRect = RectInfo.Of(wrect);
        result.Dpi = Native.GetDpiForWindow(h);
        Native.BringToForeground(h);
        var fgDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < fgDeadline && Native.GetForegroundWindow() != h)
        {
            Native.BringToForeground(h);
            Thread.Sleep(100);
        }
        Check($"{tag}-window-foreground", Native.GetForegroundWindow() == h, $"foreground=0x{Native.GetForegroundWindow().ToInt64():X}");
        var host = FindByIdIn(RootOfP(h), "AdaptiveShellHost");
        var adaptiveOk = host is not null && IsVisibleEl(host) && host.Current.BoundingRectangle.Width > 100;
        result.AdaptiveShellViaUia = adaptiveOk;
        result.AdaptiveShellDetail = host is null ? "AdaptiveShellHost not found (legacy shell: expected in profile-isolation)" : $"offscreen={host.Current.IsOffscreen} rect={host.Current.BoundingRectangle.Width:F0}x{host.Current.BoundingRectangle.Height:F0}";
        // Profile-isolation runs in the legacy shell (adaptive shell collapses SettingsPanel/ProfileSections),
        // so adaptive-shell-active is not a pass/fail gate here; recorded for diagnostics only.
        DismissFirewallP(h);
        return (proc, h, so, se);
    }

    int ShutdownP(Process proc, IntPtr h, string tag)
    {
        Native.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
        var ok = proc.WaitForExit(30000);
        if (!ok) { _ = proc.CloseMainWindow(); ok = proc.WaitForExit(10000); }
        if (!ok && !proc.HasExited) { proc.Kill(entireProcessTree: false); ok = proc.WaitForExit(10000); }
        proc.Refresh();
        var code = proc.HasExited ? proc.ExitCode : -1;
        var gone = h == IntPtr.Zero || !Native.IsWindow(h);
        var orphan = false;
        try
        {
            var survivors = Process.GetProcessesByName("OwnTV.Desktop.App");
            orphan = survivors.Any(p => p.Id == proc.Id && !p.HasExited);
            foreach (var s in survivors) s.Dispose();
        }
        catch { }
        Check($"{tag}-graceful-shutdown", ok && gone && !orphan && code == 0, $"exitCode={code} hwndGone={gone} orphan={orphan}");
        Native.RemoveTopmost(h);
        result.ProcessExitCode = code;
        // Do not dispose here: callers (e.g. PROFILE-04 checkpoint reporting) still need
        // Process metadata after shutdown. Lifetime ends in the top-level finally, which
        // disposes every tracked launched process after reporting is complete.
        return code;
    }

    (bool Ok, bool ReadOk, string Log, long Active, int AlfaTotal, int AlfaTarget, int BetaTotal, int BetaTarget) ReadDbOnce(
        long expActive, int eAT, int eATg, int eBT, int eBTg)
    {
        var activeQ = QueryActiveProfileId(stagedDbPath);
        var qa = QueryProfileCounts(stagedDbPath, fx.AlfaProfileId, fx);
        var qb = QueryProfileCounts(stagedDbPath, fx.BetaProfileId, fx);
        var readOk = activeQ.Ok && qa.Ok && qb.Ok;
        var log = $"active={activeQ.Value}({activeQ.Log}) alfa(total={qa.Total},target={qa.Target},ok={qa.Ok}) beta(total={qb.Total},target={qb.Target},ok={qb.Ok}) expectedActive={expActive} expectedAlfa=({eAT},{eATg}) expectedBeta=({eBT},{eBTg})";
        LogDb("read-db: " + log);
        return (readOk && activeQ.Value == expActive && qa.Total == eAT && qa.Target == eATg && qb.Total == eBT && qb.Target == eBTg,
            readOk, log, activeQ.Value, qa.Total, qa.Target, qb.Total, qb.Target);
    }

    (bool Ok, bool ReadOk, string Log, long Active, int AlfaTotal, int AlfaTarget, int BetaTotal, int BetaTarget) PollDbState(
        Process proc, long expActive, int eAT, int eATg, int eBT, int eBTg, int seconds)
    {
        var dl = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var last = ReadDbOnce(expActive, eAT, eATg, eBT, eBTg);
            if (last.Ok || proc.HasExited || DateTime.UtcNow >= dl) return last;
            Thread.Sleep(250);
        }
    }

    ((string Path, string Sha)? Shot, bool Ok, string Detail, Bitmap? Crop) CaptureStable(IntPtr h, Process proc, string fileName, bool expectOn)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var wait = WaitAlphaStable(h, proc, expectOn, attempt == 0 ? 60 : 25);
            if (!wait.Ok)
            {
                if (attempt == 3) return (null, false, $"waitStable failed last={wait.Detail}", null);
                continue;
            }
            DismissFirewallP(h);
            Native.BringToForeground(h);
            _ = Native.ClientToScreen(h, 0, 0, out var origin);
            Native.SetCursorPos(origin.X + 40, origin.Y + 40);
            Thread.Sleep(150);
            Rectangle? innerRel = null;
            try
            {
                var btn = SingleVisibleById(h, "HeroFavoriteButton", out _);
                if (btn is not null)
                {
                    var r = btn.Current.BoundingRectangle;
                    innerRel = new Rectangle(
                        Math.Max(0, (int)Math.Round(r.X - origin.X) + 14),
                        Math.Max(0, (int)Math.Round(r.Y - origin.Y) + 14),
                        Math.Max(8, (int)Math.Round(r.Width) - 28),
                        Math.Max(8, (int)Math.Round(r.Height) - 28));
                }
            }
            catch { innerRel = null; }
            var path = Path.Combine(evidenceDir, fileName);
            Bitmap? crop = null;
            using (var bmp = CaptureClientBitmapP(h))
            {
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                if (innerRel is not null)
                {
                    var rel = innerRel.Value;
                    if (rel.Right <= bmp.Width && rel.Bottom <= bmp.Height)
                    {
                        crop = bmp.Clone(rel, bmp.PixelFormat);
                    }
                }
            }
            var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            var after = ObserveHome(h);
            var afterOk = after.Hero == fx.TargetTitle && !after.Loading && (expectOn ? after.AlphaCards >= 1 : after.AlphaCards == 0);
            if (afterOk)
            {
                return ((path, sha), true, $"capture attempt={attempt} after={after.Detail} wait={wait.Detail}", crop);
            }
            crop?.Dispose();
            if (attempt == 3)
            {
                return ((path, sha), false, $"capture attempt={attempt} invalidated after={after.Detail} wait={wait.Detail}", null);
            }
        }
        return (null, false, "capture exhausted", null);
    }

    bool PressFavorite(IntPtr h, Process proc)
    {
        DismissFirewallP(h);
        Native.BringToForeground(h);
        var btn = SingleVisibleById(h, "HeroFavoriteButton", out var visibleCount);
        if (btn is null)
        {
            result.Notes.Add($"press-favorite: HeroFavoriteButton visibleCount={visibleCount} (expected exactly 1)");
            return false;
        }
        var pre = ObserveHome(h);
        if (pre.Hero != fx.TargetTitle)
        {
            result.Notes.Add($"press-favorite: hero before press is '{pre.Hero}' (expected '{fx.TargetTitle}'); not pressing. {pre.Detail}");
            return false;
        }
        var r = btn.Current.BoundingRectangle;
        var cx = (int)(r.X + r.Width / 2);
        var cy = (int)(r.Y + r.Height / 2);
        Native.SetCursorPos(cx, cy);
        Thread.Sleep(60);
        Native.mouse_event(0x0002, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
        Thread.Sleep(200);
        var during = ObserveHome(h);
        result.HeroTitleAtClick = during.Hero;
        if (during.Hero == fx.TargetTitle)
        {
            Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
        }
        else
        {
            _ = Native.ClientToScreen(h, 0, 0, out var origin);
            Native.SetCursorPos(origin.X + 40, origin.Y + 40);
            Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
            result.Notes.Add($"press-favorite: hero changed while pressed to '{during.Hero}'; released away from button to avoid toggling the wrong hero.");
            return false;
        }
        _ = Native.ClientToScreen(h, 0, 0, out var parkOrigin);
        Native.SetCursorPos(parkOrigin.X + 40, parkOrigin.Y + 40);
        _ = proc;
        return true;
    }

    (bool Ok, string Detail) SwitchProfileViaUi(IntPtr h, Process proc, string targetName, long targetId)
    {
        var detail = "";
        DismissFirewallP(h);
        Native.BringToForeground(h);

        // SettingsView.ProfileSections is a plain StackPanel with no AutomationPeer, so it
        // never appears in UIA under AutomationId="ProfileSections" (verified in both shells:
        // visible Settings/Profiles elements exist, but that AutomationId does not). Scope all
        // Settings searches to the visible adaptive host (legacy shell: window root) and
        // discover Settings via its visible PageTitle/heading texts instead.
        AutomationElement? SettingsScope(AutomationElement? rootNow)
        {
            if (rootNow is null) return null;
            var shellHost = FindByIdIn(rootNow, "AdaptiveShellHost");
            return shellHost is not null && IsVisibleEl(shellHost) ? shellHost : rootNow;
        }

        bool HasVisibleText(AutomationElement? scope, string[] labels)
        {
            if (scope is null) return false;
            try
            {
                var texts = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                foreach (AutomationElement t in texts)
                {
                    try { if (labels.Contains(t.Current.Name) && IsVisibleEl(t)) return true; } catch { }
                }
            }
            catch { }
            return false;
        }

        var profileTitleLabels = new[] { "Profiles", "Perfis" };
        var localProfilesLabels = new[] { "Local profiles", "Perfis locais" };

        // 1) Open Settings > Profiles via a MoreButton inside AdaptiveShellHost. Two buttons
        //    share the AutomationId at some window sizes: the TopBar app-menu button (MoreClicked
        //    → OpenSettingsAsync("profiles") → Settings > Profiles) and the NavigationRail "More"
        //    button (NavigationRequested(More) → a "More" page). Try each visible candidate until
        //    the visible Settings Profiles page (title + local heading + Alfa/Beta rows) appears.
        var root = RootOfP(h);
        var entryCandidates = new List<AutomationElement>();
        // Legacy shell entry: ProfileButton (rail avatar) -> OpenSettingsAsync("profiles") -> Settings > Profiles.
        entryCandidates.AddRange(AllByIdIn(root, "ProfileButton").Where(IsVisibleEl));
        // Adaptive shell entry (fallback): MoreButton inside AdaptiveShellHost (TopBar app-menu) -> same handler.
        var host = FindByIdIn(root, "AdaptiveShellHost");
        if (host is not null) entryCandidates.AddRange(AllByIdIn(host, "MoreButton").Where(IsVisibleEl));
        if (entryCandidates.Count == 0)
        {
            return (false, "no visible profile entry button (ProfileButton or AdaptiveShellHost MoreButton)");
        }
        Console.WriteLine($"profile-switch: entry candidates={entryCandidates.Count}");
        AutomationElement? settingsScope = null;
        var settingsFound = false;
        var moreDetail = "";
        foreach (var candidate in entryCandidates)
        {
            try
            {
                if (candidate.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                {
                    ((InvokePattern)pattern).Invoke();
                    Console.WriteLine($"profile-switch: invoked MoreButton at rect={candidate.Current.BoundingRectangle} via UIA InvokePattern");
                }
                else
                {
                    RealClickCenter(candidate);
                    Console.WriteLine($"profile-switch: clicked MoreButton at rect={candidate.Current.BoundingRectangle} via synthetic mouse");
                }
            }
            catch (Exception ex)
            {
                moreDetail = $"invoke failed at {candidate.Current.BoundingRectangle}: {ex.Message}; ";
                continue;
            }
            // Probe: did this open the visible Settings Profiles page (PageTitle + local heading,
            // with Alfa + Beta rows)? SettingsView loads its profile rows asynchronously, so give
            // it a bounded window before trying the next candidate (the rail "More" button would
            // otherwise navigate us away to the "More" page).
            var probeDl = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < probeDl && !proc.HasExited && !settingsFound)
            {
                try { settingsScope = SettingsScope(RootOfP(h)); } catch { settingsScope = null; }
                if (settingsScope is not null
                    && HasVisibleText(settingsScope, profileTitleLabels)
                    && HasVisibleText(settingsScope, localProfilesLabels))
                {
                    var t = TextsOf(settingsScope);
                    if (t.Contains("Alfa") && t.Contains("Beta")) { settingsFound = true; break; }
                    moreDetail += $"Settings Profiles visible but Alfa/Beta not both present: [{string.Join(", ", t.Take(20))}]; ";
                }
                Thread.Sleep(250);
            }
            if (settingsFound) break;
        }
        if (!settingsFound || settingsScope is null)
        {
            var dump = TreeSummarySwitch(RootOfP(h));
            return (false, $"Settings Profiles not visible after trying {entryCandidates.Count} MoreButton candidate(s). {moreDetail}rootTexts=[{string.Join(" | ", TextsOf(RootOfP(h)).Take(12))}] tree=[{dump}]");
        }

        // Reacquire the Settings scope fresh (elements may have been realized since the probe).
        settingsScope = SettingsScope(RootOfP(h)) ?? settingsScope;

        // 3) Exact target name + geometrically aligned Edit button (exactly one).
        AutomationElement? nameEl = null;
        var nameCands = new List<AutomationElement>();
        try
        {
            var allTexts = settingsScope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in allTexts)
            {
                try { if (string.Equals(t.Current.Name, targetName, StringComparison.Ordinal) && IsVisibleEl(t)) nameCands.Add(t); } catch { }
            }
        }
        catch { }
        if (nameCands.Count != 1)
        {
            return (false, $"target profile name '{targetName}' visible text count={nameCands.Count} (expected exactly 1)");
        }
        nameEl = nameCands[0];
        var nameRect = nameEl.Current.BoundingRectangle;
        var nameCenterY = nameRect.Y + nameRect.Height / 2;
        var editLabels = new[] { "Edit", "Editar" };
        var editCands = new List<AutomationElement>();
        var editDiag = new List<string>();
        try
        {
            var buttons = settingsScope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement b in buttons)
            {
                try
                {
                    if (!editLabels.Contains(b.Current.Name) || !IsVisibleEl(b)) continue;
                    var br = b.Current.BoundingRectangle;
                    editDiag.Add($"'{b.Current.Name}' id={b.Current.AutomationId} rect={br} off={b.Current.IsOffscreen}");
                    var centerY = br.Y + br.Height / 2;
                    if (Math.Abs(centerY - nameCenterY) <= Math.Max(24, nameRect.Height) && br.X >= nameRect.X)
                    {
                        editCands.Add(b);
                    }
                }
                catch { }
            }
        }
        catch { }
        if (editCands.Count != 1)
        {
            return (false, $"aligned Edit/Editar candidate count={editCands.Count} for target '{targetName}' at nameRect={nameRect} (expected exactly 1). Visible Edit candidates: [{string.Join("; ", editDiag)}]");
        }
        RealClickCenter(editCands[0]);

        // 4) Poll the unique Switch button (realizing scroll position if offscreen).
        AutomationElement? switchBtn = null;
        var switchLabels = new[] { "Switch to this profile", "Trocar para este perfil" };
        var dl2 = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < dl2 && !proc.HasExited)
        {
            var rootNow = RootOfP(h);
            var scopeNow = SettingsScope(rootNow);
            var cands = new List<AutomationElement>();
            if (scopeNow is not null)
            {
                try
                {
                    var buttons = scopeNow.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                    foreach (AutomationElement b in buttons)
                    {
                        try { if (switchLabels.Contains(b.Current.Name)) cands.Add(b); } catch { }
                    }
                }
                catch { }
            }
            var visibleSwitch = cands.Where(IsVisibleEl).ToList();
            if (visibleSwitch.Count == 1)
            {
                switchBtn = visibleSwitch[0];
                break;
            }
            if (cands.Count == 1 && visibleSwitch.Count == 0)
            {
                try
                {
                    if (cands[0].TryGetCurrentPattern(ScrollItemPattern.Pattern, out var sp))
                    {
                        ((ScrollItemPattern)sp).ScrollIntoView();
                    }
                }
                catch { }
            }
            detail = $"switch-button candidates total={cands.Count} visible={visibleSwitch.Count}";
            Thread.Sleep(300);
        }
        if (switchBtn is null)
        {
            var dump = TreeSummarySwitch(RootOfP(h));
            return (false, $"unique visible Switch button not found after Edit click. {detail} rootTexts=[{string.Join(" | ", TextsOf(RootOfP(h)).Take(20))}] tree=[{dump}]");
        }
        RealClickCenter(switchBtn);

        // 5) Poll DB active id + Settings IN USE marker on the target row.
        var inUseLabels = new[] { "IN USE", "EM UTILIZAÇÃO" };
        var dl3 = DateTime.UtcNow.AddSeconds(30);
        var dbOk = false;
        var tagOk = false;
        while (DateTime.UtcNow < dl3 && !proc.HasExited)
        {
            var activeQ = QueryActiveProfileId(stagedDbPath);
            dbOk = activeQ.Ok && activeQ.Value == targetId;
            var rootNow = RootOfP(h);
            var scopeNow = SettingsScope(rootNow);
            tagOk = false;
            if (scopeNow is not null)
            {
                try
                {
                    AutomationElement? rowName = null;
                    var tagCenterYs = new List<double>();
                    var allTexts = scopeNow.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                    foreach (AutomationElement t in allTexts)
                    {
                        try
                        {
                            if (!IsVisibleEl(t)) continue;
                            if (string.Equals(t.Current.Name, targetName, StringComparison.Ordinal)) rowName = t;
                            if (inUseLabels.Any(l => (t.Current.Name ?? "").Contains(l, StringComparison.OrdinalIgnoreCase)))
                            {
                                var tr = t.Current.BoundingRectangle;
                                tagCenterYs.Add(tr.Y + tr.Height / 2);
                            }
                        }
                        catch { }
                    }
                    if (rowName is not null && tagCenterYs.Count >= 1)
                    {
                        var nr = rowName.Current.BoundingRectangle;
                        var rowCenterY = nr.Y + nr.Height / 2;
                        tagOk = tagCenterYs.Any(y => Math.Abs(y - rowCenterY) <= Math.Max(24, nr.Height));
                    }
                }
                catch { }
            }
            detail = $"after switch click: dbActiveOk={dbOk} inUseTagAligned={tagOk} targetId={targetId}";
            if (dbOk && tagOk) break;
            Thread.Sleep(300);
        }
        if (!dbOk || !tagOk)
        {
            return (false, $"switch confirmation incomplete. {detail}");
        }

        // 6) Return Home via the visible HomeButton (reacquired fresh).
        var rootHome = RootOfP(h);
        var homeCands = AllByIdIn(rootHome, "NavHome").Where(IsVisibleEl)
            .Concat(AllByIdIn(rootHome, "HomeButton").Where(IsVisibleEl))
            .ToList();
        if (homeCands.Count != 1)
        {
            return (false, $"visible home button count={homeCands.Count} (expected exactly 1; NavHome or HomeButton)");
        }
        Native.BringToForeground(h);
        RealClickCenter(homeCands[0]);
        var dl4 = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < dl4 && !proc.HasExited)
        {
            var obs = ObserveHome(h);
            if (obs.Hero is not null && !obs.Loading) break;
            Thread.Sleep(300);
        }
        var homeObs = ObserveHome(h);
        if (homeObs.Hero is null || homeObs.Loading)
        {
            return (false, $"Home did not stabilize after HomeButton click: {homeObs.Detail}");
        }
        return (true, $"switch to '{targetName}' confirmed. {detail}; home: {homeObs.Detail}");
    }

    // Diagnostic: summarize the UIA subtree (ids/names of interest) after a MoreButton invoke,
    // so we can tell whether the visible Settings/Profiles page actually materialized.
    static string TreeSummarySwitch(AutomationElement? root)
    {
        if (root is null) return "<root null>";
        var sb = new StringBuilder();
        try
        {
            var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            var interest = new[] { "Profile", "Profiles", "Perfis", "Settings", "More", "Alfa", "Beta", "Local profiles", "Perfis locais", "Edit", "Editar", "Switch", "IN USE", "EM UTILIZAÇÃO" };
            int n = 0;
            foreach (AutomationElement el in all)
            {
                if (n++ > 400) { sb.Append("...truncated"); break; }
                try
                {
                    var aid = el.Current.AutomationId ?? "";
                    var name = el.Current.Name ?? "";
                    var ct = el.Current.ControlType.ProgrammaticName;
                    if (aid.Length > 0 || interest.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        sb.Append($"[{aid}|{name}|{ct}|{el.Current.BoundingRectangle}|off={el.Current.IsOffscreen}] ");
                    }
                }
                catch { }
            }
        }
        catch { }
        return sb.ToString();
    }

    // ---- Fixture (stop before launch on verification failure) ----
    fx = await SeedProfileIsolationFixtureAsync(stagedDbPath);
    titles = fx.Titles;
    result.FixtureProfileId = fx.AlfaProfileId;
    result.FixtureSourceId = fx.SourceId;
    result.FixtureMovieId = fx.TargetMovieId;
    result.FixtureTargetTitle = fx.TargetTitle;
    result.FixtureTargetRemoteId = fx.TargetRemoteId;
    var fixtureOk = VerifyProfileIsolationFixture(stagedDbPath, fx, out var fixtureDetail);
    LogDb("fixture: " + fixtureDetail);
    Check("profile-fixture-seeded-and-verified", fixtureOk, fixtureDetail);
    result.Notes.Add($"Profile fixture: AlfaId={fx.AlfaProfileId} BetaId={fx.BetaProfileId} SourceId={fx.SourceId} TargetVodKey={fx.TargetVodKey} TargetMovieId={fx.TargetMovieId}. ProfileManager.CreateAsync internally lists profiles (seeding Default on an empty DB), so Alfa was created via production SqliteProfileRepository.CreateAsync and Beta via ProfileManager.CreateAsync; both verified ids 1/2.");
    if (!fixtureOk) { return false; }

    var (proc1, hwnd1, out1, err1) = LaunchP("profile-launch1");

    // ---- PROFILE-01 ----
    var db1 = PollDbState(proc1, fx.AlfaProfileId, 1, 1, 0, 0, 30);
    var cap1 = CaptureStable(hwnd1, proc1, "profile-01-alfa-on.png", true);
    var pix1 = PixelCheck(true, cap1.Crop);
    if (cap1.Crop is not null) { onRef?.Dispose(); onRef = cap1.Crop; }
    var obs1 = ObserveHome(hwnd1);
    var ui1 = cap1.Ok && obs1.Hero == fx.TargetTitle && obs1.AlphaCards >= 1 && !obs1.Loading;
    var status1 = !db1.ReadOk ? "NOT VERIFIED" : (db1.Ok && ui1 && pix1.Consistent && cap1.Shot is not null ? "PASS" : "FAIL");
    ProfileCheckpoint("PROFILE-01", status1, proc1, hwnd1, fx.AlfaProfileId, db1.Active, "ON", ui1 ? "ON" : "OFF/UNKNOWN",
        $"UI {obs1.Detail}; captureOk={cap1.Ok} ({cap1.Detail}); pixel {pix1.Detail}", db1.Log, db1, cap1.Shot);
    if (status1 != "PASS")
    {
        result.StdOutTail = string.Join("\n", out1.TakeLast(30));
        result.StdErrTail = string.Join("\n", err1.TakeLast(30));
        ShutdownP(proc1, hwnd1, "profile-launch1-fail");
        return false;
    }

    // ---- PROFILE-02 ----
    var sw2 = SwitchProfileViaUi(hwnd1, proc1, "Beta", fx.BetaProfileId);
    LogDb("switch-to-beta: " + sw2.Detail);
    if (!sw2.Ok)
    {
        var dbFail2 = PollDbState(proc1, fx.BetaProfileId, 1, 1, 0, 0, 5);
        ProfileCheckpoint("PROFILE-02", "FAIL", proc1, hwnd1, fx.BetaProfileId, dbFail2.Active, "OFF", "UNKNOWN",
            $"UI switch failed: {sw2.Detail}", dbFail2.Log, dbFail2, null);
        ShutdownP(proc1, hwnd1, "profile-launch1-fail");
        return false;
    }
    var db2 = PollDbState(proc1, fx.BetaProfileId, 1, 1, 0, 0, 30);
    var cap2 = CaptureStable(hwnd1, proc1, "profile-02-beta-off.png", false);
    var pix2 = PixelCheck(false, cap2.Crop);
    if (cap2.Crop is not null) { offRef?.Dispose(); offRef = cap2.Crop; }
    var obs2 = ObserveHome(hwnd1);
    var ui2 = cap2.Ok && obs2.Hero == fx.TargetTitle && obs2.AlphaCards == 0 && !obs2.Loading;
    var status2 = !db2.ReadOk ? "NOT VERIFIED" : (db2.Ok && ui2 && pix2.Consistent && cap2.Shot is not null ? "PASS" : "FAIL");
    ProfileCheckpoint("PROFILE-02", status2, proc1, hwnd1, fx.BetaProfileId, db2.Active, "OFF", ui2 ? "OFF" : "ON/UNKNOWN",
        $"switch: {sw2.Detail}; UI {obs2.Detail}; captureOk={cap2.Ok} ({cap2.Detail}); pixel {pix2.Detail}", db2.Log, db2, cap2.Shot);
    if (status2 != "PASS") { ShutdownP(proc1, hwnd1, "profile-launch1-fail"); return false; }

    // ---- PROFILE-03 (ON in Beta; preserved for restart) ----
    var pre3 = WaitAlphaStable(hwnd1, proc1, false, 60);
    var pressed3 = pre3.Ok && PressFavorite(hwnd1, proc1);
    var db3 = PollDbState(proc1, fx.BetaProfileId, 1, 1, 1, 1, 30);
    var cap3 = CaptureStable(hwnd1, proc1, "profile-03-beta-on.png", true);
    var pix3 = PixelCheck(true, cap3.Crop);
    if (cap3.Crop is not null) { onRef?.Dispose(); onRef = cap3.Crop; }
    var obs3 = ObserveHome(hwnd1);
    var ui3 = cap3.Ok && obs3.Hero == fx.TargetTitle && obs3.AlphaCards >= 1 && !obs3.Loading;
    var status3 = !db3.ReadOk ? "NOT VERIFIED" : (pre3.Ok && pressed3 && db3.Ok && ui3 && pix3.Consistent && cap3.Shot is not null ? "PASS" : "FAIL");
    ProfileCheckpoint("PROFILE-03", status3, proc1, hwnd1, fx.BetaProfileId, db3.Active, "ON", ui3 ? "ON" : "OFF/UNKNOWN",
        $"preStableOk={pre3.Ok} ({pre3.Detail}); pressed={pressed3} heroAtClick='{result.HeroTitleAtClick}'; UI {obs3.Detail}; captureOk={cap3.Ok} ({cap3.Detail}); pixel {pix3.Detail}", db3.Log, db3, cap3.Shot);
    if (status3 != "PASS") { ShutdownP(proc1, hwnd1, "profile-launch1-fail"); return false; }

    // ---- PROFILE-04: graceful restart, Beta ON persisted, toggle OFF, return to Alfa ----
    var exit1 = ShutdownP(proc1, hwnd1, "profile-launch1");
    var exit1Ok = exit1 == 0;
    var dbAfterClose = ReadDbOnce(fx.BetaProfileId, 1, 1, 1, 1);
    LogDb($"after-launch1-close exit={exit1}: {dbAfterClose.Log}");
    var p4parts = new List<string> { $"launch1Exit={exit1} afterCloseDbOk={dbAfterClose.Ok}" };
    var p4Db = dbAfterClose;
    (string Path, string Sha)? lastShot4 = null;
    var p4Ok = exit1Ok && dbAfterClose.Ok;
    Process? proc2 = null;
    IntPtr hwnd2 = IntPtr.Zero;

    if (p4Ok)
    {
        var launched2 = LaunchP("profile-launch2");
        proc2 = launched2.Proc;
        hwnd2 = launched2.Hwnd;
        var out2 = launched2.Out;
        var err2 = launched2.Err;
        var db4a = PollDbState(proc2, fx.BetaProfileId, 1, 1, 1, 1, 30);
        p4Db = db4a;
        var cap4a = CaptureStable(hwnd2, proc2, "profile-04-beta-on-after-restart.png", true);
        lastShot4 = cap4a.Shot;
        var pix4a = PixelCheck(true, cap4a.Crop);
        if (cap4a.Crop is not null) { onRef?.Dispose(); onRef = cap4a.Crop; }
        var obs4a = ObserveHome(hwnd2);
        var ui4a = cap4a.Ok && obs4a.Hero == fx.TargetTitle && obs4a.AlphaCards >= 1 && !obs4a.Loading;
        var restartOk = db4a.Ok && ui4a && pix4a.Consistent && cap4a.Shot is not null;
        if (!db4a.ReadOk) restartOk = false;
        p4parts.Add($"restartBetaOn dbOk={db4a.Ok} readOk={db4a.ReadOk} uiOk={ui4a} ({obs4a.Detail}) captureOk={cap4a.Ok} pixel=({pix4a.Detail}) shot={cap4a.Shot?.Path}");
        p4Ok = restartOk;

        if (p4Ok)
        {
            var pre4 = WaitAlphaStable(hwnd2, proc2, true, 60);
            var pressed4 = pre4.Ok && PressFavorite(hwnd2, proc2);
            var db4b = PollDbState(proc2, fx.BetaProfileId, 1, 1, 0, 0, 30);
            p4Db = db4b;
            var cap4b = CaptureStable(hwnd2, proc2, "profile-04-beta-off.png", false);
            lastShot4 = cap4b.Shot;
            var pix4b = PixelCheck(false, cap4b.Crop);
            if (cap4b.Crop is not null) { offRef?.Dispose(); offRef = cap4b.Crop; }
            var obs4b = ObserveHome(hwnd2);
            var ui4b = cap4b.Ok && obs4b.Hero == fx.TargetTitle && obs4b.AlphaCards == 0 && !obs4b.Loading;
            var offOk = pre4.Ok && pressed4 && db4b.Ok && ui4b && pix4b.Consistent && cap4b.Shot is not null;
            p4parts.Add($"betaToggleOff preOk={pre4.Ok} pressed={pressed4} heroAtClick='{result.HeroTitleAtClick}' dbOk={db4b.Ok} uiOk={ui4b} ({obs4b.Detail}) captureOk={cap4b.Ok} pixel=({pix4b.Detail}) shot={cap4b.Shot?.Path}");
            p4Ok = offOk;

            if (p4Ok)
            {
                var sw4 = SwitchProfileViaUi(hwnd2, proc2, "Alfa", fx.AlfaProfileId);
                p4parts.Add($"switchBackToAlfa ok={sw4.Ok} ({sw4.Detail})");
                p4Ok = sw4.Ok;
            }
            if (p4Ok)
            {
                var db4c = PollDbState(proc2, fx.AlfaProfileId, 1, 1, 0, 0, 30);
                p4Db = db4c;
                var cap4c = CaptureStable(hwnd2, proc2, "profile-04-alfa-restored.png", true);
                lastShot4 = cap4c.Shot;
                var pix4c = PixelCheck(true, cap4c.Crop);
                if (cap4c.Crop is not null) { onRef?.Dispose(); onRef = cap4c.Crop; }
                var obs4c = ObserveHome(hwnd2);
                var ui4c = cap4c.Ok && obs4c.Hero == fx.TargetTitle && obs4c.AlphaCards >= 1 && !obs4c.Loading;
                var restoredOk = db4c.Ok && ui4c && pix4c.Consistent && cap4c.Shot is not null;
                p4parts.Add($"alfaRestored dbOk={db4c.Ok} readOk={db4c.ReadOk} uiOk={ui4c} ({obs4c.Detail}) captureOk={cap4c.Ok} pixel=({pix4c.Detail}) shot={cap4c.Shot?.Path}");
                p4Ok = restoredOk && db4c.ReadOk;
            }
        }

        var exit2 = ShutdownP(proc2, hwnd2, "profile-launch2");
        p4parts.Add($"launch2Exit={exit2}");
        p4Ok = p4Ok && exit2 == 0;
        result.StdOutTail = string.Join("\n", out2.TakeLast(30));
        result.StdErrTail = string.Join("\n", err2.TakeLast(30));
        try { SqliteConnection.ClearAllPools(); } catch { }
        result.ErrosLogTail = ReadTail(Path.Combine(stagedDataDir, "erros.log"), 50);
        result.DataDirListing = ListStageDataFiles(Path.GetDirectoryName(stagedDbPath) ?? stagedDataDir);
    }

    var p4Status = !p4Db.ReadOk && !p4Ok ? "NOT VERIFIED" : (p4Ok ? "PASS" : "FAIL");
    var p4Proc = proc2 ?? proc1;
    var p4Hwnd = proc2 is not null ? hwnd2 : hwnd1;
    ProfileCheckpoint("PROFILE-04", p4Status, p4Proc, p4Hwnd, fx.AlfaProfileId, p4Db.Active, "Alfa ON (final)",
        p4Db.AlfaTarget >= 1 ? "ON" : "OFF/UNKNOWN",
        string.Join("; ", p4parts), p4Db.Log, p4Db, lastShot4);
    try { onRef?.Dispose(); } catch { }
    try { offRef?.Dispose(); } catch { }
    return p4Ok;
}

// ---- Step 11B.6E-B: deterministic PROFILE-05 (real MainWindow + opt-in Home load gate) ----
// Self-contained scenario: helpers below are local copies of the proven profile-isolation
// UIA helpers so the existing scenarios stay byte-identical. The gate env var is set only
// on this scenario's child process (LaunchP05); SQLite is read-only after launch; the Beta
// switch happens exclusively through the production Settings UI.
async Task<bool> RunProfile05ScenarioAsync(string stagedAppDir, string stagedDataDir, string stagedDbPath)
{
    var gateDir = Path.Combine(evidenceDir, "gate");
    Directory.CreateDirectory(gateDir);
    foreach (var stale in Directory.GetFiles(gateDir, "*")) { try { File.Delete(stale); } catch { } }

    var timelinePath = Path.Combine(evidenceDir, "timeline.jsonl");
    void Timeline(string label, string detail)
    {
        var line = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["label"] = label,
            ["detail"] = detail,
        });
        try { File.AppendAllText(timelinePath, line + "\n", Encoding.UTF8); } catch { }
        Console.WriteLine($"[timeline] {label} - {detail}");
    }
    void LogDb5(string entry) { lock (result.Notes) { result.DbQueryLog = (result.DbQueryLog ?? "") + $"{DateTimeOffset.UtcNow:HH:mm:ss} {entry}\n"; } }

    static AutomationElement? RootOf5(IntPtr h)
    {
        try { return AutomationElement.FromHandle(h); } catch { return null; }
    }
    static AutomationElement? FindById5(AutomationElement? scope, string id)
    {
        if (scope is null) return null;
        try { return scope.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)); }
        catch { return null; }
    }
    static List<AutomationElement> AllById5(AutomationElement? scope, string id)
    {
        var list = new List<AutomationElement>();
        if (scope is null) return list;
        try
        {
            var found = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
            foreach (AutomationElement el in found) list.Add(el);
        }
        catch { }
        return list;
    }
    static bool IsVisible5(AutomationElement el)
    {
        try
        {
            var r = el.Current.BoundingRectangle;
            return !el.Current.IsOffscreen && r.Width > 2 && r.Height > 2;
        }
        catch { return false; }
    }
    static List<string> TextsOf5(AutomationElement? scope)
    {
        var names = new List<string>();
        if (scope is null) return names;
        try
        {
            var texts = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in texts)
            {
                try { if (!string.IsNullOrWhiteSpace(t.Current.Name)) names.Add(t.Current.Name); } catch { }
            }
        }
        catch { }
        return names;
    }
    static void RealClick5(AutomationElement el)
    {
        var r = el.Current.BoundingRectangle;
        var cx = (int)(r.X + r.Width / 2);
        var cy = (int)(r.Y + r.Height / 2);
        Native.SetCursorPos(cx, cy);
        Thread.Sleep(60);
        Native.mouse_event(0x0002, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
        Thread.Sleep(90);
        Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
    }

    ProfileIsolationFixture fx5 = null!;
    var titles5 = new List<string>();

    (string? Hero, int AlphaCards, bool Loading, string Detail) ObserveHome5(IntPtr h)
    {
        var root = RootOf5(h);
        if (root is null) return (null, -1, true, "UIA root unavailable");
        var titleEls = new List<(string Name, int Top, int Cx, int Cy)>();
        try
        {
            var allTextsEl = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in allTextsEl)
            {
                try
                {
                    var name = t.Current.Name;
                    if (!titles5.Contains(name)) continue;
                    var tr = t.Current.BoundingRectangle;
                    titleEls.Add((name, (int)Math.Round(tr.Top), (int)Math.Round(tr.X + tr.Width / 2), (int)Math.Round(tr.Y + tr.Height / 2)));
                }
                catch { }
            }
        }
        catch { }
        var namesOnly = titleEls.Select(e => e.Name).ToList();
        var alphaOccurrences = namesOnly.Count(t => t == fx5.TargetTitle);
        string? hero = null;
        var heroCandCount = 0;
        var heroGrid = FindById5(root, "HeroGrid");
        if (heroGrid is not null)
        {
            try
            {
                var gr = heroGrid.Current.BoundingRectangle;
                var cands = titleEls.Where(e => e.Cx >= gr.Left && e.Cx <= gr.Right && e.Cy >= gr.Top && e.Cy <= gr.Bottom).Select(e => e.Name).ToList();
                heroCandCount = cands.Count;
                var distinct = cands.Distinct().ToList();
                if (distinct.Count == 1) hero = distinct[0];
            }
            catch { }
        }
        if (hero is null && titleEls.Count > 0)
        {
            var minTop = titleEls.Min(e => e.Top);
            var topCluster = titleEls.Where(e => Math.Abs(e.Top - minTop) <= 4).Select(e => e.Name).Distinct().ToList();
            if (topCluster.Count == 1) hero = topCluster[0];
            heroCandCount = Math.Max(heroCandCount, titleEls.Count);
        }
        var alphaCards = alphaOccurrences - (hero == fx5.TargetTitle ? 1 : 0);
        var loading = namesOnly.Any(t => t.Contains("Loading trending") || t.Contains("Loading your rows"));
        var avatarB = TextsOf5(root).Contains("B");
        return (hero, alphaCards, loading, $"hero='{hero}' heroGeomCandidates={heroCandCount} alphaFavoriteCards={alphaCards} alphaTextOccurrences={alphaOccurrences} loading={loading} avatarBVisible={avatarB}");
    }

    (bool Ok, string Detail) WaitBetaStable5(IntPtr h, Process proc, int timeoutSeconds)
    {
        var dl = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var stable = 0;
        var lastCards = int.MinValue;
        string? lastHero = null;
        var detail = "no observation";
        while (DateTime.UtcNow < dl)
        {
            if (proc.HasExited) break;
            var obs = ObserveHome5(h);
            detail = obs.Detail;
            var stateOk = obs.Hero == fx5.TargetTitle && !obs.Loading && obs.AlphaCards == 0;
            if (stateOk && stable >= 1 && obs.AlphaCards == lastCards && obs.Hero == lastHero)
            {
                return (true, detail + " stableTwoConsecutive=true");
            }
            stable = stateOk ? 1 : 0;
            lastCards = obs.AlphaCards;
            lastHero = obs.Hero;
            Thread.Sleep(400);
        }
        return (false, detail + " stableTwoConsecutive=false expectBetaOff=true");
    }

    static Bitmap CaptureClientBitmap5(IntPtr h)
    {
        if (!Native.TryGetClientRect(h, out var cr) || cr.Width <= 0 || cr.Height <= 0
            || !Native.ClientToScreen(h, 0, 0, out var origin))
        {
            throw new InvalidOperationException("client rect unavailable");
        }
        var bmp = new Bitmap(cr.Width, cr.Height);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(origin.X, origin.Y, 0, 0, new Size(cr.Width, cr.Height));
        return bmp;
    }

    static double? ImgDiff5(Bitmap? a, Bitmap? b)
    {
        if (a is null || b is null || a.Width != b.Width || a.Height != b.Height) return null;
        double sum = 0;
        long n = 0;
        for (var y = 0; y < a.Height; y += 2)
        {
            for (var x = 0; x < a.Width; x += 2)
            {
                var ca = a.GetPixel(x, y);
                var cb = b.GetPixel(x, y);
                sum += Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B);
                n++;
            }
        }
        return n == 0 ? null : sum / (3.0 * n);
    }

    ((string Path, string Sha)? Shot, Bitmap? Bmp) CaptureShot5(IntPtr h, string fileName)
    {
        Native.BringToForeground(h);
        Thread.Sleep(200);
        var path = Path.Combine(evidenceDir, fileName);
        using var bmp = CaptureClientBitmap5(h);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        return ((path, sha), (Bitmap)bmp.Clone());
    }

    (bool Ok, bool ReadOk, string Log, long Active, int AlfaTotal, int AlfaTarget, int BetaTotal, int BetaTarget) ReadDb5(long expActive)
    {
        var activeQ = QueryActiveProfileId(stagedDbPath);
        var qa = QueryProfileCounts(stagedDbPath, fx5.AlfaProfileId, fx5);
        var qb = QueryProfileCounts(stagedDbPath, fx5.BetaProfileId, fx5);
        var readOk = activeQ.Ok && qa.Ok && qb.Ok;
        var log = $"active={activeQ.Value}({activeQ.Log}) alfa(total={qa.Total},target={qa.Target}) beta(total={qb.Total},target={qb.Target}) expectedActive={expActive} expectedAlfa=(1,1) expectedBeta=(0,0)";
        LogDb5("read-db5: " + log);
        return (readOk && activeQ.Value == expActive, readOk, log, activeQ.Value, qa.Total, qa.Target, qb.Total, qb.Target);
    }

    void ReleaseGateOp(string operationId)
    {
        var releasePath = Path.Combine(gateDir, $"release-{operationId}.go");
        if (!File.Exists(releasePath))
        {
            File.WriteAllText(releasePath, "go\n", Encoding.UTF8);
        }
        Timeline("gate-release-published", operationId);
    }

    void ReleaseAllGateOps()
    {
        try
        {
            foreach (var reach in Directory.GetFiles(gateDir, "reach-*.json"))
            {
                var name = Path.GetFileName(reach);
                var opId = name["reach-".Length..^".json".Length];
                ReleaseGateOp(opId);
            }
        }
        catch { }
    }

    List<Dictionary<string, object?>> ReadGateEvents5()
    {
        var events = new List<Dictionary<string, object?>>();
        var path = Path.Combine(gateDir, "events.jsonl");
        if (!File.Exists(path)) return events;
        string[] lines;
        try { lines = File.ReadAllLines(path); } catch { return events; }
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var dict = new Dictionary<string, object?>();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Number => prop.Value.TryGetInt64(out var n) ? (object)n : prop.Value.GetDouble(),
                        JsonValueKind.String => prop.Value.GetString(),
                        _ => prop.Value.ToString(),
                    };
                }
                events.Add(dict);
            }
            catch { }
        }
        return events;
    }

    Dictionary<string, object?>? FindGateEvent5(string eventName, long? profileId = null, string? operationId = null)
    {
        foreach (var e in ReadGateEvents5())
        {
            if (e.TryGetValue("event", out var ev) && string.Equals(ev?.ToString(), eventName, StringComparison.Ordinal))
            {
                if (profileId is not null && !(e.TryGetValue("profileId", out var pid) && pid is long p && p == profileId.Value)) continue;
                if (operationId is not null && !(e.TryGetValue("operationId", out var oid) && string.Equals(oid?.ToString(), operationId, StringComparison.Ordinal))) continue;
                return e;
            }
        }
        return null;
    }

    async Task<Dictionary<string, object?>?> WaitGateEvent5(Process proc, string eventName, long? profileId, string? operationId, int timeoutSeconds, string label)
    {
        var dl = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < dl)
        {
            var found = FindGateEvent5(eventName, profileId, operationId);
            if (found is not null) return found;
            if (proc.HasExited) return null;
            await Task.Delay(200);
        }
        Timeline("gate-event-timeout", $"{label} event={eventName} profileId={profileId} op={operationId}");
        return null;
    }

    bool GateBool(Dictionary<string, object?> e, string key) =>
        e.TryGetValue(key, out var v) && v is bool b && b;

    string GateStr(Dictionary<string, object?> e, string key) =>
        e.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

    long GateLong(Dictionary<string, object?> e, string key) =>
        e.TryGetValue(key, out var v) && v is long n ? n : -1;

    (Process Proc, IntPtr Hwnd, ConcurrentQueue<string> Out, ConcurrentQueue<string> Err) LaunchP05()
    {
        var psi = new ProcessStartInfo(Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe"))
        {
            Arguments = "--adaptive-shell-integration", WorkingDirectory = stagedAppDir,
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = false,
        };
        // Only this child process of the profile-05 scenario receives the gate directory.
        psi.Environment["OWNTV_HOME_LOAD_GATE_DIR"] = gateDir;
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start staged app (profile-05).");
        process = proc;
        launchedProcesses.Add(proc);
        proc.EnableRaisingEvents = true;
        var so = new ConcurrentQueue<string>();
        var se = new ConcurrentQueue<string>();
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardOutput.ReadLineAsync()) is not null) so.Enqueue(l); });
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardError.ReadLineAsync()) is not null) se.Enqueue(l); });
        var h = IntPtr.Zero;
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            proc.Refresh();
            if (proc.HasExited) break;
            h = proc.MainWindowHandle;
            if (h != IntPtr.Zero && Native.IsWindowVisible(h)
                && Native.TryGetWindowRect(h, out var wr) && wr.Width > 100
                && Native.GetClassName(h).StartsWith("HwndWrapper[OwnTV.Desktop.App", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Native.GetWindowText(h), "OwnTV", StringComparison.Ordinal)) break;
            Thread.Sleep(100);
        }
        var ready = h != IntPtr.Zero && !proc.HasExited && Native.IsWindow(h) && Native.IsWindowVisible(h);
        Check("profile-05-launch-mainwindow-hwnd-valid", ready, $"hwnd=0x{h.ToInt64():X} pid={proc.Id} gateDir={gateDir}");
        if (!ready) throw new InvalidOperationException("profile-05: MainWindow not visible");
        result.ProcessId = proc.Id;
        result.WindowHandle = $"0x{h.ToInt64():X}";
        result.WindowTitle = Native.GetWindowText(h);
        result.WindowClass = Native.GetClassName(h);
        Native.BringToForeground(h);
        var host = FindById5(RootOf5(h), "AdaptiveShellHost");
        var adaptiveOk = host is not null && IsVisible5(host) && host.Current.BoundingRectangle.Width > 100;
        result.AdaptiveShellViaUia = adaptiveOk;
        result.AdaptiveShellDetail = host is null ? "AdaptiveShellHost not found" : $"offscreen={host.Current.IsOffscreen} rect={host.Current.BoundingRectangle.Width:F0}x{host.Current.BoundingRectangle.Height:F0}";
        Check("profile-05-adaptive-shell-host", adaptiveOk, result.AdaptiveShellDetail);
        Timeline("app-launched", $"pid={proc.Id} gateDir={gateDir}");
        return (proc, h, so, se);
    }

    int ShutdownP05(Process proc, IntPtr h)
    {
        ReleaseAllGateOps();
        Native.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
        var ok = proc.WaitForExit(30000);
        if (!ok) { _ = proc.CloseMainWindow(); ok = proc.WaitForExit(10000); }
        if (!ok && !proc.HasExited) { proc.Kill(entireProcessTree: false); ok = proc.WaitForExit(10000); }
        proc.Refresh();
        var code = proc.HasExited ? proc.ExitCode : -1;
        var gone = h == IntPtr.Zero || !Native.IsWindow(h);
        var orphan = false;
        try
        {
            var survivors = Process.GetProcessesByName("OwnTV.Desktop.App");
            orphan = survivors.Any(p => p.Id == proc.Id && !p.HasExited);
            foreach (var s in survivors) s.Dispose();
        }
        catch { }
        Check("profile-05-graceful-shutdown", ok && gone && !orphan && code == 0, $"exitCode={code} hwndGone={gone} orphan={orphan}");
        Native.RemoveTopmost(h);
        result.ProcessExitCode = code;
        Timeline("app-shutdown", $"exitCode={code} hwndGone={gone} orphan={orphan}");
        return code;
    }

    (bool Ok, string Detail) SwitchBetaStopBeforeHome5(IntPtr h, Process proc)
    {
        Native.BringToForeground(h);
        AutomationElement? SettingsScope5(AutomationElement? rootNow)
        {
            if (rootNow is null) return null;
            var shellHost = FindById5(rootNow, "AdaptiveShellHost");
            return shellHost is not null && IsVisible5(shellHost) ? shellHost : rootNow;
        }
        bool HasVisibleText5(AutomationElement? scope, string[] labels)
        {
            if (scope is null) return false;
            try
            {
                var texts = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                foreach (AutomationElement t in texts)
                {
                    try { if (labels.Contains(t.Current.Name) && IsVisible5(t)) return true; } catch { }
                }
            }
            catch { }
            return false;
        }
        var profileTitleLabels = new[] { "Profiles", "Perfis" };
        var localProfilesLabels = new[] { "Local profiles", "Perfis locais" };
        var root = RootOf5(h);
        var entryCandidates = new List<AutomationElement>();
        entryCandidates.AddRange(AllById5(root, "ProfileButton").Where(IsVisible5));
        var host = FindById5(root, "AdaptiveShellHost");
        if (host is not null) entryCandidates.AddRange(AllById5(host, "MoreButton").Where(IsVisible5));
        if (entryCandidates.Count == 0)
        {
            return (false, "no visible profile entry button (ProfileButton or AdaptiveShellHost MoreButton)");
        }
        AutomationElement? settingsScope = null;
        var settingsFound = false;
        foreach (var candidate in entryCandidates)
        {
            try
            {
                if (candidate.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                {
                    ((InvokePattern)pattern).Invoke();
                }
                else
                {
                    RealClick5(candidate);
                }
            }
            catch { continue; }
            var probeDl = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < probeDl && !proc.HasExited && !settingsFound)
            {
                try { settingsScope = SettingsScope5(RootOf5(h)); } catch { settingsScope = null; }
                if (settingsScope is not null
                    && HasVisibleText5(settingsScope, profileTitleLabels)
                    && HasVisibleText5(settingsScope, localProfilesLabels))
                {
                    var t = TextsOf5(settingsScope);
                    if (t.Contains("Alfa") && t.Contains("Beta")) { settingsFound = true; break; }
                }
                Thread.Sleep(250);
            }
            if (settingsFound) break;
        }
        if (!settingsFound || settingsScope is null)
        {
            return (false, $"Settings Profiles not visible after trying {entryCandidates.Count} entry candidate(s); rootTexts=[{string.Join(" | ", TextsOf5(RootOf5(h)).Take(12))}]");
        }
        settingsScope = SettingsScope5(RootOf5(h)) ?? settingsScope;
        var nameCands = new List<AutomationElement>();
        try
        {
            var allTexts = settingsScope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in allTexts)
            {
                try { if (string.Equals(t.Current.Name, "Beta", StringComparison.Ordinal) && IsVisible5(t)) nameCands.Add(t); } catch { }
            }
        }
        catch { }
        if (nameCands.Count != 1)
        {
            return (false, $"target profile name 'Beta' visible text count={nameCands.Count} (expected exactly 1)");
        }
        var nameRect = nameCands[0].Current.BoundingRectangle;
        var nameCenterY = nameRect.Y + nameRect.Height / 2;
        var editLabels = new[] { "Edit", "Editar" };
        var editCands = new List<AutomationElement>();
        try
        {
            var buttons = settingsScope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement b in buttons)
            {
                try
                {
                    if (!editLabels.Contains(b.Current.Name) || !IsVisible5(b)) continue;
                    var br = b.Current.BoundingRectangle;
                    var centerY = br.Y + br.Height / 2;
                    if (Math.Abs(centerY - nameCenterY) <= Math.Max(24, nameRect.Height) && br.X >= nameRect.X)
                    {
                        editCands.Add(b);
                    }
                }
                catch { }
            }
        }
        catch { }
        if (editCands.Count != 1)
        {
            return (false, $"aligned Edit/Editar candidate count={editCands.Count} for 'Beta' (expected exactly 1)");
        }
        RealClick5(editCands[0]);
        AutomationElement? switchBtn = null;
        var switchLabels = new[] { "Switch to this profile", "Trocar para este perfil" };
        var dl2 = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < dl2 && !proc.HasExited)
        {
            var scopeNow = SettingsScope5(RootOf5(h));
            var cands = new List<AutomationElement>();
            if (scopeNow is not null)
            {
                try
                {
                    var buttons = scopeNow.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                    foreach (AutomationElement b in buttons)
                    {
                        try { if (switchLabels.Contains(b.Current.Name)) cands.Add(b); } catch { }
                    }
                }
                catch { }
            }
            var visibleSwitch = cands.Where(IsVisible5).ToList();
            if (visibleSwitch.Count == 1) { switchBtn = visibleSwitch[0]; break; }
            if (cands.Count == 1 && visibleSwitch.Count == 0)
            {
                try
                {
                    if (cands[0].TryGetCurrentPattern(ScrollItemPattern.Pattern, out var sp))
                    {
                        ((ScrollItemPattern)sp).ScrollIntoView();
                    }
                }
                catch { }
            }
            Thread.Sleep(300);
        }
        if (switchBtn is null)
        {
            return (false, "unique visible Switch button not found after Edit click");
        }
        RealClick5(switchBtn);
        var inUseLabels = new[] { "IN USE", "EM UTILIZAÇÃO" };
        var dl3 = DateTime.UtcNow.AddSeconds(30);
        var dbOk = false;
        var tagOk = false;
        var detail = "";
        while (DateTime.UtcNow < dl3 && !proc.HasExited)
        {
            var activeQ = QueryActiveProfileId(stagedDbPath);
            dbOk = activeQ.Ok && activeQ.Value == fx5.BetaProfileId;
            var scopeNow = SettingsScope5(RootOf5(h));
            tagOk = false;
            if (scopeNow is not null)
            {
                try
                {
                    AutomationElement? rowName = null;
                    var tagCenterYs = new List<double>();
                    var allTexts = scopeNow.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                    foreach (AutomationElement t in allTexts)
                    {
                        try
                        {
                            if (!IsVisible5(t)) continue;
                            if (string.Equals(t.Current.Name, "Beta", StringComparison.Ordinal)) rowName = t;
                            if (inUseLabels.Any(l => (t.Current.Name ?? "").Contains(l, StringComparison.OrdinalIgnoreCase)))
                            {
                                var tr = t.Current.BoundingRectangle;
                                tagCenterYs.Add(tr.Y + tr.Height / 2);
                            }
                        }
                        catch { }
                    }
                    if (rowName is not null && tagCenterYs.Count >= 1)
                    {
                        var nr = rowName.Current.BoundingRectangle;
                        var rowCenterY = nr.Y + nr.Height / 2;
                        tagOk = tagCenterYs.Any(y => Math.Abs(y - rowCenterY) <= Math.Max(24, nr.Height));
                    }
                }
                catch { }
            }
            detail = $"after switch click: dbActiveOk={dbOk} inUseTagAligned={tagOk} targetId={fx5.BetaProfileId}";
            if (dbOk && tagOk) break;
            Thread.Sleep(300);
        }
        if (!dbOk || !tagOk)
        {
            return (false, $"switch confirmation incomplete. {detail}");
        }
        // Stop before returning Home: profile-05 clicks Home itself to observe Beta reach.
        return (true, $"switch to 'Beta' confirmed. {detail}");
    }

    (bool Ok, string Detail) ClickHome5(IntPtr h, Process proc)
    {
        var rootHome = RootOf5(h);
        var homeCands = AllById5(rootHome, "NavHome").Where(IsVisible5)
            .Concat(AllById5(rootHome, "HomeButton").Where(IsVisible5))
            .ToList();
        if (homeCands.Count != 1)
        {
            return (false, $"visible home button count={homeCands.Count} (expected exactly 1; NavHome or HomeButton)");
        }
        Native.BringToForeground(h);
        RealClick5(homeCands[0]);
        return (true, "clicked visible Home button");
    }

    void P5Checkpoint(string id, string status, Process? proc, IntPtr h, long expActive, long? obsActive,
        string favExpected, string favObserved, string uiObs, string dbResult, (string Path, string Sha)? shot, string opDesc)
    {
        int? checkpointPid;
        try { checkpointPid = proc?.Id; } catch { checkpointPid = result.ProcessId; }
        result.Checkpoints.Add(new Checkpoint
        {
            Id = id, TimestampUtc = DateTimeOffset.UtcNow, ProcessId = checkpointPid,
            WindowHandle = $"0x{h.ToInt64():X}", ProfileId = obsActive, HeroIdentity = $"{fx5.TargetTitle} ({fx5.TargetVodKey})",
            FavoriteExpected = favExpected, FavoriteObserved = favObserved, SqliteResult = dbResult,
            ActiveProfileExpected = expActive, ActiveProfileObserved = obsActive,
            UiObservation = $"{opDesc} {uiObs}", ScreenshotPath = shot?.Path, ScreenshotSha256 = shot?.Sha, Status = status,
        });
        Console.WriteLine($"[{status}] {id} {opDesc} fav({favExpected}->{favObserved}) db=[{dbResult}] ui=[{uiObs}] shot={shot?.Path}");
        if (status == "PASS") Check(id, true, $"{id} {opDesc}");
        else if (status == "FAIL") Check(id, false, $"{id} {opDesc} ui=[{uiObs}] db=[{dbResult}]");
    }

    // ---- Fixture ----
    fx5 = await SeedProfileIsolationFixtureAsync(stagedDbPath);
    titles5 = fx5.Titles;
    result.FixtureProfileId = fx5.AlfaProfileId;
    result.FixtureSourceId = fx5.SourceId;
    result.FixtureMovieId = fx5.TargetMovieId;
    result.FixtureTargetTitle = fx5.TargetTitle;
    result.FixtureTargetRemoteId = fx5.TargetRemoteId;
    var fixtureOk5 = VerifyProfileIsolationFixture(stagedDbPath, fx5, out var fixtureDetail5);
    LogDb5("fixture: " + fixtureDetail5);
    Check("profile-05-fixture-seeded-and-verified", fixtureOk5, fixtureDetail5);
    if (!fixtureOk5)
    {
        Timeline("fixture-failed", fixtureDetail5);
        return false;
    }

    Process? proc5 = null;
    IntPtr hwnd5 = IntPtr.Zero;
    ConcurrentQueue<string> out5 = new();
    ConcurrentQueue<string> err5 = new();
    Bitmap? betaBmp = null;
    Bitmap? afterBmp = null;
    try
    {
        (proc5, hwnd5, out5, err5) = LaunchP05();

        // ---- Alfa pending at the gate ----
        var alfaReached = await WaitGateEvent5(proc5, "reached", fx5.AlfaProfileId, null, 60, "alfa-reached");
        if (alfaReached is null)
        {
            var dbF = ReadDb5(fx5.AlfaProfileId);
            P5Checkpoint("PROFILE-05-ALFA-PENDING", "FAIL", proc5, hwnd5, fx5.AlfaProfileId, dbF.Active, "ON", "UNKNOWN",
                "Alfa never reached the gate (gate inactive or Home load finished first)", dbF.Log, null, "op=none");
            return false;
        }
        var alfaOp = GateStr(alfaReached, "operationId");
        var alfaGen = GateLong(alfaReached, "generation");
        var alfaVer = GateLong(alfaReached, "profileVersion");
        Timeline("alfa-reached", $"op={alfaOp} gen={alfaGen} profileId=1 version={alfaVer} isCurrentAtReach={GateBool(alfaReached, "isCurrentAtReach")} tokenCancelledAtReach={GateBool(alfaReached, "tokenCancelledAtReach")}");
        var alfaReleasePath = Path.Combine(gateDir, $"release-{alfaOp}.go");
        var alfaPendingOk = GateBool(alfaReached, "isCurrentAtReach") && !File.Exists(alfaReleasePath)
            && alfaGen >= 0 && alfaVer >= 0;
        var obsA = ObserveHome5(hwnd5);
        var dbA = ReadDb5(fx5.AlfaProfileId);
        P5Checkpoint("PROFILE-05-ALFA-PENDING", alfaPendingOk && dbA.ReadOk ? "PASS" : "FAIL", proc5, hwnd5, fx5.AlfaProfileId, dbA.Active,
            "ON", "ON(pending)", $"UI {obsA.Detail}; Alfa held at gate, no release file", dbA.Log, null,
            $"op={alfaOp} profileId=1 version={alfaVer} generation={alfaGen}");
        if (!alfaPendingOk) return false;

        // ---- Real UI switch to Beta (stops before Home) ----
        var sw5 = SwitchBetaStopBeforeHome5(hwnd5, proc5);
        LogDb5("switch-to-beta: " + sw5.Detail);
        Timeline("beta-activated", sw5.Detail);
        if (!sw5.Ok)
        {
            var dbF = ReadDb5(fx5.BetaProfileId);
            P5Checkpoint("PROFILE-05-SWITCH", "FAIL", proc5, hwnd5, fx5.BetaProfileId, dbF.Active, "OFF", "UNKNOWN",
                $"UI switch failed: {sw5.Detail}", dbF.Log, null, $"alfaOp={alfaOp}");
            return false;
        }
        var dbSw = ReadDb5(fx5.BetaProfileId);
        var switchOk = dbSw.Ok && dbSw.AlfaTotal == 1 && dbSw.AlfaTarget == 1 && dbSw.BetaTotal == 0 && dbSw.BetaTarget == 0
            && !File.Exists(alfaReleasePath);
        P5Checkpoint("PROFILE-05-SWITCH", switchOk ? "PASS" : "FAIL", proc5, hwnd5, fx5.BetaProfileId, dbSw.Active,
            "OFF", "OFF", $"switch: {sw5.Detail}; Alfa release still absent", dbSw.Log, null,
            $"alfaOp={alfaOp} alfaVersion={alfaVer} alfaGeneration={alfaGen}");
        if (!switchOk) return false;

        // ---- Beta Home load reaches the gate while Alfa stays pending ----
        var home5 = ClickHome5(hwnd5, proc5);
        if (!home5.Ok)
        {
            P5Checkpoint("PROFILE-05-BETA-PENDING", "FAIL", proc5, hwnd5, fx5.BetaProfileId, dbSw.Active, "OFF", "UNKNOWN",
                $"Home click failed: {home5.Detail}", dbSw.Log, null, $"alfaOp={alfaOp}");
            return false;
        }
        var betaReached = await WaitGateEvent5(proc5, "reached", fx5.BetaProfileId, null, 60, "beta-reached");
        if (betaReached is null)
        {
            P5Checkpoint("PROFILE-05-BETA-PENDING", "FAIL", proc5, hwnd5, fx5.BetaProfileId, dbSw.Active, "OFF", "UNKNOWN",
                "Beta never reached the gate after Home click", dbSw.Log, null, $"alfaOp={alfaOp}");
            return false;
        }
        var betaOp = GateStr(betaReached, "operationId");
        var betaGen = GateLong(betaReached, "generation");
        var betaVer = GateLong(betaReached, "profileVersion");
        Timeline("beta-reached", $"op={betaOp} gen={betaGen} profileId=2 version={betaVer} isCurrentAtReach={GateBool(betaReached, "isCurrentAtReach")}");
        var overlapOk = betaOp != alfaOp && betaGen > alfaGen && betaVer > alfaVer
            && GateBool(betaReached, "isCurrentAtReach") && !File.Exists(alfaReleasePath);
        var dbB = ReadDb5(fx5.BetaProfileId);
        P5Checkpoint("PROFILE-05-BETA-PENDING", overlapOk && dbB.ReadOk ? "PASS" : "FAIL", proc5, hwnd5, fx5.BetaProfileId, dbB.Active,
            "OFF", "OFF", $"home: {home5.Detail}; Beta reached gate while Alfa release absent (overlap)", dbB.Log, null,
            $"betaOp={betaOp} profileId=2 version={betaVer} generation={betaGen}; alfaOp={alfaOp} alfaVersion={alfaVer} alfaGeneration={alfaGen}");
        if (!overlapOk) return false;

        // ---- Release Beta; prove Beta complete/stable ----
        ReleaseGateOp(betaOp);
        var betaReleased = await WaitGateEvent5(proc5, "released", fx5.BetaProfileId, betaOp, 60, "beta-released");
        var betaReturned = await WaitGateEvent5(proc5, "returned", fx5.BetaProfileId, betaOp, 60, "beta-returned");
        Timeline("beta-released-returned", $"released={(betaReleased is not null)} returned={(betaReturned is not null)} isCurrentAtRelease={(betaReleased is not null && GateBool(betaReleased, "isCurrentAtRelease"))}");
        var betaStable = WaitBetaStable5(hwnd5, proc5, 60);
        var obsB = ObserveHome5(hwnd5);
        var heartBtn = AllById5(RootOf5(hwnd5), "HeroFavoriteButton").Where(IsVisible5).Count();
        var capB = CaptureShot5(hwnd5, "profile-05-beta-complete.png");
        betaBmp = capB.Bmp;
        var dbB2 = ReadDb5(fx5.BetaProfileId);
        var betaOk = betaReleased is not null && betaReturned is not null
            && GateBool(betaReleased, "isCurrentAtRelease") && !GateBool(betaReleased, "tokenCancelledAtRelease")
            && betaStable.Ok && obsB.Hero == fx5.TargetTitle && obsB.AlphaCards == 0 && !obsB.Loading
            && heartBtn == 1 && dbB2.Ok && dbB2.AlfaTotal == 1 && dbB2.AlfaTarget == 1 && dbB2.BetaTotal == 0 && dbB2.BetaTarget == 0
            && capB.Shot is not null;
        Timeline("beta-stable", $"stableOk={betaStable.Ok} {betaStable.Detail} heartVisibleCount={heartBtn}");
        P5Checkpoint("PROFILE-05-BETA", betaOk ? "PASS" : "FAIL", proc5, hwnd5, fx5.BetaProfileId, dbB2.Active,
            "OFF", obsB.AlphaCards == 0 ? "OFF" : "ON/UNKNOWN",
            $"UI {obsB.Detail}; stable=({betaStable.Detail}); heartVisibleCount={heartBtn}; no error dialog expected", dbB2.Log, capB.Shot,
            $"betaOp={betaOp} profileId=2 version={betaVer} generation={betaGen}");
        if (!betaOk) return false;

        // ---- Release Alfa only now; stale return must not replace Beta ----
        var alfaOps = ReadGateEvents5()
            .Where(e => string.Equals(GateStr(e, "event"), "reached") && GateLong(e, "profileId") == fx5.AlfaProfileId)
            .Select(e => GateStr(e, "operationId"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (!alfaOps.Contains(alfaOp)) alfaOps.Insert(0, alfaOp);
        foreach (var op in alfaOps) ReleaseGateOp(op);
        var alfaReleased = await WaitGateEvent5(proc5, "released", fx5.AlfaProfileId, alfaOp, 60, "alfa-released");
        var alfaReturned = await WaitGateEvent5(proc5, "returned", fx5.AlfaProfileId, alfaOp, 60, "alfa-returned");
        Timeline("alfa-released-returned", $"released={(alfaReleased is not null)} returned={(alfaReturned is not null)} tokenCancelledAtRelease={(alfaReleased is not null && GateBool(alfaReleased, "tokenCancelledAtRelease"))} isCurrentAtRelease={(alfaReleased is not null && GateBool(alfaReleased, "isCurrentAtRelease"))}");
        var afterStable = WaitBetaStable5(hwnd5, proc5, 60);
        var obsAfter = ObserveHome5(hwnd5);
        var heartBtnAfter = AllById5(RootOf5(hwnd5), "HeroFavoriteButton").Where(IsVisible5).Count();
        var capAfter = CaptureShot5(hwnd5, "profile-05-after-alfa-release.png");
        afterBmp = capAfter.Bmp;
        var diffBetaAfter = ImgDiff5(betaBmp, afterBmp);
        var dbAfter = ReadDb5(fx5.BetaProfileId);
        var alfaStaleOk = alfaReleased is not null && alfaReturned is not null
            && GateBool(alfaReleased, "tokenCancelledAtRelease") && !GateBool(alfaReleased, "isCurrentAtRelease")
            && afterStable.Ok && obsAfter.Hero == fx5.TargetTitle && obsAfter.AlphaCards == 0 && !obsAfter.Loading
            && heartBtnAfter == 1 && dbAfter.Ok && dbAfter.AlfaTotal == 1 && dbAfter.AlfaTarget == 1
            && dbAfter.BetaTotal == 0 && dbAfter.BetaTarget == 0 && capAfter.Shot is not null
            && (diffBetaAfter is null || diffBetaAfter.Value < 25);
        Timeline("after-alfa-release", $"stableOk={afterStable.Ok} {afterStable.Detail} diffVsBetaComplete={(diffBetaAfter?.ToString("F2") ?? "n/a")} heartVisibleCount={heartBtnAfter}");
        P5Checkpoint("PROFILE-05-AFTER-ALFA", alfaStaleOk ? "PASS" : "FAIL", proc5, hwnd5, fx5.BetaProfileId, dbAfter.Active,
            "OFF", obsAfter.AlphaCards == 0 ? "OFF" : "ON/UNKNOWN",
            $"UI {obsAfter.Detail}; stable=({afterStable.Detail}); heartVisibleCount={heartBtnAfter}; diffVsBetaComplete={(diffBetaAfter?.ToString("F2") ?? "n/a")} (stale Alfa returned; coordinator rejection inferred from isCurrent=false + unchanged Beta UI/SQLite; no coordinator callback directly observed)", dbAfter.Log, capAfter.Shot,
            $"alfaOp={alfaOp} profileId=1 version={alfaVer} generation={alfaGen}; allAlfaOps=[{string.Join(",", alfaOps)}]");
        if (!alfaStaleOk) return false;

        result.StdOutTail = string.Join("\n", out5.TakeLast(30));
        result.StdErrTail = string.Join("\n", err5.TakeLast(30));
        try { SqliteConnection.ClearAllPools(); } catch { }
        result.ErrosLogTail = ReadTail(Path.Combine(stagedDataDir, "erros.log"), 50);
        result.DataDirListing = ListStageDataFiles(Path.GetDirectoryName(stagedDbPath) ?? stagedDataDir);
        // Copy gate events into evidence root for preservation alongside run-result.
        try { File.Copy(Path.Combine(gateDir, "events.jsonl"), Path.Combine(evidenceDir, "events.jsonl"), overwrite: true); } catch { }
        Timeline("profile-05-complete", "all checkpoints passed before shutdown");
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"profile-05 failed: {ex}");
        Timeline("profile-05-exception", ex.Message);
        try { result.StdOutTail = string.Join("\n", out5.TakeLast(30)); } catch { }
        try { result.StdErrTail = string.Join("\n", err5.TakeLast(30)); } catch { }
        return false;
    }
    finally
    {
        try { File.Copy(Path.Combine(gateDir, "events.jsonl"), Path.Combine(evidenceDir, "events.jsonl"), overwrite: true); } catch { }
        if (proc5 is not null && hwnd5 != IntPtr.Zero)
        {
            try { ShutdownP05(proc5, hwnd5); } catch { }
        }
        try { betaBmp?.Dispose(); } catch { }
        try { afterBmp?.Dispose(); } catch { }
    }
}

// ---- Step 11B.7C: SHUTDOWN-01 deterministic pending-Home shutdown on the real MainWindow ----
// Self-contained like profile-05, but only exercises the initial Alfa Home load: start it,
// hold it at the opt-in gate in shutdown mode (OWNTV_HOME_LOAD_GATE_SHUTDOWN=1 on this child
// only), confirm it is genuinely pending, send WM_CLOSE without ever publishing a gate
// release, then classify from gate events + process outcome. Cleanup/task-return events are
// reported exactly as observed; process exit is never treated as proof of async completion.
async Task<bool> RunShutdown01ScenarioAsync(string stagedAppDir, string stagedDataDir, string stagedDbPath)
{
    var gateDir = Path.Combine(evidenceDir, "gate-shutdown-01");
    Directory.CreateDirectory(gateDir);
    foreach (var stale in Directory.GetFiles(gateDir, "*")) { try { File.Delete(stale); } catch { } }

    var timelinePathS01 = Path.Combine(evidenceDir, "shutdown-01-timeline.jsonl");
    void TimelineS01(string label, string detail)
    {
        var line = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["label"] = label,
            ["detail"] = detail,
        });
        try { File.AppendAllText(timelinePathS01, line + "\n", Encoding.UTF8); } catch { }
        Console.WriteLine($"[timeline] {label} - {detail}");
    }
    void LogDbS01(string entry) { lock (result.Notes) { result.DbQueryLog = (result.DbQueryLog ?? "") + $"{DateTimeOffset.UtcNow:HH:mm:ss} {entry}\n"; } }

    static AutomationElement? RootOfS01(IntPtr h)
    {
        try { return AutomationElement.FromHandle(h); } catch { return null; }
    }
    static AutomationElement? FindByIdS01(AutomationElement? scope, string id)
    {
        if (scope is null) return null;
        try { return scope.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)); }
        catch { return null; }
    }
    static bool IsVisibleS01(AutomationElement el)
    {
        try
        {
            var r = el.Current.BoundingRectangle;
            return !el.Current.IsOffscreen && r.Width > 2 && r.Height > 2;
        }
        catch { return false; }
    }

    List<Dictionary<string, object?>> ReadGateEventsS01()
    {
        var events = new List<Dictionary<string, object?>>();
        var path = Path.Combine(gateDir, "events.jsonl");
        if (!File.Exists(path)) return events;
        string[] lines;
        try { lines = File.ReadAllLines(path); } catch { return events; }
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var dict = new Dictionary<string, object?>();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Number => prop.Value.TryGetInt64(out var n) ? (object)n : prop.Value.GetDouble(),
                        JsonValueKind.String => prop.Value.GetString(),
                        _ => prop.Value.ToString(),
                    };
                }
                events.Add(dict);
            }
            catch { }
        }
        return events;
    }

    Dictionary<string, object?>? FindGateEventS01(string eventName, string? operationId = null)
    {
        foreach (var e in ReadGateEventsS01())
        {
            if (e.TryGetValue("event", out var ev) && string.Equals(ev?.ToString(), eventName, StringComparison.Ordinal))
            {
                if (operationId is not null && !(e.TryGetValue("operationId", out var oid) && string.Equals(oid?.ToString(), operationId, StringComparison.Ordinal))) continue;
                return e;
            }
        }
        return null;
    }

    async Task<Dictionary<string, object?>?> WaitGateEventS01(Process proc, string eventName, string? operationId, int timeoutSeconds, string label)
    {
        var dl = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < dl)
        {
            var found = FindGateEventS01(eventName, operationId);
            if (found is not null) return found;
            if (proc.HasExited) return null;
            await Task.Delay(200);
        }
        TimelineS01("gate-event-timeout", $"{label} event={eventName} op={operationId}");
        return null;
    }

    static string GateStrS01(Dictionary<string, object?> e, string key) =>
        e.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";
    static long GateLongS01(Dictionary<string, object?> e, string key) =>
        e.TryGetValue(key, out var v) && v is long n ? n : -1;
    static bool GateBoolS01(Dictionary<string, object?> e, string key) =>
        e.TryGetValue(key, out var v) && v is bool b && b;

    (bool Ok, long Active, int AlfaTotal, int AlfaTarget, int BetaTotal, int BetaTarget, string Log) ReadDbS01(ProfileIsolationFixture fx)
    {
        var activeQ = QueryActiveProfileId(stagedDbPath);
        var qa = QueryProfileCounts(stagedDbPath, fx.AlfaProfileId, fx);
        var qb = QueryProfileCounts(stagedDbPath, fx.BetaProfileId, fx);
        var ok = activeQ.Ok && qa.Ok && qb.Ok;
        var log = $"active={activeQ.Value}({activeQ.Log}) alfa(total={qa.Total},target={qa.Target}) beta(total={qb.Total},target={qb.Target})";
        LogDbS01("read-db-s01: " + log);
        return (ok, activeQ.Value, qa.Total, qa.Target, qb.Total, qb.Target, log);
    }

    void S01Checkpoint(string id, string status, Process? proc, IntPtr h, string uiObs, string dbResult, (string Path, string Sha)? shot, string opDesc)
    {
        int? checkpointPid;
        try { checkpointPid = proc?.Id; } catch { checkpointPid = result.ProcessId; }
        result.Checkpoints.Add(new Checkpoint
        {
            Id = id, TimestampUtc = DateTimeOffset.UtcNow, ProcessId = checkpointPid,
            WindowHandle = $"0x{h.ToInt64():X}", ProfileId = result.FixtureProfileId,
            HeroIdentity = $"{result.FixtureTargetTitle} ({result.FixtureTargetRemoteId})",
            FavoriteExpected = "unchanged", FavoriteObserved = "see SqliteResult",
            SqliteResult = dbResult, ActiveProfileExpected = result.FixtureProfileId,
            UiObservation = $"{opDesc} {uiObs}", ScreenshotPath = shot?.Path, ScreenshotSha256 = shot?.Sha, Status = status,
        });
        Console.WriteLine($"[{status}] {id} {opDesc} ui=[{uiObs}] db=[{dbResult}] shot={shot?.Path}");
        if (status == "PASS") Check(id, true, $"{id} {opDesc}");
        else if (status == "FAIL") Check(id, false, $"{id} {opDesc} ui=[{uiObs}] db=[{dbResult}]");
    }

    (Process Proc, IntPtr Hwnd, ConcurrentQueue<string> Out, ConcurrentQueue<string> Err) LaunchS01()
    {
        var psi = new ProcessStartInfo(Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe"))
        {
            Arguments = "--adaptive-shell-integration", WorkingDirectory = stagedAppDir,
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = false,
        };
        // Only this child process receives the gate in shutdown mode.
        psi.Environment["OWNTV_HOME_LOAD_GATE_DIR"] = gateDir;
        psi.Environment["OWNTV_HOME_LOAD_GATE_SHUTDOWN"] = "1";
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start staged app (shutdown-01).");
        process = proc;
        launchedProcesses.Add(proc);
        proc.EnableRaisingEvents = true;
        var so = new ConcurrentQueue<string>();
        var se = new ConcurrentQueue<string>();
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardOutput.ReadLineAsync()) is not null) so.Enqueue(l); });
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardError.ReadLineAsync()) is not null) se.Enqueue(l); });
        var h = IntPtr.Zero;
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            proc.Refresh();
            if (proc.HasExited) break;
            h = proc.MainWindowHandle;
            if (h != IntPtr.Zero && Native.IsWindowVisible(h)
                && Native.TryGetWindowRect(h, out var wr) && wr.Width > 100
                && Native.GetClassName(h).StartsWith("HwndWrapper[OwnTV.Desktop.App", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Native.GetWindowText(h), "OwnTV", StringComparison.Ordinal)) break;
            Thread.Sleep(100);
        }
        var ready = h != IntPtr.Zero && !proc.HasExited && Native.IsWindow(h) && Native.IsWindowVisible(h);
        Check("shutdown-01-launch-mainwindow-hwnd-valid", ready, $"hwnd=0x{h.ToInt64():X} pid={proc.Id} gateDir={gateDir} shutdownMode=1");
        if (!ready) throw new InvalidOperationException("shutdown-01: MainWindow not visible");
        result.ProcessId = proc.Id;
        result.WindowHandle = $"0x{h.ToInt64():X}";
        result.WindowTitle = Native.GetWindowText(h);
        result.WindowClass = Native.GetClassName(h);
        Native.BringToForeground(h);
        TimelineS01("app-launched", $"pid={proc.Id} gateDir={gateDir} shutdownMode=1");
        return (proc, h, so, se);
    }

    // ---- Fixture (same seeded two-profile fixture mechanism as profile-05) ----
    var fxS01 = await SeedProfileIsolationFixtureAsync(stagedDbPath);
    result.FixtureProfileId = fxS01.AlfaProfileId;
    result.FixtureSourceId = fxS01.SourceId;
    result.FixtureMovieId = fxS01.TargetMovieId;
    result.FixtureTargetTitle = fxS01.TargetTitle;
    result.FixtureTargetRemoteId = fxS01.TargetRemoteId;
    var fixtureOkS01 = VerifyProfileIsolationFixture(stagedDbPath, fxS01, out var fixtureDetailS01);
    LogDbS01("fixture: " + fixtureDetailS01);
    Check("shutdown-01-fixture-seeded-and-verified", fixtureOkS01, fixtureDetailS01);
    if (!fixtureOkS01)
    {
        TimelineS01("fixture-failed", fixtureDetailS01);
        return false;
    }
    var dbBefore = ReadDbS01(fxS01);

    Process? procS01 = null;
    IntPtr hwndS01 = IntPtr.Zero;
    ConcurrentQueue<string> outS01 = new();
    ConcurrentQueue<string> errS01 = new();
    var forcedTermination = false;
    try
    {
        (procS01, hwndS01, outS01, errS01) = LaunchS01();

        // ---- Genuinely started + pending at the gate (shutdown mode) ----
        var startedEv = await WaitGateEventS01(procS01, "started", null, 60, "s01-started");
        var reachedEv = await WaitGateEventS01(procS01, "reached", null, 60, "s01-reached");
        if (startedEv is null || reachedEv is null)
        {
            var dbF = ReadDbS01(fxS01);
            S01Checkpoint("SHUTDOWN-01-PENDING", "FAIL", procS01, hwndS01,
                "Home operation never reached the shutdown-mode gate (gate inactive or load finished first)",
                dbF.Log, null, "op=none");
            return false;
        }
        var opS01 = GateStrS01(reachedEv, "operationId");
        var genS01 = GateLongS01(reachedEv, "generation");
        var verS01 = GateLongS01(reachedEv, "profileVersion");
        var releasePathS01 = Path.Combine(gateDir, $"release-{opS01}.go");
        var preCloseEvents = ReadGateEventsS01().Where(e => string.Equals(GateStrS01(e, "operationId"), opS01, StringComparison.Ordinal)).ToList();
        var preCloseHasReturned = preCloseEvents.Any(e => GateStrS01(e, "event") == "returned");
        var preCloseHasCancelled = preCloseEvents.Any(e => GateStrS01(e, "event") == "cancelled");
        var preCloseHasReleased = preCloseEvents.Any(e => GateStrS01(e, "event") == "released");
        var responsiveS01 = false;
        string responsiveDetailS01 = "UIA unavailable";
        try
        {
            var hostEl = FindByIdS01(RootOfS01(hwndS01), "AdaptiveShellHost");
            responsiveS01 = hostEl is not null && IsVisibleS01(hostEl) && !procS01.HasExited;
            responsiveDetailS01 = hostEl is null ? "AdaptiveShellHost not found" : $"visible={responsiveS01} offscreen={hostEl.Current.IsOffscreen}";
        }
        catch (Exception rex) { responsiveDetailS01 = "UIA probe failed: " + rex.Message; }
        TimelineS01("s01-pending", $"op={opS01} gen={genS01} version={verS01} profileId={GateLongS01(reachedEv, "profileId")} kidsOnly={GateBoolS01(reachedEv, "kidsOnly")} tokenCancelledAtReach={GateBoolS01(reachedEv, "tokenCancelledAtReach")} isCurrentAtReach={GateBoolS01(reachedEv, "isCurrentAtReach")} responsive={responsiveS01} ({responsiveDetailS01})");
        var pendingOk = opS01.Length > 0 && GateLongS01(reachedEv, "profileId") == fxS01.AlfaProfileId
            && !File.Exists(releasePathS01) && !preCloseHasReturned && !preCloseHasCancelled && !preCloseHasReleased
            && responsiveS01 && !procS01.HasExited;

        (string Path, string Sha)? pendingShot = null;
        try
        {
            if (Native.TryGetClientRect(hwndS01, out var crS01) && crS01.Width > 0 && crS01.Height > 0
                && Native.ClientToScreen(hwndS01, 0, 0, out var originS01))
            {
                var shotPath = Path.Combine(evidenceDir, "shutdown-01-pending.png");
                using var bmpS01 = new Bitmap(crS01.Width, crS01.Height);
                using (var g = Graphics.FromImage(bmpS01)) { g.CopyFromScreen(originS01.X, originS01.Y, 0, 0, new Size(crS01.Width, crS01.Height)); }
                bmpS01.Save(shotPath, System.Drawing.Imaging.ImageFormat.Png);
                var shaS01 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(shotPath))).ToLowerInvariant();
                pendingShot = (shotPath, shaS01);
            }
        }
        catch (Exception sex) { TimelineS01("s01-pending-screenshot-failed", sex.Message); }
        var dbPending = ReadDbS01(fxS01);
        S01Checkpoint("SHUTDOWN-01-PENDING", pendingOk && dbPending.Ok ? "PASS" : "FAIL", procS01, hwndS01,
            $"responsive={responsiveS01} ({responsiveDetailS01}); op held at gate, no release/returned/cancelled before close",
            dbPending.Log, pendingShot, $"op={opS01} generation={genS01} version={verS01}");
        if (!pendingOk) return false;

        // ---- WM_CLOSE while pending. No release file is ever published. ----
        var closeRequestedAt = DateTimeOffset.UtcNow;
        TimelineS01("wm-close-posted", $"op={opS01} at={closeRequestedAt:o}");
        Native.PostMessage(hwndS01, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);

        DateTimeOffset? cancelledSeenAt = null;
        var exitDeadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < exitDeadline)
        {
            if (cancelledSeenAt is null && FindGateEventS01("cancelled", opS01) is not null)
            {
                cancelledSeenAt = DateTimeOffset.UtcNow;
                TimelineS01("cancelled-observed", $"op={opS01} afterCloseMs={(cancelledSeenAt.Value - closeRequestedAt).TotalMilliseconds:F0}");
            }
            if (procS01.HasExited) break;
            Thread.Sleep(100);
        }
        procS01.Refresh();
        if (!procS01.HasExited)
        {
            forcedTermination = true;
            TimelineS01("graceful-timeout", $"op={opS01} no exit within 30s of WM_CLOSE; attempting CloseMainWindow");
            _ = procS01.CloseMainWindow();
            if (!procS01.WaitForExit(10000) && !procS01.HasExited)
            {
                TimelineS01("forced-kill", $"op={opS01} CloseMainWindow also failed; killing child pid={procS01.Id}");
                procS01.Kill(entireProcessTree: false);
                _ = procS01.WaitForExit(10000);
            }
        }
        procS01.Refresh();
        var exitCodeS01 = procS01.HasExited ? procS01.ExitCode : -1;
        var hwndGoneS01 = hwndS01 == IntPtr.Zero || !Native.IsWindow(hwndS01);
        TimelineS01("process-exited", $"op={opS01} exitCode={exitCodeS01} hwndGone={hwndGoneS01} forcedTermination={forcedTermination}");

        // Final event read after termination (process exit itself proves nothing about tasks).
        var cancelledEv = FindGateEventS01("cancelled", opS01);
        var releasedEv = FindGateEventS01("released", opS01);
        var returnedEv = FindGateEventS01("returned", opS01);
        var cleanupEv = FindGateEventS01("cleanup-completed");
        var cancellationObserved = cancelledEv is not null;
        var taskReturned = returnedEv is not null;
        var cleanupObserved = cleanupEv is not null;
        var classification =
            exitCodeS01 != 0 ? "E-unexpected-exit-code"
            : forcedTermination ? "D-timeout-forced-termination"
            : cancellationObserved && taskReturned ? "A-graceful-cancelled-and-returned"
            : cancellationObserved ? "B-graceful-cancelled-return-not-observed"
            : "C-graceful-exit-without-cancellation-observation";
        TimelineS01("classification", $"{classification} cancelled={cancellationObserved} released={(releasedEv is not null)} returned={taskReturned} cleanupCompleted={cleanupObserved} cleanupStatus={(cleanupEv is not null ? GateStrS01(cleanupEv, "taskStatus") : "n/a")}");

        result.StdOutTail = string.Join("\n", outS01.TakeLast(30));
        result.StdErrTail = string.Join("\n", errS01.TakeLast(30));
        try { SqliteConnection.ClearAllPools(); } catch { }
        result.ErrosLogTail = ReadTail(Path.Combine(stagedDataDir, "erros.log"), 50);
        result.DataDirListing = ListStageDataFiles(Path.GetDirectoryName(stagedDbPath) ?? stagedDataDir);
        result.ProcessExitCode = exitCodeS01;
        var logTailAll = ((result.StdOutTail ?? "") + "\n" + (result.StdErrTail ?? "") + "\n" + (result.ErrosLogTail ?? ""));
        var errorLogFlag = logTailAll.IndexOf("não tratada", StringComparison.OrdinalIgnoreCase) >= 0
            || logTailAll.IndexOf("unhandled", StringComparison.OrdinalIgnoreCase) >= 0
            || logTailAll.IndexOf("ObjectDisposedException", StringComparison.OrdinalIgnoreCase) >= 0;

        var orphanS01 = false;
        try
        {
            var survivors = Process.GetProcessesByName("OwnTV.Desktop.App");
            orphanS01 = survivors.Any(p => p.Id == procS01.Id && !p.HasExited);
            foreach (var s in survivors) s.Dispose();
        }
        catch { }

        Check("shutdown-01-cancellation-observed", cancellationObserved,
            $"classification={classification} cancelled={(cancelledEv is not null ? GateStrS01(cancelledEv, "timestampUtc") : "absent")} isCurrentAtCancellation={(cancelledEv is not null && GateBoolS01(cancelledEv, "isCurrentAtCancellation"))}");
        Check("shutdown-01-graceful-exit", !forcedTermination && procS01.HasExited && exitCodeS01 == 0,
            $"classification={classification} exitCode={exitCodeS01} hwndGone={hwndGoneS01} forcedTermination={forcedTermination}");
        Check("shutdown-01-no-error-dialog", !errorLogFlag && !forcedTermination,
            $"errorLogFlag={errorLogFlag} (modal error dialog would block graceful exit; tails scanned for unhandled/ObjectDisposed)");
        Check("shutdown-01-no-orphan", !orphanS01 && procS01.HasExited, $"orphan={orphanS01} pid={procS01.Id}");

        var dbAfterS01 = ReadDbS01(fxS01);
        var sqliteOk = dbAfterS01.Ok && dbAfterS01.Active == dbBefore.Active
            && dbAfterS01.AlfaTotal == dbBefore.AlfaTotal && dbAfterS01.AlfaTarget == dbBefore.AlfaTarget
            && dbAfterS01.BetaTotal == dbBefore.BetaTotal && dbAfterS01.BetaTarget == dbBefore.BetaTarget;
        Check("shutdown-01-sqlite-consistent", sqliteOk,
            $"before=[{dbBefore.Log}] after=[{dbAfterS01.Log}] unchangedReadOnlyState={sqliteOk} (unchanged SQLite is not proof of task completion)");

        var resultOk = cancellationObserved && !forcedTermination && exitCodeS01 == 0 && !errorLogFlag && sqliteOk && !orphanS01;
        S01Checkpoint("SHUTDOWN-01-CLOSE", cancellationObserved ? "PASS" : "FAIL", procS01, hwndS01,
            $"WM_CLOSE posted at {closeRequestedAt:o}; cancelledObserved={cancellationObserved} at={(cancelledSeenAt?.ToString("o") ?? "absent")}",
            dbPending.Log, null, $"op={opS01} closeRequestedAt={closeRequestedAt:o}");
        S01Checkpoint("SHUTDOWN-01-RESULT", resultOk ? "PASS" : "FAIL", procS01, hwndS01,
            $"classification={classification} returned={taskReturned} cleanupCompleted={cleanupObserved} exitCode={exitCodeS01} hwndGone={hwndGoneS01} errorLogFlag={errorLogFlag} orphan={orphanS01}",
            dbAfterS01.Log, null, $"op={opS01} generation={genS01} version={verS01} forcedTermination={forcedTermination}");
        result.Notes.Add($"shutdown-01 classification={classification} cancelled={cancellationObserved} returned={taskReturned} cleanupCompleted={cleanupObserved} exitCode={exitCodeS01} forcedTermination={forcedTermination} errorLogFlag={errorLogFlag}");
        try { File.Copy(Path.Combine(gateDir, "events.jsonl"), Path.Combine(evidenceDir, "shutdown-01-events.jsonl"), overwrite: true); } catch { }
        TimelineS01("shutdown-01-complete", classification);
        return resultOk;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"shutdown-01 failed: {ex}");
        TimelineS01("shutdown-01-exception", ex.Message);
        try { result.StdOutTail = string.Join("\n", outS01.TakeLast(30)); } catch { }
        try { result.StdErrTail = string.Join("\n", errS01.TakeLast(30)); } catch { }
        return false;
    }
    finally
    {
        try { File.Copy(Path.Combine(gateDir, "events.jsonl"), Path.Combine(evidenceDir, "shutdown-01-events.jsonl"), overwrite: true); } catch { }
        if (procS01 is not null && !procS01.HasExited)
        {
            try
            {
                forcedTermination = true;
                _ = procS01.CloseMainWindow();
                if (!procS01.WaitForExit(10000) && !procS01.HasExited)
                {
                    procS01.Kill(entireProcessTree: false);
                    _ = procS01.WaitForExit(10000);
                }
            }
            catch { }
        }
    }
}

// ---- Step 11B.7E: SHUTDOWN-04 deterministic pending-switch shutdown on the real MainWindow ----
// Self-contained like shutdown-01/profile-05: seed Alfa(active)/Beta, launch the real app with ONLY
// the profile-switch gate enabled (post-persist point), switch Alfa->Beta through the production
// Settings UI, hold SwitchAsync after the SQLite commit but before ProfileManager.Changed, then
// WM_CLOSE without ever publishing the release file. Afterwards a mandatory recovery launch (both
// gates disabled, same database, no reseed) verifies Beta is recovered as the active profile.
// Process exit is never treated as proof of switch/handler completion.
async Task<bool> RunShutdown04ScenarioAsync(string stagedAppDir, string stagedDataDir, string stagedDbPath)
{
    var gateDir = Path.Combine(evidenceDir, "gate-shutdown-04");
    Directory.CreateDirectory(gateDir);
    foreach (var stale in Directory.GetFiles(gateDir, "*")) { try { File.Delete(stale); } catch { } }

    var timelinePathS04 = Path.Combine(evidenceDir, "shutdown-04-timeline.jsonl");
    void TimelineS04(string label, string detail)
    {
        var line = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["label"] = label,
            ["detail"] = detail,
        });
        try { File.AppendAllText(timelinePathS04, line + "\n", Encoding.UTF8); } catch { }
        Console.WriteLine($"[timeline] {label} - {detail}");
    }
    void LogDbS04(string entry) { lock (result.Notes) { result.DbQueryLog = (result.DbQueryLog ?? "") + $"{DateTimeOffset.UtcNow:HH:mm:ss} {entry}\n"; } }

    ProfileIsolationFixture fxS04 = null!;
    var titlesS04 = new List<string>();

    static AutomationElement? RootOfS04(IntPtr h)
    {
        try { return AutomationElement.FromHandle(h); } catch { return null; }
    }
    static AutomationElement? FindByIdS04(AutomationElement? scope, string id)
    {
        if (scope is null) return null;
        try { return scope.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)); }
        catch { return null; }
    }
    static List<AutomationElement> AllByIdS04(AutomationElement? scope, string id)
    {
        var list = new List<AutomationElement>();
        if (scope is null) return list;
        try
        {
            var found = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
            foreach (AutomationElement el in found) list.Add(el);
        }
        catch { }
        return list;
    }
    static bool IsVisibleS04(AutomationElement el)
    {
        try
        {
            var r = el.Current.BoundingRectangle;
            return !el.Current.IsOffscreen && r.Width > 2 && r.Height > 2;
        }
        catch { return false; }
    }
    static List<string> TextsOfS04(AutomationElement? scope)
    {
        var names = new List<string>();
        if (scope is null) return names;
        try
        {
            var texts = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in texts)
            {
                try { if (!string.IsNullOrWhiteSpace(t.Current.Name)) names.Add(t.Current.Name); } catch { }
            }
        }
        catch { }
        return names;
    }
    static void RealClickS04(AutomationElement el)
    {
        var r = el.Current.BoundingRectangle;
        var cx = (int)(r.X + r.Width / 2);
        var cy = (int)(r.Y + r.Height / 2);
        Native.SetCursorPos(cx, cy);
        Thread.Sleep(60);
        Native.mouse_event(0x0002, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
        Thread.Sleep(90);
        Native.mouse_event(0x0004, 0, 0, UIntPtr.Zero, UIntPtr.Zero);
    }

    (string? Hero, int AlphaCards, bool Loading, string Detail) ObserveHomeS04(IntPtr h)
    {
        var root = RootOfS04(h);
        if (root is null) return (null, -1, true, "UIA root unavailable");
        var titleEls = new List<(string Name, int Top, int Cx, int Cy)>();
        try
        {
            var allTextsEl = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in allTextsEl)
            {
                try
                {
                    var name = t.Current.Name;
                    if (!titlesS04.Contains(name)) continue;
                    var tr = t.Current.BoundingRectangle;
                    titleEls.Add((name, (int)Math.Round(tr.Top), (int)Math.Round(tr.X + tr.Width / 2), (int)Math.Round(tr.Y + tr.Height / 2)));
                }
                catch { }
            }
        }
        catch { }
        var namesOnly = titleEls.Select(e => e.Name).ToList();
        var alphaOccurrences = namesOnly.Count(t => t == fxS04.TargetTitle);
        string? hero = null;
        var heroGrid = FindByIdS04(root, "HeroGrid");
        if (heroGrid is not null)
        {
            try
            {
                var gr = heroGrid.Current.BoundingRectangle;
                var cands = titleEls.Where(e => e.Cx >= gr.Left && e.Cx <= gr.Right && e.Cy >= gr.Top && e.Cy <= gr.Bottom).Select(e => e.Name).ToList();
                var distinct = cands.Distinct().ToList();
                if (distinct.Count == 1) hero = distinct[0];
            }
            catch { }
        }
        if (hero is null && titleEls.Count > 0)
        {
            var minTop = titleEls.Min(e => e.Top);
            var topCluster = titleEls.Where(e => Math.Abs(e.Top - minTop) <= 4).Select(e => e.Name).Distinct().ToList();
            if (topCluster.Count == 1) hero = topCluster[0];
        }
        var alphaCards = alphaOccurrences - (hero == fxS04.TargetTitle ? 1 : 0);
        var loading = namesOnly.Any(t => t.Contains("Loading trending") || t.Contains("Loading your rows"));
        return (hero, alphaCards, loading, $"hero='{hero}' alphaFavoriteCards={alphaCards} alphaTextOccurrences={alphaOccurrences} loading={loading}");
    }

    (bool Ok, string Detail) WaitBetaHomeStableS04(IntPtr h, Process proc, int timeoutSeconds)
    {
        var dl = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var stable = 0;
        var lastCards = int.MinValue;
        string? lastHero = null;
        var detail = "no observation";
        while (DateTime.UtcNow < dl)
        {
            if (proc.HasExited) break;
            var obs = ObserveHomeS04(h);
            var heart = AllByIdS04(RootOfS04(h), "HeroFavoriteButton").Count(IsVisibleS04);
            detail = obs.Detail + $" heartVisibleCount={heart}";
            var stateOk = obs.Hero == fxS04.TargetTitle && !obs.Loading && obs.AlphaCards == 0 && heart == 1;
            if (stateOk && stable >= 1 && obs.AlphaCards == lastCards && obs.Hero == lastHero)
            {
                return (true, detail + " stableTwoConsecutive=true");
            }
            stable = stateOk ? 1 : 0;
            lastCards = obs.AlphaCards;
            lastHero = obs.Hero;
            Thread.Sleep(400);
        }
        return (false, detail + " stableTwoConsecutive=false expectBetaOff=true");
    }

    List<Dictionary<string, object?>> ReadGateEventsS04()
    {
        var events = new List<Dictionary<string, object?>>();
        var path = Path.Combine(gateDir, "events.jsonl");
        if (!File.Exists(path)) return events;
        string[] lines;
        try { lines = File.ReadAllLines(path); } catch { return events; }
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var dict = new Dictionary<string, object?>();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Number => prop.Value.TryGetInt64(out var n) ? (object)n : prop.Value.GetDouble(),
                        JsonValueKind.String => prop.Value.GetString(),
                        _ => prop.Value.ToString(),
                    };
                }
                events.Add(dict);
            }
            catch { }
        }
        return events;
    }

    Dictionary<string, object?>? FindGateEventS04(string eventName, long? targetProfileId = null, string? operationId = null)
    {
        foreach (var e in ReadGateEventsS04())
        {
            if (e.TryGetValue("event", out var ev) && string.Equals(ev?.ToString(), eventName, StringComparison.Ordinal))
            {
                if (targetProfileId is not null && !(e.TryGetValue("targetProfileId", out var pid) && pid is long p && p == targetProfileId.Value)) continue;
                if (operationId is not null && !(e.TryGetValue("operationId", out var oid) && string.Equals(oid?.ToString(), operationId, StringComparison.Ordinal))) continue;
                return e;
            }
        }
        return null;
    }

    async Task<Dictionary<string, object?>?> WaitGateEventS04Async(Process proc, string eventName, long? targetProfileId, string? operationId, int timeoutSeconds, string label)
    {
        var dl = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < dl)
        {
            var found = FindGateEventS04(eventName, targetProfileId, operationId);
            if (found is not null) return found;
            if (proc.HasExited) return null;
            await Task.Delay(200);
        }
        TimelineS04("gate-event-timeout", $"{label} event={eventName} target={targetProfileId} op={operationId}");
        return null;
    }

    static string GateStrS04(Dictionary<string, object?> e, string key) =>
        e.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";
    static long GateLongS04(Dictionary<string, object?> e, string key) =>
        e.TryGetValue(key, out var v) && v is long n ? n : -1;

    (bool Ok, long Active, int AlfaTotal, int AlfaTarget, int BetaTotal, int BetaTarget, string Log) ReadDbS04()
    {
        var activeQ = QueryActiveProfileId(stagedDbPath);
        var qa = QueryProfileCounts(stagedDbPath, fxS04.AlfaProfileId, fxS04);
        var qb = QueryProfileCounts(stagedDbPath, fxS04.BetaProfileId, fxS04);
        var ok = activeQ.Ok && qa.Ok && qb.Ok;
        var log = $"active={activeQ.Value}({activeQ.Log}) alfa(total={qa.Total},target={qa.Target}) beta(total={qb.Total},target={qb.Target})";
        LogDbS04("read-db-s04: " + log);
        return (ok, activeQ.Value, qa.Total, qa.Target, qb.Total, qb.Target, log);
    }

    (string Path, string Sha)? CaptureShotS04(IntPtr h, string fileName)
    {
        try
        {
            Native.BringToForeground(h);
            Thread.Sleep(200);
            if (!Native.TryGetClientRect(h, out var cr) || cr.Width <= 0 || cr.Height <= 0
                || !Native.ClientToScreen(h, 0, 0, out var origin)) return null;
            var path = Path.Combine(evidenceDir, fileName);
            using var bmp = new Bitmap(cr.Width, cr.Height);
            using (var g = Graphics.FromImage(bmp)) { g.CopyFromScreen(origin.X, origin.Y, 0, 0, new Size(cr.Width, cr.Height)); }
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            return (path, sha);
        }
        catch (Exception sex) { TimelineS04("s04-screenshot-failed", sex.Message); return null; }
    }

    void S04Checkpoint(string id, string status, Process? proc, IntPtr h, long expActive, long? obsActive,
        string favExpected, string favObserved, string uiObs, string dbResult, (string Path, string Sha)? shot, string opDesc)
    {
        int? checkpointPid;
        try { checkpointPid = proc?.Id; } catch { checkpointPid = result.ProcessId; }
        result.Checkpoints.Add(new Checkpoint
        {
            Id = id, TimestampUtc = DateTimeOffset.UtcNow, ProcessId = checkpointPid,
            WindowHandle = $"0x{h.ToInt64():X}", ProfileId = obsActive, HeroIdentity = $"{fxS04.TargetTitle} ({fxS04.TargetRemoteId})",
            FavoriteExpected = favExpected, FavoriteObserved = favObserved, SqliteResult = dbResult,
            ActiveProfileExpected = expActive, ActiveProfileObserved = obsActive,
            UiObservation = $"{opDesc} {uiObs}", ScreenshotPath = shot?.Path, ScreenshotSha256 = shot?.Sha, Status = status,
        });
        Console.WriteLine($"[{status}] {id} {opDesc} fav({favExpected}->{favObserved}) db=[{dbResult}] ui=[{uiObs}] shot={shot?.Path}");
        if (status == "PASS") Check(id, true, $"{id} {opDesc}");
        else if (status == "FAIL") Check(id, false, $"{id} {opDesc} ui=[{uiObs}] db=[{dbResult}]");
    }

    AutomationElement? SettingsScopeOfS04(IntPtr h)
    {
        var root = RootOfS04(h);
        if (root is null) return null;
        var shellHost = FindByIdS04(root, "AdaptiveShellHost");
        return shellHost is not null && IsVisibleS04(shellHost) ? shellHost : root;
    }

    (bool Ok, AutomationElement? Scope, string Detail) TryOpenSettingsProfilesS04(IntPtr h, Process proc)
    {
        Native.BringToForeground(h);
        var profileTitleLabels = new[] { "Profiles", "Perfis" };
        var localProfilesLabels = new[] { "Local profiles", "Perfis locais" };
        var root = RootOfS04(h);
        var entryCandidates = new List<AutomationElement>();
        entryCandidates.AddRange(AllByIdS04(root, "ProfileButton").Where(IsVisibleS04));
        var host = FindByIdS04(root, "AdaptiveShellHost");
        if (host is not null) entryCandidates.AddRange(AllByIdS04(host, "MoreButton").Where(IsVisibleS04));
        if (entryCandidates.Count == 0)
        {
            return (false, null, "no visible profile entry button (ProfileButton or AdaptiveShellHost MoreButton)");
        }
        foreach (var candidate in entryCandidates)
        {
            try
            {
                if (candidate.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                {
                    ((InvokePattern)pattern).Invoke();
                }
                else
                {
                    RealClickS04(candidate);
                }
            }
            catch { continue; }
            var probeDl = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < probeDl && !proc.HasExited)
            {
                var scope = SettingsScopeOfS04(h);
                if (scope is not null)
                {
                    var texts = TextsOfS04(scope);
                    if (profileTitleLabels.Any(t => texts.Contains(t)) && localProfilesLabels.Any(t => texts.Contains(t))
                        && texts.Contains("Alfa") && texts.Contains("Beta"))
                    {
                        return (true, scope, "Settings Profiles visible with Alfa and Beta rows");
                    }
                }
                Thread.Sleep(250);
            }
        }
        return (false, null, $"Settings Profiles not visible after {entryCandidates.Count} entry candidate(s); rootTexts=[{string.Join(" | ", TextsOfS04(RootOfS04(h)).Take(12))}]");
    }

    bool BetaInUseAlignedS04(AutomationElement? scope)
    {
        if (scope is null) return false;
        var inUseLabels = new[] { "IN USE", "EM UTILIZAÇÃO" };
        try
        {
            AutomationElement? rowName = null;
            var tagCenterYs = new List<double>();
            var allTexts = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in allTexts)
            {
                try
                {
                    if (!IsVisibleS04(t)) continue;
                    if (string.Equals(t.Current.Name, "Beta", StringComparison.Ordinal)) rowName = t;
                    if (inUseLabels.Any(l => (t.Current.Name ?? "").Contains(l, StringComparison.OrdinalIgnoreCase)))
                    {
                        var tr = t.Current.BoundingRectangle;
                        tagCenterYs.Add(tr.Y + tr.Height / 2);
                    }
                }
                catch { }
            }
            if (rowName is not null && tagCenterYs.Count >= 1)
            {
                var nr = rowName.Current.BoundingRectangle;
                var rowCenterY = nr.Y + nr.Height / 2;
                return tagCenterYs.Any(y => Math.Abs(y - rowCenterY) <= Math.Max(24, nr.Height));
            }
        }
        catch { }
        return false;
    }

    (bool Ok, string Detail) ClickSwitchBetaS04(IntPtr h, Process proc)
    {
        var opened = TryOpenSettingsProfilesS04(h, proc);
        if (!opened.Ok || opened.Scope is null) return (false, "open settings: " + opened.Detail);
        var settingsScope = opened.Scope;
        var nameCands = new List<AutomationElement>();
        try
        {
            var allTexts = settingsScope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in allTexts)
            {
                try { if (string.Equals(t.Current.Name, "Beta", StringComparison.Ordinal) && IsVisibleS04(t)) nameCands.Add(t); } catch { }
            }
        }
        catch { }
        if (nameCands.Count != 1) return (false, $"target profile name 'Beta' visible text count={nameCands.Count} (expected exactly 1)");
        var nameRect = nameCands[0].Current.BoundingRectangle;
        var nameCenterY = nameRect.Y + nameRect.Height / 2;
        var editLabels = new[] { "Edit", "Editar" };
        var editCands = new List<AutomationElement>();
        try
        {
            var buttons = settingsScope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement b in buttons)
            {
                try
                {
                    if (!editLabels.Contains(b.Current.Name) || !IsVisibleS04(b)) continue;
                    var br = b.Current.BoundingRectangle;
                    var centerY = br.Y + br.Height / 2;
                    if (Math.Abs(centerY - nameCenterY) <= Math.Max(24, nameRect.Height) && br.X >= nameRect.X) editCands.Add(b);
                }
                catch { }
            }
        }
        catch { }
        if (editCands.Count != 1) return (false, $"aligned Edit/Editar candidate count={editCands.Count} for 'Beta' (expected exactly 1)");
        RealClickS04(editCands[0]);
        AutomationElement? switchBtn = null;
        var switchLabels = new[] { "Switch to this profile", "Trocar para este perfil" };
        var dl2 = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < dl2 && !proc.HasExited)
        {
            var scopeNow = SettingsScopeOfS04(h);
            var cands = new List<AutomationElement>();
            if (scopeNow is not null)
            {
                try
                {
                    var buttons = scopeNow.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                    foreach (AutomationElement b in buttons)
                    {
                        try { if (switchLabels.Contains(b.Current.Name)) cands.Add(b); } catch { }
                    }
                }
                catch { }
            }
            var visibleSwitch = cands.Where(IsVisibleS04).ToList();
            if (visibleSwitch.Count == 1) { switchBtn = visibleSwitch[0]; break; }
            if (cands.Count == 1 && visibleSwitch.Count == 0)
            {
                try
                {
                    if (cands[0].TryGetCurrentPattern(ScrollItemPattern.Pattern, out var sp)) ((ScrollItemPattern)sp).ScrollIntoView();
                }
                catch { }
            }
            Thread.Sleep(300);
        }
        if (switchBtn is null) return (false, "unique visible Switch button not found after Edit click");
        var clickAt = DateTimeOffset.UtcNow;
        TimelineS04("switch-click-issued", $"targetProfileId={fxS04.BetaProfileId} at={clickAt:o} pid={proc.Id}");
        RealClickS04(switchBtn);
        // Stop here: the switch is held at the post-commit gate; do NOT wait for the IN USE tag.
        return (true, $"real Switch button clicked for Beta at {clickAt:o}; pending confirmation via gate events");
    }

    (bool Exited, bool Forced, int ExitCode) WaitGracefulExitS04(Process proc, IntPtr h, string tag)
    {
        var forced = false;
        var dl = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < dl)
        {
            proc.Refresh();
            if (proc.HasExited) break;
            Thread.Sleep(100);
        }
        proc.Refresh();
        if (!proc.HasExited)
        {
            forced = true;
            TimelineS04("graceful-timeout", $"{tag} pid={proc.Id} no exit within 30s of WM_CLOSE; attempting CloseMainWindow");
            _ = proc.CloseMainWindow();
            if (!proc.WaitForExit(10000) && !proc.HasExited)
            {
                TimelineS04("forced-kill", $"{tag} pid={proc.Id} CloseMainWindow also failed; killing child");
                proc.Kill(entireProcessTree: false);
                _ = proc.WaitForExit(10000);
            }
        }
        proc.Refresh();
        var code = proc.HasExited ? proc.ExitCode : -1;
        var gone = h == IntPtr.Zero || !Native.IsWindow(h);
        TimelineS04("process-exited", $"{tag} pid={proc.Id} exitCode={code} hwndGone={gone} forcedTermination={forced}");
        return (proc.HasExited, forced, code);
    }

    static bool HasOrphanS04(Process proc)
    {
        try
        {
            var survivors = Process.GetProcessesByName("OwnTV.Desktop.App");
            var orphan = survivors.Any(p => p.Id == proc.Id && !p.HasExited);
            foreach (var s in survivors) s.Dispose();
            return orphan;
        }
        catch { return false; }
    }

    bool ErrorFlagS04(ConcurrentQueue<string> stdoutQ, ConcurrentQueue<string> stderrQ)
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
        var logTailAll = string.Join("\n", stdoutQ.TakeLast(30)) + "\n" + string.Join("\n", stderrQ.TakeLast(30)) + "\n" + ReadTail(Path.Combine(stagedDataDir, "erros.log"), 50);
        return logTailAll.IndexOf("não tratada", StringComparison.OrdinalIgnoreCase) >= 0
            || logTailAll.IndexOf("unhandled", StringComparison.OrdinalIgnoreCase) >= 0
            || logTailAll.IndexOf("ObjectDisposedException", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    (Process Proc, IntPtr Hwnd, ConcurrentQueue<string> Out, ConcurrentQueue<string> Err) LaunchS04(bool enableGate, string checkId, string tag)
    {
        var psi = new ProcessStartInfo(Path.Combine(stagedAppDir, "OwnTV.Desktop.App.exe"))
        {
            Arguments = "--adaptive-shell-integration", WorkingDirectory = stagedAppDir,
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = false,
        };
        // Never inherit gate configuration from the harness parent environment.
        psi.Environment.Remove("OWNTV_PROFILE_SWITCH_GATE_DIR");
        psi.Environment.Remove("OWNTV_PROFILE_SWITCH_GATE_POINT");
        psi.Environment.Remove("OWNTV_HOME_LOAD_GATE_DIR");
        psi.Environment.Remove("OWNTV_HOME_LOAD_GATE_SHUTDOWN");
        if (enableGate)
        {
            psi.Environment["OWNTV_PROFILE_SWITCH_GATE_DIR"] = gateDir;
            psi.Environment["OWNTV_PROFILE_SWITCH_GATE_POINT"] = "post-persist";
        }
        var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start staged app ({tag}).");
        process = proc;
        launchedProcesses.Add(proc);
        proc.EnableRaisingEvents = true;
        var so = new ConcurrentQueue<string>();
        var se = new ConcurrentQueue<string>();
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardOutput.ReadLineAsync()) is not null) so.Enqueue(l); });
        _ = Task.Run(async () => { string? l; while ((l = await proc.StandardError.ReadLineAsync()) is not null) se.Enqueue(l); });
        var h = IntPtr.Zero;
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            proc.Refresh();
            if (proc.HasExited) break;
            h = proc.MainWindowHandle;
            if (h != IntPtr.Zero && Native.IsWindowVisible(h)
                && Native.TryGetWindowRect(h, out var wr) && wr.Width > 100
                && Native.GetClassName(h).StartsWith("HwndWrapper[OwnTV.Desktop.App", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Native.GetWindowText(h), "OwnTV", StringComparison.Ordinal)) break;
            Thread.Sleep(100);
        }
        var ready = h != IntPtr.Zero && !proc.HasExited && Native.IsWindow(h) && Native.IsWindowVisible(h);
        Check(checkId, ready, $"hwnd=0x{h.ToInt64():X} pid={proc.Id} gateEnabled={enableGate} gateDir={(enableGate ? gateDir : "disabled")}");
        if (!ready) throw new InvalidOperationException($"{tag}: MainWindow not visible");
        result.ProcessId = proc.Id;
        result.WindowHandle = $"0x{h.ToInt64():X}";
        result.WindowTitle = Native.GetWindowText(h);
        result.WindowClass = Native.GetClassName(h);
        Native.BringToForeground(h);
        TimelineS04("app-launched", $"{tag} pid={proc.Id} gateEnabled={enableGate}");
        return (proc, h, so, se);
    }

    // ---- Fixture (same seeded two-profile mechanism as profile-05/shutdown-01) ----
    fxS04 = await SeedProfileIsolationFixtureAsync(stagedDbPath);
    titlesS04 = fxS04.Titles;
    result.FixtureProfileId = fxS04.AlfaProfileId;
    result.FixtureSourceId = fxS04.SourceId;
    result.FixtureMovieId = fxS04.TargetMovieId;
    result.FixtureTargetTitle = fxS04.TargetTitle;
    result.FixtureTargetRemoteId = fxS04.TargetRemoteId;
    var fixtureOkS04 = VerifyProfileIsolationFixture(stagedDbPath, fxS04, out var fixtureDetailS04);
    LogDbS04("fixture: " + fixtureDetailS04);
    Check("shutdown-04-fixture-seeded-and-verified", fixtureOkS04, fixtureDetailS04);
    if (!fixtureOkS04)
    {
        TimelineS04("fixture-failed", fixtureDetailS04);
        return false;
    }
    var dbBeforeS04 = ReadDbS04();
    var baselineOkS04 = dbBeforeS04.Ok && dbBeforeS04.Active == fxS04.AlfaProfileId
        && dbBeforeS04.AlfaTotal == 1 && dbBeforeS04.AlfaTarget == 1
        && dbBeforeS04.BetaTotal == 0 && dbBeforeS04.BetaTarget == 0;
    Check("shutdown-04-baseline-alfa-active", baselineOkS04, dbBeforeS04.Log);
    if (!baselineOkS04)
    {
        TimelineS04("baseline-failed", dbBeforeS04.Log);
        return false;
    }

    Process procS04 = null!;
    IntPtr hwndS04 = IntPtr.Zero;
    Process procR04 = null!;
    IntPtr hwndR04 = IntPtr.Zero;
    ConcurrentQueue<string> outS04 = new();
    ConcurrentQueue<string> errS04 = new();
    try
    {
        (procS04, hwndS04, outS04, errS04) = LaunchS04(true, "shutdown-04-launch-mainwindow-hwnd-valid", "shutdown-04");

        // ---- Real UI switch Alfa -> Beta (stops right after the Switch click) ----
        var clickResult = ClickSwitchBetaS04(hwndS04, procS04);
        LogDbS04("switch-click: " + clickResult.Detail);
        if (!clickResult.Ok)
        {
            var dbF = ReadDbS04();
            S04Checkpoint("SHUTDOWN-04-PENDING", "FAIL", procS04, hwndS04, fxS04.BetaProfileId, dbF.Active,
                "OFF", "UNKNOWN", $"UI switch click failed: {clickResult.Detail}", dbF.Log, null, "op=none");
            return false;
        }

        // ---- Post-commit barrier evidence ----
        var committedEv = await WaitGateEventS04Async(procS04, "persistence-committed", fxS04.BetaProfileId, null, 60, "s04-persistence-committed");
        var reachedEv = committedEv is null ? null
            : await WaitGateEventS04Async(procS04, "barrier-reached", fxS04.BetaProfileId, GateStrS04(committedEv, "operationId").Length > 0 ? GateStrS04(committedEv, "operationId") : null, 60, "s04-barrier-reached");
        if (committedEv is null || reachedEv is null)
        {
            var dbF = ReadDbS04();
            S04Checkpoint("SHUTDOWN-04-PENDING", "FAIL", procS04, hwndS04, fxS04.BetaProfileId, dbF.Active,
                "OFF", "UNKNOWN", "Switch never reached the post-commit gate (gate inactive or UI switch failed)", dbF.Log, null, "op=none");
            return false;
        }
        var opS04 = GateStrS04(reachedEv, "operationId");
        var releasePathS04 = Path.Combine(gateDir, $"release-{opS04}.go");
        var preEvents = ReadGateEventsS04().Where(e => string.Equals(GateStrS04(e, "operationId"), opS04, StringComparison.Ordinal)).ToList();
        var hasReleasedPre = preEvents.Any(e => GateStrS04(e, "event") == "barrier-released");
        var hasReturnedPre = preEvents.Any(e => GateStrS04(e, "event") == "switch-returned")
            || FindGateEventS04("switch-returned", fxS04.BetaProfileId) is not null;
        var responsiveS04 = false;
        string responsiveDetailS04 = "UIA unavailable";
        try
        {
            var hostEl = FindByIdS04(RootOfS04(hwndS04), "AdaptiveShellHost");
            responsiveS04 = hostEl is not null && IsVisibleS04(hostEl) && !procS04.HasExited;
            responsiveDetailS04 = hostEl is null ? "AdaptiveShellHost not found" : $"visible={responsiveS04} offscreen={hostEl.Current.IsOffscreen}";
        }
        catch (Exception rex) { responsiveDetailS04 = "UIA probe failed: " + rex.Message; }
        TimelineS04("s04-pending", $"op={opS04} target={GateLongS04(reachedEv, "targetProfileId")} phase={GateStrS04(reachedEv, "phase")} responsive={responsiveS04} ({responsiveDetailS04}) hasReleased={hasReleasedPre} hasReturned={hasReturnedPre} releaseExists={File.Exists(releasePathS04)}");
        var dbPendingS04 = ReadDbS04();
        var pendingOk = opS04.Length > 0 && GateLongS04(committedEv, "targetProfileId") == fxS04.BetaProfileId
            && !File.Exists(releasePathS04) && !hasReleasedPre && !hasReturnedPre
            && responsiveS04 && !procS04.HasExited
            && dbPendingS04.Ok && dbPendingS04.Active == fxS04.BetaProfileId
            && dbPendingS04.AlfaTotal == dbBeforeS04.AlfaTotal && dbPendingS04.AlfaTarget == dbBeforeS04.AlfaTarget
            && dbPendingS04.BetaTotal == dbBeforeS04.BetaTotal && dbPendingS04.BetaTarget == dbBeforeS04.BetaTarget;
        var pendingShotS04 = CaptureShotS04(hwndS04, "shutdown-04-pending.png");
        S04Checkpoint("SHUTDOWN-04-PENDING", pendingOk ? "PASS" : "FAIL", procS04, hwndS04, fxS04.BetaProfileId, dbPendingS04.Active,
            "OFF", "OFF", $"responsive={responsiveS04} ({responsiveDetailS04}); SQLite shows Beta while switch held post-commit/pre-Changed; no release/returned",
            dbPendingS04.Log, pendingShotS04, $"op={opS04} click={clickResult.Detail}");
        if (!pendingOk) return false;

        // ---- WM_CLOSE while pending. The release file is NEVER published. ----
        var closeRequestedAtS04 = DateTimeOffset.UtcNow;
        TimelineS04("close-requested", $"op={opS04} at={closeRequestedAtS04:o} pid={procS04.Id}");
        Native.PostMessage(hwndS04, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        var (exitedS04, forcedS04, exitCodeS04) = WaitGracefulExitS04(procS04, hwndS04, "shutdown-04-first");
        var hwndGoneS04 = hwndS04 == IntPtr.Zero || !Native.IsWindow(hwndS04);
        var orphanS04 = !exitedS04 || HasOrphanS04(procS04);

        result.StdOutTail = string.Join("\n", outS04.TakeLast(30));
        result.StdErrTail = string.Join("\n", errS04.TakeLast(30));
        try { SqliteConnection.ClearAllPools(); } catch { }
        result.ErrosLogTail = ReadTail(Path.Combine(stagedDataDir, "erros.log"), 50);
        result.DataDirListing = ListStageDataFiles(Path.GetDirectoryName(stagedDbPath) ?? stagedDataDir);
        result.ProcessExitCode = exitCodeS04;
        var errorFlagS04 = ErrorFlagS04(outS04, errS04);
        var firstPidS04 = procS04.Id;

        // Final event read after termination (process exit itself proves nothing about the switch).
        var committedFinal = FindGateEventS04("persistence-committed", fxS04.BetaProfileId, opS04);
        var releasedFinal = FindGateEventS04("barrier-released", fxS04.BetaProfileId, opS04);
        var returnedFinal = FindGateEventS04("switch-returned", fxS04.BetaProfileId);
        var shutdownObsFinal = FindGateEventS04("shutdown-observed");
        var timeoutFinal = FindGateEventS04("timeout", fxS04.BetaProfileId, opS04);
        var dbAfterS04 = ReadDbS04();
        var countsUnchangedS04 = dbAfterS04.AlfaTotal == dbBeforeS04.AlfaTotal && dbAfterS04.AlfaTarget == dbBeforeS04.AlfaTarget
            && dbAfterS04.BetaTotal == dbBeforeS04.BetaTotal && dbAfterS04.BetaTarget == dbBeforeS04.BetaTarget;
        var sqliteOkS04 = dbAfterS04.Ok && dbAfterS04.Active == fxS04.BetaProfileId && countsUnchangedS04;
        var sqliteInconsistentS04 = !dbAfterS04.Ok
            || (committedFinal is not null && dbAfterS04.Active != fxS04.BetaProfileId)
            || !countsUnchangedS04;
        var classificationS04 =
            forcedS04 ? "E-shutdown-timeout-forced-termination"
            : errorFlagS04 || exitCodeS04 != 0 ? "D-unhandled-exception-or-error-dialog"
            : sqliteInconsistentS04 ? "F-sqlite-inconsistency"
            : committedFinal is null ? (FindGateEventS04("switch-started", fxS04.BetaProfileId, opS04) is not null
                ? "B-graceful-abandoned-before-persistence" : "G-insufficient-evidence")
            : returnedFinal is not null || releasedFinal is not null ? "A-graceful-switch-completed"
            : "C-graceful-persistence-committed-notification-incomplete";
        TimelineS04("classification", $"{classificationS04} committed={(committedFinal is not null)} released={(releasedFinal is not null)} returned={(returnedFinal is not null)} shutdownObserved={(shutdownObsFinal is not null)} timeout={(timeoutFinal is not null)} exitCode={exitCodeS04} forced={forcedS04} errorFlag={errorFlagS04} sqliteOk={sqliteOkS04}");
        Check("shutdown-04-persistence-committed", committedFinal is not null && reachedEv is not null,
            $"classification={classificationS04} committedAt={(committedFinal is not null ? GateStrS04(committedFinal, "timestampUtc") : "absent")}");
        Check("shutdown-04-switch-held-pending", returnedFinal is null && releasedFinal is null && !File.Exists(releasePathS04),
            $"returnedPresent={(returnedFinal is not null)} releasedPresent={(releasedFinal is not null)} releaseFileExists={File.Exists(releasePathS04)}");
        Check("shutdown-04-graceful-exit", !forcedS04 && exitedS04 && exitCodeS04 == 0,
            $"classification={classificationS04} exitCode={exitCodeS04} hwndGone={hwndGoneS04} forcedTermination={forcedS04}");
        Check("shutdown-04-no-error-dialog", !errorFlagS04 && !forcedS04,
            $"errorLogFlag={errorFlagS04} (modal error dialog would block graceful exit; tails scanned for unhandled/ObjectDisposed)");
        Check("shutdown-04-no-orphan", !orphanS04 && exitedS04, $"orphan={orphanS04} pid={firstPidS04}");
        Check("shutdown-04-sqlite-consistent-post-shutdown", sqliteOkS04,
            $"before=[{dbBeforeS04.Log}] pending=[{dbPendingS04.Log}] after=[{dbAfterS04.Log}]");
        var closeOkS04 = classificationS04.StartsWith("C-", StringComparison.Ordinal) && sqliteOkS04 && !orphanS04;
        S04Checkpoint("SHUTDOWN-04-CLOSE", closeOkS04 ? "PASS" : "FAIL", procS04, hwndS04, fxS04.BetaProfileId, dbAfterS04.Active,
            "OFF", "OFF", $"WM_CLOSE at {closeRequestedAtS04:o}; classification={classificationS04}; returnedPresent={(returnedFinal is not null)} shutdownObserved={(shutdownObsFinal is not null)}",
            dbAfterS04.Log, null, $"op={opS04} firstPid={firstPidS04} exitCode={exitCodeS04} forced={forcedS04} errorFlag={errorFlagS04}");
        try { File.Copy(Path.Combine(gateDir, "events.jsonl"), Path.Combine(evidenceDir, "shutdown-04-events.jsonl"), overwrite: true); } catch { }
        if (!closeOkS04)
        {
            result.Notes.Add($"shutdown-04 classification={classificationS04} op={opS04} firstPid={firstPidS04} exitCode={exitCodeS04} forced={forcedS04} errorFlag={errorFlagS04} sqliteOk={sqliteOkS04} (recovery skipped: first shutdown did not reach expected C state)");
            TimelineS04("shutdown-04-complete", classificationS04);
            return false;
        }

        // ---- Mandatory recovery launch: same database, both gates disabled, no reseed ----
        var recoveryOk = false;
        var recoveryClass = "NOT VERIFIED";
        var recoveryDetail = "recovery launch did not run";
        ConcurrentQueue<string> outR04 = new();
        ConcurrentQueue<string> errR04 = new();
        try
        {
            (procR04, hwndR04, outR04, errR04) = LaunchS04(false, "shutdown-04-recovery-launch-hwnd-valid", "shutdown-04-recovery");
            var dbRecStart = ReadDbS04();
            var openedR = TryOpenSettingsProfilesS04(hwndR04, procR04);
            var inUseR = openedR.Ok && BetaInUseAlignedS04(openedR.Scope);
            var inUseDetail = openedR.Ok ? $"Beta IN USE aligned={inUseR}" : "NOT VERIFIED (settings: " + openedR.Detail + ")";
            var homeDetail = "NOT VERIFIED (home navigation not attempted)";
            var homeOk = false;
            if (openedR.Ok)
            {
                var rootHome = RootOfS04(hwndR04);
                var homeCands = AllByIdS04(rootHome, "NavHome").Where(IsVisibleS04)
                    .Concat(AllByIdS04(rootHome, "HomeButton").Where(IsVisibleS04)).ToList();
                if (homeCands.Count == 1)
                {
                    Native.BringToForeground(hwndR04);
                    RealClickS04(homeCands[0]);
                    var stableR = WaitBetaHomeStableS04(hwndR04, procR04, 60);
                    homeOk = stableR.Ok;
                    homeDetail = $"home stable Beta state={stableR.Ok} ({stableR.Detail})";
                }
                else
                {
                    homeDetail = $"NOT VERIFIED (visible home button count={homeCands.Count}, expected exactly 1)";
                }
            }
            var recShot = CaptureShotS04(hwndR04, "shutdown-04-recovery.png");
            var recCloseAt = DateTimeOffset.UtcNow;
            TimelineS04("close-requested", $"recovery pid={procR04.Id} at={recCloseAt:o}");
            Native.PostMessage(hwndR04, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
            var (exitedR, forcedR, exitCodeR) = WaitGracefulExitS04(procR04, hwndR04, "shutdown-04-recovery");
            var orphanR = !exitedR || HasOrphanS04(procR04);
            var errorR = ErrorFlagS04(outR04, errR04);
            var dbRecFinal = ReadDbS04();
            var recCountsOk = dbRecFinal.AlfaTotal == dbBeforeS04.AlfaTotal && dbRecFinal.AlfaTarget == dbBeforeS04.AlfaTarget
                && dbRecFinal.BetaTotal == dbBeforeS04.BetaTotal && dbRecFinal.BetaTarget == dbBeforeS04.BetaTarget;
            var dbRecOk = dbRecStart.Ok && dbRecStart.Active == fxS04.BetaProfileId
                && dbRecStart.AlfaTotal == dbBeforeS04.AlfaTotal && dbRecStart.BetaTotal == dbBeforeS04.BetaTotal
                && dbRecFinal.Ok && dbRecFinal.Active == fxS04.BetaProfileId && recCountsOk;
            recoveryOk = inUseR && homeOk && dbRecOk && !forcedR && exitedR && exitCodeR == 0 && !orphanR && !errorR;
            recoveryClass = recoveryOk ? "PASS" : (inUseR || dbRecOk ? "FAIL" : "NOT VERIFIED");
            recoveryDetail = $"recoveryPid={procR04.Id} inUse=[{inUseDetail}] home=[{homeDetail}] dbStart=[{dbRecStart.Log}] dbFinal=[{dbRecFinal.Log}] exitCode={exitCodeR} forced={forcedR} orphan={orphanR} errorFlag={errorR} shot={(recShot?.Path ?? "none")} recoveryClass={recoveryClass}";
            TimelineS04("recovery-observed", recoveryDetail);
            Check("shutdown-04-recovery-beta-active-in-settings", inUseR, inUseDetail);
            Check("shutdown-04-recovery-home-reflects-beta", homeOk, homeDetail);
            Check("shutdown-04-recovery-graceful-exit", !forcedR && exitedR && exitCodeR == 0 && !orphanR && !errorR,
                $"exitCode={exitCodeR} forced={forcedR} orphan={orphanR} errorFlag={errorR}");
            Check("shutdown-04-recovery-sqlite-unchanged", dbRecOk, $"start=[{dbRecStart.Log}] final=[{dbRecFinal.Log}]");
            S04Checkpoint("SHUTDOWN-04-RECOVERY", recoveryOk ? "PASS" : "FAIL", procR04, hwndR04, fxS04.BetaProfileId, dbRecFinal.Active,
                "OFF", "OFF", recoveryDetail, dbRecFinal.Log, recShot, $"recoveryClass={recoveryClass}");
        }
        catch (Exception rex)
        {
            recoveryDetail = "NOT VERIFIED (recovery exception: " + rex.Message + ")";
            recoveryClass = "NOT VERIFIED";
            TimelineS04("recovery-exception", rex.Message);
            var dbRecFail = ReadDbS04();
            S04Checkpoint("SHUTDOWN-04-RECOVERY", "FAIL", procR04, hwndR04, fxS04.BetaProfileId, dbRecFail.Active,
                "OFF", "UNKNOWN", recoveryDetail, dbRecFail.Log, null, $"recoveryClass={recoveryClass}");
        }

        var resultOkS04 = closeOkS04 && recoveryOk;
        S04Checkpoint("SHUTDOWN-04-RESULT", resultOkS04 ? "PASS" : "FAIL", procS04, hwndS04, fxS04.BetaProfileId, dbAfterS04.Active,
            "OFF", "OFF", $"classification={classificationS04} recovery={recoveryClass} exitCode={exitCodeS04} forced={forcedS04} errorFlag={errorFlagS04} sqliteOk={sqliteOkS04}",
            dbAfterS04.Log, null, $"op={opS04} firstPid={firstPidS04} recovery=[{recoveryDetail}]");
        result.Notes.Add($"shutdown-04 classification={classificationS04} recovery={recoveryClass} op={opS04} firstPid={firstPidS04} exitCode={exitCodeS04} forced={forcedS04} errorFlag={errorFlagS04} sqliteOk={sqliteOkS04}");
        try { File.Copy(Path.Combine(gateDir, "events.jsonl"), Path.Combine(evidenceDir, "shutdown-04-events.jsonl"), overwrite: true); } catch { }
        TimelineS04("shutdown-04-complete", $"{classificationS04} recovery={recoveryClass}");
        return resultOkS04;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"shutdown-04 failed: {ex}");
        TimelineS04("shutdown-04-exception", ex.Message);
        try { result.StdOutTail = string.Join("\n", outS04.TakeLast(30)); } catch { }
        try { result.StdErrTail = string.Join("\n", errS04.TakeLast(30)); } catch { }
        return false;
    }
    finally
    {
        try { File.Copy(Path.Combine(gateDir, "events.jsonl"), Path.Combine(evidenceDir, "shutdown-04-events.jsonl"), overwrite: true); } catch { }
        // Cleanup only: never publish the gate release file, not even here.
        foreach (var p in new[] { procR04, procS04 })
        {
            if (p is not null && !p.HasExited)
            {
                try
                {
                    _ = p.CloseMainWindow();
                    if (!p.WaitForExit(10000) && !p.HasExited)
                    {
                        p.Kill(entireProcessTree: false);
                        _ = p.WaitForExit(10000);
                    }
                }
                catch { }
            }
        }
    }
}

void WriteResult()
{
    result.FinishedAtUtc = DateTimeOffset.UtcNow;
    result.Checks = new Dictionary<string, string>(checks);
    try
    {
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(evidenceDir, "metadata.json"), json + "\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(evidenceDir, "run-result.json"), json + "\n", Encoding.UTF8);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"metadata write failed: {ex.Message}");
    }
    Console.WriteLine($"RESULT {result.Status} evidence={evidenceDir} screenshot={screenshotPath} sha256={screenshotSha256}");
}

// ---------------- helpers ----------------

static bool CheckDesktop(bool simulateBlocked, out string detail)
{
    if (simulateBlocked)
    {
        detail = "simulated via --simulate-blocked-desktop (deterministic BLOCKED test path)";
        return false;
    }
    if (Environment.UserInteractive == false)
    {
        detail = "Environment.UserInteractive is false (headless/service session)";
        return false;
    }
    try
    {
        if (Process.GetCurrentProcess().SessionId == 0)
        {
            detail = "running in session 0";
            return false;
        }
    }
    catch { /* fall through to desktop checks */ }
    var desktop = Native.OpenInputDesktop();
    if (desktop == IntPtr.Zero)
    {
        detail = $"OpenInputDesktop failed (Win32 error {Marshal.GetLastWin32Error()}); desktop locked/unavailable";
        return false;
    }
    Native.CloseDesktop(desktop);
    var desktopWindow = Native.GetDesktopWindow();
    if (desktopWindow == IntPtr.Zero || !Native.IsWindowVisible(desktopWindow))
    {
        detail = "desktop window not visible";
        return false;
    }
    detail = $"interactive session={Environment.UserDomainName}\\{Environment.UserName} inputDesktop=open";
    return true;
}

static string? ResolveAppBuildDir(string? explicitDir)
{
    if (!string.IsNullOrWhiteSpace(explicitDir)) return explicitDir;
    var candidates = new[]
    {
        @"src\OwnTV.Desktop.App\bin\Debug\net10.0-windows",
        @"src\OwnTV.Desktop.App\bin\Release\net10.0-windows",
    };
    string? best = null;
    DateTime bestWrite = DateTime.MinValue;
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            foreach (var rel in candidates)
            {
                var candidate = Path.Combine(dir.FullName, rel);
                var exe = Path.Combine(candidate, "OwnTV.Desktop.App.exe");
                if (File.Exists(exe))
                {
                    var write = File.GetLastWriteTimeUtc(exe);
                    if (write > bestWrite) { bestWrite = write; best = candidate; }
                }
            }
            dir = dir.Parent;
        }
    }
    return best;
}

void CopyDirectory(string sourceDir, string destDir)
{
    Directory.CreateDirectory(destDir);
    foreach (var file in Directory.EnumerateFiles(sourceDir))
    {
        File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: false);
    }
    foreach (var subdir in Directory.EnumerateDirectories(sourceDir))
    {
        CopyDirectory(subdir, Path.Combine(destDir, Path.GetFileName(subdir)));
    }
}

static bool HasSqliteHeader(string path)
{
    try
    {
        // The app holds pooled SQLite connections open; read with shared access.
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var header = new byte[16];
        if (fs.Read(header, 0, header.Length) != 16) return false;
        return Encoding.ASCII.GetString(header) == "SQLite format 3\0";
    }
    catch { return false; }
}

static string? ListStageDataFiles(string stageDir)
{
    try
    {
        if (!Directory.Exists(stageDir)) return "stage missing";
        var files = Directory.EnumerateFiles(stageDir, "*", SearchOption.AllDirectories)
            .Select(f => $"{Path.GetRelativePath(stageDir, f)} ({new FileInfo(f).Length} bytes)")
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .Take(200);
        return string.Join("\n", files);
    }
    catch (Exception ex) { return $"unavailable: {ex.Message}"; }
}

static string? ReadTail(string path, int maxLines)
{
    try
    {
        if (!File.Exists(path)) return null;
        var lines = File.ReadAllLines(path);
        return string.Join("\n", lines.TakeLast(maxLines));
    }
    catch { return null; }
}

static bool AnalyzeNonUniform(Bitmap bitmap, out int distinctColors)
{
    distinctColors = 0;
    if (bitmap.Width == 0 || bitmap.Height == 0) return false;
    var seen = new HashSet<int>();
    var stepX = Math.Max(1, bitmap.Width / 64);
    var stepY = Math.Max(1, bitmap.Height / 64);
    long sum = 0, sumSq = 0;
    var count = 0;
    for (var y = 0; y < bitmap.Height; y += stepY)
    {
        for (var x = 0; x < bitmap.Width; x += stepX)
        {
            var c = bitmap.GetPixel(x, y);
            seen.Add(c.ToArgb());
            var lum = (c.R + c.G + c.B) / 3;
            sum += lum;
            sumSq += (long)lum * lum;
            count++;
        }
    }
    distinctColors = seen.Count;
    if (count == 0) return false;
    var mean = (double)sum / count;
    var variance = (double)sumSq / count - mean * mean;
    // Non-uniform evidence only: needs variation and multiple colors. Not proof of correct UI.
    return seen.Count >= 4 && variance > 25.0;
}

static void TryDeleteDirectory(string dir)
{
    // Bounded retries (20 x 250ms = 5s) for transient locks only; pools are cleared by caller.
    for (var attempt = 0; attempt < 20; attempt++)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            return;
        }
        catch (IOException) { Thread.Sleep(250); }
        catch (UnauthorizedAccessException) { Thread.Sleep(250); }
    }
}

static string ResolveGitHead(string? appBuildDir)
{
    string[] starts = [Directory.GetCurrentDirectory(), AppContext.BaseDirectory, appBuildDir ?? ""];
    foreach (var start in starts.Where(s => !string.IsNullOrWhiteSpace(s)))
    {
        var dir = new DirectoryInfo(Path.GetFullPath(start));
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")))
            {
                try
                {
                    var gitExe = ResolveGitExe();
                    if (gitExe is null) continue;
                    var psi = new ProcessStartInfo(gitExe)
                    {
                        Arguments = "rev-parse HEAD",
                        WorkingDirectory = dir.FullName,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    };
                    using var p = Process.Start(psi);
                    if (p is not null && p.WaitForExit(5000))
                    {
                        var head = p.StandardOutput.ReadToEnd().Trim();
                        if (head.Length > 0) return head;
                    }
                }
                catch { /* try parent */ }
            }
            dir = dir.Parent;
        }
    }
    return "unknown";
}

static string? ResolveGitExe()
{
    foreach (var candidate in new[] { @"C:\Program Files\Git\cmd\git.exe", @"C:\Program Files\Git\bin\git.exe" })
    {
        if (File.Exists(candidate)) return candidate;
    }
    var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
    foreach (var dir in pathEnv.Split(';'))
    {
        if (string.IsNullOrWhiteSpace(dir)) continue;
        var exe = Path.Combine(dir.Trim(), "git.exe");
        if (File.Exists(exe)) return exe;
    }
    return "git";
}

// ---------------- Step 11B.2 fixture helpers (production stores; read-only verification) ----------------

static SqliteConnection OpenReadOnly(string dbPath)
{
    var cs = new SqliteConnectionStringBuilder
    {
        DataSource = dbPath,
        Mode = SqliteOpenMode.ReadOnly,
        Cache = SqliteCacheMode.Shared,
        DefaultTimeout = 5,
    }.ToString();
    var conn = new SqliteConnection(cs);
    conn.Open();
    return conn;
}

static FavoriteQuery QueryFavorites(string dbPath, long profileId, string targetRemoteId)
{
    try
    {
        using var conn = OpenReadOnly(dbPath);
        using var totalCmd = conn.CreateCommand();
        totalCmd.CommandText = "SELECT COUNT(*) FROM favorites WHERE profileId = $p;";
        totalCmd.Parameters.AddWithValue("$p", profileId);
        var total = Convert.ToInt32(totalCmd.ExecuteScalar());
        using var targetCmd = conn.CreateCommand();
        targetCmd.CommandText = """
            SELECT COUNT(*) FROM favorites f JOIN movies m ON m.id = f.itemId
            WHERE f.profileId = $p AND f.mediaType = 'MOVIE' AND m.remoteId = $r;
            """;
        targetCmd.Parameters.AddWithValue("$p", profileId);
        targetCmd.Parameters.AddWithValue("$r", targetRemoteId);
        var target = Convert.ToInt32(targetCmd.ExecuteScalar());
        return new FavoriteQuery(total, target > 0,
            $"favorites(profile={profileId},MOVIE,remote={targetRemoteId}) total={total} target={target}");
    }
    catch (SqliteException ex)
    {
        return new FavoriteQuery(-1, false, $"sqlite busy/error: {ex.Message}");
    }
}

static bool VerifySeededFixture(string dbPath, SeededFixture seeded, out string detail, long expectedMovies = 4, long expectedFavorites = 0, long expectedTrending = 4)
{
    try
    {
        using var conn = OpenReadOnly(dbPath);
        long ScalarLong(string sql, Action<SqliteCommand>? bind = null)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            bind?.Invoke(cmd);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        var profiles = ScalarLong("SELECT COUNT(*) FROM profiles;");
        var movies = ScalarLong("SELECT COUNT(*) FROM movies WHERE sourceId = $s;", c => c.Parameters.AddWithValue("$s", seeded.SourceId));
        var trending = ScalarLong("SELECT COUNT(*) FROM trending_items WHERE sourceId = $s;", c => c.Parameters.AddWithValue("$s", seeded.SourceId));
        var favorites = ScalarLong("SELECT COUNT(*) FROM favorites;");
        string? tmdbKey = null;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT `value` FROM windows_meta WHERE `key` = 'vod.tmdbKey';";
            tmdbKey = cmd.ExecuteScalar() as string;
        }
        var ok = profiles == 1 && movies == expectedMovies && trending == expectedTrending && favorites == expectedFavorites && !string.IsNullOrWhiteSpace(tmdbKey);
        detail = $"profiles={profiles} movies={movies} trending_items={trending} favorites={favorites} tmdbKey={(string.IsNullOrWhiteSpace(tmdbKey) ? "missing" : "present")} sourceId={seeded.SourceId} profileId={seeded.ProfileId}";
        return ok;
    }
    catch (Exception ex)
    {
        detail = $"verify failed: {ex.Message}";
        return false;
    }
}

static async Task<SeededFixture> SeedHeroFixtureAsync(string dbPath, bool extraFavorites = false)
{
    Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
    var database = new MobileDatabase(dbPath);
    await database.MigrateAsync().ConfigureAwait(false);

    long sourceId;
    long profileId;
    await using (var connection = await database.OpenAsync())
    {
        await using (var command = connection.Command("""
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
            .Bind("$type", "M3U").Bind("$name", "Harness Source").Bind("$url", "http://127.0.0.1/harness/playlist.m3u")
            .Bind("$user", "user").Bind("$pass", "pass").Bind("$syncLive", 1).Bind("$syncMovies", 1).Bind("$syncSeries", 1)
            .Bind("$importPortalEpg", 0).Bind("$hlsSupported", 1).Bind("$preferHls", 1)
            .Bind("$livePrerollSecs", 0).Bind("$liveLatencyCustomSecs", 0).Bind("$maxConnections", 4)
            .Bind("$maxConnectionsProbedAt", 0).Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$cleanChannelNames", 0).Bind("$ignoreConnectionLimit", 0).Bind("$catchupPreferHls", 0))
        {
            var result = await command.ExecuteScalarAsync();
            sourceId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
        }

        await using (var epgCommand = connection.Command("""
            INSERT INTO windows_source_epg_extensions (sourceId, epgEnabled, epgRefreshHours, epgUseLogos)
            VALUES ($id, $enabled, $hours, $logos);
            """).Bind("$id", sourceId).Bind("$enabled", 0).Bind("$hours", 6).Bind("$logos", 1))
        {
            await epgCommand.ExecuteNonQueryAsync();
        }

        await using (var profileCommand = connection.Command("""
            INSERT INTO profiles (name, isKids, pinHash, createdAt, avatarColor, avatarId)
            VALUES ($name, $kids, $pin, $created, $avatarColor, $avatarId);
            SELECT last_insert_rowid();
            """)
            .Bind("$name", "Harness Profile A").Bind("$kids", 0).Bind("$pin", "")
            .Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$avatarColor", 0).Bind("$avatarId", 0))
        {
            var result = await profileCommand.ExecuteScalarAsync();
            profileId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    await new SqliteProfileRepository(database).SetCurrentAsync(profileId, default).ConfigureAwait(false);

    var movies = new[]
    {
        new VodTitle(new VodKey(sourceId, "harness-alpha"), VodKind.Movie, "Harness Hero Alpha", "Drama",
            "http://127.0.0.1/harness/alpha.mp4", PosterUrl: null, BackdropUrl: null, Year: 2024, Rating: 8.0,
            DurationSecs: 7200, Plot: "Alpha harness hero plot."),
        new VodTitle(new VodKey(sourceId, "harness-beta"), VodKind.Movie, "Harness Hero Beta", "Drama",
            "http://127.0.0.1/harness/beta.mp4", PosterUrl: null, BackdropUrl: null, Year: 2024, Rating: 8.1,
            DurationSecs: 7200, Plot: "Beta harness hero plot."),
        new VodTitle(new VodKey(sourceId, "harness-gamma"), VodKind.Movie, "Harness Hero Gamma", "Drama",
            "http://127.0.0.1/harness/gamma.mp4", PosterUrl: null, BackdropUrl: null, Year: 2024, Rating: 8.2,
            DurationSecs: 7200, Plot: "Gamma harness hero plot."),
        new VodTitle(new VodKey(sourceId, "harness-delta"), VodKind.Movie, "Harness Hero Delta", "Drama",
            "http://127.0.0.1/harness/delta.mp4", PosterUrl: null, BackdropUrl: null, Year: 2024, Rating: 8.3,
            DurationSecs: 7200, Plot: "Delta harness hero plot."),
    };
    // 11B.3B: thirteen extra catalog movies pre-favorited for the profile, so the profile has
    // 14 movie favorites while Hero Beta is favorited (13 after Beta is removed). NOTE: the
    // production Home loader caps every row at 8 cards (HomeDataLoader limit=8 ->
    // HomeLibraryService Take(size)), so the FavoriteMovies row renders at most 8 cards
    // (8 x 114 DIP = 912 DIP) regardless of the DB favorite count. Overflow therefore also
    // requires a viewport narrower than 912 DIP; the NAV2 block resizes the real window to
    // achieve that without touching production. Trending/Heroes stay first four.
    var extraMovies = extraFavorites
        ? Enumerable.Range(1, 13).Select(i => new VodTitle(
            new VodKey(sourceId, $"harness-extra-{i}"), VodKind.Movie, $"Harness Extra {i}", "Drama",
            $"http://127.0.0.1/harness/extra{i}.mp4", PosterUrl: null, BackdropUrl: null, Year: 2024, Rating: 7.0 + i * 0.1,
            DurationSecs: 5400, Plot: $"Extra harness movie {i}.")).ToArray()
        : [];
    movies = movies.Concat(extraMovies).ToArray();
    await new MobileVodWriter(database).ReplaceSourceAsync(sourceId, "Harness Source", movies, [], default).ConfigureAwait(false);

    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var items = movies.Take(4).Select((m, i) => new TrendingItem(
        Position: i, Kind: VodKind.Movie, ItemKey: m.Key.Value, TmdbId: 91001 + i, Title: m.Name, Year: 2024,
        PosterUrl: null, BackdropUrl: null, Overview: m.Plot, Rating: m.Rating, TrailerKey: null,
        LogoUrl: null, TrendingRank: i + 1)).ToList();
    var snapshot = new OwnTV.Core.Domain.TrendingSnapshot(sourceId, OwnTV.Core.Domain.TrendingSnapshotStatus.Ready, "en-US", now, now, now + 24 * 60 * 60 * 1000, items);
    await new MobileTrendingStore(database).SaveAsync(snapshot).ConfigureAwait(false);
    await new MobileVodLibraryStore(database).SetSettingAsync("tmdbKey", "harness-test-key").ConfigureAwait(false);
    if (extraFavorites)
    {
        var library = new MobileVodLibraryStore(database);
        foreach (var extra in extraMovies)
        {
            await library.SetFavoriteAsync(profileId, VodKind.Movie, extra.Key.Value, true).ConfigureAwait(false);
        }
    }

    SqliteConnection.ClearAllPools();
    var movieSeeds = new List<MovieSeed>();
    using (var conn = OpenReadOnly(dbPath))
    {
        foreach (var m in movies)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id FROM movies WHERE sourceId = $s AND remoteId = $r;";
            cmd.Parameters.AddWithValue("$s", sourceId);
            cmd.Parameters.AddWithValue("$r", m.Key.NativeId);
            var id = Convert.ToInt64(cmd.ExecuteScalar());
            movieSeeds.Add(new MovieSeed(m.Key.NativeId, m.Name, id));
        }
    }
    return new SeededFixture { SourceId = sourceId, ProfileId = profileId, Movies = movieSeeds };
}

// ---------------- Step 11B.5B fixture helpers (production APIs; read-only verification) ----------------

static async Task<ProfileIsolationFixture> SeedProfileIsolationFixtureAsync(string dbPath)
{
    Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
    var database = new MobileDatabase(dbPath);
    await database.MigrateAsync().ConfigureAwait(false);

    // Production profile creation without manual SQL. ProfileManager.CreateAsync internally
    // calls repository.ListAsync (uniqueness), and SqliteProfileRepository.ListAsync seeds a
    // "Default" profile when the table is empty; creating Alfa through the production
    // repository first (no seeding in repository.CreateAsync) keeps the deterministic IDs
    // Alfa=1 / Beta=2, after which Beta is created through ProfileManager.CreateAsync itself.
    var repository = new SqliteProfileRepository(database);
    var alfa = await repository.CreateAsync("Alfa", false, null, default).ConfigureAwait(false);
    var manager = new ProfileManager(repository);
    var beta = await manager.CreateAsync("Beta", false, null, default).ConfigureAwait(false);
    if (alfa.Id != 1 || beta.Id != 2)
    {
        throw new InvalidOperationException($"Unexpected profile IDs from production creation: Alfa={alfa.Id} (expected 1), Beta={beta.Id} (expected 2).");
    }
    if (!await manager.SwitchAsync(alfa.Id, null, default).ConfigureAwait(false))
    {
        throw new InvalidOperationException("ProfileManager.SwitchAsync(Alfa) was rejected.");
    }
    await new MobileGeneralSettingsStore(database)
        .UpdateAsync(g => g.With("settings_lock", false).With("profile_lock", false), default)
        .ConfigureAwait(false);

    long sourceId;
    await using (var connection = await database.OpenAsync())
    {
        await using (var command = connection.Command("""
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
            .Bind("$type", "M3U").Bind("$name", "Harness Source").Bind("$url", "http://127.0.0.1/harness/playlist.m3u")
            .Bind("$user", "user").Bind("$pass", "pass").Bind("$syncLive", 1).Bind("$syncMovies", 1).Bind("$syncSeries", 1)
            .Bind("$importPortalEpg", 0).Bind("$hlsSupported", 1).Bind("$preferHls", 1)
            .Bind("$livePrerollSecs", 0).Bind("$liveLatencyCustomSecs", 0).Bind("$maxConnections", 4)
            .Bind("$maxConnectionsProbedAt", 0).Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$cleanChannelNames", 0).Bind("$ignoreConnectionLimit", 0).Bind("$catchupPreferHls", 0))
        {
            var result = await command.ExecuteScalarAsync();
            sourceId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
        }

        await using (var epgCommand = connection.Command("""
            INSERT INTO windows_source_epg_extensions (sourceId, epgEnabled, epgRefreshHours, epgUseLogos)
            VALUES ($id, $enabled, $hours, $logos);
            """).Bind("$id", sourceId).Bind("$enabled", 0).Bind("$hours", 6).Bind("$logos", 1))
        {
            await epgCommand.ExecuteNonQueryAsync();
        }
    }

    var movies = new[]
    {
        new VodTitle(new VodKey(sourceId, "harness-alpha"), VodKind.Movie, "Harness Hero Alpha", "Drama",
            "http://127.0.0.1/harness/alpha.mp4", PosterUrl: null, BackdropUrl: null, Year: 2024, Rating: 8.0,
            DurationSecs: 7200, Plot: "Alpha harness hero plot."),
        new VodTitle(new VodKey(sourceId, "harness-beta"), VodKind.Movie, "Harness Hero Beta", "Drama",
            "http://127.0.0.1/harness/beta.mp4", PosterUrl: null, BackdropUrl: null, Year: 2024, Rating: 8.1,
            DurationSecs: 7200, Plot: "Beta harness hero plot."),
        new VodTitle(new VodKey(sourceId, "harness-gamma"), VodKind.Movie, "Harness Hero Gamma", "Drama",
            "http://127.0.0.1/harness/gamma.mp4", PosterUrl: null, BackdropUrl: null, Year: 2024, Rating: 8.2,
            DurationSecs: 7200, Plot: "Gamma harness hero plot."),
        new VodTitle(new VodKey(sourceId, "harness-delta"), VodKind.Movie, "Harness Hero Delta", "Drama",
            "http://127.0.0.1/harness/delta.mp4", PosterUrl: null, BackdropUrl: null, Year: 2024, Rating: 8.3,
            DurationSecs: 7200, Plot: "Delta harness hero plot."),
    };
    await new MobileVodWriter(database).ReplaceSourceAsync(sourceId, "Harness Source", movies, [], default).ConfigureAwait(false);

    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var items = movies.Select((m, i) => new TrendingItem(
        Position: i, Kind: VodKind.Movie, ItemKey: m.Key.Value, TmdbId: 91001 + i, Title: m.Name, Year: 2024,
        PosterUrl: null, BackdropUrl: null, Overview: m.Plot, Rating: m.Rating, TrailerKey: null,
        LogoUrl: null, TrendingRank: i + 1)).ToList();
    var snapshot = new OwnTV.Core.Domain.TrendingSnapshot(sourceId, OwnTV.Core.Domain.TrendingSnapshotStatus.Ready, "en-US", now, now, now + 24 * 60 * 60 * 1000, items);
    await new MobileTrendingStore(database).SaveAsync(snapshot).ConfigureAwait(false);
    var library = new MobileVodLibraryStore(database);
    await library.SetSettingAsync("tmdbKey", "harness-test-key").ConfigureAwait(false);
    await library.SetFavoriteAsync(alfa.Id, VodKind.Movie, movies[0].Key.Value, true).ConfigureAwait(false);

    SqliteConnection.ClearAllPools();
    long targetMovieId;
    using (var conn = OpenReadOnly(dbPath))
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM movies WHERE sourceId = $s AND remoteId = $r;";
        cmd.Parameters.AddWithValue("$s", sourceId);
        cmd.Parameters.AddWithValue("$r", movies[0].Key.NativeId);
        targetMovieId = Convert.ToInt64(cmd.ExecuteScalar());
    }
    return new ProfileIsolationFixture
    {
        AlfaProfileId = alfa.Id,
        BetaProfileId = beta.Id,
        SourceId = sourceId,
        TargetTitle = movies[0].Name,
        TargetRemoteId = movies[0].Key.NativeId,
        TargetVodKey = movies[0].Key.Value,
        TargetMovieId = targetMovieId,
        Titles = movies.Select(m => m.Name).ToList(),
    };
}

static (bool Ok, long Value, string Log) QueryActiveProfileId(string dbPath)
{
    for (var attempt = 0; attempt < 10; attempt++)
    {
        try
        {
            using var conn = OpenReadOnly(dbPath);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT `value` FROM windows_meta WHERE `key` = 'active_profile_id';";
            var value = cmd.ExecuteScalar();
            if (value is null or DBNull)
            {
                return (false, -1, "active_profile_id missing");
            }
            var parsed = long.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out var id);
            return parsed ? (true, id, $"active_profile_id={id}") : (false, -1, $"active_profile_id unparseable: {value}");
        }
        catch (SqliteException ex) when ((ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6) && attempt < 9)
        {
            Thread.Sleep(250);
        }
        catch (SqliteException ex)
        {
            return (false, -1, $"sqlite error {ex.SqliteErrorCode}: {ex.Message}");
        }
    }
    return (false, -1, "sqlite busy/locked persisted across retries");
}

static (bool Ok, int Total, int Target, string Log) QueryProfileCounts(string dbPath, long profileId, ProfileIsolationFixture fx)
{
    for (var attempt = 0; attempt < 10; attempt++)
    {
        try
        {
            using var conn = OpenReadOnly(dbPath);
            using var totalCmd = conn.CreateCommand();
            totalCmd.CommandText = "SELECT COUNT(*) FROM favorites WHERE profileId = $p;";
            totalCmd.Parameters.AddWithValue("$p", profileId);
            var total = Convert.ToInt32(totalCmd.ExecuteScalar());
            using var targetCmd = conn.CreateCommand();
            targetCmd.CommandText = """
                SELECT COUNT(*) FROM favorites f JOIN movies m ON m.id = f.itemId
                WHERE f.profileId = $p AND f.mediaType = 'MOVIE' AND m.sourceId = $s AND m.remoteId = $r;
                """;
            targetCmd.Parameters.AddWithValue("$p", profileId);
            targetCmd.Parameters.AddWithValue("$s", fx.SourceId);
            targetCmd.Parameters.AddWithValue("$r", fx.TargetRemoteId);
            var target = Convert.ToInt32(targetCmd.ExecuteScalar());
            return (true, total, target, $"profile={profileId} total={total} target={target} sourceId={fx.SourceId} remoteId={fx.TargetRemoteId}");
        }
        catch (SqliteException ex) when ((ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6) && attempt < 9)
        {
            Thread.Sleep(250);
        }
        catch (SqliteException ex)
        {
            return (false, -1, -1, $"sqlite error {ex.SqliteErrorCode}: {ex.Message}");
        }
    }
    return (false, -1, -1, "sqlite busy/locked persisted across retries");
}

static bool VerifyProfileIsolationFixture(string dbPath, ProfileIsolationFixture fx, out string detail)
{
    try
    {
        var active = QueryActiveProfileId(dbPath);
        var alfa = QueryProfileCounts(dbPath, fx.AlfaProfileId, fx);
        var beta = QueryProfileCounts(dbPath, fx.BetaProfileId, fx);
        using var conn = OpenReadOnly(dbPath);
        long ScalarLong(string sql, Action<SqliteCommand>? bind = null)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            bind?.Invoke(cmd);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        var profiles = ScalarLong("SELECT COUNT(*) FROM profiles;");
        var movies = ScalarLong("SELECT COUNT(*) FROM movies WHERE sourceId = $s;", c => c.Parameters.AddWithValue("$s", fx.SourceId));
        var trending = ScalarLong("SELECT COUNT(*) FROM trending_items WHERE sourceId = $s;", c => c.Parameters.AddWithValue("$s", fx.SourceId));
        var favorites = ScalarLong("SELECT COUNT(*) FROM favorites;");
        var names = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name, IFNULL(pinHash, '') FROM profiles ORDER BY id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                names.Add($"{reader.GetInt64(0)}:{reader.GetString(1)}:pinLen={reader.GetString(2).Length}");
            }
        }
        string? tmdbKey = null;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT `value` FROM windows_meta WHERE `key` = 'vod.tmdbKey';";
            tmdbKey = cmd.ExecuteScalar() as string;
        }
        var expectedNames = $"{fx.AlfaProfileId}:Alfa:pinLen=0,{fx.BetaProfileId}:Beta:pinLen=0";
        var ok = active.Ok && active.Value == fx.AlfaProfileId
            && alfa.Ok && alfa.Total == 1 && alfa.Target == 1
            && beta.Ok && beta.Total == 0 && beta.Target == 0
            && profiles == 2 && movies == 4 && trending == 4 && favorites == 1
            && string.Join(",", names) == expectedNames
            && !string.IsNullOrWhiteSpace(tmdbKey);
        detail = $"profiles={profiles} [{string.Join(",", names)}] movies={movies} trending_items={trending} favorites={favorites} "
            + $"active={active.Log} alfa(total={alfa.Total},target={alfa.Target},ok={alfa.Ok}) beta(total={beta.Total},target={beta.Target},ok={beta.Ok}) "
            + $"tmdbKey={(string.IsNullOrWhiteSpace(tmdbKey) ? "missing" : "present")} sourceId={fx.SourceId} targetMovieId={fx.TargetMovieId} vodKey={fx.TargetVodKey}";
        return ok;
    }
    catch (Exception ex)
    {
        detail = $"verify failed: {ex.Message}";
        return false;
    }
}

static Options ParseArgs(string[] args)
{
    var o = new Options();
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--app-build" when i + 1 < args.Length: o.AppBuildDir = args[++i]; break;
            case "--evidence-dir" when i + 1 < args.Length: o.EvidenceDir = args[++i]; break;
            case "--timeout-seconds" when i + 1 < args.Length && int.TryParse(args[++i], out var t) && t > 0: o.TimeoutSeconds = t; break;
            case "--keep-temp": o.KeepTemp = true; break;
            case "--dry-run": o.DryRun = true; break;
            case "--simulate-blocked-desktop": o.SimulateBlockedDesktop = true; break;
            case "--scenario" when i + 1 < args.Length: o.Scenario = args[++i]; break;
            case "--help" or "-h":
                Console.WriteLine("Usage: RealMainWindowHarness [--scenario launch-capture|hero-favorite] [--app-build <dir>] [--evidence-dir <dir>] [--timeout-seconds <n>] [--keep-temp] [--dry-run] [--simulate-blocked-desktop]");
                break;
            default:
                Console.WriteLine($"unknown argument ignored: {args[i]}");
                break;
        }
    }
    return o;
}

internal sealed class Options
{
    public string? AppBuildDir { get; set; }
    public string? EvidenceDir { get; set; }
    public int TimeoutSeconds { get; set; } = 60;
    public bool KeepTemp { get; set; }
    public bool DryRun { get; set; }
    public bool SimulateBlockedDesktop { get; set; }
    public string Scenario { get; set; } = "launch-capture";
}

internal sealed class RunResult
{
    public string Step { get; set; } = "11B.1";
    public string Status { get; set; } = "FAILED";
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset? FinishedAtUtc { get; set; }
    public string EvidenceDir { get; set; } = "";
    public bool KeepTemp { get; set; }
    public bool SimulateBlockedDesktop { get; set; }
    public bool DesktopCheck { get; set; }
    public bool DesktopBlocked { get; set; }
    public string? BlockReason { get; set; }
    public string? GitHead { get; set; }
    public string? AppBuildDir { get; set; }
    public string? StageDir { get; set; }
    public string? StagedExePath { get; set; }
    public string? StagedDbPath { get; set; }
    public Dictionary<string, bool>? NativeDeps { get; set; }
    public int? ProcessId { get; set; }
    public string? ProcessMainModulePath { get; set; }
    public string? WindowHandle { get; set; }
    public string? WindowTitle { get; set; }
    public string? WindowClass { get; set; }
    public RectInfo? WindowRect { get; set; }
    public RectInfo? ClientRectScreen { get; set; }
    public uint? Dpi { get; set; }
    public bool AdaptiveShellViaUia { get; set; }
    public string? AdaptiveShellDetail { get; set; }
    public string? ScreenshotPath { get; set; }
    public string? ScreenshotSha256 { get; set; }
    public int ScreenshotWidth { get; set; }
    public int ScreenshotHeight { get; set; }
    public bool ScreenshotNonUniform { get; set; }
    public string? ShutdownDetail { get; set; }
    public int? ProcessExitCode { get; set; }
    public Dictionary<string, string> Checks { get; set; } = new();
    public List<string> Notes { get; set; } = [];
    public string? Error { get; set; }
    public string? StdOutTail { get; set; }
    public string? StdErrTail { get; set; }
    public string? ErrosLogTail { get; set; }
    public string? DataDirListing { get; set; }
    public string Scenario { get; set; } = "launch-capture";
    public List<Checkpoint> Checkpoints { get; set; } = [];
    public long? FixtureProfileId { get; set; }
    public long? FixtureSourceId { get; set; }
    public long? FixtureMovieId { get; set; }
    public string? FixtureTargetTitle { get; set; }
    public string? FixtureTargetRemoteId { get; set; }
    public string? HeroTitleAtClick { get; set; }
    public string? DbQueryLog { get; set; }
}

internal sealed class Checkpoint
{
    public string Id { get; set; } = "";
    public DateTimeOffset TimestampUtc { get; set; }
    public int? ProcessId { get; set; }
    public string? WindowHandle { get; set; }
    public long? ProfileId { get; set; }
    public string? HeroIdentity { get; set; }
    public string? FavoriteExpected { get; set; }
    public string? FavoriteObserved { get; set; }
    public string? SqliteResult { get; set; }
    public long? ActiveProfileExpected { get; set; }
    public long? ActiveProfileObserved { get; set; }
    public long? AlfaFavoriteTotal { get; set; }
    public long? AlfaTargetCount { get; set; }
    public long? BetaFavoriteTotal { get; set; }
    public long? BetaTargetCount { get; set; }
    public string? UiObservation { get; set; }
    public string? ScreenshotPath { get; set; }
    public string? ScreenshotSha256 { get; set; }
    public string Status { get; set; } = "";
}

internal readonly record struct RectInfo(int Left, int Top, int Width, int Height)
{
    public static RectInfo Of(rect_ r) => new(r.Left, r.Top, r.Width, r.Height);
}

[StructLayout(LayoutKind.Sequential)]
internal struct rect_
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
    public rect_(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; }
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

internal static class Native
{
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr OpenInputDesktop();
    [DllImport("user32.dll", SetLastError = true)] public static extern bool CloseDesktop(IntPtr hDesk);
    [DllImport("user32.dll")] public static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool GetWindowRect(IntPtr hWnd, out rect_ lpRect);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool GetClientRect(IntPtr hWnd, out rect_ lpRect);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll", SetLastError = true)] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetCursorPos(int x, int y);
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public MOUSEINPUT mi; }
    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint cInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool GetCursorPos(out POINT lpPoint);

    public static void DragWithSendInput(int startX, int startY, int endX, int endY, int steps)
    {
        var screenW = GetSystemMetrics(0); var screenH = GetSystemMetrics(1);
        static int Norm(int v, int max) => (int)Math.Round(v * 65535.0 / Math.Max(1, max));
        var inputs = new List<INPUT>();
        void AddMove(int x, int y) => inputs.Add(new INPUT { type = 0, mi = new MOUSEINPUT { dx = Norm(x, screenW), dy = Norm(y, screenH), mouseData = 0, dwFlags = 0x8000 /* ABSOLUTE */ | 0x0001 /* MOVE */, time = 0, dwExtraInfo = UIntPtr.Zero } });
        void AddButton(uint flags) => inputs.Add(new INPUT { type = 0, mi = new MOUSEINPUT { dx = Norm(startX, screenW), dy = Norm(startY, screenH), mouseData = 0, dwFlags = flags, time = 0, dwExtraInfo = UIntPtr.Zero } });
        AddMove(startX, startY);
        AddButton(0x0002);
        for (var i = 1; i <= steps; i++)
        {
            AddMove(startX + (endX - startX) * i / steps, startY + (endY - startY) * i / steps);
        }
        AddButton(0x0004);
        SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, UIntPtr dwData, UIntPtr dwExtraInfo);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_SHOWWINDOW = 0x0040;

    public static void BringToForeground(IntPtr hWnd)
    {
        ShowWindow(hWnd, 9 /* SW_RESTORE */);
        // Alt-key press releases the foreground lock for this process (standard Win32 workaround).
        keybd_event(0x12 /* VK_MENU */, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, 0x0002 /* KEYEVENTF_KEYUP */, UIntPtr.Zero);
        var foreground = GetForegroundWindow();
        var fgThread = GetWindowThreadProcessId(foreground, out _);
        var currentThread = GetCurrentThreadId();
        var attached = false;
        if (fgThread != 0 && fgThread != currentThread)
        {
            attached = AttachThreadInput(currentThread, fgThread, true);
        }
        _ = SetForegroundWindow(hWnd);
        _ = BringWindowToTop(hWnd);
        if (attached) AttachThreadInput(currentThread, fgThread, false);
        // Pin on top only for the capture; removed by RemoveTopmost right after capture.
        SetWindowPos(hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
    }

    public static void RemoveTopmost(IntPtr hWnd)
    {
        SetWindowPos(hWnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
    }

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }

    public static string GetWindowText(IntPtr hWnd)
    {
        var len = GetWindowTextLength(hWnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        _ = GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string GetClassName(IntPtr hWnd)
    {
        var sb = new StringBuilder(512);
        _ = GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static bool TryGetWindowRect(IntPtr hWnd, out rect_ rect) => GetWindowRect(hWnd, out rect);
    public static bool TryGetClientRect(IntPtr hWnd, out rect_ rect) => GetClientRect(hWnd, out rect);

    public static bool ClientToScreen(IntPtr hWnd, int x, int y, out POINT screenPoint)
    {
        var pt = new POINT { X = x, Y = y };
        var ok = ClientToScreen(hWnd, ref pt);
        screenPoint = pt;
        return ok;
    }
}

internal sealed record MovieSeed(string RemoteId, string Title, long MovieId);

internal sealed class SeededFixture
{
    public long SourceId { get; set; }
    public long ProfileId { get; set; }
    public List<MovieSeed> Movies { get; set; } = [];
}

internal sealed record FavoriteQuery(int Total, bool TargetPresent, string Log);

internal sealed class ProfileIsolationFixture
{
    public long AlfaProfileId { get; set; }
    public long BetaProfileId { get; set; }
    public long SourceId { get; set; }
    public string TargetTitle { get; set; } = "";
    public string TargetRemoteId { get; set; } = "";
    public string TargetVodKey { get; set; } = "";
    public long TargetMovieId { get; set; }
    public List<string> Titles { get; set; } = [];
}
