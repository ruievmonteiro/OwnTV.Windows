using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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
    private readonly SyncProtocolMode _mode;

    public HttpAutoSyncTransport(
        string myDeviceId,
        IRequestSigner signer,
        TimeProvider? time = null,
        HttpClient? http = null,
        IRedactedTrace? trace = null,
        SyncProtocolMode mode = SyncProtocolMode.Core)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(myDeviceId);

        _myDeviceId = myDeviceId;
        _signer = signer;
        _time = time ?? TimeProvider.System;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _trace = trace;
        _mode = mode;
    }

    public async Task<ProtocolCapabilities> NegotiateAsync(
        DeviceEndpoint endpoint,
        string secret,
        ProtocolCapabilities mine,
        CancellationToken ct)
    {
        if (_mode == SyncProtocolMode.Core)
        {
            var uri = HttpPairingClient.BuildUri(endpoint, SyncProtocol.CoreAutoHelloPath);
            using var request = CreateCoreSigned(HttpMethod.Get, uri, secret, []);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var dto = await response.Content.ReadFromJsonAsync<CoreHelloDto>(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Negociação sem resposta.");

            return new ProtocolCapabilities(
                SyncProtocol.Version,
                dto.Sections
                    .Select(section => Enum.TryParse<BackupSection>(section, out var parsed) ? parsed : (BackupSection?)null)
                    .Where(section => section is not null)
                    .Select(section => section!.Value)
                    .ToHashSet(),
                endpoint.Port,
                mine.GapMs);
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(CapabilitiesDto.From(mine));
        var legacyUri = HttpPairingClient.BuildUri(endpoint, SyncProtocol.NegotiatePath);

        using var legacyRequest = CreateSigned(HttpMethod.Post, legacyUri, secret, body);
        legacyRequest.Content = new ByteArrayContent(body);
        legacyRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var legacyResponse = await _http.SendAsync(legacyRequest, ct).ConfigureAwait(false);
        legacyResponse.EnsureSuccessStatusCode();

        var capabilities = await legacyResponse.Content.ReadFromJsonAsync<CapabilitiesDto>(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Negociação sem resposta.");

        return capabilities.ToCapabilities();
    }

    public async Task<BackupEnvelope> ExportAsync(DeviceEndpoint endpoint, string secret, CancellationToken ct)
    {
        var path = _mode == SyncProtocolMode.Core ? SyncProtocol.CoreAutoExportPath : SyncProtocol.ExportPath;
        var uri = HttpPairingClient.BuildUri(endpoint, path);
        using var request = _mode == SyncProtocolMode.Core
            ? CreateCoreSigned(HttpMethod.Get, uri, secret, [])
            : CreateSigned(HttpMethod.Get, uri, secret, []);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var schema = ReadSchema(response, _mode == SyncProtocolMode.Core ? SyncProtocol.CorePayloadVersion : SyncProtocol.Version);

        var content = new MemoryStream();
        await response.Content.CopyToAsync(content, ct).ConfigureAwait(false);
        content.Position = 0;

        _trace?.Write(TraceDirection.Response, path, ReadOnlySpan<byte>.Empty);
        return new BackupEnvelope(
            content,
            _mode == SyncProtocolMode.Core ? secret : string.Empty,
            schema);
    }

    public async Task ImportAsync(DeviceEndpoint endpoint, string secret, BackupEnvelope payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var bytes = await ReadAllAsync(payload.Content, ct).ConfigureAwait(false);
        var path = _mode == SyncProtocolMode.Core ? SyncProtocol.CoreAutoImportPath : SyncProtocol.ImportPath;
        var uri = HttpPairingClient.BuildUri(endpoint, path);

        using var request = _mode == SyncProtocolMode.Core
            ? CreateCoreSigned(HttpMethod.Post, uri, secret, bytes)
            : CreateSigned(HttpMethod.Post, uri, secret, bytes);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation(
            SyncProtocol.SchemaHeader,
            (_mode == SyncProtocolMode.Core ? SyncProtocol.CorePayloadVersion : payload.SchemaVersion)
                .ToString(System.Globalization.CultureInfo.InvariantCulture));

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task NotifyDisabledAsync(DeviceEndpoint endpoint, string secret, CancellationToken ct)
    {
        var path = _mode == SyncProtocolMode.Core ? SyncProtocol.CoreAutoNoticePath : SyncProtocol.DisablePath;
        var uri = HttpPairingClient.BuildUri(endpoint, path);
        var body = _mode == SyncProtocolMode.Core
            ? Encoding.UTF8.GetBytes("{\"type\":\"turned-off\"}")
            : [];

        using var request = _mode == SyncProtocolMode.Core
            ? CreateCoreSigned(HttpMethod.Post, uri, secret, body)
            : CreateSigned(HttpMethod.Post, uri, secret, body);
        if (_mode == SyncProtocolMode.Core)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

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

    private HttpRequestMessage CreateCoreSigned(HttpMethod method, string uri, string secret, byte[] body)
    {
        var parsed = new Uri(uri);
        var time = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var nonce = _signer.NewCoreNonce();
        var signature = _signer.SignCore(secret, method.Method, parsed.AbsolutePath, time, nonce, body);

        _trace?.Write(TraceDirection.Request, parsed.AbsolutePath, body);

        var request = new HttpRequestMessage(method, parsed);
        request.Headers.Add(SyncProtocol.CoreDeviceHeader, _myDeviceId);
        request.Headers.Add(SyncProtocol.CoreTimeHeader, time.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add(SyncProtocol.CoreNonceHeader, nonce);
        request.Headers.Add(SyncProtocol.CoreSignatureHeader, signature);
        request.Headers.TryAddWithoutValidation(SyncProtocol.SchemaHeader, SyncProtocol.CorePayloadVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return request;
    }

    private static int ReadSchema(HttpResponseMessage response, int fallback) =>
        response.Headers.TryGetValues(SyncProtocol.SchemaHeader, out var values) &&
        int.TryParse(values.FirstOrDefault(), out var parsed)
            ? parsed
            : fallback;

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

    private sealed class CoreHelloDto
    {
        [JsonPropertyName("device")]
        public string Device { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("sections")]
        public string[] Sections { get; set; } = [];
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
