using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using OwnTV.Application.Files;
using OwnTV.Application.Playback;
using OwnTV.Application.Ports;
using OwnTV.Application.Recording;
using OwnTV.Application.Profiles;
using OwnTV.Application.Sports;
using OwnTV.Application.Vod;
using OwnTV.Backup.Own;
using OwnTV.Core.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Sports;
using OwnTV.Core.Updates;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Network;
using OwnTV.Infrastructure.Stalker;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
using OwnTV.Infrastructure.Updates;
using OwnTV.Sync.Local;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Desktop.App;

public sealed record BackupImportResult(int Facts, int Assets, BackupFormat Format);

public sealed record EpgRefreshResult(int Channels, int Programmes, long SourceId = 0);

public sealed record StalkerLibraryImportResult(PlaylistImportResult Channels, VodImportResult Vod);

/// <summary>Transient status for the non-blocking shell toast.</summary>
public sealed record UiProgress(string Title, string Detail = "");

/// <summary>
/// The repository is private, so the anonymous GitHub Releases endpoint is not usable.
/// Flip <see cref="UpdatesEnabled"/> to true if the repository becomes public.
/// </summary>
public static class UpdateDistribution
{
    public static readonly bool UpdatesEnabled = false;
    public const string ReleasesPageUrl = "https://github.com/ruievmonteiro/OwnTV.Windows/releases";
}

