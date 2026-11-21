namespace OwnTV.Sync.Local.Abstractions;

public sealed record DeviceEndpoint(string Address, int Port, string DeviceId);

public sealed record DiscoveredDevice(string Name, DeviceEndpoint Endpoint);

/// <summary>
/// mDNS/Bonjour discovery plus a manual address path.
/// Discovery is a convenience: AP isolation and VLANs make the manual endpoint mandatory.
/// </summary>
public interface IDeviceDiscovery : IAsyncEnumerable<DiscoveredDevice>
{
    void Advertise(string name, int port, string deviceId);
    void StopAdvertising();
}
