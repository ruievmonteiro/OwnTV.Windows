using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using OwnTV.Infrastructure.Storage;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App;

public partial class App : WpfApplication
{
    private static AppServices? _services;

    private static TranslationSource T => TranslationSource.Instance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // One class handler covers the main window, secondary windows, dialogs and Popup trees.
        BackNavigation.Register();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // Fail-closed isolation: test/capture launches must never resolve to the real profile.
        // Checked before any capture branch, directory creation or AppServices initialization.
        try
        {
            AppPaths.EnsureIsolatedForTestMode(e.Args);
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Debug.WriteLine(ex.Message);
            Shutdown(86);
            return;
        }

        // Opt-in off-screen screenshot of the isolated prototype (--adaptive-shell-capture /
        // --capture-screenshot). Also before AppServices.CreateAsync: no database, storage,
        // service, window activation or screen-pixel read is involved; the process renders the
        // preview in-process and exits with a status code. Normal and preview startup unchanged.
        if (AdaptiveShellCapture.TryParse(e.Args, out var captureOutput, out var captureWidthDip, out var captureHeightDip, out var captureHeroIndex, out var captureError))
        {
            if (captureError is not null)
            {
                Debug.WriteLine("adaptive-shell-capture: " + captureError);
                Console.WriteLine("adaptive-shell-capture: " + captureError);
                Shutdown(2);
                return;
            }

            _ = CaptureAndShutdownAsync(captureOutput, captureWidthDip, captureHeightDip, captureHeroIndex);
            return;
        }

        // Opt-in off-screen screenshot of the REAL HOME integration host (--real-home-capture / --capture-real-home).
        // This window loads REAL data via AppServices, so it requires a database and may take longer.
        if (AdaptiveShellCapture.TryParseRealHomeCapture(e.Args, out var realHomeOutput, out var realHomeWidthDip, out var realHomeHeightDip, out var realHomeHeroIndex, out var realHomeMode, out var realHomeError))
        {
            if (realHomeError is not null)
            {
                Debug.WriteLine("real-home-capture: " + realHomeError);
                Console.WriteLine("real-home-capture: " + realHomeError);
                Shutdown(2);
                return;
            }

            _ = CaptureRealHomeAndShutdownAsync(realHomeOutput, realHomeWidthDip, realHomeHeightDip, realHomeHeroIndex, realHomeMode);
            return;
        }
        // Opt-in isolated shell prototype (--adaptive-shell-preview). Intentionally before
        // AppServices.CreateAsync so no database, storage or service is touched. Normal
        // preview startup unchanged when the argument is absent.
        if (e.Args.Any(arg => string.Equals(arg, "--adaptive-shell-preview", StringComparison.Ordinal)))
        {
            var preview = new AdaptiveShellPreviewWindow();
            MainWindow = preview;
            UiThemeService.Apply(new GeneralSettings());
            preview.Show();
            return;
        }