/// <summary>
/// Composition root for the desktop app. Handlers are wired here and nowhere else,
/// so view models never construct infrastructure types.
/// </summary>
public sealed class AppServices : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HmacRequestSigner _signer = new();
    private readonly MdnsDeviceDiscovery _mdns = new();
    private readonly OwnBackupPayloadCodec _codec = new();
    private readonly MergeEngine _merge = new();
    private readonly AssetFileStore _assets;
    private HttpClient _playlistClient = null!;
    private HttpClient _f2Client = null!;
    private HttpClient _introClient = null!;
    private HttpClient _sportsClient = null!;
    private readonly GitHubReleaseSource _updateSource = new();
    private readonly UpdateDownloader _updateDownloader = new();
    private StalkerPortalSource? _stalkerPortal;
    private EspnSportsSource? _espnSports;
    private readonly SportsNotifier _sportsNotifier = new();
    private FileSportsConfigStore _sportsConfigs = null!;
    private CancellationTokenSource? _measurementCts;
    private readonly Dictionary<string, string> _stalkerMacs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _trendingGate = new(1, 1);
    private readonly MobileRecordingStore _recordingStore;
    private readonly MobileGeneralSettingsStore _generalSettingsStore;
    private bool _syncStarted;
    private long _profileVersion;
    private readonly ProfileContextApplier _profileApplier = new();

    private static TranslationSource T => TranslationSource.Instance;

    /// <summary>Creates a fully initialized instance without blocking the caller thread.</summary>
    public static async Task<AppServices> CreateAsync(CancellationToken ct = default)
    {
        // Fail closed: a test/capture-mode process must never open the real profile here.
        AppPaths.EnsureIsolatedForTestMode();

        var mobileDatabase = new MobileDatabase(Path.Combine(AppPaths.DataRoot, "owntv-core.db"));
        await mobileDatabase.MigrateAsync(ct).ConfigureAwait(false);

        var services = new AppServices(mobileDatabase, AppPaths.DataRoot);
        await services.InitializeAsync(ct).ConfigureAwait(false);
        return services;
    }

    /// <summary>
    /// Creates a fully initialized instance using the specified database file. The instance
    /// data root is derived from the database file location (never the real profile), so the
    /// whole service graph stays inside that isolated root.
    /// </summary>
    public static async Task<AppServices> CreateAsync(string databasePath, CancellationToken ct = default)
    {
        var fullDatabasePath = Path.GetFullPath(databasePath);
        var dataRoot = Path.GetDirectoryName(fullDatabasePath)
            ?? throw new ArgumentException("Database path must have a parent directory.", nameof(databasePath));
        if (!AppDataPaths.AreDisjointPaths(dataRoot, AppPaths.DefaultRealRoot))
        {
            throw new InvalidOperationException(
                "AppServices.CreateAsync(databasePath) requires a database outside the real user profile.");
        }

        AppPaths.ConfigureIsolatedRoot(dataRoot);

        var mobileDatabase = new MobileDatabase(fullDatabasePath);
        await mobileDatabase.MigrateAsync(ct).ConfigureAwait(false);

        var services = new AppServices(mobileDatabase, dataRoot);
        await services.InitializeAsync(ct).ConfigureAwait(false);
        return services;
    }

    /// <summary>Synchronous, side-effect-free object graph; all I/O happens in <see cref="InitializeAsync"/>.</summary>
    private AppServices(MobileDatabase mobileDatabase, string dataRoot)
    {
        MobileDatabase = mobileDatabase;
        DataRoot = AppDataPaths.NormalizePath(dataRoot);
        _assets = new AssetFileStore(Path.Combine(DataRoot, "assets"));
        LanguageSettingsStore = new MobileLanguageSettingsStore(mobileDatabase);
        UiSettingsStore = new MobileUiSettings(mobileDatabase);
        _generalSettingsStore = new MobileGeneralSettingsStore(mobileDatabase);
        GeneralSettingsStore = _generalSettingsStore;
        ProviderLessons = new MobileProviderLessonStore(_generalSettingsStore);
        PlaybackTrackPrefs = new MobilePlaybackTrackPrefsStore(mobileDatabase);
        NetworkSettings = new MobileNetworkSettingsStore(_generalSettingsStore);
        PlaylistPreferencesStore = new MobilePlaylistPreferences(mobileDatabase);
        WatchHistory = new MobileWatchHistoryStore(mobileDatabase);
        RecordingScheduleStore = new MobileRecordingScheduleStore(mobileDatabase);
        Pins = new PinGate();
        Profiles = new ProfileManager(
            ProfileSwitchTestGate.WrapRepository(new SqliteProfileRepository(mobileDatabase)), Pins);
        Profiles.Changed += OnProfilesChanged;
        // All persistence runs on MobileDatabase end-to-end (owntv-core.db).
        Categories = new MobileCategoryQuery(mobileDatabase);
        Channels = new KidsChannelQuery(
            new MobileChannelQuery(mobileDatabase), Categories, () => CurrentProfile?.IsKids == true);
        Sources = new MobileSourceRepository(mobileDatabase);
        Stats = new MobileCatalogStats(mobileDatabase);
        PlaylistImporter = new MobileM3uPlaylistImporter(mobileDatabase);
        Importer = PlaylistImporter;
        EpgSettingsStore = new MobileEpgSettingsStore(mobileDatabase);
        OverlaySettingsStore = new MobileOverlaySettings(mobileDatabase);
        EpgStore = new MobileEpgStore(mobileDatabase);
        EpgFeeds = new MobileEpgFeedStore(mobileDatabase);
        Programmes = new MobileProgrammeQuery(mobileDatabase, EpgFeeds);
        _sportsConfigs = new FileSportsConfigStore(DataRoot);
        UpdateSettingsStore = new MobileUpdateSettings(mobileDatabase);
        Catchup = new CatchupResolver();
        SourceConnectionTestStore = new MobileSourceConnectionTestStore(mobileDatabase);
        VodQuery = new MobileVodQuery(mobileDatabase);
        VodWriter = new MobileVodWriter(mobileDatabase);
        // Wave-2/3 coordination: favorites/history/hidden/locked/progress writes land in the same
        // MobileDatabase the Catalog queries read (Room favorites/watch_history + windows_vod_*).
        VodLibraryStore = new MobileVodLibraryStore(mobileDatabase);
        VodDownloadStore = new MobileVodDownloadStore(mobileDatabase);
        var localFileProgressStore = new LocalFileProgressStore(mobileDatabase);
        LocalFiles = new LocalFilesService(localFileProgressStore);
        SmbFiles = new SmbFilesService(localFileProgressStore, new UncFileSystem(), new WNetSmbSessionProvider());
        WebDavFiles = new WebDavFilesService(localFileProgressStore, new WebDavFileSystem());
        JellyfinLibrary = new JellyfinLibraryService(new JellyfinClient(), localFileProgressStore);
        RemoteServerConfigs = new RemoteServerConfigService(
            new MobileRemoteServerConfigStore(mobileDatabase), new WinCredCredentialStore());
        JellyfinSync = new JellyfinCatalogSyncer(
            mobileDatabase, new JellyfinClient(),
            new MobileRemoteServerConfigStore(mobileDatabase), new WinCredCredentialStore());
        M3uVodImporter = PlaylistImporter;
        TmdbVod = new TmdbVodClient(VodLibraryStore);
        HomeLibrary = new HomeLibraryService(VodQuery, VodLibraryStore, TmdbVod);
        TrendingStore = new MobileTrendingStore(mobileDatabase);
        _recordingStore = new MobileRecordingStore(mobileDatabase);
        SyncSettingsStore = new MobileSyncSettings(mobileDatabase);
        SourceFilterStore = new MobileSourceFilterStore(mobileDatabase);
        SyncState = new MobileSyncStateStore(mobileDatabase);
        SyncPayloads = new MobileSyncPayloadStore(mobileDatabase);
        Pairing = new PairingState();
        Discovery = new UdpDeviceDiscovery();
        DiscoveryForSync = new CompositeDeviceDiscovery([Discovery, _mdns]);
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        // Independent reads run concurrently off the caller thread instead of serially blocking it.
        var languageTask = LanguageSettingsStore.LoadAsync(ct);
        var uiPreferencesTask = UiSettingsStore.LoadAsync(ct);
        var generalSettingsTask = GeneralSettingsStore.LoadAsync(ct);
        var overlaySettingsTask = OverlaySettingsStore.LoadAsync(ct);
        var updateSettingsTask = UpdateSettingsStore.LoadAsync(ct);
        var currentProfileTask = Profiles.CurrentAsync(ct);
        var epgSettingsTask = EpgSettingsStore.LoadAsync(ct);
        var stalkerMacsTask = EpgSettingsStore.LoadStalkerMacsAsync(ct);
        var syncPreferencesTask = SyncSettingsStore.LoadAsync(ct);

        await Task.WhenAll(
            languageTask,
            uiPreferencesTask,
            generalSettingsTask,
            overlaySettingsTask,
            updateSettingsTask,
            currentProfileTask,
            epgSettingsTask,
            stalkerMacsTask,
            syncPreferencesTask).ConfigureAwait(false);

        Language = await languageTask.ConfigureAwait(false);
        T.SetCulture(Language.Culture);
        UiPreferences = await uiPreferencesTask.ConfigureAwait(false);
        GeneralSettings = await generalSettingsTask.ConfigureAwait(false);
        OverlaySettings = await overlaySettingsTask.ConfigureAwait(false);
        UpdateSettings = await updateSettingsTask.ConfigureAwait(false);
        CurrentProfile = await currentProfileTask.ConfigureAwait(false);
        var epgSettings = await epgSettingsTask.ConfigureAwait(false);
        foreach (var (portal, mac) in await stalkerMacsTask.ConfigureAwait(false))
        {
            _stalkerMacs[portal] = mac;
        }
        Preferences = await syncPreferencesTask.ConfigureAwait(false);

        // Reuse the already-loaded general document instead of re-reading it for proxy/DNS.
        Proxy = new ProxyConfig(
            GeneralSettings.GetBool("proxy.enabled"),
            GeneralSettings.Get("proxy.host"),
            GeneralSettings.GetInt("proxy.port"),
            GeneralSettings.Get("proxy.username"),
            GeneralSettings.Get("proxy.password"));
        Dns = new DnsConfig(
            GeneralSettings.GetBool("dns.enabled"),
            GeneralSettings.Get("dns.host"),
            GeneralSettings.GetInt("dns.port") is var dnsPort && dnsPort > 0 ? dnsPort : 53,
            GeneralSettings.Get("dns.doh"));
        RebuildNetworkClients();

        AppLogger.Detailed = GeneralSettings.GetBool("logging");

        try
        {
            await MobileStalkerSources.RepairAsync(MobileDatabase, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao reunificar fontes Stalker", ex);
        }

        try
        {
            await MobileM3uSources.RepairAsync(MobileDatabase, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao reunificar fontes M3U", ex);
        }

        // RebuildNetworkClients already created _sportsClient for this Proxy/Dns snapshot.
        _espnSports = new EspnSportsSource(_sportsClient);
        Sports = new SportsService(
            _espnSports,
            _sportsConfigs,
            new FileSportsCacheStore(DataRoot),
            _sportsNotifier,
            new CatalogSportsChannelSource(Channels, Programmes));
        Sports.SetEnabled(FeatureFlags.IsEnabled(GeneralSettings, RolloutFeature.F7));
        Sports.SetContext((int)(CurrentProfile?.Id ?? 1), Language.Culture);
        await Sports.InitializeAsync(ct).ConfigureAwait(false);

        Xtream = new XtreamClient(_f2Client);
        XmltvEpg = new XmltvEpgSource(_f2Client);
        XtreamImporter = new MobileXtreamCatalogImporter(Xtream, MobileDatabase);

        _stalkerPortal = new StalkerPortalSource(StalkerEpgOptions.From(epgSettings));
        StalkerPortal = _stalkerPortal;
        StalkerImporter = new MobileStalkerCatalogImporter(StalkerPortal, MobileDatabase);
        PlaybackResolver = CreatePlaybackResolver(epgSettings);
        ConnectionTester = new SourceConnectionTester(
            Channels,
            () => PlaybackResolver,
            EpgSettingsStore,
            SourceConnectionTestStore,
            _playlistClient);

        StalkerVod = new StalkerVodSource(StalkerEpgOptions.From(epgSettings));
        StalkerVodImporter = new MobileStalkerVodImporter(StalkerVod, MobileDatabase);
        VodLibrary = new VodLibraryService(VodQuery, VodLibraryStore, TmdbVod, StalkerVod, VodWriter, Pins, Sources, Xtream)
        {
            ProfileId = CurrentProfile?.Id ?? 1,
            KidsOnly = CurrentProfile?.IsKids == true,
        };
        Trending = new TrendingService(VodQuery, TrendingStore, TmdbVod, Sources, VodLibraryStore)
        {
            Enabled = !string.Equals(
                GeneralSettings.Get("metadata_source"),
                "off",
                StringComparison.OrdinalIgnoreCase),
            Language = GeneralSettings.Get("metadata_language"),
            OnError = ex => AppLogger.Log("Trending refresh failed", ex)
        };
        Trending.Changed += (_, _) => CatalogChanged?.Invoke(this, EventArgs.Empty);
        VodLibrary.MetadataSource = GeneralSettings.Get("metadata_source");
        HomeLibrary.MetadataSource = GeneralSettings.Get("metadata_source");
        TmdbVod.Language = GeneralSettings.Get("metadata_language");
        VodPlaybackResolver = new VodPlaybackUrlResolver(StalkerVod, StalkerVod.PortalUrl);

        DownloadsDirectory = Path.Combine(
            DataRoot,
            "downloads");
        VodDownload = new VodDownloadService(VodDownloadStore, DownloadsDirectory)
        {
            WifiOnly = GeneralSettings.GetBool("wifi_only"),
            IsMeteredConnection = () => !NetworkInterface.GetAllNetworkInterfaces().Any(network =>
                network.OperationalStatus == OperationalStatus.Up &&
                network.NetworkInterfaceType == NetworkInterfaceType.Wireless80211),
            MeteredError = OwnTV.Core.Download.DownloadErrors.Metered,
        };
        VodDownload.MaxConnectionsPerDownload = Math.Clamp(
            GeneralSettings.GetInt("download_connections"),
            1,
            OwnTV.Core.Download.ConnectionRamp.MaxConnections);
        VodDownload.DefaultProviderCap = Math.Clamp(
            GeneralSettings.GetInt("download_provider_cap"),
            1,
            OwnTV.Core.Download.ConnectionRamp.MaxConnections);
        await VodDownload.InitializeAsync(ct).ConfigureAwait(false);

        RecordingsDirectory = Path.Combine(
            DataRoot,
            "recordings");
        var recordingEngine = new RecordingEngine(
            _recordingStore,
            PlaybackResolver,
            RecordingsDirectory);
        RecordingManager = new RecordingManager(
            RecordingScheduleStore,
            _recordingStore,
            _recordingStore,
            recordingEngine)
        {
            OnError = ex => AppLogger.Log("Recording scheduler failed", ex)
        };

        DeviceIdentity = await MobileDeviceIdentity.CreateAsync(MobileDatabase, ct: ct).ConfigureAwait(false);
        ChannelFavorites = new MobileChannelFavoriteStore(MobileDatabase);

        // Core hosts its companion routes on 8089. This is what a Mobile peer records at pairing,
        // so listening on the Windows-only 8710 made both "Sync now" buttons unreachable.
        var serverPort = Preferences.Protocol == SyncProtocolMode.Core
            ? SyncProtocol.CoreManualPort
            : Preferences.Port;
        SyncHandler = new SyncEndpointHandler(
            DeviceIdentity,
            SyncState,
            SyncPayloads,
            _codec,
            _signer,
            Pairing)
        {
            Port = serverPort,
            GapMs = Preferences.GapMs,
            Sections = Preferences.Sections,
            Mode = Preferences.Protocol
        };
        SyncServer = new LocalSyncServer(SyncHandler, serverPort);
        if (Preferences.Protocol == SyncProtocolMode.Core)
        {
            AutoSyncServer = new LocalSyncServer(SyncHandler, SyncProtocol.CoreAutoSyncPort);
        }

        Sync = new SyncCoordinator(
            DeviceIdentity,
            SyncState,
            SyncPayloads,
            _merge,
            _codec,
            _signer,
            serverPort,
            Preferences.GapMs,
            discovery: DiscoveryForSync,
            protocol: Preferences.Protocol,
            sections: Preferences.Sections);
    }

    private void RebuildNetworkClients()
    {
        var previousPlaylist = _playlistClient;
        var previousF2 = _f2Client;
        var previousIntro = _introClient;
        var previousSports = _sportsClient;
        _playlistClient = NetworkClientFactory.Create(Proxy, Dns);
        _f2Client = NetworkClientFactory.Create(Proxy, Dns);
        _introClient = NetworkClientFactory.Create(Proxy, Dns);
        _sportsClient = NetworkClientFactory.Create(Proxy, Dns);
        _espnSports?.UseClient(_sportsClient);
        IntroDb = new TheIntroDbClient(_introClient);
        Xtream = new XtreamClient(_f2Client);
        XmltvEpg = new XmltvEpgSource(_f2Client);
        XtreamImporter = new MobileXtreamCatalogImporter(Xtream, MobileDatabase);
        if (ConnectionTester is not null && EpgSettingsStore is not null && SourceConnectionTestStore is not null)
        {
            ConnectionTester = new SourceConnectionTester(
                Channels,
                () => PlaybackResolver,
                EpgSettingsStore,
                SourceConnectionTestStore,
                _playlistClient);
        }
        previousPlaylist?.Dispose();
        previousF2?.Dispose();
        previousIntro?.Dispose();
        previousSports?.Dispose();
    }

    /// <summary>Raised when catalog visibility or provider contents change outside MainWindow.</summary>
    public event EventHandler? CatalogChanged;

    /// <summary>Raised when an EPG source finishes a sync attempt.</summary>
    public event EventHandler? EpgChanged;

    /// <summary>Raised when a background operation starts, ends or changes detail.</summary>
    public event EventHandler<UiProgress?>? ProgressChanged;

    /// <summary>Raised when the persisted shell scale changes.</summary>
    public event EventHandler<UiPreferences>? UiPreferencesChanged;

    /// <summary>Raised when any catalog-backed setting changes.</summary>
    public event EventHandler<GeneralSettings>? GeneralSettingsChanged;

    public MobileDatabase MobileDatabase { get; }

    /// <summary>Isolated per-instance data root backing every auxiliary store of this graph.</summary>
    public string DataRoot { get; }
    public PinGate Pins { get; }
    public IChannelQuery Channels { get; }
    public ICategoryQuery Categories { get; }
    public ISourceRepository Sources { get; }
    public ICatalogStats Stats { get; }
    public IPlaylistImporter Importer { get; }
    public MobileM3uPlaylistImporter PlaylistImporter { get; }
    public IEpgSettingsStore EpgSettingsStore { get; }
    public ILanguageSettingsStore LanguageSettingsStore { get; }
    public LanguageSettings Language { get; private set; } = null!;
    public IUiSettingsStore UiSettingsStore { get; }
    public UiPreferences UiPreferences { get; private set; } = null!;
    public IGeneralSettingsStore GeneralSettingsStore { get; }
    /// <summary>Panel-wide playback lessons (windows_meta via the general-settings document).</summary>
    public IProviderLessonStore ProviderLessons { get; }
    /// <summary>Per-item+profile remembered track languages (playback_prefs table).</summary>
    public IPlaybackTrackPrefsStore PlaybackTrackPrefs { get; }
    public GeneralSettings GeneralSettings { get; private set; } = null!;
    public IPlaylistPreferencesStore PlaylistPreferencesStore { get; }
    public ISourceConnectionTestStore SourceConnectionTestStore { get; }
    public SourceConnectionTester ConnectionTester { get; private set; } = null!;
    public IWatchHistoryStore WatchHistory { get; }
    public IChannelFavoriteStore ChannelFavorites { get; private set; } = null!;
    public IRecordingScheduleStore RecordingScheduleStore { get; }
    public ProfileManager Profiles { get; }
    public Profile? CurrentProfile { get; private set; }

    /// <summary>
    /// Captures the effective profile context (id, monotonic version, kids flag) atomically
    /// enough for race validation: the version changes only when the effective context applied
    /// in <see cref="OnProfilesChanged"/> actually changes, including A → B → A transitions.
    /// </summary>
    public ProfileContext CaptureProfileContext() =>
        new(CurrentProfile?.Id ?? 1, Volatile.Read(ref _profileVersion), CurrentProfile?.IsKids == true);

    /// <summary>Profile link applied to newly imported sources (Room <c>profile_source</c>).</summary>
    private long[] CurrentProfileIds => [CurrentProfile?.Id ?? 1];
    public event EventHandler? ProfilesChanged;
    public IOverlaySettingsStore OverlaySettingsStore { get; }
    public OverlayPreferences OverlaySettings { get; private set; } = null!;
    public ISourceFilterStore SourceFilterStore { get; }
    public IEpgStore EpgStore { get; }
    public IProgrammeQuery Programmes { get; }

    /// <summary>
    /// Batched "what is on now" lookup for a whole channel list (Mobile
    /// <c>loadNowPlaying</c>/<c>nowProgrammesFor</c> equivalent): ONE guide-window
    /// query over the given channels' native-id prefixes, reduced to the programme
    /// containing <paramref name="nowUtc"/> per channel. The 24h look-back covers
    /// long programmes under the store's overlap semantics (start &lt; to ∧ stop &gt; from).
    /// Channels without a current programme are simply absent from the result.
    /// </summary>
    public async Task<IReadOnlyDictionary<ChannelId, Programme>> NowProgrammesAsync(
        IReadOnlyList<Channel> channels, CancellationToken ct = default, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var idsByKey = new Dictionary<string, List<ChannelId>>(StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            var key = channel.Id.NativeId.Split('#')[0];
            if (!idsByKey.TryGetValue(key, out var ids))
            {
                ids = [];
                idsByKey[key] = ids;
            }

            ids.Add(channel.Id);
        }

        var result = new Dictionary<ChannelId, Programme>();
        if (idsByKey.Count == 0)
        {
            return result;
        }

        await foreach (var programme in Programmes.StreamAsync(
                           new GuideWindow(idsByKey.Keys.ToList(), now.AddHours(-24), now.AddMinutes(1)), ct)
                       .ConfigureAwait(false))
        {
            if (programme.StartUtc > now || programme.EndUtc <= now ||
                !idsByKey.TryGetValue(programme.ChannelKey, out var ids))
            {
                continue;
            }

            foreach (var id in ids)
            {
                // Overlapping feeds: keep the latest-starting containing programme.
                if (!result.TryGetValue(id, out var current) || programme.StartUtc > current.StartUtc)
                {
                    result[id] = programme;
                }
            }
        }

        return result;
    }
    public SportsService Sports { get; private set; } = null!;
    public SportsNotifier SportsNotifier => _sportsNotifier;
    public IEpgFeedStore EpgFeeds { get; }
    public IXtreamClient Xtream { get; private set; } = null!;
    public MobileXtreamCatalogImporter XtreamImporter { get; private set; } = null!;
    public IXmltvEpgSource XmltvEpg { get; private set; } = null!;
    public ICatchupResolver Catchup { get; }
    public INetworkSettingsStore NetworkSettings { get; }
    public ProxyConfig Proxy { get; private set; } = null!;
    public DnsConfig Dns { get; private set; } = null!;
    public string? MpvProxy => Proxy.ToMpvProxy();

    /// <summary>Read-only TheIntroDB client; direct from this device, never through a relay.</summary>
    public TheIntroDbClient IntroDb { get; private set; } = null!;
    public IStalkerPortalSource StalkerPortal { get; private set; } = null!;
    public IStalkerCatalogImporter StalkerImporter { get; private set; } = null!;
    public IPlaybackUrlResolver PlaybackResolver { get; private set; } = null!;

    public IVodQuery VodQuery { get; }
    public IVodWriter VodWriter { get; }
    public IVodLibraryStore VodLibraryStore { get; }
    public IVodDownloadStore VodDownloadStore { get; }
    public LocalFilesService LocalFiles { get; }
    public SmbFilesService SmbFiles { get; }
    public WebDavFilesService WebDavFiles { get; }
    public JellyfinLibraryService JellyfinLibrary { get; }
    public RemoteServerConfigService RemoteServerConfigs { get; }
    public JellyfinCatalogSyncer JellyfinSync { get; }
    public IVodImporter StalkerVodImporter { get; private set; } = null!;
    public IVodImporter M3uVodImporter { get; }
    public IStalkerVodSource StalkerVod { get; private set; } = null!;
    public TmdbVodClient TmdbVod { get; }
    public VodLibraryService VodLibrary { get; private set; } = null!;
    public HomeLibraryService HomeLibrary { get; }
    public ITrendingStore TrendingStore { get; }
    public TrendingService Trending { get; private set; } = null!;
    public VodDownloadService VodDownload { get; private set; } = null!;
    public string DownloadsDirectory { get; private set; } = null!;
    public IRecordingStore RecordingStore => _recordingStore;
    public RecordingManager RecordingManager { get; private set; } = null!;
    public string RecordingsDirectory { get; private set; } = null!;
    public IVodPlaybackResolver VodPlaybackResolver { get; private set; } = null!;

    public IUpdateSettingsStore UpdateSettingsStore { get; }
    public UpdateSettings UpdateSettings { get; private set; } = null!;
    public string CurrentVersion { get; } = ReadCurrentVersion();

    public IDeviceIdentity DeviceIdentity { get; private set; } = null!;
    public ISyncSettingsStore SyncSettingsStore { get; }
    public ISyncStateStore SyncState { get; }
    public ISyncPayloadStore SyncPayloads { get; }
    public PairingState Pairing { get; }
    public UdpDeviceDiscovery Discovery { get; }

    public CompositeDeviceDiscovery DiscoveryForSync { get; }
    public SyncEndpointHandler SyncHandler { get; private set; } = null!;
    public LocalSyncServer SyncServer { get; private set; } = null!;
    public LocalSyncServer? AutoSyncServer { get; private set; }
    public SyncCoordinator Sync { get; private set; } = null!;

    public SyncPreferences Preferences { get; private set; } = null!;
    public bool IsSyncRunning => SyncServer.IsRunning;

    /// <summary>Starts a background Trending refresh; never blocks the caller.</summary>
    public void QueueTrendingRefresh() => _ = WarmTrendingAsync();

    private async Task WarmTrendingAsync()
    {
        // Serialize refreshes started by startup and by several imports in a row.
        await _trendingGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Trending.WarmAllAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Trending refresh failed", ex);
        }
        finally
        {
            _trendingGate.Release();
        }
    }

    /// <summary>
    /// Forces a TMDB Trending re-sync now, ignoring the per-source refresh deadline. Used by the
    /// Settings → TMDB API button. Returns how many snapshots changed.
    /// </summary>
    public async Task<int> ForceTrendingRefreshAsync(CancellationToken ct = default)
    {
        await _trendingGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Trending.RefreshNowAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _trendingGate.Release();
        }
    }

    /// <summary>Starts the local endpoint and, if enabled, the background sync loop.</summary>
    public async Task StartSyncAsync(CancellationToken ct = default)
    {
        if (_syncStarted)
        {
            return;
        }

        _syncStarted = true;
        try
        {
            SyncServer.Start();
        }
        catch (SocketException)
        {
            // A port conflict must not prevent the catalog from working; pairing by address
            // is then unavailable until the port is freed.
            return;
        }

        if (AutoSyncServer is not null)
        {
            try
            {
                AutoSyncServer.Start();
            }
            catch (SocketException)
            {
                // Manual sync still works; the signed listener just stays down on 8090.
            }
        }

        DiscoveryForSync.Advertise(DeviceIdentity.Name, SyncServer.Port, DeviceIdentity.DeviceId);
        SyncHandler.Port = SyncServer.Port;

        if (Preferences.AutoSyncEnabled)
        {
            await Sync.StartBackgroundAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> SetAutoSyncAsync(bool enabled, CancellationToken ct = default)
    {
        Preferences = Preferences with { AutoSyncEnabled = enabled };
        await SyncSettingsStore.SaveAsync(Preferences, ct).ConfigureAwait(false);

        if (enabled)
        {
            await Sync.StartBackgroundAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await Sync.StopBackgroundAsync().ConfigureAwait(false);
        }

        return enabled;
    }

    public string BeginPairing() => Pairing.Begin();

    public void EndPairing() => Pairing.Stop();

    public async Task<RemoteDeviceInfo> PairAsync(
        string address,
        int port,
        string pin,
        bool enableAutoSync,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);

        // Discovery may surface the Core auto listener (8090); pairing and manual sync live on 8089.
        var manualPort = Preferences.Protocol == SyncProtocolMode.Core && port == SyncProtocol.CoreAutoSyncPort
            ? SyncProtocol.CoreManualPort
            : port;
        var endpoint = new DeviceEndpoint(address, manualPort, string.Empty);
        var client = new HttpPairingClient(myPort: SyncServer.Port, mode: Preferences.Protocol);
        // Core guards /sync/hello with the same PIN/secret as /sync/pair; legacy uses no credential here.
        var credential = Preferences.Protocol == SyncProtocolMode.Core ? pin : string.Empty;
        var info = await client.HelloAsync(endpoint, credential, ct).ConfigureAwait(false);
        var result = await client.PairAsync(
            endpoint,
            pin,
            DeviceIdentity.DeviceId,
            DeviceIdentity.Name,
            ct).ConfigureAwait(false);

        var paired = new PairedDevice(
            info.DeviceId,
            info.Name,
            result.Secret,
            address,
            manualPort,
            DateTimeOffset.UtcNow);
        await SyncState.UpsertPairedAsync(paired, ct).ConfigureAwait(false);

        if (enableAutoSync)
        {
            await SyncState.UpsertAgreementAsync(
                new AutoSyncAgreement(
                    paired.DeviceId,
                    Preferences.Sections.Select(section => section.ToString()).ToHashSet(StringComparer.Ordinal),
                    1,
                    info.Name,
                    Preferences.GapMs,
                    0,
                    0,
                    0),
                ct).ConfigureAwait(false);
        }

        return info;
    }

    public async Task<IReadOnlyList<DiscoveredDevice>> DiscoverAsync(CancellationToken ct = default) =>
        await Discovery.ProbeAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<PairedDevice>> ListPairedAsync(CancellationToken ct = default) =>
        await SyncState.ListPairedAsync(ct).ConfigureAwait(false);

    public async Task RemovePairedAsync(string deviceId, CancellationToken ct = default)
    {
        await SyncState.RemoveAgreementAsync(deviceId, ct).ConfigureAwait(false);
        await SyncState.RemovePairedAsync(deviceId, ct).ConfigureAwait(false);
    }

    public async Task<SyncReport> RunSyncAsync(CancellationToken ct = default)
    {
        var report = await Sync.RunOnceAsync(ct).ConfigureAwait(false);
        var synced = await SyncPayloads.ExportAsync(ct).ConfigureAwait(false);
        await ApplyF2FactsAsync(
            synced.Sections.Values.SelectMany(section => section.Facts),
            ct).ConfigureAwait(false);
        return report;
    }

    /// <summary>One-shot refresh at startup for imported Stalker sources whose interval elapsed.</summary>
    public async Task RefreshDueEpgSourcesAsync(CancellationToken ct = default)
    {
        try
        {
            var sources = await Sources.ListAsync(ct).ConfigureAwait(false);
            foreach (var source in sources)
            {
                var knownKind = string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase);
                if (ct.IsCancellationRequested || !knownKind || !source.EpgEnabled)
                {
                    continue;
                }

                if (source.EpgStatus == EpgSyncStatus.Connecting)
                {
                    await Sources
                        .SetEpgStatusAsync(source.Id, EpgSyncStatus.NotSynced, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                var interval = TimeSpan.FromHours(Math.Clamp(source.EpgRefreshHours, 1, 720));
                if (source.EpgLastSyncUtc is { } last && DateTimeOffset.UtcNow - last < interval)
                {
                    continue;
                }

                try
                {
                    var now = DateTimeOffset.UtcNow;
                    await RefreshEpgAsync(source.Id, now, null, ct: ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLogger.Log($"Falha no refresh EPG inicial de '{source.Name}'", ex);
                }
            }

            await RefreshDueEpgFeedsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha no refresh EPG inicial", ex);
        }
    }

    /// <summary>One-shot refresh at startup for playlists chosen to refresh then or whose interval elapsed.</summary>
    public async Task RefreshDuePlaylistsAsync(CancellationToken ct = default)
    {
        try
        {
            var preferences = await PlaylistPreferencesStore.LoadAsync(ct).ConfigureAwait(false);
            var sources = await Sources.ListAsync(ct).ConfigureAwait(false);
            foreach (var source in sources)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var refresh = preferences.RefreshFor(source.Id);
                if (refresh.Mode == PlaylistRefreshMode.Off)
                {
                    continue;
                }

                if (refresh.Mode != PlaylistRefreshMode.Startup &&
                    refresh.Threshold is { } threshold &&
                    DateTimeOffset.UtcNow - source.UpdatedAtUtc < threshold)
                {
                    continue;
                }

                try
                {
                    await ResyncSourceAsync(source.Id, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLogger.Log($"Falha no refresh inicial da lista '{source.Name}'", ex);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha no refresh inicial das listas", ex);
        }
    }

    public async Task SaveProxyAsync(ProxyConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await NetworkSettings.SaveProxyAsync(config, ct).ConfigureAwait(false);
        Proxy = config;
        GeneralSettings = await GeneralSettingsStore.LoadAsync(ct).ConfigureAwait(false);
        RebuildNetworkClients();
        GeneralSettingsChanged?.Invoke(this, GeneralSettings);
    }

    public async Task SaveDnsAsync(DnsConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await NetworkSettings.SaveDnsAsync(config, ct).ConfigureAwait(false);
        Dns = config;
        GeneralSettings = await GeneralSettingsStore.LoadAsync(ct).ConfigureAwait(false);
        RebuildNetworkClients();
        GeneralSettingsChanged?.Invoke(this, GeneralSettings);
    }

    public async Task<XtreamLibraryImportResult> ImportXtreamAsync(
        XtreamImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var result = await XtreamImporter.ImportAsync(request, progress, ct, profileIds: CurrentProfileIds).ConfigureAwait(false);
        CatalogChanged?.Invoke(this, EventArgs.Empty);
        QueueTrendingRefresh();
        return result;
    }

    public async Task<XtreamLibraryImportResult> ImportXtreamSourceAsync(
        XtreamImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default,
        PlaylistRefresh? autoRefresh = null,
        bool makeDefault = false)
    {
        var result = await XtreamImporter
            .ImportAsync(
                request,
                progress,
                ct,
                (sourceId, created) => ApplyXtreamSourcePreferencesAsync(
                    sourceId,
                    created,
                    autoRefresh ?? PlaylistRefresh.Off,
                    makeDefault,
                    ct),
                profileIds: CurrentProfileIds)
            .ConfigureAwait(false);
        CatalogChanged?.Invoke(this, EventArgs.Empty);
        QueueTrendingRefresh();

        var remainderLive = request.Live == SyncScopeChoice.Later;
        var remainderMovies = request.Movies == SyncScopeChoice.Later;
        var remainderSeries = request.Series == SyncScopeChoice.Later;
        if (remainderLive || remainderMovies || remainderSeries)
        {
            var sourceId = result.Channels.SourceId;
            _ = Task.Run(async () =>
            {
                try
                {
                    await XtreamImporter
                        .SyncRemainderAsync(
                            sourceId,
                            request,
                            remainderLive,
                            remainderMovies,
                            remainderSeries,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    CatalogChanged?.Invoke(this, EventArgs.Empty);
                    QueueTrendingRefresh();
                }
                catch (Exception ex)
                {
                    AppLogger.Log($"Xtream background sync failed for '{request.SourceName}'", ex);
                }
            });
        }

        return result;
    }

    private async Task ApplyXtreamSourcePreferencesAsync(
        long sourceId,
        bool created,
        PlaylistRefresh autoRefresh,
        bool makeDefault,
        CancellationToken ct)
    {
        var preferences = await PlaylistPreferencesStore.LoadAsync(ct).ConfigureAwait(false);
        var originalRefresh = preferences.RefreshFor(sourceId);
        var originalDefault = preferences.DefaultSourceId;
        var originalRefreshExplicitlyStored = preferences.RefreshBySource?.ContainsKey(sourceId) == true;

        try
        {
            await PlaylistPreferencesStore.SetRefreshAsync(sourceId, autoRefresh, ct).ConfigureAwait(false);
            if (makeDefault)
            {
                await PlaylistPreferencesStore.SetDefaultSourceAsync(sourceId, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            if (created)
            {
                await PlaylistPreferencesStore.RemoveSourceAsync(sourceId, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                if (originalRefreshExplicitlyStored)
                {
                    await PlaylistPreferencesStore.SetRefreshAsync(sourceId, originalRefresh, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await PlaylistPreferencesStore.SetRefreshAsync(sourceId, PlaylistRefresh.Off, CancellationToken.None).ConfigureAwait(false);
                }

                if (makeDefault)
                {
                    await PlaylistPreferencesStore.SetDefaultSourceAsync(originalDefault, CancellationToken.None).ConfigureAwait(false);
                }
            }

            throw;
        }
    }

    public Task<HlsProbeResult> ProbeXtreamHlsAsync(XtreamAccount account, string? streamId = null, CancellationToken ct = default) =>
        Xtream.ProbeHlsAsync(account, streamId, ct);

    public Task<IReadOnlyList<EpgFeed>> ListEpgFeedsAsync(CancellationToken ct = default) =>
        EpgFeeds.ListAsync(ct);

    public Task<EpgFeed> AddEpgFeedAsync(string name, string url, string? userAgent, CancellationToken ct = default) =>
        EpgFeeds.AddAsync(name, url, userAgent, ct: ct);

    /// <summary>
    /// Registers an XMLTV feed for a playlist unless the URL is already known. An unlinked feed with
    /// the same URL is adopted, so the feed follows the playlist's lifecycle.
    /// </summary>
    public async Task EnsureEpgFeedAsync(
        string name,
        string url,
        string? userAgent,
        long? sourceId = null,
        CancellationToken ct = default)
    {
        var feeds = await EpgFeeds.ListAsync(ct).ConfigureAwait(false);
        var existing = feeds.FirstOrDefault(
            feed => string.Equals(feed.Url, url, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (sourceId is not null && existing.SourceId is null)
            {
                await EpgFeeds.LinkAsync(existing.Id, sourceId, ct).ConfigureAwait(false);
                EpgChanged?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        await EpgFeeds.AddAsync(name, url, userAgent, sourceId, ct).ConfigureAwait(false);
        EpgChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpdateEpgFeedAsync(EpgFeed feed, CancellationToken ct = default)
    {
        var existing = await EpgFeeds.GetAsync(feed.Id, ct).ConfigureAwait(false);
        var urlChanged = existing is not null &&
                         !string.Equals(existing.Url.Trim(), feed.Url.Trim(), StringComparison.OrdinalIgnoreCase);
        await EpgFeeds.UpdateAsync(feed, ct).ConfigureAwait(false);
        if (urlChanged)
        {
            await EpgFeeds.RemoveProgrammesAsync(feed.Id, ct).ConfigureAwait(false);
        }

        EpgChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RemoveEpgFeedAsync(long id, CancellationToken ct = default)
    {
        await EpgFeeds.RemoveAsync(id, ct).ConfigureAwait(false);
        EpgChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> MoveEpgFeedAsync(long id, bool up, CancellationToken ct = default)
    {
        var moved = await EpgFeeds.MoveAsync(id, up, ct).ConfigureAwait(false);
        if (moved)
        {
            EpgChanged?.Invoke(this, EventArgs.Empty);
        }
        return moved;
    }

    public async Task<EpgRefreshResult> RefreshEpgFeedAsync(long id, CancellationToken ct = default)
    {
        var feed = await EpgFeeds.GetAsync(id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(T.Get("Error.EpgPortal"));
        await EpgFeeds.MarkErrorAsync(id, null, CancellationToken.None).ConfigureAwait(false);
        ReportProgress(T.Get("Progress.EpgRefresh"), feed.Name);
        try
        {
            var batch = await XmltvEpg
                .FetchAsync(feed.Id, feed.Url, feed.UserAgent, ct)
                .ConfigureAwait(false);
            var written = await EpgStore.ApplyAsync(feed.Id, batch, ct).ConfigureAwait(false);
            await EpgFeeds.MarkAsync(
                id,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                null,
                CancellationToken.None).ConfigureAwait(false);
            return new EpgRefreshResult(0, written, id);
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Falha no feed EPG '{feed.Name}'", ex);
            await EpgFeeds.MarkErrorAsync(id, ex.Message, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            ClearProgress();
            EpgChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task RefreshDueEpgFeedsAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromHours(Math.Clamp(GeneralSettings.GetInt("epg.feed_refresh_hours"), 1, 720));
        foreach (var feed in await EpgFeeds.ListAsync(ct).ConfigureAwait(false))
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }
            if (feed.LastSyncAtMs is { } last && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(last) < interval)
            {
                continue;
            }
            try
            {
                await RefreshEpgFeedAsync(feed.Id, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLogger.Log($"Falha no refresh inicial do feed EPG '{feed.Name}'", ex);
            }
        }
    }

    public async Task<EpgRefreshResult> RefreshEpgAsync(
        long sourceId,
        DateTimeOffset fromUtc,
        DateTimeOffset? toUtc,
        IProgress<EpgFetchProgress>? progress = null,
        CancellationToken ct = default)
    {
        var source = await Sources.GetAsync(sourceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(T.Get("Error.EpgPortal"));
        var isXtream = string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase);
        var isStalker = string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase);
        if ((!isXtream && !isStalker) || string.IsNullOrWhiteSpace(source.Url))
        {
            throw new InvalidOperationException(T.Get("Error.EpgPortal"));
        }

        await Sources.SetEpgStatusAsync(sourceId, EpgSyncStatus.Connecting, CancellationToken.None)
            .ConfigureAwait(false);
        ReportProgress(T.Get("Progress.EpgRefresh"), T.Get("Progress.Starting"));
        try
        {
            if (isXtream)
            {
                return await RefreshXtreamEpgAsync(source, fromUtc, toUtc, progress, ct).ConfigureAwait(false);
            }

            var options = await OptionsForEpgSourceAsync(source, ct).ConfigureAwait(false);
            var keys = await Channels.ListEpgKeysAsync(sourceId, ct).ConfigureAwait(false);
            var channelIds = await Channels.ListStalkerChannelIdsAsync(sourceId, ct).ConfigureAwait(false);
            if (keys.Count == 0)
            {
                await Sources.RecordEpgSyncAsync(
                    sourceId, EpgSyncStatus.Synced, 0, 0, DateTimeOffset.UtcNow, CancellationToken.None)
                    .ConfigureAwait(false);
                return new EpgRefreshResult(0, 0, sourceId);
            }

            using var epgSource = new StalkerEpgSource(options);
            var reported = progress is null
                ? null
                : new Progress<EpgFetchProgress>(value =>
                {
                    progress.Report(value);
                    ReportProgress(
                        T.Get("Progress.EpgRefresh"),
                        T.Get("Progress.SeasonsChecked", value.Completed, value.Total));
                });
            var fetched = await epgSource
                .FetchAsync(new EpgRequest(keys, fromUtc, toUtc, channelIds), reported, ct)
                .ConfigureAwait(false);
            var allowed = keys.ToHashSet(StringComparer.Ordinal);
            var accepted = fetched.Programmes
                .Where(programme => allowed.Contains(programme.ChannelKey))
                .ToList();
            if (accepted.Count != fetched.Programmes.Count)
            {
                AppLogger.Log(
                    $"EPG de '{source.Name}': {fetched.Programmes.Count - accepted.Count} programa(s) " +
                    "de canais filtrados pelo REGEX foram descartados.");
            }

            var written = await EpgStore
                .ApplyAsync(sourceId, new EpgBatch(accepted, fetched.FetchedAtUtc), ct)
                .ConfigureAwait(false);

            if (source.EpgUseLogos)
            {
                await ApplyEpgLogosAsync(source, options, ct).ConfigureAwait(false);
            }

            await Sources.RecordEpgSyncAsync(
                sourceId, EpgSyncStatus.Synced, keys.Count, written, DateTimeOffset.UtcNow, CancellationToken.None)
                .ConfigureAwait(false);
            return new EpgRefreshResult(keys.Count, written, sourceId);
        }
        catch (StalkerEpgMappingException ex)
        {
            // The portal answered, but none of its channel ids belongs to the REGEX-filtered
            // catalog. Keep the last counts and stop retrying until the user re-enables it.
            AppLogger.Log(
                $"EPG de '{source.Name}': sincronização automática desabilitada por ausência de canais do filtro.",
                ex);
            await Sources.SaveEpgConfigAsync(
                sourceId, false, source.EpgRefreshHours, source.EpgUseLogos, CancellationToken.None)
                .ConfigureAwait(false);
            await Sources.SetEpgStatusAsync(
                sourceId, EpgSyncStatus.DisabledNoChannels, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Falha no refresh EPG de '{source.Name}'", ex);
            await Sources.RecordEpgSyncAsync(
                sourceId, EpgSyncStatus.Failed, 0, 0, null, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            ClearProgress();
            EpgChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<EpgRefreshResult> RefreshXtreamEpgAsync(
        Source source,
        DateTimeOffset fromUtc,
        DateTimeOffset? toUtc,
        IProgress<EpgFetchProgress>? progress,
        CancellationToken ct)
    {
        var account = new XtreamAccount(source.Url!, source.Username!, source.Password!, source.PreferHls);
        var zone = XtreamServerTimeZone.ToTimeZone(source.ServerTimeZone) ?? TimeZoneInfo.Utc;
        var allowed = (await Channels.ListEpgKeysAsync(source.Id, ct).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
        var streams = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var channel in Channels
                           .StreamAsync(new ChannelFilter(source.Id, null, null, 10_000), ct)
                           .ConfigureAwait(false))
        {
            var marker = channel.Id.NativeId.IndexOf('#');
            if (marker <= 0)
            {
                continue;
            }
            var key = channel.Id.NativeId[..marker];
            var native = channel.Id.NativeId[(marker + 1)..];
            if (!allowed.Contains(key) ||
                !native.StartsWith("xtream:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            streams.TryAdd(key, native["xtream:".Length..]);
        }

        if (streams.Count == 0)
        {
            await Sources.RecordEpgSyncAsync(
                source.Id, EpgSyncStatus.Synced, 0, 0, DateTimeOffset.UtcNow, CancellationToken.None)
                .ConfigureAwait(false);
            return new EpgRefreshResult(0, 0, source.Id);
        }

        var fetched = DateTimeOffset.UtcNow;
        var live = new List<Programme>();
        var archive = new List<Programme>();
        var archiveKey = $"xtream.archive.{source.Id}";
        var archiveId = ArchiveGuidePlan.StoreId(source.Id);
        var attempted = false;
        var completed = 0;

        foreach (var (key, streamId) in streams)
        {
            ct.ThrowIfCancellationRequested();
            var shortEpg = await Xtream.ShortEpgAsync(account, streamId, 50, ct).ConfigureAwait(false);
            foreach (var entry in shortEpg)
            {
                var start = DateTimeOffset.FromUnixTimeMilliseconds(entry.StartUtcMs);
                var stop = DateTimeOffset.FromUnixTimeMilliseconds(entry.StopUtcMs);
                if (stop <= fromUtc || (toUtc is { } to && start >= to))
                {
                    continue;
                }
                var url = CatchupUrl.ForXtream(account, streamId, start, stop, zone, source.CatchupPreferHls);
                live.Add(new Programme(
                    key,
                    start,
                    stop,
                    entry.Title,
                    entry.Description,
                    url is not null ? CatchupUrl.TimeshiftPhpAlternate(url) ?? url : null,
                    source.Id));
            }

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!attempted && ArchiveGuidePlan.Due(ReadLongSetting(archiveKey), nowMs))
            {
                attempted = true;
                try
                {
                    var schedule = await Xtream.ScheduleAsync(account, streamId, ct).ConfigureAwait(false);
                    var windowStart = ArchiveGuidePlan.WindowStart(
                        nowMs,
                        source.CatchupDays > 0 ? source.CatchupDays : ArchiveGuidePlan.DefaultCatchupDays,
                        7 * 24 * 60 * 60 * 1000L);
                    var blockers = (await Programmes.ListAsync(
                            new GuideWindow([key], DateTimeOffset.FromUnixTimeMilliseconds(windowStart), DateTimeOffset.FromUnixTimeMilliseconds(nowMs)),
                            ct)
                        .ConfigureAwait(false))
                        .Select(p => (p.StartUtc.ToUnixTimeMilliseconds(), p.EndUtc.ToUnixTimeMilliseconds()))
                        .ToList();
                    foreach (var entry in ArchiveGuidePlan.ToStore(schedule, blockers, windowStart, nowMs))
                    {
                        var start = DateTimeOffset.FromUnixTimeMilliseconds(entry.StartUtcMs);
                        var stop = DateTimeOffset.FromUnixTimeMilliseconds(entry.StopUtcMs);
                        var url = CatchupUrl.ForXtream(account, streamId, start, stop, zone, source.CatchupPreferHls);
                        archive.Add(new Programme(
                            key,
                            start,
                            stop,
                            entry.Title,
                            entry.Description,
                            url is not null ? CatchupUrl.TimeshiftPhpAlternate(url) ?? url : null,
                            archiveId));
                    }
                    await SaveGeneralSettingAsync(archiveKey, nowMs.ToString(System.Globalization.CultureInfo.InvariantCulture), ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLogger.Log($"Falha no arquivo EPG de '{source.Name}'", ex);
                    var retry = ArchiveGuidePlan.FailedAt(nowMs);
                    await SaveGeneralSettingAsync(archiveKey, retry.ToString(System.Globalization.CultureInfo.InvariantCulture), CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }

            completed++;
            progress?.Report(new EpgFetchProgress(completed, streams.Count));
        }

        var written = await EpgStore.ApplyAsync(source.Id, new EpgBatch(live, fetched), ct).ConfigureAwait(false);
        if (archive.Count > 0)
        {
            written += await EpgStore.ApplyAsync(archiveId, new EpgBatch(archive, fetched), ct).ConfigureAwait(false);
        }

        await Sources.RecordEpgSyncAsync(
            source.Id,
            EpgSyncStatus.Synced,
            streams.Count,
            written,
            DateTimeOffset.UtcNow,
            CancellationToken.None).ConfigureAwait(false);
        return new EpgRefreshResult(streams.Count, written, source.Id);
    }

    private long? ReadLongSetting(string key) =>
        long.TryParse(GeneralSettings.Get(key), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private async Task<StalkerEpgOptions> OptionsForEpgSourceAsync(Source source, CancellationToken ct)
    {
        var settings = await EpgSettingsStore.LoadAsync(ct).ConfigureAwait(false);
        var mac = source.Url is null ? null : _stalkerMacs.GetValueOrDefault(PortalKey(source.Url));
        return new StalkerEpgOptions(
            source.Url,
            settings.Token,
            settings.ChannelMap,
            settings.StreamTemplate,
            mac ?? settings.Mac,
            settings.SerialNumber,
            settings.DeviceId,
            settings.DeviceId2,
            settings.Signature,
            !string.IsNullOrWhiteSpace(source.UserAgent) ? source.UserAgent : settings.UserAgent,
            !string.IsNullOrWhiteSpace(source.Referer) ? source.Referer : settings.Referer,
            !string.IsNullOrWhiteSpace(source.Username) ? source.Username : settings.Login,
            !string.IsNullOrWhiteSpace(source.Password) ? source.Password : settings.Password);
    }

    private async Task ApplyEpgLogosAsync(Source source, StalkerEpgOptions options, CancellationToken ct)
    {
        try
        {
            using var portal = new StalkerPortalSource(options);
            var channels = await portal.ListChannelsAsync(ct).ConfigureAwait(false);
            var logos = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var channel in channels)
            {
                if (string.IsNullOrWhiteSpace(channel.EpgKey))
                {
                    continue;
                }

                var url = MobileStalkerCatalogImporter.ResolveLogoUrl(channel.LogoUrl, source.Url ?? string.Empty);
                if (url is not null)
                {
                    logos[channel.EpgKey] = url;
                }
            }

            await Sources.UpdateEpgLogosAsync(source.Id, logos, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Falha ao aplicar logos EPG de '{source.Name}'", ex);
        }
    }

    private IPlaybackUrlResolver CreatePlaybackResolver(EpgSettings settings) =>
        new StalkerPlaybackUrlResolver(
            Sources,
            settings,
            portal => _stalkerMacs.GetValueOrDefault(PortalKey(portal)));

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string PortalKey(string portalUrl) =>
        portalUrl.Trim().TrimEnd('/').ToLowerInvariant();

    public async Task SaveEpgSettingsAsync(EpgSettings settings, CancellationToken ct = default)
    {
        await EpgSettingsStore.SaveAsync(settings, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(settings.PortalUrl) && !string.IsNullOrWhiteSpace(settings.Mac))
        {
            await EpgSettingsStore
                .SaveStalkerMacAsync(settings.PortalUrl, settings.Mac, ct)
                .ConfigureAwait(false);
            _stalkerMacs[PortalKey(settings.PortalUrl)] = settings.Mac.Trim();
        }

        var previous = _stalkerPortal;
        var next = new StalkerPortalSource(StalkerEpgOptions.From(settings));
        _stalkerPortal = next;
        StalkerPortal = next;
        StalkerImporter = new MobileStalkerCatalogImporter(next, MobileDatabase);
        (PlaybackResolver as IDisposable)?.Dispose();
        PlaybackResolver = CreatePlaybackResolver(settings);

        StalkerVod?.Dispose();
        var nextVod = new StalkerVodSource(StalkerEpgOptions.From(settings));
        StalkerVod = nextVod;
        StalkerVodImporter = new MobileStalkerVodImporter(nextVod, MobileDatabase);
        VodPlaybackResolver = new VodPlaybackUrlResolver(nextVod, nextVod.PortalUrl);
        VodLibrary.SetStalkerSource(nextVod);
        previous?.Dispose();
    }

    public async Task SaveOverlaySettingsAsync(OverlayPreferences preferences, CancellationToken ct = default)
    {
        await OverlaySettingsStore.SaveAsync(preferences, ct).ConfigureAwait(false);
        OverlaySettings = preferences;
    }

    public async Task SaveLanguageAsync(string culture, CancellationToken ct = default)
    {
        var normalized = AppLanguages.Normalize(culture);
        await LanguageSettingsStore.SaveAsync(new LanguageSettings(normalized), ct).ConfigureAwait(false);
        Language = new LanguageSettings(normalized);
        T.SetCulture(normalized);
    }

    public async Task SaveUiPreferencesAsync(UiPreferences preferences, CancellationToken ct = default)
    {
        await UiSettingsStore.SaveAsync(preferences, ct).ConfigureAwait(false);
        UiPreferences = preferences;
        UiPreferencesChanged?.Invoke(this, preferences);
    }

    public async Task SaveGeneralSettingAsync(string key, string value, CancellationToken ct = default)
    {
        // Atomic read-modify-write through the store gate: concurrent network/general edits
        // can no longer overwrite each other via a stale cached document.
        GeneralSettings = await _generalSettingsStore.UpdateAsync(current => current.With(key, value), ct).ConfigureAwait(false);
        if (key == "metadata_source")
        {
            VodLibrary.MetadataSource = value;
            HomeLibrary.MetadataSource = value;
            Trending.Enabled = !string.Equals(value, "off", StringComparison.OrdinalIgnoreCase);
            if (Trending.Enabled)
            {
                QueueTrendingRefresh();
            }
        }
        else if (key == "metadata_language")
        {
            TmdbVod.Language = value;
            Trending.Language = value;
            QueueTrendingRefresh();
        }
        else if (key == "wifi_only")
        {
            VodDownload.WifiOnly = bool.TryParse(value, out var wifiOnly) && wifiOnly;
        }
        else if (key == "logging")
        {
            AppLogger.Detailed = bool.TryParse(value, out var detailed) && detailed;
        }
        else if (key == FeatureFlags.Key(RolloutFeature.F7))
        {
            Sports.SetEnabled(bool.TryParse(value, out var enabled) && enabled);
        }
        GeneralSettingsChanged?.Invoke(this, GeneralSettings);
    }

    public async Task SetVodHiddenAsync(VodTitle title, bool hidden, CancellationToken ct = default)
    {
        await VodLibrary.SetHiddenAsync(title, hidden, ct).ConfigureAwait(false);
        CatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task SaveGeneralSettingAsync(string key, bool value, CancellationToken ct = default) =>
        SaveGeneralSettingAsync(key, value ? "true" : "false", ct);

    public Task SaveGeneralSettingAsync(string key, int value, CancellationToken ct = default) =>
        SaveGeneralSettingAsync(key, value.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);

    public bool SettingsLocked =>
        GeneralSettings.GetBool("settings_lock") ||
        (GeneralSettings.GetBool("profile_lock") && !string.IsNullOrEmpty(CurrentProfile?.PinHash));

    public Task<bool> VerifySettingsPinAsync(string pin, CancellationToken ct = default)
    {
        if (!SettingsLocked)
        {
            return Task.FromResult(true);
        }

        var hashes = new List<string?>
        {
            GeneralSettings.GetBool("settings_lock") ? GeneralSettings.Get("settings_lock_pin") : null,
            GeneralSettings.GetBool("profile_lock") ? CurrentProfile?.PinHash : null,
        };
        return Task.FromResult(Pins.Verify(PinDoor.Settings, pin, [.. hashes]).Accepted);
    }

    /// <summary>Closes session-only unlocks and clears throttling when the app is left.</summary>
    public void ResetLocks()
    {
        VodLibrary.Relock();
        foreach (var door in Enum.GetValues<PinDoor>())
        {
            Pins.Reset(door);
        }
    }

    private async void OnProfilesChanged(object? sender, EventArgs e)
    {
        // Overlapping raises are sequenced: a handler whose repository read finishes after a
        // newer change began must not apply its (now possibly obsolete) profile over the
        // newer context. The apply segment itself is synchronous, and the previous-context
        // comparison is against the last applied context at that moment.
        var sequence = await _profileApplier.ApplyAsync(
            () => Profiles.CurrentAsync(),
            profile =>
            {
                var previousProfileId = CurrentProfile?.Id ?? 1;
                var previousKidsOnly = CurrentProfile?.IsKids == true;
                CurrentProfile = profile;
                VodLibrary.ProfileId = CurrentProfile?.Id ?? 1;
                VodLibrary.KidsOnly = CurrentProfile?.IsKids == true;
                // Lifecycle boundary: the version moves only when the effective context just
                // applied (together with the VodLibrary context above) differs from the
                // previously applied one, so unrelated list notifications (create/rename of
                // a non-active profile) do not invalidate in-flight operations, while
                // A → B → A always does.
                if (VodLibrary.ProfileId != previousProfileId || VodLibrary.KidsOnly != previousKidsOnly)
                {
                    Interlocked.Increment(ref _profileVersion);
                }
            }).ConfigureAwait(true);
        if (sequence < 0)
        {
            return; // Superseded by a newer profile change; its handler owns the event.
        }

        VodLibrary.Relock();
        Sports.SetContext((int)(CurrentProfile?.Id ?? 1), Language.Culture);
        await Sports.InitializeAsync().ConfigureAwait(true);
        if (!_profileApplier.IsLatest(sequence))
        {
            return; // A newer change applied meanwhile; it will raise the event.
        }

        foreach (var door in Enum.GetValues<PinDoor>())
        {
            Pins.Reset(door);
        }

        ProfilesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RecordWatchAsync(Channel channel, string? category, CancellationToken ct = default)
    {
        AppLogger.Verbose($"Tuned {channel.Name} ({category ?? "uncategorised"}).");
        if (!GeneralSettings.GetBool("watch_history"))
        {
            return;
        }

        await WatchHistory.RecordAsync(channel, category, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
    }

    public void ReportProgress(string title, string detail = "") =>
        ProgressChanged?.Invoke(this, new UiProgress(title, detail));

    public void ClearProgress() => ProgressChanged?.Invoke(this, null);

    public async Task SaveSourceFiltersAsync(
        string categoryRegex,
        bool showHiddenCategories,
        CancellationToken ct = default)
    {
        await SourceFilterStore
            .SaveAsync(new SourceFilterPreferences(categoryRegex, showHiddenCategories), ct)
            .ConfigureAwait(false);

        CatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    public string? GetStalkerMac(string? portalUrl) =>
        string.IsNullOrWhiteSpace(portalUrl)
            ? null
            : _stalkerMacs.GetValueOrDefault(PortalKey(portalUrl));

    /// <summary>
    /// Full per-source edit, matching `OwnTV_Core.SourceEditor`: name/origin, per-source provider
    /// options (UA, Referer, Xtream credentials + prefer-HLS, catch-up HLS) and Live/Movies/Series
    /// scope. Blank name/address keeps current; blank UA/Referer clears; blank Xtream password keeps
    /// current. Returns whether a re-sync is needed.
    /// </summary>
    public async Task<bool> UpdateSourceDetailsAsync(
        long sourceId,
        string name,
        string? url,
        string? importOrigin,
        string? mac,
        string userAgent,
        string referer,
        string username,
        string password,
        bool preferHls,
        bool catchupPreferHls,
        bool syncLive,
        bool syncMovies,
        bool syncSeries,
        CancellationToken ct = default)
    {
        var existing = await Sources.GetAsync(sourceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(T.Get("Error.SourceMissing"));

        var kind = existing.Kind.ToLowerInvariant();
        var isXtream = kind == "xtream";
        var newUserAgent = BlankToNull(userAgent);
        var newReferer = BlankToNull(referer);
        var newUsername = isXtream ? BlankToNull(username) ?? existing.Username : existing.Username;
        var newPassword = isXtream
            ? (password.Length > 0 ? password : existing.Password)
            : existing.Password;
        var newPreferHls = isXtream ? preferHls : existing.PreferHls;

        // `UpdatePlaylistSourceAsync` saves name/origin(+MAC for Stalker) and reports resync needs.
        var needsResync = await UpdatePlaylistSourceAsync(
                sourceId, name, url, importOrigin, mac, ct)
            .ConfigureAwait(false);

        var accountChanged = isXtream &&
            (!string.Equals(existing.Username, newUsername, StringComparison.Ordinal) ||
             !string.Equals(existing.Password, newPassword, StringComparison.Ordinal));
        var scopeTurnedOn =
            (!existing.SyncLive && syncLive) ||
            (!existing.SyncMovies && syncMovies) ||
            (!existing.SyncSeries && syncSeries);
        needsResync = needsResync || accountChanged || scopeTurnedOn;

        await Sources.SaveProviderConfigAsync(
                sourceId,
                newUsername,
                newPassword,
                newUserAgent,
                newReferer,
                newPreferHls,
                existing.CatchupDays,
                catchupPreferHls,
                existing.ServerTimeZone,
                existing.GiveUpMs,
                ct)
            .ConfigureAwait(false);
        await Sources.SaveScopeAsync(sourceId, syncLive, syncMovies, syncSeries, ct).ConfigureAwait(false);
        CatalogChanged?.Invoke(this, EventArgs.Empty);
        return needsResync;
    }

    private static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Saves an edited playlist. Returns whether the provider details changed enough to need a
    /// fresh fetch, following the mobile core's SourceEditor.needsResync rule.</summary>
    public async Task<bool> UpdatePlaylistSourceAsync(
        long sourceId,
        string name,
        string? url,
        string? importOrigin,
        string? mac,
        CancellationToken ct = default)
    {
        var existing = await Sources.GetAsync(sourceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(T.Get("Error.SourceMissing"));

        var newUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        var newMac = string.IsNullOrWhiteSpace(mac) ? null : mac.Trim();
        var isStalker = string.Equals(existing.Kind, "stalker", StringComparison.OrdinalIgnoreCase);
        var oldMac = existing.Url is null ? null : _stalkerMacs.GetValueOrDefault(PortalKey(existing.Url));
        var macChanged = isStalker && newMac is not null &&
                         !string.Equals(newMac, oldMac, StringComparison.Ordinal);
        var urlChanged = !string.Equals(existing.Url, newUrl, StringComparison.Ordinal);
        var originChanged = !string.Equals(existing.ImportOrigin, importOrigin, StringComparison.Ordinal);

        await Sources.UpdateSourceAsync(sourceId, name, newUrl, importOrigin, ct).ConfigureAwait(false);
        if (isStalker && newMac is not null)
        {
            if (newUrl is not null)
            {
                await EpgSettingsStore.SaveStalkerMacAsync(newUrl, newMac, ct).ConfigureAwait(false);
                _stalkerMacs[PortalKey(newUrl)] = newMac;
            }

            if (oldMac is not null && newUrl is not null &&
                !string.Equals(PortalKey(existing.Url!), PortalKey(newUrl), StringComparison.Ordinal))
            {
                _stalkerMacs.Remove(PortalKey(existing.Url!));
            }
        }

        CatalogChanged?.Invoke(this, EventArgs.Empty);
        return urlChanged || originChanged || macChanged || existing.UpdatedAtUtc == default;
    }

    /// <summary>Adds a new M3U playlist from a local file or an http(s) address.</summary>
    public async Task<M3uLibraryImportResult> ImportPlaylistAsync(
        string sourceName,
        string origin,
        string? userAgent = null,
        string? referer = null,
        bool catchupPreferHls = false,
        string? epgUrl = null,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(origin);

        M3uLibraryImportResult result;
        var localPath = LocalPlaylistPath(origin);
        if (localPath is not null)
        {
            result = await PlaylistImporter.ImportAllAsync(
                new PlaylistImportRequest(
                    sourceName,
                    FilePath: localPath,
                    UserAgent: userAgent,
                    Referer: referer,
                    CatchupPreferHls: catchupPreferHls),
                progress,
                ct, profileIds: CurrentProfileIds).ConfigureAwait(false);
        }
        else if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
                 uri.Scheme is "http" or "https")
        {
            using var response = await GetPlaylistResponseAsync(uri, userAgent, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            result = await PlaylistImporter.ImportAllAsync(
                new PlaylistImportRequest(
                    sourceName,
                    uri.AbsoluteUri,
                    "m3u",
                    Content: content,
                    UserAgent: userAgent,
                    Referer: referer,
                    CatchupPreferHls: catchupPreferHls),
                progress,
                ct, profileIds: CurrentProfileIds).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException(T.Get("Error.NoOrigin"));
        }

        CatalogChanged?.Invoke(this, EventArgs.Empty);
        QueueTrendingRefresh();
        await RegisterEpgFeedsAsync(
                result.Channels.SourceId, sourceName, epgUrl, result.Channels.EpgUrls, userAgent)
            .ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Keeps the feeds a playlist registered in step with what the playlist declares: a manually
    /// entered URL wins over the header, an unlinked feed with the same URL is adopted, and a
    /// playlist that already has a guide attached (manual or previously discovered) is left alone.
    /// </summary>
    private async Task RegisterEpgFeedsAsync(
        long sourceId,
        string sourceName,
        string? manualUrl,
        IReadOnlyList<string>? detectedUrls,
        string? userAgent)
    {
        if (sourceId <= 0)
        {
            return;
        }

        var feeds = await EpgFeeds.ListAsync().ConfigureAwait(false);
        if (feeds.Any(feed => feed.SourceId == sourceId))
        {
            return;
        }

        string[] desired = !string.IsNullOrWhiteSpace(manualUrl)
            ? [manualUrl.Trim()]
            : (detectedUrls ?? []).ToArray();
        if (desired.Length == 0)
        {
            return;
        }

        var changed = false;
        foreach (var url in desired)
        {
            var existing = feeds.FirstOrDefault(
                feed => string.Equals(feed.Url, url, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                await EpgFeeds.AddAsync(sourceName, url, userAgent, sourceId).ConfigureAwait(false);
                changed = true;
            }
            else if (existing.SourceId is null)
            {
                await EpgFeeds.LinkAsync(existing.Id, sourceId).ConfigureAwait(false);
                changed = true;
            }
        }

        if (changed)
        {
            EpgChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Resolves plain paths and <c>file://</c> URIs to an existing local playlist file.</summary>
    private static string? LocalPlaylistPath(string origin)
    {
        var path = Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsFile
            ? uri.LocalPath
            : origin;
        return File.Exists(path) ? path : null;
    }

    /// <summary>Downloads a playlist with the source's User-Agent, when one is configured.</summary>
    private async Task<HttpResponseMessage> GetPlaylistResponseAsync(
        Uri uri,
        string? userAgent,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent.Trim());
        }

        return await _playlistClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Re-imports one provider (M3U file/URL or Stalker portal) in place.</summary>
    public async Task<SourceResyncResult> ResyncSourceAsync(
        long sourceId,
        CancellationToken ct = default,
        bool removeMissing = false)
    {
        var source = await Sources.GetAsync(sourceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(T.Get("Error.SourceMissing"));
        var cleanup = await PlaylistPreferencesStore.GetNameCleanupAsync(sourceId, ct).ConfigureAwait(false);

        if (string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase))
        {
            var options = await OptionsForEpgSourceAsync(source, ct).ConfigureAwait(false);
            if (!options.IsConfigured)
            {
                throw new InvalidOperationException(T.Get("Error.StalkerImportPortal"));
            }

            using var portal = new StalkerPortalSource(options);
            var channels = await new MobileStalkerCatalogImporter(portal, MobileDatabase)
                .ImportAsync(new StalkerImportRequest(
                    source.Name,
                    ReplaceExisting: removeMissing,
                    NameCleanup: cleanup), ct: ct, profileIds: CurrentProfileIds)
                .ConfigureAwait(false);
            var vod = await ImportStalkerVodForSourceAsync(
                    source.Name, options, ct, prune: removeMissing)
                .ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            QueueTrendingRefresh();
            return new SourceResyncResult(channels, vod);
        }

        if (string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(source.Url) ||
                string.IsNullOrWhiteSpace(source.Username) ||
                string.IsNullOrWhiteSpace(source.Password))
            {
                throw new InvalidOperationException(T.Get("Error.StalkerImportPortal"));
            }
            var result = await XtreamImporter.ImportAsync(
                new XtreamImportRequest(
                    source.Name,
                    source.Url,
                    source.Username,
                    source.Password,
                    source.PreferHls,
                    source.CatchupDays,
                    source.CatchupPreferHls,
                    source.UserAgent,
                    source.Referer,
                    source.ServerTimeZone,
                    source.GiveUpMs,
                    removeMissing,
                    cleanup),
                ct: ct, profileIds: CurrentProfileIds).ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            QueueTrendingRefresh();
            return new SourceResyncResult(result.Channels, result.Vod);
        }

        if (!string.Equals(source.Kind, "m3u", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(T.Get("Error.SourceKind", source.Kind));
        }

        var origin = source.ImportOrigin ?? source.Url;
        if (string.IsNullOrWhiteSpace(origin))
        {
            throw new InvalidOperationException(T.Get("Error.NoOrigin"));
        }

        var resyncPath = LocalPlaylistPath(origin);
        if (resyncPath is not null)
        {
            var result = await PlaylistImporter.ImportAllAsync(
                new PlaylistImportRequest(
                    source.Name,
                    source.Url,
                    source.Kind,
                    FilePath: resyncPath,
                    ReplaceExistingChannels: removeMissing,
                    NameCleanup: cleanup,
                    PruneMissingVod: removeMissing,
                    UserAgent: source.UserAgent,
                    Referer: source.Referer,
                    CatchupPreferHls: source.CatchupPreferHls),
                ct: ct, profileIds: CurrentProfileIds).ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            QueueTrendingRefresh();
            await RegisterEpgFeedsAsync(source.Id, source.Name, null, result.Channels.EpgUrls, source.UserAgent)
                .ConfigureAwait(false);
            return new SourceResyncResult(result.Channels, result.Vod);
        }

        if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https")
        {
            using var response = await GetPlaylistResponseAsync(uri, source.UserAgent, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var result = await PlaylistImporter.ImportAllAsync(
                new PlaylistImportRequest(
                    source.Name,
                    source.Url,
                    source.Kind,
                    Content: content,
                    ReplaceExistingChannels: removeMissing,
                    NameCleanup: cleanup,
                    PruneMissingVod: removeMissing,
                    UserAgent: source.UserAgent,
                    Referer: source.Referer,
                    CatchupPreferHls: source.CatchupPreferHls),
                ct: ct, profileIds: CurrentProfileIds).ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            QueueTrendingRefresh();
            await RegisterEpgFeedsAsync(source.Id, source.Name, null, result.Channels.EpgUrls, source.UserAgent)
                .ConfigureAwait(false);
            return new SourceResyncResult(result.Channels, result.Vod);
        }

        throw new InvalidOperationException(T.Get("Error.OriginUnavailable"));
    }

    /// <summary>Clears every local channel, category and source while keeping settings and manual EPG feeds.</summary>
    public async Task<int> ClearChannelsAsync(CancellationToken ct = default)
    {
        var removed = await new MobileCatalogWriter(MobileDatabase).ClearAsync(ct).ConfigureAwait(false);
        await PurgeUserDataOrphansAsync(deletedSourceId: null, ct).ConfigureAwait(false);
        await EpgFeeds.RemoveAllLinkedAsync(ct).ConfigureAwait(false);
        EpgChanged?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    /// <summary>Deletes one playlist, all catalog data imported from it and the guides it registered.</summary>
    public async Task DeleteSourceAsync(long sourceId, CancellationToken ct = default)
    {
        await new MobileCatalogWriter(MobileDatabase).DeleteSourceAsync(sourceId, ct).ConfigureAwait(false);
        await PurgeUserDataOrphansAsync(sourceId, ct).ConfigureAwait(false);
        await EpgFeeds.RemoveBySourceAsync(sourceId, ct).ConfigureAwait(false);
        await PlaylistPreferencesStore.RemoveSourceAsync(sourceId, ct).ConfigureAwait(false);
        await SourceConnectionTestStore.RemoveSourceAsync(sourceId, ct).ConfigureAwait(false);
        CatalogChanged?.Invoke(this, EventArgs.Empty);
        EpgChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Mobile orphan cleanup after catalog removal: per-source playback prefs/quirks are deleted
    /// by source, then Room purge rules drop favorites/history/progress/content-order/custom-category/
    /// series-order rows whose catalog items no longer exist. Downloads are kept (local files).
    /// </summary>
    private async Task PurgeUserDataOrphansAsync(long? deletedSourceId, CancellationToken ct)
    {
        await using var connection = await MobileDatabase.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            if (deletedSourceId is { } sourceId)
            {
                await PlaybackPrefsDao.DeleteBySourceAsync(conn, sourceId, token).ConfigureAwait(false);
                await PlaybackQuirkDao.DeleteBySourceAsync(conn, sourceId, token).ConfigureAwait(false);
            }

            await FavoriteDao.PurgeOrphansAsync(conn, token).ConfigureAwait(false);
            await HistoryDao.PurgeOrphansAsync(conn, token).ConfigureAwait(false);
            await ProgressDao.PurgeOrphansAsync(conn, token).ConfigureAwait(false);
            await ContentOrderDao.PurgeOrphansAsync(conn, token).ConfigureAwait(false);
            await CustomCategoryDao.PurgeOrphansAsync(conn, token).ConfigureAwait(false);
            await SeriesSortOrderDao.PurgeOrphansAsync(conn, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<SourceTestResult> TestSourceAsync(long sourceId, CancellationToken ct = default)
    {
        var source = await Sources.GetAsync(sourceId, ct).ConfigureAwait(false)
                     ?? throw new InvalidOperationException($"Source {sourceId} no longer exists.");
        return await ConnectionTester.TestAsync(source, ct).ConfigureAwait(false);
    }

    /// <summary>Opens sample streams to learn the provider's connection ceiling.</summary>
    public async Task<ConnectionLimitInfo> MeasureSourceAsync(
        long sourceId,
        IProgress<ProbeProgress>? progress = null,
        CancellationToken ct = default)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var previous = Interlocked.Exchange(ref _measurementCts, linked);
        previous?.Dispose();
        try
        {
            var source = await Sources.GetAsync(sourceId, linked.Token).ConfigureAwait(false)
                         ?? throw new InvalidOperationException($"Source {sourceId} no longer exists.");
            return await ConnectionTester.MeasureAsync(source, progress, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            if (ReferenceEquals(_measurementCts, linked))
            {
                _measurementCts = null;
            }

            linked.Dispose();
        }
    }

    /// <summary>Abandons a running measurement; partial results are discarded.</summary>
    public void CancelMeasurement()
    {
        try
        {
            _measurementCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The measurement finished between the click and the cancel.
        }
    }

    public Task<ConnectionLimitInfo> GetConnectionLimitAsync(
        long sourceId,
        CancellationToken ct = default) =>
        SourceConnectionTestStore.LoadAsync(sourceId, ct);

    public Task<ConnectionLimitInfo> SetIgnoreConnectionLimitAsync(
        long sourceId,
        bool ignore,
        CancellationToken ct = default) =>
        ConnectionTester.SetIgnoreAsync(sourceId, ignore, ct);

    public async Task<PlaylistImportResult> ImportStalkerChannelsAsync(
        string sourceName,
        CancellationToken ct = default) =>
        (await ImportStalkerLibraryAsync(sourceName, null, ct).ConfigureAwait(false)).Channels;

    /// <summary>Live channels and both VOD catalogues from one Stalker portal, like the mobile sync.</summary>
    public async Task<StalkerLibraryImportResult> ImportStalkerLibraryAsync(
        string sourceName,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default,
        SyncScopeChoice live = SyncScopeChoice.Now,
        SyncScopeChoice movies = SyncScopeChoice.Now,
        SyncScopeChoice series = SyncScopeChoice.Now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        var settings = await EpgSettingsStore.LoadAsync(ct).ConfigureAwait(false);
        var options = StalkerEpgOptions.From(settings);
        if (!options.IsConfigured)
        {
            throw new InvalidOperationException(T.Get("Error.StalkerImportPortal"));
        }

        var emptyChannels = new PlaylistImportResult(0, 0, 0, 0, TimeSpan.Zero);
        var emptyVod = new VodImportResult(0, 0, 0);
        var anySection = live != SyncScopeChoice.Off || movies != SyncScopeChoice.Off || series != SyncScopeChoice.Off;
        if (!anySection)
        {
            return new StalkerLibraryImportResult(emptyChannels, emptyVod);
        }

        var sourceId = await EnsureStalkerSourceAsync(sourceName, options, ct, live, movies, series).ConfigureAwait(false);
        var priorityLive = live == SyncScopeChoice.Now;
        var priorityMovies = movies == SyncScopeChoice.Now;
        var prioritySeries = series == SyncScopeChoice.Now;
        var remainderLive = live == SyncScopeChoice.Later;
        var remainderMovies = movies == SyncScopeChoice.Later;
        var remainderSeries = series == SyncScopeChoice.Later;

        var channels = emptyChannels;
        var vod = emptyVod;

        if (priorityLive)
        {
            using var portal = new StalkerPortalSource(options);
            channels = await new MobileStalkerCatalogImporter(portal, MobileDatabase)
                .ImportAsync(new StalkerImportRequest(sourceName), ct: ct, profileIds: CurrentProfileIds)
                .ConfigureAwait(false);
        }

        if (priorityMovies || prioritySeries)
        {
            vod = await ImportStalkerVodScopeAsync(
                    sourceName,
                    options,
                    priorityMovies,
                    prioritySeries,
                    progress,
                    ct,
                    pruneMissing: false)
                .ConfigureAwait(false);
        }

        CatalogChanged?.Invoke(this, EventArgs.Empty);
        QueueTrendingRefresh();

        if (remainderLive || remainderMovies || remainderSeries)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await SyncStalkerSourceScopeAsync(
                            sourceId,
                            sourceName,
                            options,
                            remainderLive,
                            remainderMovies,
                            remainderSeries,
                            progress,
                            ct)
                        .ConfigureAwait(false);
                    CatalogChanged?.Invoke(this, EventArgs.Empty);
                    QueueTrendingRefresh();
                }
                catch (Exception ex)
                {
                    AppLogger.Log($"Stalker background sync failed for '{sourceName}'", ex);
                }
            });
        }

        return new StalkerLibraryImportResult(channels, vod);
    }

    private async Task<long> EnsureStalkerSourceAsync(
        string sourceName,
        StalkerEpgOptions options,
        CancellationToken ct,
        SyncScopeChoice live,
        SyncScopeChoice movies,
        SyncScopeChoice series)
    {
        var portalUrl = options.PortalUrl!.Trim();
        var writer = new MobileCatalogWriter(MobileDatabase);
        var source = await writer.EnsureSourceAsync(
                new CatalogSourceDescriptor(
                    sourceName,
                    MobileStalkerSources.Kind,
                    portalUrl,
                    portalUrl,
                    Username: NullIfBlank(options.Login),
                    Password: string.IsNullOrWhiteSpace(options.Password) ? null : options.Password,
                    UserAgent: NullIfBlank(options.UserAgent),
                    Referer: NullIfBlank(options.Referer),
                    SyncLive: live != SyncScopeChoice.Off,
                    SyncMovies: movies != SyncScopeChoice.Off,
                    SyncSeries: series != SyncScopeChoice.Off),
                ct)
            .ConfigureAwait(false);
        return source.Id;
    }

    private async Task<VodImportResult> ImportStalkerVodScopeAsync(
        string sourceName,
        StalkerEpgOptions options,
        bool includeMovies,
        bool includeSeries,
        IProgress<PlaylistImportProgress>? progress,
        CancellationToken ct,
        bool pruneMissing)
    {
        using var vodSource = new StalkerVodSource(options);
        return await new MobileStalkerVodImporter(vodSource, MobileDatabase)
            .ImportAsync(
                new VodImportRequest(sourceName, VodKind.Movie, true, progress, PruneMissing: pruneMissing),
                ct,
                includeMovies,
                includeSeries,
                profileIds: CurrentProfileIds)
            .ConfigureAwait(false);
    }

    private async Task SyncStalkerSourceScopeAsync(
        long sourceId,
        string sourceName,
        StalkerEpgOptions options,
        bool syncLive,
        bool syncMovies,
        bool syncSeries,
        IProgress<PlaylistImportProgress>? progress,
        CancellationToken ct)
    {
        if (syncLive)
        {
            using var portal = new StalkerPortalSource(options);
            _ = await new MobileStalkerCatalogImporter(portal, MobileDatabase)
                .ImportAsync(new StalkerImportRequest(sourceName, ReplaceExisting: false), ct: ct, profileIds: CurrentProfileIds)
                .ConfigureAwait(false);
        }

        if (syncMovies || syncSeries)
        {
            _ = await ImportStalkerVodScopeAsync(
                    sourceName,
                    options,
                    syncMovies,
                    syncSeries,
                    progress,
                    ct,
                    pruneMissing: false)
                .ConfigureAwait(false);
        }
    }

    private async Task<VodImportResult> ImportStalkerVodForSourceAsync(
        string sourceName,
        StalkerEpgOptions options,
        CancellationToken ct,
        bool prune = true)
    {
        using var vodSource = new StalkerVodSource(options);
        return await new MobileStalkerVodImporter(vodSource, MobileDatabase)
            .ImportAsync(new VodImportRequest(
                sourceName, VodKind.Movie, true, PruneMissing: prune), ct, includeMovies: true, includeSeries: true, profileIds: CurrentProfileIds)
            .ConfigureAwait(false);
    }

    public async Task<VodImportResult> ImportStalkerVodAsync(
        VodKind kind,
        string sourceName,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        var settings = await EpgSettingsStore.LoadAsync(ct).ConfigureAwait(false);
        var options = StalkerEpgOptions.From(settings);
        if (!options.IsConfigured)
        {
            throw new InvalidOperationException(T.Get("Error.StalkerImportPortal"));
        }

        using var vodSource = new StalkerVodSource(options);
        var result = await new MobileStalkerVodImporter(vodSource, MobileDatabase)
            .ImportAsync(new VodImportRequest(sourceName, kind, true, progress), ct, includeMovies: true, includeSeries: true, profileIds: CurrentProfileIds)
            .ConfigureAwait(false);
        QueueTrendingRefresh();
        return result;
    }

    public async Task<VodImportResult> ImportM3uVodAsync(
        string sourceName,
        Stream content,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var request = new VodImportRequest(sourceName, VodKind.Movie, true, progress) with
        {
            Content = content
        };
        var result = await PlaylistImporter.ImportVodAsync(request, ct, CurrentProfileIds).ConfigureAwait(false);
        QueueTrendingRefresh();
        return result;
    }

    public async Task<BackupFormat> ProbeBackupAsync(string path, CancellationToken ct = default)
    {
        var (stream, format) = await OpenBackupAsync(path, ct).ConfigureAwait(false);
        await using (stream)
        {
            return format;
        }
    }

    public Task<BackupImportResult> ImportBackupAsync(
        string path,
        string? password,
        CancellationToken ct = default) =>
        ImportBackupAsync(path, password, MergePolicy.Merge, ct);

    public async Task<BackupImportResult> ImportBackupAsync(
        string path,
        string? password,
        MergePolicy policy,
        CancellationToken ct = default)
    {
        var (stream, format) = await OpenBackupAsync(path, ct).ConfigureAwait(false);
        await using (stream)
        {
            var incoming = await _codec.ReadAsync(stream, password, ct).ConfigureAwait(false);
            var local = await SyncPayloads.ExportAsync(ct).ConfigureAwait(false);
            var merge = _merge.Merge(new MergeInput(
                local,
                incoming,
                Enum.GetValues<BackupSection>().ToHashSet(),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Policy: policy));

            await SyncPayloads.ApplyAsync(merge.ToPayload(local.SchemaVersion), ct).ConfigureAwait(false);
            var incomingFacts = incoming.Sections.Values.SelectMany(section => section.Facts).ToArray();
            await ApplyF2FactsAsync(incomingFacts, ct).ConfigureAwait(false);
            await ApplySportsFactsAsync(incomingFacts, ct).ConfigureAwait(false);
            var assets = await _assets.ApplyAsync(incoming.Assets, ct).ConfigureAwait(false);
            return new BackupImportResult(merge.Changes.Count, assets, format);
        }
    }

    private async Task PersistF2FactsAsync(CancellationToken ct)
    {
        var current = await SyncPayloads.ExportAsync(ct).ConfigureAwait(false);
        var snapshot = await CaptureF2SnapshotAsync(ct).ConfigureAwait(false);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var configs = new Dictionary<int, SportsConfig>();
        foreach (var profile in await Profiles.ListAsync(ct).ConfigureAwait(false))
        {
            configs[(int)profile.Id] = await _sportsConfigs.LoadAsync((int)profile.Id, ct).ConfigureAwait(false);
        }

        var facts = F2BackupFacts.ToFacts(snapshot, nowMs, DeviceIdentity.DeviceId)
            .Concat(SportsBackupFacts.ToFacts(configs, nowMs, DeviceIdentity.DeviceId))
            .ToArray();
        var payload = new BackupPayload(
            current.SchemaVersion,
            new Dictionary<BackupSection, SectionData>(current.Sections)
            {
                [BackupSection.Settings] = new SectionData(BackupSection.Settings, facts),
            },
            current.Assets);
        await SyncPayloads.ApplyAsync(payload, ct).ConfigureAwait(false);
    }

    private async Task<F2Snapshot> CaptureF2SnapshotAsync(CancellationToken ct)
    {
        var sources = await Sources.ListAsync(ct).ConfigureAwait(false);
        var xtream = sources
            .Where(source => string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase))
            .Select(source => new F2XtreamSourceSnapshot(
                source.Name,
                source.Url ?? string.Empty,
                source.Username ?? string.Empty,
                source.Password ?? string.Empty,
                source.PreferHls,
                source.CatchupDays,
                source.CatchupPreferHls,
                source.UserAgent,
                source.Referer,
                source.ServerTimeZone,
                source.GiveUpMs))
            .ToList();
        var feeds = await EpgFeeds.ListAsync(ct).ConfigureAwait(false);
        return new F2Snapshot(xtream, feeds, Proxy, Dns);
    }

    private async Task ApplyF2FactsAsync(IEnumerable<Fact> facts, CancellationToken ct)
    {
        var relevant = facts
            .Where(fact => fact.EntityKey is F2BackupFacts.XtreamKey or F2BackupFacts.FeedsKey
                or F2BackupFacts.ProxyKey or F2BackupFacts.DnsKey)
            .ToList();
        if (relevant.Count == 0)
        {
            return;
        }

        var snapshot = F2BackupFacts.FromFacts(relevant);
        if (relevant.Any(fact => fact.EntityKey == F2BackupFacts.XtreamKey))
        {
            foreach (var account in snapshot.XtreamSources)
            {
                await new MobileCatalogWriter(MobileDatabase)
                    .EnsureSourceAsync(
                        new CatalogSourceDescriptor(
                            account.Name,
                            "xtream",
                            account.Url,
                            account.Url,
                            account.Username,
                            account.Password,
                            account.UserAgent,
                            account.Referer,
                            account.PreferHls,
                            account.CatchupDays,
                            account.CatchupPreferHls,
                            account.ServerTimeZone,
                            account.GiveUpMs),
                        ct)
                    .ConfigureAwait(false);
            }
        }

        if (relevant.Any(fact => fact.EntityKey == F2BackupFacts.FeedsKey))
        {
            await EpgFeeds.MergeJsonAsync(EpgFeedJson.Write(snapshot.EpgFeeds), ct).ConfigureAwait(false);
            EpgChanged?.Invoke(this, EventArgs.Empty);
        }

        if (relevant.Any(fact => fact.EntityKey == F2BackupFacts.ProxyKey))
        {
            await SaveProxyAsync(snapshot.Proxy, ct).ConfigureAwait(false);
        }

        if (relevant.Any(fact => fact.EntityKey == F2BackupFacts.DnsKey))
        {
            await SaveDnsAsync(snapshot.Dns, ct).ConfigureAwait(false);
        }
    }

    private async Task ApplySportsFactsAsync(IEnumerable<Fact> facts, CancellationToken ct)
    {
        var configs = SportsBackupFacts.FromFacts(facts);
        const string coreBlock = "core:block:sportsConfigs:";
        foreach (var fact in facts.Where(fact => fact.EntityKey.StartsWith(coreBlock, StringComparison.Ordinal)))
        {
            if (int.TryParse(fact.EntityKey[coreBlock.Length..], out var profileId) && profileId > 0)
            {
                configs[profileId] = SportsConfig.FromJson(fact.Json);
            }
        }

        foreach (var (profileId, config) in configs)
        {
            await _sportsConfigs.SaveAsync(profileId, config, ct).ConfigureAwait(false);
        }

        if (configs.Count > 0)
        {
            Sports.SetContext((int)(CurrentProfile?.Id ?? 1), Language.Culture);
            await Sports.InitializeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Read-only diff of a backup against the current facts, for the import preview.</summary>
    public async Task<MergePreview> PreviewBackupAsync(
        string path,
        string? password,
        MergePolicy policy = MergePolicy.Merge,
        CancellationToken ct = default)
    {
        var (stream, _) = await OpenBackupAsync(path, ct).ConfigureAwait(false);
        await using (stream)
        {
            var incoming = await _codec.ReadAsync(stream, password, ct).ConfigureAwait(false);
            var local = await SyncPayloads.ExportAsync(ct).ConfigureAwait(false);
            return _merge.Preview(new MergeInput(
                local,
                incoming,
                Enum.GetValues<BackupSection>().ToHashSet(),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Policy: policy));
        }
    }

    /// <summary>Read-only diff for every paired device, for the sync preview.</summary>
    public Task<IReadOnlyList<SyncPreviewReport>> PreviewSyncAsync(CancellationToken ct = default) =>
        Sync.PreviewAsync(ct);

    public Task ExportBackupAsync(string path, string? password, CancellationToken ct = default) =>
        ExportBackupAsync(path, password, null, ct);

    public async Task ExportBackupAsync(
        string path,
        string? password,
        IReadOnlySet<BackupSection>? sections,
        CancellationToken ct = default)
    {
        await PersistF2FactsAsync(ct).ConfigureAwait(false);
        var facts = await SyncPayloads.ExportAsync(ct).ConfigureAwait(false);
        var chosen = sections is null
            ? facts.Sections
            : facts.Sections
                .Where(pair => sections.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
        var assets = await _assets.LoadAsync(ct).ConfigureAwait(false);
        var payload = new BackupPayload(facts.SchemaVersion, chosen, assets);

        await using var stream = File.Create(path);
        await _codec.WriteAsync(payload, stream, password, ct).ConfigureAwait(false);

        await SaveGeneralSettingAsync(
            "backup.last_at_ms",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ct).ConfigureAwait(false);
        await SaveGeneralSettingAsync(
            "backup.last_sections",
            string.Join(',', chosen.Keys.Select(section => section.ToString())),
            ct).ConfigureAwait(false);
        await SaveGeneralSettingAsync("backup.last_path", path, ct).ConfigureAwait(false);
    }

    private async Task<(FileStream Stream, BackupFormat Format)> OpenBackupAsync(
        string path,
        CancellationToken ct)
    {
        var stream = File.OpenRead(path);
        try
        {
            var head = new byte[FormatConstants.EncryptedMagic.Length];
            var read = await stream.ReadAsync(head, ct).ConfigureAwait(false);
            var format = _codec.Probe(head.AsSpan(0, read));
            stream.Position = 0;
            return (stream, format);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Fetches the latest public release and records the check timestamp.</summary>
    public async Task<UpdateInfo?> GetLatestReleaseAsync(CancellationToken ct = default)
    {
        var info = await _updateSource.CheckAsync(ct).ConfigureAwait(false);
        UpdateSettings = UpdateSettings with { LastCheckUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        await UpdateSettingsStore.SaveAsync(UpdateSettings, ct).ConfigureAwait(false);
        return info;
    }

    public bool IsUpdateAvailable(UpdateInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return UpdateVersion.IsNewer(info.Version, CurrentVersion) &&
               !string.Equals(
                   UpdateVersion.Normalize(info.Version),
                   UpdateSettings.SkippedVersion,
                   StringComparison.OrdinalIgnoreCase);
    }

    public async Task SkipVersionAsync(string version, CancellationToken ct = default)
    {
        UpdateSettings = UpdateSettings with { SkippedVersion = UpdateVersion.Normalize(version) };
        await UpdateSettingsStore.SaveAsync(UpdateSettings, ct).ConfigureAwait(false);
    }

    public async Task SetAutoCheckAsync(bool enabled, CancellationToken ct = default)
    {
        UpdateSettings = UpdateSettings with { AutoCheckEnabled = enabled };
        await UpdateSettingsStore.SaveAsync(UpdateSettings, ct).ConfigureAwait(false);
    }

    public Task<string> DownloadUpdateAsync(
        UpdateInfo info,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        var asset = info.Assets.Count > 0
            ? info.Assets[0]
            : throw new InvalidOperationException(T.Get("Error.NoAsset"));
        return _updateDownloader.DownloadAsync(asset, Path.Combine(DataRoot, "updates"), progress, ct);
    }

    public static void OpenFile(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private static string ReadCurrentVersion()
    {
        var informational = typeof(AppServices).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var value = string.IsNullOrWhiteSpace(informational) ? "0.0.0" : informational;
        var suffix = value.IndexOf('+');
        return suffix > 0 ? value[..suffix] : value;
    }

    public async ValueTask DisposeAsync()
    {
        CancelMeasurement();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await Sync.StopBackgroundAsync().ConfigureAwait(false);
        await Discovery.DisposeAsync().ConfigureAwait(false);
        await _mdns.DisposeAsync().ConfigureAwait(false);
        await SyncServer.DisposeAsync().ConfigureAwait(false);
        if (AutoSyncServer is not null)
        {
            await AutoSyncServer.DisposeAsync().ConfigureAwait(false);
        }
        _stalkerPortal?.Dispose();
        StalkerVod?.Dispose();
        await VodDownload.DisposeAsync().ConfigureAwait(false);
        await RecordingManager.DisposeAsync().ConfigureAwait(false);
        (PlaybackResolver as IDisposable)?.Dispose();
        Sports.Dispose();
        _playlistClient.Dispose();
        _introClient.Dispose();
        _sportsClient.Dispose();
        _updateSource.Dispose();
        _lifetime.Dispose();
    }
}
