using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

/// <summary>
/// Minimal DNS-SD (mDNS) discovery for the OwnTV_Core service types. Android's NSD registers
/// <c>_owntv._tcp.</c> with an <c>id</c> TXT attribute; Windows has no built-in equivalent, so this
/// answers and sends the same PTR/SRV/TXT/A records on 224.0.0.251:5353.
/// </summary>
public sealed class MdnsDeviceDiscovery : IDeviceDiscovery, IAsyncDisposable
{
    private static readonly IPAddress MulticastAddress = IPAddress.Parse("224.0.0.251");
    private const int MdnsPort = 5353;
    private const int Ptr = 12;
    private const int Srv = 33;
    private const int Txt = 16;
    private const int A = 1;
    private const int TtlSeconds = 120;

    private readonly object _gate = new();
    private readonly Channel<DiscoveredDevice> _found = Channel.CreateUnbounded<DiscoveredDevice>();
    private Advertisement? _advertisement;
    private UdpClient? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;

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
        EnsureListener();
        await SendQueryAsync(SyncProtocol.ServiceType, ct).ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<DiscoveredDevice>();

        try
        {
            while (await _found.Reader.WaitToReadAsync(deadline.Token).ConfigureAwait(false))
            {
                while (_found.Reader.TryRead(out var device))
                {
                    var key = device.Endpoint.DeviceId + "@" + device.Endpoint.Address;
                    if (seen.Add(key))
                    {
                        results.Add(device);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }

        foreach (var device in results)
        {
            yield return device;
        }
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
                listener = new UdpClient();
                listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                listener.JoinMulticastGroup(MulticastAddress);
            }
            catch (SocketException)
            {
                // Another resolver owns the port; manual addresses remain available.
                return;
            }

            _listener = listener;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => ListenAsync(listener, _cts.Token));
        }
    }

    private async Task ListenAsync(UdpClient listener, CancellationToken ct)
    {
        var endpoint = new IPEndPoint(IPAddress.Any, MdnsPort);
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

            try
            {
                var message = DnsMessage.Parse(received.Buffer);
                if (message.IsQuery)
                {
                    if (message.Questions.Any(question =>
                            question.Type == Ptr &&
                            question.Name.EndsWith(SyncProtocol.ServiceType.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)))
                    {
                        await SendResponseAsync(listener, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                foreach (var device in message.ToDevices(received.RemoteEndPoint.Address))
                {
                    await _found.Writer.WriteAsync(device, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException)
            {
                // Malformed multicast traffic is routine; never let it stop the listener.
            }
        }
    }

    private async Task SendQueryAsync(string serviceType, CancellationToken ct)
    {
        var listener = _listener;
        if (listener is null)
        {
            return;
        }

        var name = serviceType.TrimEnd('.') + ".local";
        var packet = DnsMessage.Query(name).ToArray();
        try
        {
            await listener.SendAsync(packet, new IPEndPoint(MulticastAddress, MdnsPort), ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
        }
    }

    private async Task SendResponseAsync(UdpClient listener, CancellationToken ct)
    {
        Advertisement? advertisement;
        lock (_gate)
        {
            advertisement = _advertisement;
        }

        if (advertisement is null)
        {
            return;
        }

        var hostName = SanitizeHostName(Environment.MachineName) + ".local";
        var instance = SanitizeServiceName(advertisement.Name) + "._owntv._tcp.local";
        var service = "_owntv._tcp.local";
        var packet = DnsMessage.Response(instance, service, hostName, advertisement.Port, advertisement.Name, advertisement.DeviceId, LocalAddress()).ToArray();
        try
        {
            await listener.SendAsync(packet, new IPEndPoint(MulticastAddress, MdnsPort), ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
        }
    }

    private static IPAddress LocalAddress()
    {
        foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
        {
            if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
            {
                return address;
            }
        }

        return IPAddress.Loopback;
    }

    private static string SanitizeHostName(string value)
    {
        var cleaned = new string(value.Select(character => char.IsLetterOrDigit(character) ? character : '-').ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "owntv-pc" : cleaned;
    }

    private static string SanitizeServiceName(string value)
    {
        var cleaned = new string(value.Take(40)
            .Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' ? character : ' ')
            .ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "OwnTV" : cleaned.Trim();
    }

    private sealed record Advertisement(string Name, int Port, string DeviceId);

    private readonly record struct DnsQuestion(string Name, int Type);

    private sealed class DnsMessage
    {
        private readonly List<DnsQuestion> _questions = [];
        private readonly List<(string Name, int Type, byte[] Data)> _records = [];

        public bool IsQuery { get; private init; }

        public IReadOnlyList<DnsQuestion> Questions => _questions;

        public static DnsMessage Query(string name)
        {
            var message = new DnsMessage { IsQuery = true };
            message._questions.Add(new DnsQuestion(name, Ptr));
            return message;
        }

        public static DnsMessage Response(
            string instance,
            string service,
            string hostName,
            int port,
            string name,
            string deviceId,
            IPAddress address)
        {
            var message = new DnsMessage();
            message.AddRecord(service, Ptr, EncodeName(instance));

            var srv = new byte[6 + EncodeName(hostName).Length];
            BinaryPrimitives.WriteUInt16BigEndian(srv.AsSpan(0), 0);
            BinaryPrimitives.WriteUInt16BigEndian(srv.AsSpan(2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(srv.AsSpan(4), (ushort)port);
            EncodeName(hostName).CopyTo(srv, 6);
            message.AddRecord(instance, Srv, srv);

            var txt = new List<byte>();
            foreach (var value in new[] { $"id={deviceId}", $"name={name}" })
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                txt.Add((byte)bytes.Length);
                txt.AddRange(bytes);
            }

            message.AddRecord(instance, Txt, txt.ToArray());
            message.AddRecord(hostName, A, address.GetAddressBytes());
            return message;
        }

        public byte[] ToArray()
        {
            var size = 12 + _questions.Sum(question => EncodeName(question.Name).Length + 4) +
                       _records.Sum(record => EncodeName(record.Name).Length + 10 + record.Data.Length);
            var bytes = new byte[size];
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(0), 0);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), IsQuery ? (ushort)0 : (ushort)0x8400);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), (ushort)_questions.Count);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6), (ushort)(IsQuery ? 0 : _records.Count));

            var offset = 12;
            foreach (var question in _questions)
            {
                offset += WriteName(bytes, offset, question.Name);
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset), (ushort)question.Type);
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset + 2), 1);
                offset += 4;
            }

            foreach (var record in _records)
            {
                offset += WriteName(bytes, offset, record.Name);
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset), (ushort)record.Type);
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset + 2), 0x8001);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset + 4), TtlSeconds);
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset + 8), (ushort)record.Data.Length);
                offset += 10;
                record.Data.CopyTo(bytes, offset);
                offset += record.Data.Length;
            }

            return bytes[..offset];
        }

        public static DnsMessage Parse(byte[] bytes)
        {
            if (bytes.Length < 12)
            {
                throw new InvalidDataException("Truncated mDNS header.");
            }

            var message = new DnsMessage { IsQuery = (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2)) & 0x8000) == 0 };
            var offset = 12;
            var questions = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4));
            var answers = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(6));
            var additional = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(10));

            for (var index = 0; index < questions; index++)
            {
                var name = ReadName(bytes, ref offset);
                if (offset + 4 > bytes.Length)
                {
                    throw new InvalidDataException("Truncated mDNS question.");
                }

                var type = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
                offset += 4;
                message._questions.Add(new DnsQuestion(name, type));
            }

            for (var index = 0; index < answers + additional; index++)
            {
                var name = ReadName(bytes, ref offset);
                if (offset + 10 > bytes.Length)
                {
                    throw new InvalidDataException("Truncated mDNS record.");
                }

                var type = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
                var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 8));
                offset += 10;
                if (offset + length > bytes.Length)
                {
                    throw new InvalidDataException("Truncated mDNS record data.");
                }

                message._records.Add((name, type, bytes.AsSpan(offset, length).ToArray()));
                offset += length;
            }

            return message;
        }

        public IEnumerable<DiscoveredDevice> ToDevices(IPAddress source)
        {
            var srv = new Dictionary<string, (string Host, int Port)>(StringComparer.OrdinalIgnoreCase);
            var txt = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var addresses = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);

            foreach (var (name, type, data) in _records)
            {
                switch (type)
                {
                    case Srv when data.Length >= 6:
                        srv[name] = (ReadName(data, 6), BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4)));
                        break;
                    case Txt:
                        txt[name] = ParseTxt(data);
                        break;
                    case A when data.Length == 4:
                        addresses[name] = new IPAddress(data);
                        break;
                }
            }

            foreach (var (name, record) in srv)
            {
                if (!name.EndsWith(SyncProtocol.ServiceType.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var attributes = txt.GetValueOrDefault(name) ?? [];
                var deviceId = attributes.GetValueOrDefault("id");
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    continue;
                }

                var address = addresses.GetValueOrDefault(record.Host) ?? source;
                var displayName = attributes.GetValueOrDefault("name") ?? name.Split('.')[0];
                yield return new DiscoveredDevice(displayName, new DeviceEndpoint(address.ToString(), record.Port, deviceId));
            }
        }

        private void AddRecord(string name, int type, byte[] data) => _records.Add((name, type, data));

        private static Dictionary<string, string> ParseTxt(byte[] data)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var offset = 0;
            while (offset < data.Length)
            {
                var length = data[offset++];
                if (length == 0 || offset + length > data.Length)
                {
                    break;
                }

                var entry = Encoding.UTF8.GetString(data, offset, length);
                offset += length;
                var separator = entry.IndexOf('=');
                if (separator > 0)
                {
                    values[entry[..separator]] = entry[(separator + 1)..];
                }
            }

            return values;
        }

        private static byte[] EncodeName(string name)
        {
            var result = new List<byte>();
            foreach (var label in name.TrimEnd('.').Split('.'))
            {
                var bytes = Encoding.ASCII.GetBytes(label);
                result.Add((byte)bytes.Length);
                result.AddRange(bytes);
            }

            result.Add(0);
            return result.ToArray();
        }

        private static int WriteName(byte[] destination, int offset, string name)
        {
            var encoded = EncodeName(name);
            encoded.CopyTo(destination, offset);
            return encoded.Length;
        }

        private static string ReadName(byte[] data, ref int offset) => ReadName(data, ref offset, 0);

        private static string ReadName(byte[] data, ref int offset, int depth)
        {
            if (depth > 10 || offset >= data.Length)
            {
                throw new InvalidDataException("Invalid mDNS name.");
            }

            var labels = new List<string>();
            var jumped = false;
            var originalOffset = offset;
            while (true)
            {
                if (offset >= data.Length)
                {
                    throw new InvalidDataException("Truncated mDNS name.");
                }

                var length = data[offset];
                if ((length & 0xC0) == 0xC0)
                {
                    if (offset + 1 >= data.Length)
                    {
                        throw new InvalidDataException("Truncated mDNS pointer.");
                    }

                    var pointer = ((length & 0x3F) << 8) | data[offset + 1];
                    if (!jumped)
                    {
                        originalOffset = offset + 2;
                    }

                    offset = pointer;
                    jumped = true;
                    continue;
                }

                offset++;
                if (length == 0)
                {
                    break;
                }

                if (offset + length > data.Length)
                {
                    throw new InvalidDataException("Truncated mDNS label.");
                }

                labels.Add(Encoding.ASCII.GetString(data, offset, length));
                offset += length;
            }

            if (!jumped)
            {
                originalOffset = offset;
            }

            offset = originalOffset;
            return string.Join('.', labels);
        }

        private static string ReadName(byte[] data, int offset)
        {
            var cursor = offset;
            return ReadName(data, ref cursor);
        }
    }
}
