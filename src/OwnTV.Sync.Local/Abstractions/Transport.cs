using OwnTV.Core.Ports;

namespace OwnTV.Sync.Local.Abstractions;

public sealed record ProtocolCapabilities(
    int Version,
    IReadOnlySet<BackupSection> Sections,
    int AutoSyncPort,
    long GapMs);

public sealed record BackupEnvelope(Stream Content, string Password, int SchemaVersion);

/// <summary>Auto-sync wire operations. Implementations own endpoints, headers and status codes.</summary>
public interface IAutoSyncTransport
{
    Task<ProtocolCapabilities> NegotiateAsync(
        DeviceEndpoint endpoint,
        string secret,
        ProtocolCapabilities mine,
        CancellationToken ct);

    Task<BackupEnvelope> ExportAsync(DeviceEndpoint endpoint, string secret, CancellationToken ct);

    Task ImportAsync(DeviceEndpoint endpoint, string secret, BackupEnvelope payload, CancellationToken ct);

    Task NotifyDisabledAsync(DeviceEndpoint endpoint, string secret, CancellationToken ct);
}
