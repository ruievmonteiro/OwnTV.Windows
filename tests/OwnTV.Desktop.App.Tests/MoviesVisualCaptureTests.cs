using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
/// Renders the real <see cref="MoviesView"/> off-screen (STA + RenderTargetBitmap) in an isolated
/// child process against a temporary seeded database (explicit temp dbPath; services are built
/// before the STA thread starts). Two hard rules from the P2 incident apply:
///  - the child must never run the real App.OnStartup (production database + MainWindow modal),
///    so this dispatcher is NEVER pumped: MoviesView's collections are populated synchronously
///    via reflection (mirroring RefreshCoreAsync's applied state) instead of awaiting RefreshAsync;
///  - the Application created here stays inside the child process, so later suite tests are
///    not poisoned by a shut-down/absent Application.Current.
/// PNGs land under %TEMP%\owntv-capture for visual comparison with the Android Movies screen.
/// </summary>
public sealed class MoviesVisualCaptureTests
{
    private const int WidthDip = 1280;
    private const int HeightDip = 800;
    private const string ChildEnvVar = "OWNtv_MOVIES_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void Movies_RendersOffscreenWithSeededTempDatabase()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");
    private static string RootPath => Path.Combine(CaptureDir, "windows-movies.png");
    private static string PreviewPath => Path.Combine(CaptureDir, "windows-movies-preview.png");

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
            Arguments = $"-class {typeof(MoviesVisualCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", typeof(MoviesVisualCaptureTests).Name);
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
        Assert.True(File.Exists(RootPath), $"Movies capture missing: {RootPath}");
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
        var errorLog = Path.Combine(CaptureDir, "movies-child-unhandled.txt");
        Directory.CreateDirectory(CaptureDir);
        try { File.WriteAllText(errorLog, string.Empty); } catch { /* best effort */ }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(errorLog, "AppDomain: " + e.ExceptionObject + Environment.NewLine); } catch { }
        };

        var tempDir = Path.Combine(Path.GetTempPath(), "owntv-capture",
            "movies-capture-" + Guid.NewGuid().ToString("N"));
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

                var view = new MoviesView(services, VodKind.Movie);
                var host = HostOffscreen(view);

                PopulateSynchronously(view);
                host.UpdateLayout();
                Assert.True(view.HasSnapshot, "MoviesView snapshot was not applied by the harness.");
                var posterItems = (System.Windows.Controls.ListBox)view.FindName("PosterItems");
                Assert.True(posterItems.Items.Count > 0, "MoviesView poster rows were not built by the harness.");

                // Rating chip carries the numeric value next to the star (Mobile
                // StageRatingChip), and grid cards are title-only (no meta line).
                var chipValues = FindVisualChildren<TextBlock>(view)
                    .Where(b => b.Text == "9.2" && b.Visibility == Visibility.Visible)
                    .ToArray();
                Assert.NotEmpty(chipValues);
                var metaLines = FindVisualChildren<TextBlock>(view)
                    .Where(b => b.Text.StartsWith("2019 ·", StringComparison.Ordinal))
                    .ToArray();
                Assert.Empty(metaLines);

                RenderToPng(host, RootPath);

                // Selected-title presentation (S2 detail pane): invoke the presenter with the
                // first synthetic title when the method exists; before S2 this is a no-op skip.
                var presenter = typeof(MoviesView)
                    .GetMethod("ShowPreview", BindingFlags.NonPublic | BindingFlags.Instance);
                if (presenter is not null)
                {
                    presenter.Invoke(view, new object[] { SyntheticTitles(1)[0] });
                    host.UpdateLayout();
                    RenderToPng(host, PreviewPath);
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

    /// <summary>
    /// Mirrors RefreshCoreAsync's applied state without awaiting the async load (which would
    /// require pumping this dispatcher — see class summary): injects the synthetic titles into
    /// the view's private collections, runs its synchronous row layout, and sets the same
    /// crumb/count/subtitle/category texts RefreshCoreAsync would set.
    /// </summary>
    private static void PopulateSynchronously(MoviesView view)
    {
        var titles = SyntheticTitles(1);
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var viewType = typeof(MoviesView);

        var cards = (ObservableCollection<VodCard>)viewType.GetField("_cards", flags)!.GetValue(view)!;
        var titlesByKey = (Dictionary<VodKey, VodTitle>)viewType.GetField("_titles", flags)!.GetValue(view)!;
        cards.Clear();
        titlesByKey.Clear();
        foreach (var title in titles)
        {
            titlesByKey[title.Key] = title;
            // One favourite so the card's favourite badge is exercised in the capture.
            cards.Add(new VodCard(title, title.Key.Value.EndsWith("movie:3"), null));
        }

        viewType.GetField("_total", flags)!.SetValue(view, titles.Length);
        viewType.GetField("_offset", flags)!.SetValue(view, titles.Length);
        viewType.GetField("_hasMore", flags)!.SetValue(view, false);
        viewType.GetProperty("HasSnapshot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(view, true);
        viewType.GetMethod("UpdatePosterRows", flags)!.Invoke(view, null);

        var t = TranslationSource.Instance;
        var allLabel = t.Get("Movies.All");
        ((TextBlock)view.FindName("CrumbText")).Text =
            string.Format(System.Globalization.CultureInfo.CurrentCulture, "{0} · {1}", allLabel, t.Get("Movies.Count", titles.Length));
        ((TextBlock)view.FindName("CountText")).Text = t.Get("Movies.Count", titles.Length);
        ((TextBlock)view.FindName("SubtitleText")).Text =
            string.Format(System.Globalization.CultureInfo.CurrentCulture, "{0} · {1}", t.Get("Movies.Title"), allLabel);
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
        // Deliberately no SelectedItem: it would raise SelectionChanged -> async refresh on
        // this unpumped STA thread (thread-affinity fatal). The panel is collapsed here anyway.
    }

    private static VodTitle[] SyntheticTitles(long sourceId)
    {
        // Null poster URLs: the capture must not depend on the network; cards render their
        // gradient/monogram placeholders, which is exactly the offline look being compared.
        var titles = new List<VodTitle>();
        for (var i = 1; i <= 14; i++)
        {
            var category = i switch { <= 5 => "Action", <= 10 => "Comedy", _ => "Drama" };
            titles.Add(new VodTitle(
                new VodKey(sourceId, "movie:" + i),
                VodKind.Movie,
                $"{category} Movie {i}",
                category,
                "http://test/movie" + i + ".mp4",
                PosterUrl: null,
                BackdropUrl: null,
                Year: 2018 + i,
                Rating: 9.5 - i * 0.3,
                DurationSecs: 5400 + i * 300,
                Plot: "Synopsis for the " + category + " title number " + i +
                      ", long enough to wrap over several lines in the detail pane.",
                GenresJson: "[\"" + category + "\",\"Thriller\"]",
                AddedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - i * 86400000L));
        }

        return titles.ToArray();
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
        await writer.ReplaceSourceAsync(sourceId, "Test Source", SyntheticTitles(sourceId), [], CancellationToken.None);
    }

    private static void DisposeQuietly(AppServices services) =>
        services.DisposeAsync().GetAwaiter().GetResult();

    private static Border HostOffscreen(MoviesView view)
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
