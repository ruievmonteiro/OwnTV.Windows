using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using OwnTV.Application.Ports;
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
    private readonly OwnBackupPayloadCodec _codec = new();
    private readonly MergeEngine _merge = new();
    private readonly AssetFileStore _assets = new(AppPaths.AssetsRoot);
    private readonly HttpClient _playlistClient = new();
    private readonly GitHubReleaseSource _updateSource = new();
    private readonly UpdateDownloader _updateDownloader = new();
    private StalkerPortalSource? _stalkerPortal;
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
        WatchHistory = new SqliteWatchHistory(database);
        Channels = new SqliteChannelQuery(database);
        Categories = new SqliteCategoryQuery(database);
        Sources = new SqliteSourceRepository(database);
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

        VodQuery = new SqliteVodQuery(database);
        VodWriter = new SqliteVodWriter(database);
        VodLibraryStore = new SqliteVodLibraryStore(database);
        VodDownloadStore = new SqliteVodDownloadStore(database);
        StalkerVod = new StalkerVodSource(StalkerEpgOptions.From(epgSettings));
        StalkerVodImporter = new StalkerVodImporter(database, StalkerVod);
        M3uVodImporter = new M3uVodImporter(database);
        TmdbVod = new TmdbVodClient(VodLibraryStore);
        VodLibrary = new VodLibraryService(VodQuery, VodLibraryStore, TmdbVod, StalkerVod, VodWriter);
        VodPlaybackResolver = new VodPlaybackUrlResolver(StalkerVod, StalkerVod.PortalUrl);

        var downloadRoot = Path.Combine(
            Path.GetDirectoryName(Database.Path) ?? AppContext.BaseDirectory,
            "downloads");
        VodDownload = new VodDownloadService(VodDownloadStore, downloadRoot);
        VodDownload.InitializeAsync().GetAwaiter().GetResult();

        DeviceIdentity = new SqliteDeviceIdentity(database);
        SyncSettingsStore = new SqliteSyncSettings(database);
        SourceFilterStore = new SqliteSourceFilterStore(database);
        SyncState = new SqliteSyncStateStore(database);
        SyncPayloads = new SqliteSyncPayloadStore(database);
        Pairing = new PairingState();
        Discovery = new UdpDeviceDiscovery();

        Preferences = SyncSettingsStore.LoadAsync().GetAwaiter().GetResult();
        SyncHandler = new SyncEndpointHandler(
            DeviceIdentity,
            SyncState,
            SyncPayloads,
            _codec,
            _signer,
            Pairing)
        {
            Port = Preferences.Port,
            GapMs = Preferences.GapMs
        };
        SyncServer = new LocalSyncServer(SyncHandler, Preferences.Port);
        Sync = new SyncCoordinator(
            DeviceIdentity,
            SyncState,
            SyncPayloads,
            _merge,
            _codec,
            _signer,
            Preferences.Port,
            Preferences.GapMs,
            discovery: Discovery);
    }

    /// <summary>Raised when catalog visibility or provider contents change outside MainWindow.</summary>
    public event EventHandler? CatalogChanged;

    /// <summary>Raised when an EPG source finishes a sync attempt.</summary>
    public event EventHandler? EpgChanged;

    /// <summary>Raised when a background operation starts, ends or changes detail.</summary>
    public event EventHandler<UiProgress?>? ProgressChanged;

    /// <summary>Raised when the persisted shell scale changes.</summary>
    public event EventHandler<UiPreferences>? UiPreferencesChanged;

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
    public IWatchHistoryStore WatchHistory { get; }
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
    public ITmdbVodClient TmdbVod { get; }
    public VodLibraryService VodLibrary { get; }
    public VodDownloadService VodDownload { get; }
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
    public SyncEndpointHandler SyncHandler { get; }
    public LocalSyncServer SyncServer { get; }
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

        Discovery.Advertise(DeviceIdentity.Name, SyncServer.Port, DeviceIdentity.DeviceId);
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

        var endpoint = new DeviceEndpoint(address, port, string.Empty);
        var client = new HttpPairingClient(myPort: SyncServer.Port);
        var info = await client.HelloAsync(endpoint, string.Empty, ct).ConfigureAwait(false);
        var result = await client.PairAsync(
            endpoint,
            pin,
            DeviceIdentity.DeviceId,
            DeviceIdentity.Name,
            ct).ConfigureAwait(false);

        var paired = new PairedDevice(
            result.DeviceId,
            result.Name,
            result.Secret,
            address,
            port,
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
        StalkerVodImporter = new StalkerVodImporter(Database, nextVod);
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

    public async Task RecordWatchAsync(Channel channel, string? category, CancellationToken ct = default) =>
        await WatchHistory.RecordAsync(channel, category, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);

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

    /// <summary>Re-imports one provider (M3U file/URL or Stalker portal) in place.</summary>
    public async Task<PlaylistImportResult> ResyncSourceAsync(long sourceId, CancellationToken ct = default)
    {
        var source = await Sources.GetAsync(sourceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(T.Get("Error.SourceMissing"));

        if (string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase))
        {
            var options = await OptionsForEpgSourceAsync(source, ct).ConfigureAwait(false);
            if (!options.IsConfigured)
            {
                throw new InvalidOperationException(T.Get("Error.StalkerImportPortal"));
            }

            using var portal = new StalkerPortalSource(options);
            var channels = await new StalkerCatalogImporter(Database, portal)
                .ImportAsync(new StalkerImportRequest(source.Name), ct)
                .ConfigureAwait(false);
            await ImportStalkerVodForSourceAsync(source.Name, options, ct).ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            return channels;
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
                    ReplaceExistingChannels: true),
                ct: ct).ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            return result.Channels;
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
                    ReplaceExistingChannels: true),
                ct: ct).ConfigureAwait(false);
            CatalogChanged?.Invoke(this, EventArgs.Empty);
            return result.Channels;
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
        CatalogChanged?.Invoke(this, EventArgs.Empty);
        EpgChanged?.Invoke(this, EventArgs.Empty);
    }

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

    private async Task ImportStalkerVodForSourceAsync(
        string sourceName,
        StalkerEpgOptions options,
        CancellationToken ct)
    {
        using var vodSource = new StalkerVodSource(options);
        await new StalkerVodImporter(Database, vodSource, Sources)
            .ImportAsync(new VodImportRequest(sourceName, VodKind.Movie, true), ct)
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

    public async Task<BackupImportResult> ImportBackupAsync(
        string path,
        string? password,
        CancellationToken ct = default)
    {
        var (stream, format) = await OpenBackupAsync(path, ct).ConfigureAwait(false);
        await using (stream)
        {
            var payload = await _codec.ReadAsync(stream, password, ct).ConfigureAwait(false);
            await SyncPayloads.ApplyAsync(payload, ct).ConfigureAwait(false);
            var assets = await _assets.ApplyAsync(payload.Assets, ct).ConfigureAwait(false);
            var facts = payload.Sections.Values.Sum(section => section.Facts.Count);
            return new BackupImportResult(facts, assets, format);
        }
    }

    public async Task ExportBackupAsync(string path, string? password, CancellationToken ct = default)
    {
        var facts = await SyncPayloads.ExportAsync(ct).ConfigureAwait(false);
        var assets = await _assets.LoadAsync(ct).ConfigureAwait(false);
        var payload = new BackupPayload(facts.SchemaVersion, facts.Sections, assets);

        await using var stream = File.Create(path);
        await _codec.WriteAsync(payload, stream, password, ct).ConfigureAwait(false);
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
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await Sync.StopBackgroundAsync().ConfigureAwait(false);
        await Discovery.DisposeAsync().ConfigureAwait(false);
        await SyncServer.DisposeAsync().ConfigureAwait(false);
        _stalkerPortal?.Dispose();
        StalkerVod?.Dispose();
        await VodDownload.DisposeAsync().ConfigureAwait(false);
        (PlaybackResolver as IDisposable)?.Dispose();
        _playlistClient.Dispose();
        _updateSource.Dispose();
        _lifetime.Dispose();
    }
}