        // Opt-in isolated real-data integration host (--real-home-integration). Unlike the mock
        // preview above, the window itself creates and owns its AppServices instance (and applies
        // the real settings theme after creation), so no services are created here. Normal
        // startup below is unchanged when the argument is absent.
        if (e.Args.Any(arg => string.Equals(arg, "--real-home-integration", StringComparison.Ordinal)))
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            var realHomeWindow = new RealHomeIntegrationWindow();
            MainWindow = realHomeWindow;
            realHomeWindow.Show();
            return;
        }

        Directory.CreateDirectory(AppPaths.DataRoot);

        AppServices services;
        try
        {
            // One-time, indexed DDL; awaited (not blocked) so a broken schema never opens the window.
            services = await AppServices.CreateAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao migrar a base de dados", ex);
            MessageBox.Show(
                T.Get("App.DatabaseError", ex.Message),
                "OwnTV",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        _services = services;
        services.GeneralSettingsChanged += OnGeneralSettingsChanged;

        // --adaptive-shell-integration is a MainWindow opt-in flag, not a headless CLI
        // switch: exempt it so startup reaches MainWindow, which reads the flag itself.
        if (e.Args.Length > 0
            && e.Args[0].StartsWith("--", StringComparison.Ordinal)
            && !string.Equals(e.Args[0], "--adaptive-shell-integration", StringComparison.Ordinal))
        {
            Shutdown(await RunCliAsync(services, e.Args).ConfigureAwait(true));
            return;
        }

        var window = new MainWindow(services);
        MainWindow = window;
        UiThemeService.Apply(services.GeneralSettings);
        window.Show();

        // The endpoint never blocks the catalog window; a port conflict only disables pairing.
        _ = services.StartSyncAsync();
        // One-shot refresh at startup only: no polling or background service is started.
        _ = services.RefreshDueEpgSourcesAsync();
        _ = services.RefreshDuePlaylistsAsync();
        services.QueueTrendingRefresh();

        _ = CheckUpdatesOnStartupAsync(services);
    }

    private async Task CaptureAndShutdownAsync(string outputPath, int widthDip, int heightDip, int heroIndex)
    {
        var exitCode = 1;
        try
        {
            exitCode = await AdaptiveShellCapture.CaptureAsync(outputPath, widthDip, heightDip, heroIndex).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"adaptive-shell-capture failed: {ex}");
            Console.WriteLine($"adaptive-shell-capture failed: {ex.Message}");
            try { File.AppendAllText(Path.GetFullPath(outputPath) + ".capture.txt", "FAIL exception: " + ex + Environment.NewLine); } catch (Exception) { }
        }

        Shutdown(exitCode);
    }

    private async Task CaptureRealHomeAndShutdownAsync(string outputPath, int widthDip, int heightDip, int heroIndex, AdaptiveShellCapture.RealHomeCaptureMode mode)
    {
        var exitCode = 1;
        try
        {
            exitCode = await AdaptiveShellCapture.CaptureRealHomeAsync(outputPath, widthDip, heightDip, heroIndex, mode).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"real-home-capture failed: {ex}");
            Console.WriteLine($"real-home-capture failed: {ex.Message}");
            try { File.AppendAllText(Path.GetFullPath(outputPath) + ".capture.txt", "FAIL exception: " + ex + Environment.NewLine); } catch (Exception) { }
        }

        Shutdown(exitCode);
    }
    private static void OnGeneralSettingsChanged(object? sender, GeneralSettings settings) =>
        UiThemeService.Apply(settings);

    private async Task CheckUpdatesOnStartupAsync(AppServices services)
    {
        try
        {
            if (!UpdateDistribution.UpdatesEnabled)
            {
                return;
            }

            if (!services.UpdateSettings.AutoCheckEnabled)
            {
                return;
            }

            var elapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - services.UpdateSettings.LastCheckUtcMs;
            if (services.UpdateSettings.LastCheckUtcMs > 0 && elapsed < TimeSpan.FromHours(6).TotalMilliseconds)
            {
                return;
            }

            // No tray notification: this only refreshes the last-check timestamp.
            await services.GetLatestReleaseAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao verificar atualizações no arranque", ex);
        }
    }

    private void OnDispatcherUnhandledException(
        object sender,
        System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        AppLogger.Log("Exceção não tratada na interface", e.Exception);
        MessageBox.Show(
            T.Get("App.UnexpectedError", e.Exception.Message),
            "OwnTV",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        AppLogger.Log("Exceção não tratada no processo", e.ExceptionObject as Exception);

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLogger.Log("Tarefa sem observação de exceção", e.Exception);
        e.SetObserved();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        BackNavigation.Unregister();
        if (_services is not null)
        {
            _services.GeneralSettingsChanged -= OnGeneralSettingsChanged;
            _services.ResetLocks();
        }
        _services?.DisposeAsync().GetAwaiter().GetResult();
        _services = null;
        base.OnExit(e);
    }

    /// <summary>
    /// Headless switches used to seed and measure the catalog without clicking:
    /// <c>--seed-synthetic [count]</c>, <c>--stats</c>, <c>--query-bench</c>,
    /// <c>--reimport-stalker</c> and <c>--protocol-probe [deviceId|all] [outputDir]</c>.
    /// </summary>
    private static async Task<int> RunCliAsync(AppServices services, string[] args)
    {
        switch (args[0])
        {
            case "--protocol-probe":
                return ProtocolProbe.Run(services, args);

            case "--seed-synthetic":
            {
                var count = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 50_000;
                using var content = new MemoryStream(Encoding.UTF8.GetBytes(SyntheticPlaylist.Build(count)));
                var result = await services.Importer
                    .ImportAsync(new PlaylistImportRequest("Sintético 50k", Content: content))
                    .ConfigureAwait(false);
                Console.WriteLine($"seeded={result.Channels} categories={result.Categories} elapsedMs={result.Duration.TotalMilliseconds:0}");
                return 0;
            }

            case "--stats":
            {
                var counts = await services.Stats.GetCountsAsync(CancellationToken.None).ConfigureAwait(false);
                Console.WriteLine($"sources={counts.Sources} categories={counts.Categories} channels={counts.Channels}");
                return 0;
            }

            case "--reimport-stalker":
            {
                var sources = (await services.Sources.ListAsync(CancellationToken.None).ConfigureAwait(false))
                    .Where(source => string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (sources.Length == 0)
                {
                    Console.WriteLine("no stalker sources");
                    return 1;
                }

                var failed = false;
                foreach (var source in sources)
                {
                    try
                    {
                        var result = await services.ResyncSourceAsync(source.Id).ConfigureAwait(false);
                        Console.WriteLine(
                            $"reimported={source.Name} channels={result.Channels.Channels} categories={result.Channels.Categories} movies={result.Vod.Titles} episodes={result.Vod.Episodes} elapsedMs={result.Channels.Duration.TotalMilliseconds:0}");
                        foreach (var warning in result.Vod.Warnings)
                        {
                            Console.WriteLine($"warning={source.Name} {warning}");
                        }
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        Console.WriteLine($"failed={source.Name} error={ex.Message}");
                    }
                }

                return failed ? 1 : 0;
            }

            case "--query-bench":
            {
                var stopwatch = Stopwatch.StartNew();
                var count = 0;
                var enumerator = services.Channels
                    .StreamAsync(new ChannelFilter(null, null, null, PageSize: 2000), CancellationToken.None)
                    .GetAsyncEnumerator(CancellationToken.None);

                try
                {
                    while (await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        count++;
                    }
                }
                finally
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }

                stopwatch.Stop();
                Console.WriteLine($"channels={count} elapsedMs={stopwatch.ElapsedMilliseconds}");
                return 0;
            }

            default:
                Console.WriteLine("unknown switch: " + args[0]);
                return 2;
        }
    }
}
