namespace OwnTV.Sync.Local.Abstractions;

public sealed record RemoteDeviceInfo(
    string Name,
    string AppVersion,
    int PayloadVersion,
    string DeviceId,
    string SessionPassword);

public sealed record PairingResult(string Secret, string DeviceId, string Name);

/// <summary>PIN exchange and identity handshake against a paired OwnTV device.</summary>
public interface IPairingClient
{
    Task<RemoteDeviceInfo> HelloAsync(DeviceEndpoint endpoint, string credential, CancellationToken ct);

    Task<PairingResult> PairAsync(
        DeviceEndpoint endpoint,
        string pin,
        string myDeviceId,
        string myName,
        CancellationToken ct);
}
