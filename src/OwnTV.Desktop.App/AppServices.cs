using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using OwnTV.Application.Ports;
using OwnTV.Application.Profiles;
using OwnTV.Application.Vod;
using OwnTV.Backup.Own;
using OwnTV.Core.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.Updates;
using OwnTV.Desktop.App.Localization;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Stalker;
using OwnTV.Infrastructure.Storage;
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
    private readonly AssetFileStore _assets = new(AppPaths.AssetsRoot);
    private readonly HttpClient _playlistClient = new();
    private readonly GitHubReleaseSource _updateSource = new();
    private readonly UpdateDownloader _updateDownloader = new();
    private StalkerPortalSource? _stalkerPortal;
    private CancellationTokenSource? _measurementCts;
    private readonly Dictionary<string, string> _stalkerMacs = new(StringComparer.Ordinal);
    private bool _syncStarted;

    private static TranslationSource T => TranslationSource.Instance;

    public AppServices(StorageDatabase database)
    {
        Database = database;
        LanguageSettingsStore = new SqliteLanguageSettingsStore(database);
        Language = LanguageSettingsStore.LoadAsync().GetAwaiter().GetResult();
        T.SetCulture(Language.Culture);
        UiSettingsStore = new SqliteUiSettings(database);
        UiPreferences = UiSettingsStore.LoadAsync().GetAwaiter().GetResult();
        GeneralSettingsStore = new SqliteGeneralSettings(database);
        GeneralSettings = GeneralSettingsStore.LoadAsync().GetAwaiter().GetResult();
        PlaylistPreferencesStore = new SqlitePlaylistPreferences(database);
        WatchHistory = new SqliteWatchHistory(database);
        RecordingScheduleStore = new SqliteRecordingScheduleStore(database);
        Profiles = new ProfileManager(new SqliteProfileRepository(database));
        CurrentProfile = Profiles.CurrentAsync().GetAwaiter().GetResult();
        AppLogger.Detailed = GeneralSettings.GetBool("logging");
        Channels = new SqliteChannelQuery(database);
        Categories = new SqliteCategoryQuery(database);
        Sources = new SqliteSourceRepository(database);
        try
        {
            StalkerSources.RepairAsync(database, Sources, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao reunificar fontes Stalker", ex);
        }

        try
        {
            M3uSources.RepairAsync(database, Sources, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao reunificar fontes M3U", ex);
        }

        Stats = new SqliteCatalogStats(database);
        PlaylistImporter = new M3uPlaylistImporter(database);
        Importer = PlaylistImporter;
        EpgSettingsStore = new SqliteEpgSettings(database);
        OverlaySettingsStore = new SqliteOverlaySettings(database);
        OverlaySettings = OverlaySettingsStore.LoadAsync().GetAwaiter().GetResult();
        EpgStore = new SqliteEpgStore(database);
        Programmes = new SqliteProgrammeQuery(database);
        UpdateSettingsStore = new SqliteUpdateSettings(database);
        UpdateSettings = UpdateSettingsStore.LoadAsync().GetAwaiter().GetResult();

        var epgSettings = EpgSettingsStore.LoadAsync().GetAwaiter().GetResult();
        foreach (var (portal, mac) in EpgSettingsStore.LoadStalkerMacsAsync().GetAwaiter().GetResult())
        {
            _stalkerMacs[portal] = mac;
        }

        _stalkerPortal = new StalkerPortalSource(StalkerEpgOptions.From(epgSettings));
        StalkerPortal = _stalkerPortal;
        StalkerImporter = new StalkerCatalogImporter(database, StalkerPortal);
        PlaybackResolver = CreatePlaybackResolver(epgSettings);
        SourceConnectionTestStore = new SqliteSourceConnectionTestStore(database);
        ConnectionTester = new SourceConnectionTester(
            Channels,
            () => PlaybackResolver,
            EpgSettingsStore,
            SourceConnectionTestStore,
            _playlistClient);

        VodQuery = new SqliteVodQuery(database);
        VodWriter = new SqliteVodWriter(database);
        VodLibraryStore = new SqliteVodLibraryStore(database);
        VodDownloadStore = new SqliteVodDownloadStore(database);
        StalkerVod = new StalkerVodSource(StalkerEpgOptions.From(epgSettings));
        StalkerVodImporter = new StalkerVodImporter(database, StalkerVod, Sources);
        M3uVodImporter = new M3uVodImporter(database);
        TmdbVod = new TmdbVodClient(VodLibraryStore);
        VodLibrary = new VodLibraryService(VodQuery, VodLibraryStore, TmdbVod, StalkerVod, VodWriter)
        {
            ProfileId = CurrentProfile?.Id ?? 1,
        };
        Profiles.Changed += OnProfilesChanged;
        VodLibrary.MetadataSource = GeneralSettings.Get("metadata_source");
        TmdbVod.Language = GeneralSettings.Get("metadata_language");
        VodPlaybackResolver = new VodPlaybackUrlResolver(StalkerVod, StalkerVod.PortalUrl);

        DownloadsDirectory = Path.Combine(
            Path.GetDirectoryName(Database.Path) ?? AppContext.BaseDirectory,
            "downloads");
        VodDownload = new VodDownloadService(VodDownloadStore, DownloadsDirectory)
        {
            WifiOnly = GeneralSettings.GetBool("wifi_only"),
            IsMeteredConnection = () => !NetworkInterface.GetAllNetworkInterfaces().Any(network =>
                network.OperationalStatus == OperationalStatus.Up &&
                network.NetworkInterfaceType == NetworkInterfaceType.Wireless80211),
            MeteredError = T.Get("Settings.Watch.WifiWait"),
        };
        VodDownload.InitializeAsync().GetAwaiter().GetResult();

        DeviceIdentity = new SqliteDeviceIdentity(database);
        ChannelFavorites = new SqliteChannelFavoriteStore(database, DeviceIdentity);
        SyncSettingsStore = new SqliteSyncSettings(database);
        SourceFilterStore = new SqliteSourceFilterStore(database);
        SyncState = new SqliteSyncStateStore(database);
        SyncPayloads = new SqliteSyncPayloadStore(database);
        Pairing = new PairingState();
        Discovery = new UdpDeviceDiscovery();
        _mdns = new MdnsDeviceDiscovery();
        DiscoveryForSync = new CompositeDeviceDiscovery([Discovery, _mdns]);

        Preferences = SyncSettingsStore.LoadAsync().GetAwaiter().GetResult();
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

    public StorageDatabase Database { get; }
    public IChannelQuery Channels { get; }
    public ICategoryQuery Categories { get; }
    public ISourceRepository Sources { get; }
    public ICatalogStats Stats { get; }
    public IPlaylistImporter Importer { get; }
    public M3uPlaylistImporter PlaylistImporter { get; }
    public IEpgSettingsStore EpgSettingsStore { get; }
    public ILanguageSettingsStore LanguageSettingsStore { get; }
    public LanguageSettings Language { get; private set; }
    public IUiSettingsStore UiSettingsStore { get; }
    public UiPreferences UiPreferences { get; private set; }
    public IGeneralSettingsStore GeneralSettingsStore { get; }
    public GeneralSettings GeneralSettings { get; private set; }
    public IPlaylistPreferencesStore PlaylistPreferencesStore { get; }
    public ISourceConnectionTestStore SourceConnectionTestStore { get; }
    public SourceConnectionTester ConnectionTester { get; }
    public IWatchHistoryStore WatchHistory { get; }
    public IChannelFavoriteStore ChannelFavorites { get; }
    public IRecordingScheduleStore RecordingScheduleStore { get; }
    public ProfileManager Profiles { get; }
    public Profile? CurrentProfile { get; private set; }
    public event EventHandler? ProfilesChanged;
    public IOverlaySettingsStore OverlaySettingsStore { get; }
    public OverlayPreferences OverlaySettings { get; private set; }
    public ISourceFilterStore SourceFilterStore { get; }
    public IEpgStore EpgStore { get; }
    public IProgrammeQuery Programmes { get; }
    public IStalkerPortalSource StalkerPortal { get; private set; }
    public IStalkerCatalogImporter StalkerImporter { get; private set; }
    public IPlaybackUrlResolver PlaybackResolver { get; private set; }

    public IVodQuery VodQuery { get; }
    public IVodWriter VodWriter { get; }
    public IVodLibraryStore VodLibraryStore { get; }
    public IVodDownloadStore VodDownloadStore { get; }
    public IVodImporter StalkerVodImporter { get; private set; }
    public IVodImporter M3uVodImporter { get; }
    public IStalkerVodSource StalkerVod { get; private set; }
    public TmdbVodClient TmdbVod { get; }
    public VodLibraryService VodLibrary { get; }
    public VodDownloadService VodDownload { get; }
    public string DownloadsDirectory { get; }
    public IVodPlaybackResolver VodPlaybackResolver { get; private set; }

    public IUpdateSettingsStore UpdateSettingsStore { get; }
    public UpdateSettings UpdateSettings { get; private set; }
    public string CurrentVersion { get; } = ReadCurrentVersion();

    public IDeviceIdentity DeviceIdentity { get; }
    public ISyncSettingsStore SyncSettingsStore { get; }
    public ISyncStateStore SyncState { get; }
    public ISyncPayloadStore SyncPayloads { get; }
    public PairingState Pairing { get; }
    public UdpDeviceDiscovery Discovery { get; }

    public CompositeDeviceDiscovery DiscoveryForSync { get; }
    public SyncEndpointHandler SyncHandler { get; }
    public LocalSyncServer SyncServer { get; }
    public LocalSyncServer? AutoSyncServer { get; }
    public SyncCoordinator Sync { get; }

    public SyncPreferences Preferences { get; private set; }
    public bool IsSyncRunning => SyncServer.IsRunning;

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

    public async Task<SyncReport> RunSyncAsync(CancellationToken ct = default) =>
        await Sync.RunOnceAsync(ct).ConfigureAwait(false);

    /// <summary>One-shot refresh at startup for imported Stalker sources whose interval elapsed.</summary>
    public async Task RefreshDueEpgSourcesAsync(CancellationToken ct = default)
    {
        try
        {
            var sources = await Sources.ListAsync(ct).ConfigureAwait(false);
            foreach (var source in sources)
            {
                if (ct.IsCancellationRequested ||
                    !string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase) ||
                    !source.EpgEnabled)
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

    public async Task<EpgRefreshResult> RefreshEpgAsync(
        long sourceId,
        DateTimeOffset fromUtc,
        DateTimeOffset? toUtc,
        IProgress<EpgFetchProgress>? progress = null,
        CancellationToken ct = default)
    {
        var source = await Sources.GetAsync(sourceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(T.Get("Error.EpgPortal"));
        if (!string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(source.Url))
        {
            throw new InvalidOperationException(T.Get("Error.EpgPortal"));
        }

        await Sources.SetEpgStatusAsync(sourceId, EpgSyncStatus.Connecting, CancellationToken.None)
            .ConfigureAwait(false);
        ReportProgress(T.Get("Progress.EpgRefresh"), T.Get("Progress.Starting"));
        try
        {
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

    private async Task<StalkerEpgOptions> OptionsForEpgSourceAsync(Source source, CancellationToken ct)
    {
        var settings = await EpgSettingsStore.LoadAsync(ct).ConfigureAwait(false);
        var mac = source.Url is null ? null : _stalkerMacs.GetValueOrDefault(PortalKey(source.Url));
        return new StalkerEpgOptions(
            source.Url,
            settings.Token,
            settings.ChannelMap,
            settings.StreamTemplate,
            mac ?? settings.Mac);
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

                var url = StalkerCatalogImporter.ResolveLogoUrl(channel.LogoUrl, source.Url ?? string.Empty);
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
        StalkerImporter = new StalkerCatalogImporter(Database, next);
        (PlaybackResolver as IDisposable)?.Dispose();
        PlaybackResolver = CreatePlaybackResolver(settings);

        StalkerVod?.Dispose();
        var nextVod = new StalkerVodSource(StalkerEpgOptions.From(settings));
        StalkerVod = nextVod;
        StalkerVodImporter = new StalkerVodImporter(Database, nextVod, Sources);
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
        GeneralSettings = GeneralSettings.With(key, value);
        await GeneralSettingsStore.SaveAsync(GeneralSettings, ct).ConfigureAwait(false);
        if (key == "metadata_source")
        {
            VodLibrary.MetadataSource = value;
        }
        else if (key == "metadata_language")
        {
            TmdbVod.Language = value;
        }
        else if (key == "wifi_only")
        {
            VodDownload.WifiOnly = bool.TryParse(value, out var wifiOnly) && wifiOnly;
        }
        else if (key == "logging")
        {
            AppLogger.Detailed = bool.TryParse(value, out var detailed) && detailed;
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

    public async Task<bool> VerifySettingsPinAsync(string pin, CancellationToken ct = default)
    {
        if (GeneralSettings.GetBool("settings_lock"))
        {
            return ProfilePin.Verify(pin, GeneralSettings.Get("settings_lock_pin"));
        }

        if (GeneralSettings.GetBool("profile_lock") && CurrentProfile is { } profile)
        {
            return await Profiles.VerifyAsync(profile.Id, pin, ct).ConfigureAwait(false);
        }

        return true;
    }

    private async void OnProfilesChanged(object? sender, EventArgs e)
    {
        CurrentProfile = await Profiles.CurrentAsync().ConfigureAwait(true);
        VodLibrary.ProfileId = CurrentProfile?.Id ?? 1;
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
    /// Saves an edited playlist. Returns whether the provider details changed enough to need a
    /// fresh fetch, following the mobile core's SourceEditor.needsResync rule.
    /// </summary>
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
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(origin);

        M3uLibraryImportResult result;
        if (File.Exists(origin))
        {
            result = await PlaylistImporter.ImportAllAsync(
                new PlaylistImportRequest(sourceName, FilePath: origin),
                progress,
                ct).ConfigureAwait(false);
        }
        else if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
                 uri.Scheme is "http" or "https")
        {
            using var response = await _playlistClient.GetAsync(uri, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            result = await PlaylistImporter.ImportAllAsync(
                new PlaylistImportRequest(sourceName, uri.AbsoluteUri, "m3u", Content: content),
                progress,
                ct).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException(T.Get("Error.NoOrigin"));
        }

        CatalogChanged?.Invoke(this, EventArgs.Empty);
        return result;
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
            var channels = await new StalkerCatalogImporter(Database, portal)
                .ImportAsync(new StalkerImportRequest(
                    source.Name,
                    ReplaceExisting: removeMissing,
                    NameCleanup: cleanup), ct)
                .ConfigureAwait(false);
            var vod = await ImportStalkerVodForSourceAsync(
                    source.Name, options, ct, prune: removeMissing)
                .ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            return new SourceResyncResult(channels, vod);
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

        if (File.Exists(origin))
        {
            var result = await PlaylistImporter.ImportAllAsync(
                new PlaylistImportRequest(
                    source.Name,
                    source.Url,
                    source.Kind,
                    FilePath: origin,
                    ReplaceExistingChannels: removeMissing,
                    NameCleanup: cleanup,
                    PruneMissingVod: removeMissing),
                ct: ct).ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            return new SourceResyncResult(result.Channels, result.Vod);
        }

        if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https")
        {
            using var response = await _playlistClient.GetAsync(uri, ct).ConfigureAwait(false);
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
                    PruneMissingVod: removeMissing),
                ct: ct).ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            return new SourceResyncResult(result.Channels, result.Vod);
        }

        throw new InvalidOperationException(T.Get("Error.OriginUnavailable"));
    }

    /// <summary>Clears every local channel, category and source while keeping settings and EPG data.</summary>
    public async Task<int> ClearChannelsAsync(CancellationToken ct = default) =>
        await new CatalogWriter(Database).ClearAsync(ct).ConfigureAwait(false);

    /// <summary>Deletes one playlist and all catalog data imported from it.</summary>
    public async Task DeleteSourceAsync(long sourceId, CancellationToken ct = default)
    {
        await new CatalogWriter(Database).DeleteSourceAsync(sourceId, ct).ConfigureAwait(false);
        await PlaylistPreferencesStore.RemoveSourceAsync(sourceId, ct).ConfigureAwait(false);
        await SourceConnectionTestStore.RemoveSourceAsync(sourceId, ct).ConfigureAwait(false);
        CatalogChanged?.Invoke(this, EventArgs.Empty);
        EpgChanged?.Invoke(this, EventArgs.Empty);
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
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        var settings = await EpgSettingsStore.LoadAsync(ct).ConfigureAwait(false);
        var options = StalkerEpgOptions.From(settings);
        if (!options.IsConfigured)
        {
            throw new InvalidOperationException(T.Get("Error.StalkerImportPortal"));
        }

        var channels = await StalkerImporter
            .ImportAsync(new StalkerImportRequest(sourceName), ct)
            .ConfigureAwait(false);

        using var vodSource = new StalkerVodSource(options);
        var vod = await new StalkerVodImporter(Database, vodSource, Sources)
            .ImportAsync(new VodImportRequest(sourceName, VodKind.Movie, true, progress), ct)
            .ConfigureAwait(false);

        CatalogChanged?.Invoke(this, EventArgs.Empty);
        return new StalkerLibraryImportResult(channels, vod);
    }

    private async Task<VodImportResult> ImportStalkerVodForSourceAsync(
        string sourceName,
        StalkerEpgOptions options,
        CancellationToken ct,
        bool prune = true)
    {
        using var vodSource = new StalkerVodSource(options);
        return await new StalkerVodImporter(Database, vodSource, Sources)
            .ImportAsync(new VodImportRequest(
                sourceName, VodKind.Movie, true, PruneMissing: prune), ct)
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
        return await new StalkerVodImporter(Database, vodSource, Sources)
            .ImportAsync(new VodImportRequest(sourceName, kind, true, progress), ct)
            .ConfigureAwait(false);
    }

    public Task<VodImportResult> ImportM3uVodAsync(
        string sourceName,
        Stream content,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var request = new VodImportRequest(sourceName, VodKind.Movie, true, progress) with
        {
            Content = content
        };
        return M3uVodImporter.ImportAsync(request, ct);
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
            var assets = await _assets.ApplyAsync(incoming.Assets, ct).ConfigureAwait(false);
            return new BackupImportResult(merge.Changes.Count, assets, format);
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
        return _updateDownloader.DownloadAsync(asset, AppPaths.UpdatesRoot, progress, ct);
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
        (PlaybackResolver as IDisposable)?.Dispose();
        _playlistClient.Dispose();
        _updateSource.Dispose();
        _lifetime.Dispose();
    }
}
