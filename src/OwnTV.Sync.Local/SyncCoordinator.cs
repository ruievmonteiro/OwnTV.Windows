using System.Collections.Concurrent;
using OwnTV.Application.Ports;
using OwnTV.Core.Ports;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

/// <summary>Read-only result of a sync rehearsal: what a real run would do, without writing.</summary>
public sealed record SyncPreviewReport(
    string DeviceId,
    string Name,
    bool Success,
    MergePreview Preview,
    string? Error);

/// <summary>
/// Orchestrates one Local Sync round: negotiate, exchange payloads, merge, apply locally
/// and push the merged facts back. Every peer runs the same algorithm, so both converge.
/// </summary>
public sealed class SyncCoordinator : ISyncCoordinator, IAsyncDisposable
{
    private readonly ISyncStateStore _state;
    private readonly ISyncPayloadStore _payloads;
    private readonly IMergeEngine _merge;
    private readonly IBackupPayloadCodec _codec;
    private readonly IAutoSyncTransport _transport;
    private readonly IDeviceDiscovery? _discovery;
    private readonly TimeProvider _time;
    private readonly long _gapMs;
    private readonly int _localPort;
    private readonly SyncProtocolMode _protocol;
    private readonly IReadOnlySet<BackupSection> _sections;

    private readonly StatusStream _status = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _backgroundGate = new();

    private Task? _background;
    private CancellationTokenSource? _backgroundCts;

    public SyncCoordinator(
        IDeviceIdentity identity,
        ISyncStateStore state,
        ISyncPayloadStore payloads,
        IMergeEngine merge,
        IBackupPayloadCodec codec,
        IRequestSigner signer,
        int localPort,
        long gapMs,
        TimeProvider? time = null,
        IDeviceDiscovery? discovery = null,
        IAutoSyncTransport? transport = null,
        SyncProtocolMode protocol = SyncProtocolMode.Core,
        IReadOnlySet<BackupSection>? sections = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(payloads);
        ArgumentNullException.ThrowIfNull(merge);
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(signer);

        _state = state;
        _payloads = payloads;
        _merge = merge;
        _codec = codec;
        _time = time ?? TimeProvider.System;
        _localPort = localPort;
        _gapMs = Math.Max(15_000, gapMs);
        _discovery = discovery;
        _protocol = protocol;
        _sections = sections ?? Enum.GetValues<BackupSection>().ToHashSet();
        _transport = transport ?? new HttpAutoSyncTransport(
            identity.DeviceId,
            signer,
            _time,
            mode: protocol);
    }

    public IObservable<SyncStatus> Status => _status;

    public async Task<SyncReport> RunOnceAsync(CancellationToken ct) =>
        await RunAsync(deviceIds: null, ct).ConfigureAwait(false);

