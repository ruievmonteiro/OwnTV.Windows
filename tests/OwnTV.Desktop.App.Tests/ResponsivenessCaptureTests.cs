using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwnTV.Core.Domain;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Phase 18.6 responsiveness captures: the campaign-changed screens (Guide, Movies,
/// Player, Servers, Settings profiles leaf, Home) rendered off-screen in an isolated
/// child process at 1600x1000, then resized (same view instance, re-arranged) to
/// 1024x640 and 800x500. Synthetic data only (temp DBs via the real importers/stores,
/// synthetic presentation models); the dispatcher is never pumped.
/// </summary>
public sealed class ResponsivenessCaptureTests
{
    private const string ChildEnvVar = "OWNTV_RESP_CAPTURE_CHILD";
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(180);

    private static readonly (int W, int H, string Tag)[] Sizes =
    [
        (1600, 1000, "1600"),
        (1024, 640, "1024"),
        (800, 500, "800"),
    ];

    [Fact]
    public void ResponsiveScreens_RenderAtReducedSizes()
    {
        if (Environment.GetEnvironmentVariable(ChildEnvVar) == "1")
        {
            RunCaptureDirect();
            return;
        }

        SpawnChildCapture();
    }

    private static string CaptureDir => Path.Combine(Path.GetTempPath(), "owntv-capture");

    private static string PathFor(string screen, string tag) =>
        Path.Combine(CaptureDir, $"windows-resp-{screen}-{tag}.png");

    private static readonly string[] Screens = ["guide", "movies", "player", "servers", "profiles", "home", "picker", "live", "seriesdetail"];

    private static void SpawnChildCapture()
    {
        Directory.CreateDirectory(CaptureDir);
        foreach (var screen in Screens)
        {
            foreach (var (_, _, tag) in Sizes)
            {
                try { File.Delete(PathFor(screen, tag)); } catch { /* best effort */ }
            }
        }

        var exe = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe");
        Assert.True(File.Exists(exe), $"Test exe not found for child capture: {exe}");

        var start = new ProcessStartInfo(exe)
        {
            Arguments = $"-class {typeof(ResponsivenessCaptureTests).FullName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables[ChildEnvVar] = "1";
        var isolationRoot = Path.Combine(Path.GetTempPath(), "owntv-capture-data", nameof(ResponsivenessCaptureTests));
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
        foreach (var screen in Screens)
        {
            foreach (var (w, h, tag) in Sizes)
            {
                Assert.True(File.Exists(PathFor(screen, tag)), $"{screen}@{tag} capture missing");
                var decoder = new PngBitmapDecoder(new Uri(PathFor(screen, tag)), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                Assert.Equal(w, decoder.Frames[0].PixelWidth);
                Assert.Equal(h, decoder.Frames[0].PixelHeight);
            }
        }
    }

    private static string Tail(string text) =>
        text.Length <= 800 ? text : text[^800..];

    private static void RunCaptureDirect()
    {
        var errorLog = Path.Combine(CaptureDir, "resp-child-unhandled.txt");
        Directory.CreateDirectory(CaptureDir);
        try { File.WriteAllText(errorLog, string.Empty); } catch { /* best effort */ }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(errorLog, "AppDomain: " + e.ExceptionObject + Environment.NewLine); } catch { }
        };

        var tempDir = Path.Combine(Path.GetTempPath(), "owntv-capture",
            "resp-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "core.db");
        var ct = CancellationToken.None;

        var db = new MobileDatabase(dbPath);
        db.MigrateAsync(ct).GetAwaiter().GetResult();
        SeedGuideCatalog(db, ct);
        SeedServers(db, ct);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var services = AppServices.CreateAsync(dbPath, ct).GetAwaiter().GetResult();
        try
        {
            services.Profiles.CreateAsync("Bruno", isKids: false, null, ct).GetAwaiter().GetResult();
            services.Profiles.CreateAsync("Carla Kids", isKids: true, "1234", ct).GetAwaiter().GetResult();
            // Long-name profile (19.8): 26 chars, exercises tile/row truncation.
            services.Profiles.CreateAsync("Alexandrina Constantinopla", isKids: false, null, ct).GetAwaiter().GetResult();

            RunSta(() =>
            {
                EnsureApplicationResources();
                UiThemeService.Apply(services.GeneralSettings);
                CaptureGuide(services);
                CaptureMovies(services);
                CapturePlayer();
                CaptureServers(services);
                CaptureProfiles(services);
                CaptureHome();
                CapturePicker(services);
                CaptureLive();
                CaptureSeriesDetail(services);
            });
        }
        finally
        {
            services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { /* best effort */ }
        }
    }

    // --- Guide ---------------------------------------------------------------------------------------------

    private static void CaptureGuide(AppServices services)
    {
        var view = new GuideView(services);
        var host = HostAt(view, Sizes[0].W, Sizes[0].H);
        foreach (var (w, h, tag) in Sizes)
        {
            Resize(host, view, w, h);
            var timeScroll = (ScrollViewer)view.FindName("TimeScroll");
            var minuteWidth = Math.Clamp(timeScroll.ViewportWidth / 120.0, 2.0, 20.0);
            typeof(GuideView)
                .GetField("_minuteWidth", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(view, minuteWidth);
            view.RefreshAsync().GetAwaiter().GetResult();
            host.UpdateLayout();
            RenderToPng(host, PathFor("guide", tag), w, h);
        }
    }

    private static void SeedGuideCatalog(MobileDatabase db, CancellationToken ct)
    {
        var playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="alpha1" group-title="News",Alpha One HD
            http://127.0.0.1/alpha1.m3u8
            #EXTINF:-1 tvg-id="beta2" group-title="News",Beta Two
            http://127.0.0.1/beta2.m3u8
            #EXTINF:-1 tvg-id="gamma3" group-title="Docs",Gamma Three
            http://127.0.0.1/gamma3.m3u8
            #EXTINF:-1 tvg-id="delta4" group-title="Docs",Delta Four
            http://127.0.0.1/delta4.m3u8
            #EXTINF:-1 tvg-id="epsilon5" group-title="Sport",Epsilon Five
            http://127.0.0.1/epsilon5.m3u8
            #EXTINF:-1 tvg-id="zeta6" group-title="Sport",Zeta Six
            http://127.0.0.1/zeta6.m3u8
            """;
        var result = new MobileM3uPlaylistImporter(db).ImportAllAsync(
            new PlaylistImportRequest("GuideResp", SourceUrl: "http://127.0.0.1/guide.m3u",
                Content: new MemoryStream(Encoding.UTF8.GetBytes(playlist))), null, ct).GetAwaiter().GetResult();
        var sourceId = result.Channels.SourceId;
        var now = DateTimeOffset.UtcNow;
        var programmes = new List<Programme>();
        foreach (var key in new[] { "alpha1", "beta2", "gamma3", "delta4", "epsilon5", "zeta6" })
        {
            programmes.Add(new Programme(key, now.AddMinutes(-180), now.AddMinutes(-75), $"Morning Magazine {key}", "Past programme.", null, sourceId));
            programmes.Add(new Programme(key, now.AddMinutes(-75), now.AddMinutes(-20), $"News Bulletin {key}", null, null, sourceId));
            programmes.Add(new Programme(key, now.AddMinutes(-20), now.AddMinutes(35), $"Live Now Show {key}", "On now.", null, sourceId));
            programmes.Add(new Programme(key, now.AddMinutes(35), now.AddMinutes(105), $"Prime Drama Number {key} With A Rather Long Title For Truncation", "Prime-time drama.", null, sourceId));
            programmes.Add(new Programme(key, now.AddMinutes(105), now.AddMinutes(190), $"Late Movie {key}", null, null, sourceId));
        }

        new MobileEpgStore(db).ApplyAsync(sourceId, new EpgBatch(programmes, now), ct).GetAwaiter().GetResult();
    }

    // --- Movies ------------------------------------------------------------------------------------------------

    private static void CaptureMovies(AppServices services)
    {
        var view = new MoviesView(services, VodKind.Movie);
        var host = HostAt(view, Sizes[0].W, Sizes[0].H);
        PopulateMoviesSynchronously(view);
        typeof(MoviesView)
            .GetMethod("ShowPreview", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(view, [SyntheticTitles(1)[0]]);
        foreach (var (w, h, tag) in Sizes)
        {
            Resize(host, view, w, h);
            RenderToPng(host, PathFor("movies", tag), w, h);
        }
    }

    private static void PopulateMoviesSynchronously(MoviesView view)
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

        ((ListBox)view.FindName("CategoryList")).ItemsSource = categories;
    }

    private static VodTitle[] SyntheticTitles(long sourceId)
    {
        var titles = new List<VodTitle>();
        for (var i = 1; i <= 14; i++)
        {
            var category = i switch { <= 5 => "Action", <= 10 => "Comedy", _ => "Drama" };
            titles.Add(new VodTitle(
                new VodKey(sourceId, "movie:" + i),
                VodKind.Movie,
                $"{category} Movie {i}",
                category,
                $"http://127.0.0.1/movie{i}.mkv",
                PosterUrl: null,
                BackdropUrl: null,
                Year: 2018 + i,
                Rating: 9.2 - i * 0.1,
                DurationSecs: 2100 + i * 300,
                Plot: $"Synopsis for the {category} title number {i}, long enough to wrap over several lines in the detail pane.",
                GenresJson: category == "Action" ? "[\"Action\",\"Thriller\"]" : category == "Comedy" ? "[\"Comedy\"]" : "[\"Drama\"]"));
        }

        return titles.ToArray();
    }

    // --- Player ------------------------------------------------------------------------------------------------

    private static void CapturePlayer()
    {
        var services = (AppServices)RuntimeHelpers.GetUninitializedObject(typeof(AppServices));
        typeof(AppServices).GetProperty(nameof(AppServices.GeneralSettings))!
            .SetValue(services, new GeneralSettings());
        var view = new PlayerView(services);
        SetPrivateField(view, "_title", "RTP 1 PT");
        SetPrivateField(view, "_channel",
            new Channel(new ChannelId(1, "6185#rtp1"), "RTP 1 PT", 10,
                "http://127.0.0.1/rtp1.m3u8", null, false, false, 0));
        typeof(PlayerView)
            .GetMethod("ApplyMetadata", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(view, null);

        var popup = (Popup)FindNamed(view, "PlayerOverlay")!;
        var overlay = (Grid)FindNamed(view, "OverlayRoot")!;
        popup.Child = null;
        var host = new Border { Background = Brushes.Black, Child = overlay };
        var metrics = (ShellMetrics)view.FindResource("PlayerMetrics");

        foreach (var (w, h, tag) in Sizes)
        {
            metrics.Width = w;
            metrics.Height = h;
            host.Width = w;
            host.Height = h;
            host.Measure(new Size(w, h));
            host.Arrange(new Rect(0, 0, w, h));
            host.UpdateLayout();
            RenderToPng(host, PathFor("player", tag), w, h);
        }
    }

    // --- Servers ------------------------------------------------------------------------------------------------

    private static void SeedServers(MobileDatabase db, CancellationToken ct)
    {
        var store = new MobileRemoteServerConfigStore(db);
        store.SaveAsync(new RemoteServerConfig("cfg-smb-1", 1, RemoteServerKind.Smb,
            Host: "nas.local", Share: "media", BaseSegments: ["Films"], Username: "alice"), ct).GetAwaiter().GetResult();
        store.SaveAsync(new RemoteServerConfig("cfg-jelly-1", 1, RemoteServerKind.Jellyfin,
            ServerUrl: "http://nas.local:8096", Username: "alice", UserId: "user-1", DeviceId: "device-1"), ct).GetAwaiter().GetResult();
    }

    private static void CaptureServers(AppServices services)
    {
        var view = new ServersView(services);
        var vm = typeof(ServersView)
            .GetField("_vm", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(view)!;
        var load = (Task)vm.GetType()
            .GetMethod(nameof(ServersViewModel.LoadAsync))!
            .Invoke(vm, [services.VodLibrary.ProfileId, CancellationToken.None])!;
        load.GetAwaiter().GetResult();
        InvokePrivate(view, "RenderServers");
        var selected = vm.GetType().GetProperty("Selected")!.GetValue(vm);
        if (selected is not null)
        {
            InvokePrivate(view, "FillForm", selected);
        }

        var host = HostAt(view, Sizes[0].W, Sizes[0].H);
        foreach (var (w, h, tag) in Sizes)
        {
            Resize(host, view, w, h);
            RenderToPng(host, PathFor("servers", tag), w, h);
        }
    }

    // --- Profiles (Settings leaf) ------------------------------------------------------------------------------------

    private static void CaptureProfiles(AppServices services)
    {
        var view = new SettingsView(services);
        var host = HostAt(view, Sizes[0].W, Sizes[0].H);
        typeof(SettingsView)
            .GetMethod("OpenRoute", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(view, new object?[] { "leaf:profiles" });
        foreach (var (w, h, tag) in Sizes)
        {
            Resize(host, view, w, h);
            RenderToPng(host, PathFor("profiles", tag), w, h);
        }
    }

    // --- Home -----------------------------------------------------------------------------------------------------

    private static void CaptureHome()
    {
        var view = new HomeView { ShowMockChrome = false };
        view.Heroes =
        [
            new HomeHeroItem("TRENDING #1", "Alpha Movie", "2024 · Drama · ★ 8.7", "A synthetic hero synopsis for the responsiveness capture harness, long enough to wrap over two lines in the hero copy block.",
                null, null, null, null, false, false, VodKind.Movie, 1, new VodKey(1, "hero-1"), "8.7"),
        ];
        view.ActiveHeroIndex = 0;
        view.HeroLoadingState = HomeLoadingState.Loaded;
        view.RowsLoadingState = HomeLoadingState.Loaded;
        view.ContentRows = new HomeContentRows(
            KeepWatching:
            [
                new HomeContentItem(new VodKey(1, "kw-1"), "Continue Film One", "1 h 56 min left", null, 0.35, 2100, true, "8.2", false, VodKind.Movie, false, null, null),
                new HomeContentItem(new VodKey(1, "kw-2"), "Live Channel Two", "Last watched 4 days ago", null, 0, 0, false, "", false, VodKind.Movie, false, null, null),
            ],
            FavoriteMovies: [],
            FavoriteSeries: [],
            ContinueWatchingMovies:
            [
                new HomeContentItem(new VodKey(1, "cw-1"), "Poster Movie One", "", null, 0.35, 2100, true, "8.7", false, VodKind.Movie, false, null, null),
            ],
            ContinueWatchingSeries: []);
        var host = HostAt(view, Sizes[0].W, Sizes[0].H);
        foreach (var (w, h, tag) in Sizes)
        {
            view.AvailableWidthDip = w;
            Resize(host, view, w, h);
            RenderToPng(host, PathFor("home", tag), w, h);
        }
    }

    // --- Profile picker (19.3) ------------------------------------------------------------------------------------------

    private static void CapturePicker(AppServices services)
    {
        var view = new ProfilePickerView(services);
        var host = HostAt(view, Sizes[0].W, Sizes[0].H);
        view.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
        foreach (var (w, h, tag) in Sizes)
        {
            Resize(host, view, w, h);
            RenderToPng(host, PathFor("picker", tag), w, h);
        }
    }

    // --- Live rows (19.5) ------------------------------------------------------------------------------------------------

    private static void CaptureLive()
    {
        Channel Make(string nativeId, string name) =>
            new(new ChannelId(1, nativeId), name, 10, "http://127.0.0.1/x.m3u8", null, false, false, 0);
        var first = Make("6185#rtp1", "Channel With A Very Long Name For Truncation Testing PT");
        var category = new CategoryNode(10, "Portugal");
        category.Channels.Add(new ChannelNode(first, "Portugal"));
        category.Channels.Add(new ChannelNode(Make("6186#rtp1hd", "RTP 1 HD PT"), "Portugal"));
        category.Channels.Add(new ChannelNode(Make("6187#rtp2", "RTP 2 PT"), "Portugal"));
        var provider = new ProviderNode(1, "Test Provider");
        provider.Categories.Add(category);
        provider.ChannelCount = category.Channels.Count;

        var view = new LiveView();
        var now = DateTimeOffset.UtcNow;
        view.EpgNowProgrammesProvider = (channels, ct) => Task.FromResult<IReadOnlyDictionary<ChannelId, Programme>>(
            new Dictionary<ChannelId, Programme>
            {
                [first.Id] = new(first.Id.NativeId.Split('#')[0], now.AddMinutes(-30), now.AddMinutes(30),
                    "Long Programme Title For The Row Line", null, null),
            });
        view.SetProviders([provider]);
        typeof(LiveView)
            .GetMethod("SetDepth", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(view, [3]);
        var host = HostAt(view, Sizes[0].W, Sizes[0].H);
        foreach (var (w, h, tag) in Sizes)
        {
            Resize(host, view, w, h);
            RenderToPng(host, PathFor("live", tag), w, h);
        }
    }

    // --- Series detail episodes (19.6) -------------------------------------------------------------------------------------

    private static void CaptureSeriesDetail(AppServices services)
    {
        var series = new VodTitle(
            new VodKey(1, "series:1"), VodKind.Series, "Sci-Fi Series", "Sci-Fi",
            "http://127.0.0.1/series1.m3u8", PosterUrl: null, BackdropUrl: null,
            Year: 2023, Rating: 8.8, DurationSecs: 0,
            Plot: "A crew answers a distress signal from a ship lost since 2149.",
            GenresJson: "[\"Sci-Fi\",\"Drama\"]");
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
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var detailType = typeof(MovieDetailView);
        var buildLine = detailType.GetMethod("BuildEpisodeLine", BindingFlags.NonPublic | BindingFlags.Static)!;
        VodEpisode Ep(string id, int season, int number, string name, int durationSecs) =>
            new(id, series.Key, season, number, name, "http://127.0.0.1/" + id + ".mp4",
                StillUrl: null, Plot: "Episode plot for " + name + ".", DurationSecs: durationSecs, AirDate: "2025-02-28");
        var episodes = new[]
        {
            Ep("ep1", 1, 1, "Pilot", 2700),
            Ep("ep2", 1, 2, "Launch", 2700),
            Ep("ep3", 1, 3, "Contact", 2820),
            Ep("ep4", 2, 1, "Return", 2760),
        };
        var cards = episodes.Select(episode =>
        {
            var resume = episode.NativeId == "ep2" ? 1500L : 0L;
            var duration = episode.DurationSecs ?? 0;
            var watched = duration > 0 && resume >= duration * 0.95;
            return new EpisodeCard(
                episode,
                episode.Name,
                episode.EpisodeNumber.ToString(System.Globalization.CultureInfo.CurrentCulture),
                episode.StillUrl,
                episode.SeasonNumber == 0
                    ? TranslationSource.Instance.Get("Movies.Special")
                    : "S" + episode.SeasonNumber.ToString(System.Globalization.CultureInfo.CurrentCulture),
                duration > 0 && resume > 0 ? Math.Clamp(resume * 100.0 / duration, 0, 100) : 0,
                (string)buildLine.Invoke(null, [episode, duration, resume, watched])!,
                episode.Plot,
                watched);
        }).ToArray();
        detailType.GetField("_episodeCards", flags)!.SetValue(detail, cards);
        detailType.GetField("_hasSeasonSelection", flags)!.SetValue(detail, true);
        detailType.GetField("_selectedSeason", flags)!.SetValue(detail, 1);
        detailType.GetMethod("RebuildSeasonBar", flags)!.Invoke(detail, [new[] { 1, 2 }]);
        detailType.GetMethod("ApplySeasonFilter", flags)!.Invoke(detail, null);

        var host = HostAt(detail, Sizes[0].W, Sizes[0].H);
        foreach (var (w, h, tag) in Sizes)
        {
            Resize(host, detail, w, h);
            RenderToPng(host, PathFor("seriesdetail", tag), w, h);
        }
    }

    // --- shared helpers -----------------------------------------------------------------------------------------------

    private static Border HostAt(FrameworkElement view, int w, int h)
    {
        var pageBrush = new SolidColorBrush(Color.FromRgb(0x05, 0x08, 0x0A));
        pageBrush.Freeze();
        var host = new Border
        {
            Width = w,
            Height = h,
            Background = pageBrush,
            Child = view,
        };
        host.Measure(new Size(w, h));
        host.Arrange(new Rect(0, 0, w, h));
        host.UpdateLayout();
        return host;
    }

    private static void Resize(Border host, FrameworkElement view, int w, int h)
    {
        view.Width = w;
        view.Height = h;
        host.Width = w;
        host.Height = h;
        host.Measure(new Size(w, h));
        host.Arrange(new Rect(0, 0, w, h));
        host.UpdateLayout();
    }

    private static void RenderToPng(UIElement element, string path, int w, int h)
    {
        var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        target.Render(element);
        target.Freeze();

        var pixels = new byte[w * h * 4];
        target.CopyPixels(pixels, w * 4, 0);
        var colors = new HashSet<int>();
        for (var i = 0; i < pixels.Length; i += 4 * 16)
        {
            colors.Add(BitConverter.ToInt32(pixels, i));
        }

        Assert.True(colors.Count > 20, $"Render looks blank/uniform ({colors.Count} distinct sampled colors) at {path}.");

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }

    private static void InvokePrivate(object target, string name, params object?[] args) =>
        target.GetType()
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(method => method.Name == name && method.GetParameters().Length == args.Length)
            .Invoke(target, args);

    private static void SetPrivateField(object target, string name, object? value) =>
        target.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(target, value);

    private static object? FindNamed(FrameworkElement view, string name)
    {
        object? found = view.FindName(name);
        if (found is not null)
        {
            return found;
        }

        return typeof(PlayerView)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
            ?.GetValue(view);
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
