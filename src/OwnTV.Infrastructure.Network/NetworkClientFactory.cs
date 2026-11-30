using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using OwnTV.Core.F2;

namespace OwnTV.Infrastructure.Network;

/// <summary>Builds HTTP clients that honour the global proxy and DNS settings in Core 1.0.72.</summary>
public static class NetworkClientFactory
{
    public static HttpClient Create(ProxyConfig proxy, DnsConfig dns)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        if (proxy.Usable)
        {
            handler.Proxy = new WebProxy(proxy.ToUri()!);
            handler.UseProxy = true;
        }
        else if (dns.Enabled)
        {
            var resolver = new BoundedDns(resolver: new ConfiguredDnsResolver(dns).ResolveAsync);
            handler.ConnectCallback = async (context, ct) =>
            {
                var addresses = await resolver.LookupAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync([.. addresses], context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return new HttpClient(handler);
    }
}