    public async Task<SyncReport> RunDeviceAsync(string deviceId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return await RunAsync(new HashSet<string>(StringComparer.Ordinal) { deviceId }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Dry run against every paired device. It negotiates, downloads and merges once, but never
    /// applies facts or uploads a container, so the shell can show the diff before asking.
    /// </summary>
    public async Task<IReadOnlyList<SyncPreviewReport>> PreviewAsync(CancellationToken ct)
    {
        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var devices = await _state.ListPairedAsync(ct).ConfigureAwait(false);
            var reports = new List<SyncPreviewReport>(devices.Count);
            foreach (var device in devices)
            {
                try
                {
                    var preview = await PreviewDeviceAsync(device, ct).ConfigureAwait(false);
                    reports.Add(new SyncPreviewReport(device.DeviceId, device.Name, true, preview, null));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    reports.Add(new SyncPreviewReport(device.DeviceId, device.Name, false, MergePreview.From(new MergeResult([], [])), ex.Message));
                }
            }

            return reports;
        }
        finally
        {
            _runGate.Release();
        }
    }

    public Task StartBackgroundAsync(CancellationToken ct)
    {
        lock (_backgroundGate)
        {
            if (_background is { IsCompleted: false })
            {
                return Task.CompletedTask;
            }

            _backgroundCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var cts = _backgroundCts;
            _background = Task.Run(() => BackgroundLoopAsync(cts.Token));
            return Task.CompletedTask;
        }
    }

    public async Task StopBackgroundAsync()
    {
        Task? background;
        CancellationTokenSource? cts;

        lock (_backgroundGate)
        {
            background = _background;
            cts = _backgroundCts;
            _background = null;
            _backgroundCts = null;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (background is not null)
        {
            try
            {
                await background.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopBackgroundAsync().ConfigureAwait(false);
        _runGate.Dispose();
    }

    private async Task<SyncReport> RunAsync(IReadOnlySet<string>? deviceIds, CancellationToken ct)
    {
        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await _state.ListPairedAsync(ct).ConfigureAwait(false);
            var devices = deviceIds is null
                ? all
                : all.Where(device => deviceIds.Contains(device.DeviceId)).ToArray();

            if (devices.Count == 0)
            {
                return new SyncReport(
                    string.Empty,
                    false,
                    0,
                    0,
                    _time.GetUtcNow(),
                    "Nenhum dispositivo emparelhado.");
            }

            var applied = 0;
            var conflicts = 0;
            var errors = new List<string>();
            var seen = new List<string>();

            foreach (var device in devices)
            {
                seen.Add(device.DeviceId);

                try
                {
                    var (changes, conflictsForDevice) = await SyncDeviceAsync(device, ct).ConfigureAwait(false);
                    applied += changes;
                    conflicts += conflictsForDevice;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"{device.Name}: {ex.Message}");
                    await RecordFailureAsync(device, ct).ConfigureAwait(false);
                }
            }

            var success = errors.Count == 0;
            var message = success ? null : string.Join("; ", errors);
            Publish(success ? SyncStage.Done : SyncStage.Failed, string.Join(",", seen), message);

            return new SyncReport(
                string.Join(",", seen),
                success,
                applied,
                conflicts,
                _time.GetUtcNow(),
                message);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<(int Changes, int Conflicts)> SyncDeviceAsync(PairedDevice device, CancellationToken ct)
    {
        var endpoint = await ResolveEndpointAsync(device, ct).ConfigureAwait(false);

        Publish(SyncStage.Negotiating, device.DeviceId, device.Name);
        var expectedVersion = _protocol == SyncProtocolMode.Core ? SyncProtocol.CorePayloadVersion : SyncProtocol.Version;
        var mine = new ProtocolCapabilities(
            expectedVersion,
            _sections,
            _localPort,
            _gapMs);

        var their = await _transport.NegotiateAsync(endpoint, device.Secret, mine, ct).ConfigureAwait(false);
        if (their.Version != expectedVersion)
        {
            throw new InvalidOperationException($"Versão de protocolo incompatível ({their.Version}).");
        }

        if (their.AutoSyncPort is > 0 and <= 65_535 && their.AutoSyncPort != device.Port)
        {
            device = device with { Port = their.AutoSyncPort };
            endpoint = endpoint with { Port = device.Port };
            await _state.UpsertPairedAsync(device, ct).ConfigureAwait(false);
        }

        Publish(SyncStage.Exporting, device.DeviceId, device.Name);
        var local = await _payloads.ExportAsync(ct).ConfigureAwait(false);

        BackupPayload remote;
        var envelope = await _transport.ExportAsync(endpoint, device.Secret, ct).ConfigureAwait(false);
        try
        {
            remote = await _codec.ReadAsync(envelope.Content, envelope.Password, ct).ConfigureAwait(false);
        }
        finally
        {
            await envelope.Content.DisposeAsync().ConfigureAwait(false);
        }

        var agreement = await _state.GetAgreementAsync(device.DeviceId, ct).ConfigureAwait(false);
        var allowed = AllowedSections(agreement, their);

        Publish(SyncStage.Merging, device.DeviceId, device.Name);
        var merge = _merge.Merge(new MergeInput(local, remote, allowed, _time.GetUtcNow().ToUnixTimeMilliseconds()));

        if (merge.Changes.Count > 0)
        {
            var schemaVersion = _protocol == SyncProtocolMode.Core ? SyncProtocol.CorePayloadVersion : local.SchemaVersion;
            var merged = merge.ToPayload(schemaVersion);
            await _payloads.ApplyAsync(merged, ct).ConfigureAwait(false);

            Publish(SyncStage.Importing, device.DeviceId, device.Name);
            await using var outgoing = new MemoryStream();
            var password = _protocol == SyncProtocolMode.Core ? device.Secret : null;
            await _codec.WriteAsync(merged, outgoing, password, ct).ConfigureAwait(false);
            outgoing.Position = 0;
            await _transport.ImportAsync(
                endpoint,
                device.Secret,
                new BackupEnvelope(outgoing, password ?? string.Empty, merged.SchemaVersion),
                ct).ConfigureAwait(false);
        }

        await RecordSuccessAsync(device, ct).ConfigureAwait(false);
        return (merge.Changes.Count, merge.Conflicts.Count);
    }

    private async Task<MergePreview> PreviewDeviceAsync(PairedDevice device, CancellationToken ct)
    {
        var endpoint = await ResolveEndpointAsync(device, ct, repairStoredPort: false).ConfigureAwait(false);

        Publish(SyncStage.Negotiating, device.DeviceId, device.Name);
        var expectedVersion = _protocol == SyncProtocolMode.Core ? SyncProtocol.CorePayloadVersion : SyncProtocol.Version;
        var mine = new ProtocolCapabilities(expectedVersion, _sections, _localPort, _gapMs);
        var their = await _transport.NegotiateAsync(endpoint, device.Secret, mine, ct).ConfigureAwait(false);
        if (their.Version != expectedVersion)
        {
            throw new InvalidOperationException($"Versão de protocolo incompatível ({their.Version}).");
        }

        if (their.AutoSyncPort is > 0 and <= 65_535 && their.AutoSyncPort != endpoint.Port)
        {
            endpoint = endpoint with { Port = their.AutoSyncPort };
        }

        Publish(SyncStage.Exporting, device.DeviceId, device.Name);
        var local = await _payloads.ExportAsync(ct).ConfigureAwait(false);
        var envelope = await _transport.ExportAsync(endpoint, device.Secret, ct).ConfigureAwait(false);
        BackupPayload remote;
        try
        {
            remote = await _codec.ReadAsync(envelope.Content, envelope.Password, ct).ConfigureAwait(false);
        }
        finally
        {
            await envelope.Content.DisposeAsync().ConfigureAwait(false);
        }

        var agreement = await _state.GetAgreementAsync(device.DeviceId, ct).ConfigureAwait(false);
        Publish(SyncStage.Merging, device.DeviceId, device.Name);
        var merge = _merge.Merge(new MergeInput(
            local,
            remote,
            AllowedSections(agreement, their),
            _time.GetUtcNow().ToUnixTimeMilliseconds()));

        return MergePreview.From(merge);
    }

    private async Task<DeviceEndpoint> ResolveEndpointAsync(
        PairedDevice device,
        CancellationToken ct,
        bool repairStoredPort = true)
    {
        if (!string.IsNullOrWhiteSpace(device.Address))
        {
            // Pairs created before the Core fix kept 8710 or the auto listener's 8090. Both are
            // unreachable for manual sync; repair the row once and keep using the companion port.
            if (_protocol == SyncProtocolMode.Core &&
                device.Port is SyncProtocol.DefaultPort or SyncProtocol.CoreAutoSyncPort)
            {
                device = device with { Port = SyncProtocol.CoreManualPort };
                if (repairStoredPort)
                {
                    await _state.UpsertPairedAsync(device, ct).ConfigureAwait(false);
                }
            }

            return new DeviceEndpoint(device.Address, device.Port, device.DeviceId);
        }

        if (_discovery is null)
        {
            throw new InvalidOperationException("Endereço do dispositivo desconhecido.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));

        try
        {
            await foreach (var discovered in _discovery.WithCancellation(deadline.Token).ConfigureAwait(false))
            {
                if (string.Equals(discovered.Endpoint.DeviceId, device.DeviceId, StringComparison.Ordinal))
                {
                    var port = _protocol == SyncProtocolMode.Core && discovered.Endpoint.Port == SyncProtocol.CoreAutoSyncPort
                        ? SyncProtocol.CoreManualPort
                        : discovered.Endpoint.Port;
                    if (port != device.Port)
                    {
                        device = device with { Port = port };
                        if (repairStoredPort)
                        {
                            await _state.UpsertPairedAsync(device, ct).ConfigureAwait(false);
                        }
                    }

                    return discovered.Endpoint with { Port = port };
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }

        throw new InvalidOperationException("Dispositivo não encontrado na rede.");
    }

    private static HashSet<BackupSection> AllowedSections(
        AutoSyncAgreement? agreement,
        ProtocolCapabilities their)
    {
        var allowed = new HashSet<BackupSection>(their.Sections);
        if (agreement is null)
        {
            return allowed;
        }

        allowed.IntersectWith(
            agreement.Sections
                .Select(section => SyncProtocol.TryParseSection(section, out var parsed) ? parsed : (BackupSection?)null)
                .Where(section => section is not null)
                .Select(section => section!.Value));

        return allowed.Count > 0 ? allowed : new HashSet<BackupSection>(their.Sections);
    }

    private async Task RecordSuccessAsync(PairedDevice device, CancellationToken ct)
    {
        var agreement = await _state.GetAgreementAsync(device.DeviceId, ct).ConfigureAwait(false);
        if (agreement is null)
        {
            return;
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        await _state.UpsertAgreementAsync(
            agreement with
            {
                LastAttemptAtUtcMs = now,
                LastSuccessAtUtcMs = now,
                Failures = 0
            },
            ct).ConfigureAwait(false);
    }

    private async Task RecordFailureAsync(PairedDevice device, CancellationToken ct)
    {
        try
        {
            var agreement = await _state.GetAgreementAsync(device.DeviceId, ct).ConfigureAwait(false);
            if (agreement is null)
            {
                return;
            }

            await _state.UpsertAgreementAsync(
                agreement with
                {
                    LastAttemptAtUtcMs = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                    Failures = agreement.Failures + 1
                },
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task BackgroundLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
                var due = await _state.ListDueAgreementsAsync(now, ct).ConfigureAwait(false);
                if (due.Count == 0)
                {
                    continue;
                }

                var ids = due.Select(agreement => agreement.DeviceId).ToHashSet(StringComparer.Ordinal);
                await RunAsync(ids, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Publish(SyncStage stage, string deviceId, string? message = null) =>
        _status.Publish(new SyncStatus(stage, deviceId, message));

    private sealed class StatusStream : IObservable<SyncStatus>
    {
        private readonly ConcurrentDictionary<long, IObserver<SyncStatus>> _observers = new();
        private long _next;

        public IDisposable Subscribe(IObserver<SyncStatus> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            var id = Interlocked.Increment(ref _next);
            _observers[id] = observer;
            return new Subscription(this, id);
        }

        public void Publish(SyncStatus status)
        {
            foreach (var observer in _observers.Values)
            {
                observer.OnNext(status);
            }
        }

        private void Remove(long id) => _observers.TryRemove(id, out _);

        private sealed class Subscription(StatusStream owner, long id) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    owner.Remove(id);
                }
            }
        }
    }
}
