using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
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
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Renders the real <see cref="MoviesView"/> in Series mode off-screen (STA + RenderTargetBitmap)
/// in an isolated child process against a temporary seeded database (explicit temp dbPath built
/// before the STA thread starts). The child never pumps its dispatcher (see
/// SettingsVisualCaptureTests for the OnStartup incident this avoids): the view's collections are
/// populated synchronously via reflection, mirroring RefreshCoreAsync's applied state. The
/// preview pane carries no inline episodes (19.6 parity with Mobile's side card).
/// PNGs land under %TEMP%\owntv-capture for visual comparison with the Android Series screen.
/// </summary>
public sealed class SeriesVisualCaptureTests
{
    private const int WidthDip = 1280;
    private const int HeightDip = 800;
    private const string ChildEnvVar = "OWNtv_SERIES_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Series_RendersOffscreenWithSeededTempDatabase()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string RootPath => Path.Combine(CaptureDir, "windows-series.png");
    private static string PreviewPath => Path.Combine(CaptureDir, "windows-series-preview.png");
    private static string DetailPath => Path.Combine(CaptureDir, "windows-series-detail.png");

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var stale in new[] { RootPath, PreviewPath, DetailPath })
        {
            try { File.Delete(stale); } catch { /* best effort */ }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(SeriesVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(SeriesVisualCaptureTests).Name);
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
        Assert.True(File.Exists(RootPath), $"Series capture missing: {RootPath}");
        Assert.True(File.Exists(DetailPath), $"Series detail capture missing: {DetailPath}");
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
        var errorLog = Path.Combine(CaptureDir, "series-child-unhandled.txt");
        Directory.CreateDirectory(CaptureDir);
        try { File.WriteAllText(errorLog, string.Empty); } catch { /* best effort */ }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(errorLog, "AppDomain: " + e.ExceptionObject + Environment.NewLine); } catch { }
        };

        var tempDir = Path.Combine(Path.GetTempPath(), "owntv-capture",
            "series-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "core.db");

        var services = CreateIsolatedServices(dbPath);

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

                var view = new MoviesView(services, VodKind.Series);
                var host = HostOffscreen(view);

                PopulateSynchronously(view);
                host.UpdateLayout();
                Assert.True(view.HasSnapshot, "Series snapshot was not applied by the harness.");
                var posterItems = (ListBox)view.FindName("PosterItems");
                Assert.True(posterItems.Items.Count > 0, "Series poster rows were not built by the harness.");

                RenderToPng(host, RootPath);

                // Selected-series presentation: invoke the presenter with the first synthetic
                // series. 19.6 parity: the two-pane card carries NO inline episode list
                // (Mobile LibraryTitleCard); episodes live on the detail overlay only.
                var presenter = typeof(MoviesView)
                    .GetMethod("ShowPreview", BindingFlags.NonPublic | BindingFlags.Instance);
                if (presenter is not null)
                {
                    var series = SyntheticSeries(1)[0];
                    presenter.Invoke(view, new object[] { series });
                    host.UpdateLayout();
                    var episodeTexts = FindVisualChildren<TextBlock>(view)
                        .Where(t => t.Text.Contains("Pilot", StringComparison.Ordinal))
                        .ToArray();
                    Assert.Empty(episodeTexts);
                    RenderToPng(host, PreviewPath);

                    // Detail overlay (episodes screen): inject EpisodeCards built with
                    // the production line builder, then render. LoadAsync continuations
                    // cannot run on this unpumped thread, so the injected state stands.
                    var detail = new MovieDetailView(
                        services, series,
                        play: (item, episode, start) => Task.CompletedTask,
                        trailer: item => Task.CompletedTask,
                        favoriteChanged: (item, favorite) => Task.CompletedTask,
                        download: item => Task.CompletedTask,
                        metadata: item => Task.CompletedTask,
                        close: () => { },
                        back: () => { },
                        more: item => { });
                    var detailFlags = BindingFlags.NonPublic | BindingFlags.Instance;
                    var detailType = typeof(MovieDetailView);
                    var buildLine = detailType.GetMethod("BuildEpisodeLine", BindingFlags.NonPublic | BindingFlags.Static)!;
                    var cards = SyntheticEpisodes(series.Key).Select(episode =>
                    {
                        var resume = episode.NativeId == "ep2" ? 1500L : 0L;
                        var duration = episode.DurationSecs ?? 0;
                        var watched = duration > 0 && resume >= duration * 0.95;
                        return new EpisodeCard(
                            episode,
                            episode.Name,
                            episode.EpisodeNumber.ToString(CultureInfo.CurrentCulture),
                            episode.StillUrl,
                            episode.SeasonNumber == 0
                                ? TranslationSource.Instance.Get("Movies.Special")
                                : "S" + episode.SeasonNumber.ToString(CultureInfo.CurrentCulture),
                            duration > 0 && resume > 0 ? Math.Clamp(resume * 100.0 / duration, 0, 100) : 0,
                            (string)buildLine.Invoke(null, [episode, duration, resume, watched])!,
                            episode.Plot,
                            watched);
                    }).ToArray();
                    detailType.GetField("_episodeCards", detailFlags)!.SetValue(detail, cards);
                    detailType.GetField("_hasSeasonSelection", detailFlags)!.SetValue(detail, true);
                    detailType.GetField("_selectedSeason", detailFlags)!.SetValue(detail, 1);
                    detailType.GetMethod("RebuildSeasonBar", detailFlags)!
                        .Invoke(detail, [new[] { 1, 2 }]);
                    detailType.GetMethod("ApplySeasonFilter", detailFlags)!.Invoke(detail, null);
                    var detailHost = HostOffscreen(detail);
                    detailHost.UpdateLayout();
                    var ep2Line = FindVisualChildren<TextBlock>(detail)
                        .FirstOrDefault(t => t.Text.Contains("20 min", StringComparison.Ordinal));
                    Assert.NotNull(ep2Line);
                    RenderToPng(detailHost, DetailPath);
                }
            });
        }
        finally
        {
            DisposeQuietly(services);
            SqliteConnection.ClearAllPools();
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

    private static void PopulateSynchronously(MoviesView view)
    {
        var titles = SyntheticSeries(1);
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var viewType = typeof(MoviesView);

        var cards = (ObservableCollection<VodCard>)viewType.GetField("_cards", flags)!.GetValue(view)!;
        var titlesByKey = (Dictionary<VodKey, VodTitle>)viewType.GetField("_titles", flags)!.GetValue(view)!;
        cards.Clear();
        titlesByKey.Clear();
        foreach (var title in titles)
        {
            titlesByKey[title.Key] = title;
            // First series carries in-progress state so its tile progress bar is exercised.
            var progress = title.Key.NativeId == "series:1"
                ? new VodProgress(1, title.Key.Value, 2_400_000, 5_400_000, 0)
                : null;
            cards.Add(new VodCard(title, title.Key.NativeId == "series:2", progress));
        }

        viewType.GetField("_total", flags)!.SetValue(view, titles.Length);
        viewType.GetField("_offset", flags)!.SetValue(view, titles.Length);
        viewType.GetField("_hasMore", flags)!.SetValue(view, false);
        viewType.GetProperty("HasSnapshot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(view, true);
        viewType.GetMethod("UpdatePosterRows", flags)!.Invoke(view, null);

        var t = TranslationSource.Instance;
        var allLabel = t.Get("Movies.All");
        ((TextBlock)view.FindName("CrumbText")).Text =
            string.Format(CultureInfo.CurrentCulture, "{0} · {1}", allLabel, t.Get("Movies.Count", titles.Length));
        ((TextBlock)view.FindName("CountText")).Text = t.Get("Movies.Count", titles.Length);
        ((TextBlock)view.FindName("SubtitleText")).Text =
            string.Format(CultureInfo.CurrentCulture, "{0} · {1}", t.Get("Series.Title"), allLabel);
        ((TextBlock)view.FindName("EmptyText")).Visibility = Visibility.Collapsed;

        var itemType = typeof(MoviesView).GetNestedType("CategoryItem", BindingFlags.NonPublic)!;
        object MakeItem(string key, string name, int count) =>
            Activator.CreateInstance(itemType, key, name, count, false)!;
        var categories = new List<object>
        {
            MakeItem(VodCategoryKeys.All, allLabel, titles.Length),
            MakeItem(VodCategoryKeys.Favorites, t.Get("Movies.Favorites"), 0),
            MakeItem(VodCategoryKeys.History, t.Get("Movies.History"), 0),
        };
        foreach (var group in titles.GroupBy(title => title.CategoryName).OrderBy(group => group.Key))
        {
            categories.Add(MakeItem(group.Key, group.Key, group.Count()));
        }

        var categoryList = (ListBox)view.FindName("CategoryList");
        categoryList.ItemsSource = categories;
        // No SelectedItem: it would raise SelectionChanged -> async refresh on this unpumped thread.
    }

    private static VodTitle[] SyntheticSeries(long sourceId)
    {
        // Null artwork URLs: offline capture; tiles render the gradient/monogram placeholder.
        return
        [
            new VodTitle(
                new VodKey(sourceId, "series:1"), VodKind.Series, "Sci-Fi Series", "Sci-Fi",
                "http://test/series1.m3u8", PosterUrl: null, BackdropUrl: null,
                Year: 2023, Rating: 8.8, DurationSecs: 0,
                Plot: "A crew answers a distress signal from a ship lost since 2149.",
                GenresJson: "[\"Sci-Fi\",\"Drama\"]"),
            new VodTitle(
                new VodKey(sourceId, "series:2"), VodKind.Series, "Drama Series", "Drama",
                "http://test/series2.m3u8", PosterUrl: null, BackdropUrl: null,
                Year: 2022, Rating: 7.4, DurationSecs: 0,
                Plot: "Family drama across three generations.",
                GenresJson: "[\"Drama\"]"),
        ];
    }

    private static VodEpisode[] SyntheticEpisodes(VodKey seriesKey)
    {
        VodEpisode Ep(string id, int season, int number, string name, int durationSecs) =>
            new(id, seriesKey, season, number, name, "http://test/" + id + ".mp4",
                StillUrl: null, Plot: "Episode plot for " + name + ".", DurationSecs: durationSecs);

        return seriesKey.NativeId == "series:1"
            ?
            [
                Ep("ep1", 1, 1, "Pilot", 2700),
                Ep("ep2", 1, 2, "Launch", 2700),
                Ep("ep3", 1, 3, "Contact", 2820),
                Ep("ep4", 2, 1, "Return", 2760),
            ]
            :
            [
                Ep("d1", 1, 1, "Beginnings", 2400),
                Ep("d2", 1, 2, "The House", 2460),
            ];
    }

    private static AppServices CreateIsolatedServices(string dbPath)
    {
        var db = new MobileDatabase(dbPath);
        db.MigrateAsync(CancellationToken.None).GetAwaiter().GetResult();
        SeedAsync(dbPath).GetAwaiter().GetResult();
        SqliteConnection.ClearAllPools();
        return AppServices.CreateAsync(dbPath, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static async Task SeedAsync(string dbPath)
    {
        var seedDb = new MobileDatabase(dbPath);
        await using var connection = await seedDb.OpenAsync(CancellationToken.None);
        var sourceId = Convert.ToInt64(await connection.Command("""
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
            .Bind("$name", "Test Source")
            .Bind("$url", "http://test/playlist.m3u")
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
            .Bind("$catchupPreferHls", 0)
            .ExecuteScalarAsync());

        await connection.Command("""
            INSERT INTO profiles (name, isKids, pinHash, createdAt, avatarColor, avatarId)
            VALUES ($name, $kids, $pin, $created, $avatarColor, $avatarId)
            """)
            .Bind("$name", "Test Profile")
            .Bind("$kids", 0)
            .Bind("$pin", "")
            .Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$avatarColor", 0)
            .Bind("$avatarId", 0)
            .ExecuteScalarAsync();

        var writer = new MobileVodWriter(seedDb);
        var series = SyntheticSeries(sourceId);
        var episodes = series.SelectMany(s => SyntheticEpisodes(s.Key)).ToArray();
        await writer.ReplaceSourceAsync(sourceId, "Test Source", series, episodes, CancellationToken.None);
    }

    private static void DisposeQuietly(AppServices services) =>
        services.DisposeAsync().GetAwaiter().GetResult();

    private static Border HostOffscreen(UIElement view)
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

        // Synthetic posters are offline gradients (no artwork URLs), so colour variety is far
        // below a real library; >40 sampled colours plus the row-count assert in the caller
        // still guard against a blank/uniform render.
        Assert.True(colors.Count > 40, $"Render looks blank/uniform ({colors.Count} distinct sampled colors).");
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

        // NEVER pump this thread's dispatcher afterwards (see class summary): constructing
        // App is safe and its generated InitializeComponent loads App.xaml resources, but
        // executing real app startup (production database + MainWindow + modal error dialog
        // in this host) must never happen here. Rendering below is fully synchronous.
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
