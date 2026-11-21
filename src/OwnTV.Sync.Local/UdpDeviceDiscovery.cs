using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

/// <summary>
/// UDP broadcast discovery: a probe is sent to the LAN and every advertising OwnTV device
/// answers with its name, id and sync port. Manual addresses remain the reliable fallback
/// because AP isolation, VLANs and firewalls routinely block broadcast.
/// </summary>
public sealed class UdpDeviceDiscovery : IDeviceDiscovery, IAsyncDisposable
{
    public const int DiscoveryPort = 8711;
    private const string ProbeText = "OWNTV_DISCOVER_V1";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();

    private UdpClient? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Advertisement? _advertisement;

    public void Advertise(string name, int port, string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (_gate)
        {
            _advertisement = new Advertisement(name, port, deviceId);
        }

        EnsureListener();
    }

    public void StopAdvertising()
    {
        lock (_gate)
        {
            _advertisement = null;
        }
    }

    public IAsyncEnumerator<DiscoveredDevice> GetAsyncEnumerator(CancellationToken ct = default) =>
        EnumerateAsync(ct).GetAsyncEnumerator(ct);

    private async IAsyncEnumerable<DiscoveredDevice> EnumerateAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var found = await ProbeAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        foreach (var device in found)
        {
            yield return device;
        }
    }

    public async Task<IReadOnlyList<DiscoveredDevice>> ProbeAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.EnableBroadcast = true;

        var probe = Encoding.ASCII.GetBytes(ProbeText);
        var destinations = new[]
        {
            new IPEndPoint(IPAddress.Broadcast, DiscoveryPort),
            new IPEndPoint(IPAddress.Loopback, DiscoveryPort)
        };

        foreach (var destination in destinations)
        {
            try
            {
                await client.SendAsync(probe, destination, ct).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                // A blocked broadcast must not stop the loopback probe.
            }
        }

        var devices = new Dictionary<string, DiscoveredDevice>(StringComparer.Ordinal);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        while (!deadline.IsCancellationRequested)
        {
            try
            {
                var received = await client.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                var dto = JsonSerializer.Deserialize<Advertisement>(received.Buffer, Json);
                if (dto is null ||
                    string.IsNullOrWhiteSpace(dto.DeviceId) ||
                    string.IsNullOrWhiteSpace(dto.Name) ||
                    dto.Port is < 1 or > 65_535)
                {
                    continue;
                }

                var address = received.RemoteEndPoint.Address.ToString();
                devices.TryAdd(dto.DeviceId + "@" + address, new DiscoveredDevice(
                    dto.Name,
                    new DeviceEndpoint(address, dto.Port, dto.DeviceId)));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
        }

        return devices.Values.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        UdpClient? listener;
        CancellationTokenSource? cts;
        Task? loop;

        lock (_gate)
        {
            listener = _listener;
            cts = _cts;
            loop = _loop;
            _listener = null;
            _cts = null;
            _loop = null;
            _advertisement = null;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        listener?.Dispose();

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts?.Dispose();
    }

    private void EnsureListener()
    {
        lock (_gate)
        {
            if (_listener is not null)
            {
                return;
            }

            UdpClient listener;
            try
            {
                listener = new UdpClient(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            }
            catch (SocketException)
            {
                // Another process already owns the discovery port; pairing still works by address.
                return;
            }

            _listener = listener;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => ListenAsync(listener, _cts.Token));
        }
    }

    private async Task ListenAsync(UdpClient listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await listener.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            if (!received.Buffer.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(ProbeText)))
            {
                continue;
            }

            Advertisement? advertisement;
            lock (_gate)
            {
                advertisement = _advertisement;
            }

            if (advertisement is null)
            {
                continue;
            }

            try
            {
                var response = JsonSerializer.SerializeToUtf8Bytes(advertisement, Json);
                await listener.SendAsync(response, received.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                // Best effort: the probe sender may have gone away.
            }
        }
    }

    private sealed record Advertisement(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("port")] int Port,
        [property: JsonPropertyName("deviceId")] string DeviceId);
}
