using System.Net;
using System.Net.Sockets;
using OwnTV.Core.F2;

namespace OwnTV.Infrastructure.Network;

/// <summary>
/// Minimal DNS wire client. Only A/AAAA answers are needed: the HTTP stack still owns TLS and
/// SNI, and the caller rewrites the socket destination to one of the returned addresses.
/// </summary>
public sealed class ConfiguredDnsResolver
{
    private readonly bool _enabled;
    private readonly string _host;
    private readonly int _port;
    private readonly string _doh;

    public ConfiguredDnsResolver(DnsConfig config)
    {
        _enabled = config.Enabled;
        _host = config.Host.Trim();
        _port = config.Port > 0 ? config.Port : 53;
        _doh = config.DohUrl.Trim();
    }

    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        if (!_enabled)
        {
            return await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        if (IPAddress.TryParse(host, out var literal))
        {
            return [literal];
        }

        var answers = new List<IPAddress>();
        try
        {
            if (!string.IsNullOrWhiteSpace(_doh))
            {
                answers.AddRange(await QueryDohAsync(host, ct).ConfigureAwait(false));
            }
            else if (_host.Length > 0)
            {
                answers.AddRange(await QueryUdpAsync(host, ct).ConfigureAwait(false));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // A failed custom server must not break playback, just fall back to the platform.
        }
        if (answers.Count > 0)
        {
            return answers.Distinct().ToList();
        }
        return await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<IPAddress>> QueryDohAsync(string host, CancellationToken ct)
    {
        if (!Uri.TryCreate(_doh, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return [];
        }
        using var client = new HttpClient();
        var result = new List<IPAddress>();
        foreach (var type in new byte[] { 1, 28 })
        {
            using var content = new ByteArrayContent(DnsWire.Query(host, type));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message");
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/dns-message"));
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var packet = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            result.AddRange(DnsWire.Answers(packet));
        }
        return result;
    }

    private async Task<IReadOnlyList<IPAddress>> QueryUdpAsync(string host, CancellationToken ct)
    {
        var result = new List<IPAddress>();
        foreach (var type in new byte[] { 1, 28 })
        {
            using var udp = new UdpClient(_host, _port);
            var query = DnsWire.Query(host, type);
            await udp.SendAsync(query, query.Length).ConfigureAwait(false);
            var received = await udp.ReceiveAsync()
                .WaitAsync(TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);
            result.AddRange(DnsWire.Answers(received.Buffer));
        }
        return result;
    }
}

internal static class DnsWire
{
    public static byte[] Query(string name, byte type)
    {
        var result = new List<byte>();
        var id = Random.Shared.Next(0, ushort.MaxValue);
        result.Add((byte)(id >> 8));
        result.Add((byte)id);
        result.AddRange([0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes(label);
            result.Add((byte)Math.Min(bytes.Length, 63));
            result.AddRange(bytes.Take(63));
        }
        result.AddRange([0x00, 0x00, type, 0x00, 0x01]);
        return [.. result];
    }

    public static IReadOnlyList<IPAddress> Answers(byte[] packet)
    {
        var answers = new List<IPAddress>();
        if (packet.Length < 12 || (packet[2] & 0x80) == 0 || (packet[3] & 0x0F) != 0)
        {
            return answers;
        }
        var questions = Read16(packet, 4);
        var count = Read16(packet, 6);
        var offset = 12;
        for (var i = 0; i < questions; i++)
        {
            offset = SkipName(packet, offset);
            if (offset < 0 || offset + 4 > packet.Length) return answers;
            offset += 4;
        }
        for (var i = 0; i < count; i++)
        {
            offset = SkipName(packet, offset);
            if (offset < 0 || offset + 10 > packet.Length) return answers;
            var type = Read16(packet, offset);
            var length = Read16(packet, offset + 8);
            offset += 10;
            if (offset + length > packet.Length) return answers;
            if (type == 1 && length == 4)
            {
                answers.Add(new IPAddress(packet.AsSpan(offset, 4)));
            }
            else if (type == 28 && length == 16)
            {
                answers.Add(new IPAddress(packet.AsSpan(offset, 16)));
            }
            offset += length;
        }
        return answers;
    }

    private static int SkipName(byte[] packet, int offset)
    {
        var jumps = 0;
        while (offset < packet.Length)
        {
            var length = packet[offset];
            if ((length & 0xC0) == 0xC0)
            {
                return offset + 2;
            }
            if (length == 0)
            {
                return offset + 1;
            }
            if (++jumps > 64 || (length & 0xC0) != 0)
            {
                return -1;
            }
            offset += length + 1;
        }
        return -1;
    }

    private static int Read16(byte[] packet, int offset) => (packet[offset] << 8) | packet[offset + 1];
}
