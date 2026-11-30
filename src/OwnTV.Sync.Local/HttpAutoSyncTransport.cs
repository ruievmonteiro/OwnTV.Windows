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
    private readonly Dictionary<string, string> _coreSessions = new(StringComparer.Ordinal);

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
            // Core's "sync now" walks the companion routes, not the auto-sync ones. The hello hands
            // out the session key that seals the container served at /backup.own; keep it for the
            // export that follows this negotiation.
            var uri = HttpPairingClient.BuildUri(endpoint, SyncProtocol.CoreHelloPath);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, secret);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var dto = await response.Content.ReadFromJsonAsync<CoreHelloDto>(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Negociação sem resposta.");
            if (string.IsNullOrWhiteSpace(dto.Session))
            {
                throw new InvalidOperationException("O dispositivo remoto não devolveu a chave da sessão.");
            }

            _coreSessions[endpoint.DeviceId] = dto.Session;
            return new ProtocolCapabilities(
                dto.Payload > 0 ? dto.Payload : SyncProtocol.CorePayloadVersion,
                Enum.GetValues<BackupSection>().ToHashSet(),
                dto.Port is > 0 and <= 65_535 ? dto.Port : endpoint.Port,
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
        var path = _mode == SyncProtocolMode.Core ? SyncProtocol.CoreBackupDownloadPath : SyncProtocol.ExportPath;
        var uri = HttpPairingClient.BuildUri(endpoint, path);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (_mode == SyncProtocolMode.Core)
        {
            request.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, secret);
        }
        else
        {
            CreateSignedHeaders(request, uri, secret, []);
        }
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var schema = ReadSchema(response, _mode == SyncProtocolMode.Core ? SyncProtocol.CorePayloadVersion : SyncProtocol.Version);

        var content = new MemoryStream();
        await response.Content.CopyToAsync(content, ct).ConfigureAwait(false);
        content.Position = 0;

        _trace?.Write(TraceDirection.Response, path, ReadOnlySpan<byte>.Empty);
        return new BackupEnvelope(
            content,
            _mode == SyncProtocolMode.Core ? _coreSessions.GetValueOrDefault(endpoint.DeviceId, secret) : string.Empty,
            schema);
    }

    public async Task ImportAsync(DeviceEndpoint endpoint, string secret, BackupEnvelope payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var bytes = await ReadAllAsync(payload.Content, ct).ConfigureAwait(false);
        var path = _mode == SyncProtocolMode.Core ? SyncProtocol.CoreBackupUploadPath : SyncProtocol.ImportPath;
        var uri = HttpPairingClient.BuildUri(endpoint, path);

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        if (_mode == SyncProtocolMode.Core)
        {
            // Core's /backup takes a data URL, not a raw HMAC-signed body, and the pairing secret
            // is both the credential and the key the sender sealed the container with.
            request.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, secret);
            var dataUrl = "data:application/octet-stream;base64," + Convert.ToBase64String(bytes);
            request.Content = new StringContent(dataUrl, Encoding.UTF8, "text/plain");
        }
        else
        {
            CreateSignedHeaders(request, uri, secret, bytes);
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Headers.TryAddWithoutValidation(
                SyncProtocol.SchemaHeader,
                payload.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task NotifyDisabledAsync(DeviceEndpoint endpoint, string secret, CancellationToken ct)
    {
        // Core's manual sync has no "turned off" notice; the agreement removal is local.
        if (_mode == SyncProtocolMode.Core)
        {
            return;
        }

        var uri = HttpPairingClient.BuildUri(endpoint, SyncProtocol.DisablePath);
        using var request = CreateSigned(HttpMethod.Post, uri, secret, []);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage CreateSigned(HttpMethod method, string uri, string secret, byte[] body)
    {
        var request = new HttpRequestMessage(method, new Uri(uri));
        CreateSignedHeaders(request, uri, secret, body);
        return request;
    }

    private void CreateSignedHeaders(HttpRequestMessage request, string uri, string secret, byte[] body)
    {
        var parsed = new Uri(uri);
        var time = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var nonce = _signer.NewNonce();
        var signature = _signer.Sign(secret, request.Method.Method, parsed.PathAndQuery, time, nonce, body);

        _trace?.Write(TraceDirection.Request, parsed.PathAndQuery, body);

        request.Headers.Add(SyncProtocol.DeviceHeader, _myDeviceId);
        request.Headers.Add(SyncProtocol.TimeHeader, time.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add(SyncProtocol.NonceHeader, nonce);
        request.Headers.Add(SyncProtocol.SignatureHeader, signature);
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

        [JsonPropertyName("app")]
        public string App { get; set; } = string.Empty;

        [JsonPropertyName("payload")]
        public int Payload { get; set; }

        [JsonPropertyName("session")]
        public string Session { get; set; } = string.Empty;

        [JsonPropertyName("port")]
        public int Port { get; set; }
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
