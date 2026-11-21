using System.Collections.Concurrent;
using OwnTV.Core.Ports;
using OwnTV.Sync.Local;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local.Tests;

internal sealed class InMemoryStateStore : ISyncStateStore
{
    private readonly ConcurrentDictionary<string, PairedDevice> _paired = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AutoSyncAgreement> _agreements = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _nonces = new(StringComparer.Ordinal);

    public Task<PairedDevice?> GetPairedAsync(string deviceId, CancellationToken ct) =>
        Task.FromResult(_paired.GetValueOrDefault(deviceId));

    public Task<IReadOnlyList<PairedDevice>> ListPairedAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PairedDevice>>(_paired.Values.ToArray());

    public Task UpsertPairedAsync(PairedDevice device, CancellationToken ct)
    {
        _paired[device.DeviceId] = device;
        return Task.CompletedTask;
    }

    public Task RemovePairedAsync(string deviceId, CancellationToken ct)
    {
        _paired.TryRemove(deviceId, out _);
        _agreements.TryRemove(deviceId, out _);
        return Task.CompletedTask;
    }

    public Task<AutoSyncAgreement?> GetAgreementAsync(string deviceId, CancellationToken ct) =>
        Task.FromResult(_agreements.GetValueOrDefault(deviceId));

    public Task<IReadOnlyList<AutoSyncAgreement>> ListDueAgreementsAsync(long nowUtcMs, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AutoSyncAgreement>>(
            _agreements.Values
                .Where(agreement => agreement.LastAttemptAtUtcMs + agreement.GapMs <= nowUtcMs)
                .ToArray());

    public Task UpsertAgreementAsync(AutoSyncAgreement agreement, CancellationToken ct)
    {
        _agreements[agreement.DeviceId] = agreement;
        return Task.CompletedTask;
    }

    public Task RemoveAgreementAsync(string deviceId, CancellationToken ct)
    {
        _agreements.TryRemove(deviceId, out _);
        return Task.CompletedTask;
    }

    public Task<bool> TryRememberNonceAsync(string nonce, long receivedAtUtcMs, CancellationToken ct) =>
        Task.FromResult(_nonces.TryAdd(nonce, receivedAtUtcMs));

    public void SeedPaired(PairedDevice device) => _paired[device.DeviceId] = device;

    public void SeedAgreement(AutoSyncAgreement agreement) => _agreements[agreement.DeviceId] = agreement;
}

internal sealed class InMemoryPayloadStore : ISyncPayloadStore
{
    private readonly Dictionary<(BackupSection Section, string Key), Fact> _facts = [];
    private readonly object _gate = new();

    public Task<BackupPayload> ExportAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            var sections = _facts
                .GroupBy(pair => pair.Key.Section)
                .ToDictionary(
                    group => group.Key,
                    group => new SectionData(group.Key, group.Select(pair => pair.Value).ToArray()));

            return Task.FromResult(new BackupPayload(
                1,
                sections,
                new Dictionary<string, byte[]>()));
        }
    }

    public Task ApplyAsync(BackupPayload payload, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var (section, data) in payload.Sections)
            {
                foreach (var fact in data.Facts)
                {
                    var key = (section, fact.EntityKey);
                    if (!_facts.TryGetValue(key, out var existing) || Compare(fact, existing) > 0)
                    {
                        _facts[key] = fact;
                    }
                }
            }
        }

        return Task.CompletedTask;
    }

    public void Seed(BackupSection section, Fact fact)
    {
        lock (_gate)
        {
            _facts[(section, fact.EntityKey)] = fact;
        }
    }

    public IReadOnlyList<Fact> Snapshot(BackupSection section)
    {
        lock (_gate)
        {
            return _facts
                .Where(pair => pair.Key.Section == section)
                .Select(pair => pair.Value)
                .OrderBy(fact => fact.EntityKey, StringComparer.Ordinal)
                .ToArray();
        }
    }

    private static int Compare(Fact left, Fact right)
    {
        var byStamp = left.UpdatedAtUtcMs.CompareTo(right.UpdatedAtUtcMs);
        if (byStamp != 0)
        {
            return byStamp;
        }

        if (left.Deleted != right.Deleted)
        {
            return left.Deleted ? 1 : -1;
        }

        return string.CompareOrdinal(left.DeviceId, right.DeviceId);
    }
}

internal sealed class TestIdentity(string deviceId, string name) : IDeviceIdentity
{
    public string DeviceId { get; } = deviceId;

    public string Name { get; } = name;
}

internal sealed record TestPeer(
    TestIdentity Identity,
    InMemoryStateStore State,
    InMemoryPayloadStore Payloads,
    PairingState Pairing,
    SyncEndpointHandler Handler,
    LocalSyncServer Server) : IDisposable
{
    public static TestPeer Create(string deviceId, string name, int port = 0)
    {
        var identity = new TestIdentity(deviceId, name);
        var state = new InMemoryStateStore();
        var payloads = new InMemoryPayloadStore();
        var pairing = new PairingState();
        var handler = new SyncEndpointHandler(
            identity,
            state,
            payloads,
            new OwnTV.Backup.Own.OwnBackupPayloadCodec(),
            new HmacRequestSigner(),
            pairing);
        var server = new LocalSyncServer(handler, port, System.Net.IPAddress.Loopback);
        server.Start();
        return new TestPeer(identity, state, payloads, pairing, handler, server);
    }

    public DeviceEndpoint Endpoint => new("127.0.0.1", Server.Port, Identity.DeviceId);

    public void Dispose() => Server.DisposeAsync().GetAwaiter().GetResult();
}
