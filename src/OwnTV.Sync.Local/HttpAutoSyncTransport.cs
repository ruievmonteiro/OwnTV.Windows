using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Core.Ports;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

/// <summary>Signed HTTP transport to a peer's local sync endpoint.</summary>
public sealed class HttpAutoSyncTransport : IAutoSyncTransport
{
    private readonly HttpClient _http;
    private readonly IRequestSigner _signer;
    private readonly TimeProvider _time;
    private readonly string _myDeviceId;
    private readonly IRedactedTrace? _trace;

    public HttpAutoSyncTransport(
        string myDeviceId,
        IRequestSigner signer,
        TimeProvider? time = null,
        HttpClient? http = null,
        IRedactedTrace? trace = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(myDeviceId);

        _myDeviceId = myDeviceId;
        _signer = signer;
        _time = time ?? TimeProvider.System;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _trace = trace;
    }

    public async Task<ProtocolCapabilities> NegotiateAsync(
        DeviceEndpoint endpoint,
        string secret,
        ProtocolCapabilities mine,
        CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(CapabilitiesDto.From(mine));
        var uri = HttpPairingClient.BuildUri(endpoint, SyncProtocol.NegotiatePath);

        using var request = CreateSigned(HttpMethod.Post, uri, secret, body);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var dto = await response.Content.ReadFromJsonAsync<CapabilitiesDto>(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Negociação sem resposta.");

        return dto.ToCapabilities();
    }

    public async Task<BackupEnvelope> ExportAsync(DeviceEndpoint endpoint, string secret, CancellationToken ct)
    {
        var uri = HttpPairingClient.BuildUri(endpoint, SyncProtocol.ExportPath);

        using var request = CreateSigned(HttpMethod.Get, uri, secret, []);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var schema = response.Headers.TryGetValues(SyncProtocol.SchemaHeader, out var values)
            ? int.TryParse(values.FirstOrDefault(), out var parsed) ? parsed : 1
            : 1;

        var content = new MemoryStream();
        await response.Content.CopyToAsync(content, ct).ConfigureAwait(false);
        content.Position = 0;

        _trace?.Write(TraceDirection.Response, SyncProtocol.ExportPath, ReadOnlySpan<byte>.Empty);
        return new BackupEnvelope(content, secret, schema);
    }

    public async Task ImportAsync(DeviceEndpoint endpoint, string secret, BackupEnvelope payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var bytes = await ReadAllAsync(payload.Content, ct).ConfigureAwait(false);
        var uri = HttpPairingClient.BuildUri(endpoint, SyncProtocol.ImportPath);

        using var request = CreateSigned(HttpMethod.Post, uri, secret, bytes);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation(SyncProtocol.SchemaHeader, payload.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task NotifyDisabledAsync(DeviceEndpoint endpoint, string secret, CancellationToken ct)
    {
        var uri = HttpPairingClient.BuildUri(endpoint, SyncProtocol.DisablePath);

        using var request = CreateSigned(HttpMethod.Post, uri, secret, []);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage CreateSigned(HttpMethod method, string uri, string secret, byte[] body)
    {
        var parsed = new Uri(uri);
        var time = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var nonce = _signer.NewNonce();
        var signature = _signer.Sign(secret, method.Method, parsed.PathAndQuery, time, nonce, body);

        _trace?.Write(TraceDirection.Request, parsed.PathAndQuery, body);

        var request = new HttpRequestMessage(method, parsed);
        request.Headers.Add(SyncProtocol.DeviceHeader, _myDeviceId);
        request.Headers.Add(SyncProtocol.TimeHeader, time.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add(SyncProtocol.NonceHeader, nonce);
        request.Headers.Add(SyncProtocol.SignatureHeader, signature);
        return request;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken ct)
    {
        if (stream is MemoryStream memory)
        {
            return memory.ToArray();
        }

        var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private sealed class CapabilitiesDto
    {
        [JsonPropertyName("version")]
        public int Version { get; set; }

        [JsonPropertyName("sections")]
        public string[] Sections { get; set; } = [];

        [JsonPropertyName("autoSyncPort")]
        public int AutoSyncPort { get; set; }

        [JsonPropertyName("gapMs")]
        public long GapMs { get; set; }

        internal static CapabilitiesDto From(ProtocolCapabilities capabilities) => new()
        {
            Version = capabilities.Version,
            Sections = capabilities.Sections.Select(section => section.ToString()).ToArray(),
            AutoSyncPort = capabilities.AutoSyncPort,
            GapMs = capabilities.GapMs
        };

        internal ProtocolCapabilities ToCapabilities() => new(
            Version,
            new HashSet<BackupSection>(
                Sections.Select(section => Enum.TryParse<BackupSection>(section, out var parsed) ? parsed : (BackupSection?)null)
                    .Where(section => section is not null)
                    .Select(section => section!.Value)),
            AutoSyncPort,
            GapMs);
    }
}
