using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

/// <summary>
/// Runs the legacy UDP probe and Core-compatible DNS-SD together. Either transport can find a
/// peer; advertising on both keeps older Windows builds and Android NSD happy during F0.
/// </summary>
public sealed class CompositeDeviceDiscovery(IEnumerable<IDeviceDiscovery> sources) : IDeviceDiscovery, IAsyncDisposable
{
    private readonly IDeviceDiscovery[] _sources = sources.ToArray();

    public void Advertise(string name, int port, string deviceId)
    {
        foreach (var source in _sources)
        {
            source.Advertise(name, port, deviceId);
        }
    }

    public void StopAdvertising()
    {
        foreach (var source in _sources)
        {
            source.StopAdvertising();
        }
    }

    public async IAsyncEnumerator<DiscoveredDevice> GetAsyncEnumerator(CancellationToken ct = default)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in _sources)
        {
            await foreach (var device in source.WithCancellation(ct).ConfigureAwait(false))
            {
                var key = device.Endpoint.DeviceId + "@" + device.Endpoint.Address + ":" + device.Endpoint.Port;
                if (seen.Add(key))
                {
                    yield return device;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var source in _sources.OfType<IAsyncDisposable>())
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }
    }
}
