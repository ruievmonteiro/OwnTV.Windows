using System.Net.Sockets;
using OwnTV.Application.Ports;
using OwnTV.Backup.Own;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Sync.Local;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Desktop.App;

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
    private bool _syncStarted;

    public AppServices(StorageDatabase database)
    {
        Database = database;
        Channels = new SqliteChannelQuery(database);
        Categories = new SqliteCategoryQuery(database);
        Sources = new SqliteSourceRepository(database);
        Stats = new SqliteCatalogStats(database);
        Importer = new M3uPlaylistImporter(database);

        DeviceIdentity = new SqliteDeviceIdentity(database);
        SyncSettingsStore = new SqliteSyncSettings(database);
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

    public StorageDatabase Database { get; }
    public IChannelQuery Channels { get; }
    public ICategoryQuery Categories { get; }
    public ISourceRepository Sources { get; }
    public ICatalogStats Stats { get; }
    public IPlaylistImporter Importer { get; }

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
    public bool IsExiting { get; set; }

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

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await Sync.StopBackgroundAsync().ConfigureAwait(false);
        await Discovery.DisposeAsync().ConfigureAwait(false);
        await SyncServer.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
