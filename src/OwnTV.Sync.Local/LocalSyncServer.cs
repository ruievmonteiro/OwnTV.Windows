using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OwnTV.Sync.Local;

/// <summary>
/// Minimal HTTP/1.1 endpoint bound to the LAN. A TcpListener is used instead of HttpListener
/// because HttpListener needs an elevated URL ACL for non-loopback prefixes on Windows.
/// Every connection carries exactly one request and is closed afterwards.
/// </summary>
public sealed class LocalSyncServer : IAsyncDisposable
{
    private readonly SyncEndpointHandler _handler;
    private readonly IPAddress _address;
    private readonly int _requestedPort;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public LocalSyncServer(SyncEndpointHandler handler, int port, IPAddress? address = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfNegative(port);

        _handler = handler;
        _requestedPort = port;
        _address = address ?? IPAddress.Any;
    }

    public bool IsRunning => _listener is not null;

    public int Port { get; private set; }

    public void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        var listener = new TcpListener(_address, _requestedPort);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _handler.Port = Port;

        _listener = listener;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
    }

    public async Task StopAsync()
    {
        var listener = _listener;
        if (listener is null)
        {
            return;
        }

        _listener = null;
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        listener.Stop();
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _loop = null;
        _cts?.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                break;
            }

            _ = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();

                var reader = new RequestReader(stream);
                var requestLine = await reader.ReadLineAsync(SyncProtocol.MaxHeaderBytes, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(requestLine))
                {
                    return;
                }

                var parts = requestLine.Split(' ', 3);
                if (parts.Length < 3 || parts[2] is not ("HTTP/1.1" or "HTTP/1.0"))
                {
                    await WriteAsync(stream, SyncHttpResponse.Error(400, "bad request"), ct).ConfigureAwait(false);
                    return;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    var line = await reader.ReadLineAsync(SyncProtocol.MaxHeaderBytes, ct).ConfigureAwait(false);
                    if (line is null)
                    {
                        return;
                    }

                    if (line.Length == 0)
                    {
                        break;
                    }

                    var separator = line.IndexOf(':', StringComparison.Ordinal);
                    if (separator <= 0)
                    {
                        continue;
                    }

                    headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
                }

                var bodyLength = 0;
                if (headers.TryGetValue("Transfer-Encoding", out var transferEncoding) &&
                    transferEncoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteAsync(stream, SyncHttpResponse.Error(411, "content length required"), ct).ConfigureAwait(false);
                    return;
                }

                if (headers.TryGetValue("Content-Length", out var lengthText) &&
                    (!int.TryParse(lengthText, out bodyLength) || bodyLength < 0))
                {
                    await WriteAsync(stream, SyncHttpResponse.Error(400, "bad content length"), ct).ConfigureAwait(false);
                    return;
                }

                var target = parts[1];
                var isForm = string.Equals(parts[0], "POST", StringComparison.OrdinalIgnoreCase) &&
                             (target.StartsWith(SyncProtocol.CorePairPath, StringComparison.Ordinal) ||
                              target.StartsWith(SyncProtocol.PairPath, StringComparison.Ordinal));
                var bodyLimit = isForm ? SyncProtocol.MaxFormBodyBytes : SyncProtocol.MaxBodyBytes;
                if (bodyLength > bodyLimit)
                {
                    await WriteAsync(stream, SyncHttpResponse.Error(413, "payload too large"), ct).ConfigureAwait(false);
                    return;
                }

                var body = bodyLength == 0 ? [] : await reader.ReadExactlyAsync(bodyLength, ct).ConfigureAwait(false);
                var queryIndex = target.IndexOf('?', StringComparison.Ordinal);
                var path = queryIndex >= 0 ? target[..queryIndex] : target;
                var remote = client.Client.RemoteEndPoint is IPEndPoint endpoint
                    ? endpoint.Address.ToString()
                    : string.Empty;

                var response = await _handler.HandleAsync(
                    new SyncHttpRequest(
                        parts[0].ToUpperInvariant(),
                        path,
                        target,
                        headers,
                        body,
                        remote),
                    ct).ConfigureAwait(false);

                await WriteAsync(stream, response, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch (InvalidDataException)
            {
            }
        }
    }

    private static async Task WriteAsync(NetworkStream stream, SyncHttpResponse response, CancellationToken ct)
    {
        var reason = response.StatusCode switch
        {
            200 => "OK",
            204 => "No Content",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            413 => "Payload Too Large",
            411 => "Length Required",
            _ => "Internal Server Error"
        };

        var header = $"HTTP/1.1 {response.StatusCode} {reason}\r\n" +
                     $"Content-Type: {response.ContentType}\r\n" +
                     $"Content-Length: {response.Body.Length}\r\n" +
                     "Cache-Control: no-store\r\n" +
                     (response.Schema is null ? string.Empty : $"{SyncProtocol.SchemaHeader}: {response.Schema}\r\n") +
                     "Connection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        if (response.Body.Length > 0)
        {
            await stream.WriteAsync(response.Body, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Small buffered reader so header parsing does not consume body bytes.</summary>
    private sealed class RequestReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[4096];
        private int _offset;
        private int _count;

        public async ValueTask<string?> ReadLineAsync(int maxBytes, CancellationToken ct)
        {
            var line = new StringBuilder(64);
            while (line.Length <= maxBytes)
            {
                if (_offset >= _count)
                {
                    _count = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                    _offset = 0;
                    if (_count == 0)
                    {
                        return line.Length == 0 ? null : line.ToString();
                    }
                }

                var value = _buffer[_offset++];
                if (value == (byte)'\n')
                {
                    if (line.Length > 0 && line[^1] == '\r')
                    {
                        line.Length--;
                    }

                    return line.ToString();
                }

                line.Append((char)value);
            }

            throw new InvalidDataException("Header line too long.");
        }

        public async ValueTask<byte[]> ReadExactlyAsync(int length, CancellationToken ct)
        {
            var result = new byte[length];
            var written = 0;

            while (written < length)
            {
                if (_offset < _count)
                {
                    var available = Math.Min(_count - _offset, length - written);
                    Array.Copy(_buffer, _offset, result, written, available);
                    _offset += available;
                    written += available;
                    continue;
                }

                var read = await stream.ReadAsync(result.AsMemory(written, length - written), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new InvalidDataException("Unexpected end of request body.");
                }

                written += read;
            }

            return result;
        }
    }
}
