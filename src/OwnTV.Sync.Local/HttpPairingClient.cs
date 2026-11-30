using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Core.Ports;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

/// <summary>PIN handshake against a peer's local sync endpoint.</summary>
public sealed class HttpPairingClient : IPairingClient
{
    private readonly HttpClient _http;
    private readonly int _myPort;
    private readonly SyncProtocolMode _mode;
    private string _remoteDeviceId = string.Empty;
    private string _remoteName = string.Empty;

    public HttpPairingClient(
        HttpClient? http = null,
        int myPort = SyncProtocol.DefaultPort,
        SyncProtocolMode mode = SyncProtocolMode.Core)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _myPort = myPort;
        _mode = mode;
    }

    public async Task<RemoteDeviceInfo> HelloAsync(DeviceEndpoint endpoint, string credential, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        if (_mode == SyncProtocolMode.Core)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(endpoint, SyncProtocol.CoreHelloPath));
            if (!string.IsNullOrEmpty(credential))
            {
                request.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, credential);
            }

            request.Headers.TryAddWithoutValidation(
                SyncProtocol.SchemaHeader,
                SyncProtocol.CorePayloadVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));

            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException("O dispositivo remoto não está em modo de emparelhamento.");
            }

            response.EnsureSuccessStatusCode();
            EnsureSchema(response);

            var core = await response.Content.ReadFromJsonAsync<CoreHelloDto>(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Resposta de hello vazia.");

            if (string.IsNullOrWhiteSpace(core.Device) || string.IsNullOrWhiteSpace(core.Session))
            {
                throw new InvalidOperationException("Resposta de hello inválida.");
            }

            _remoteDeviceId = core.Device;
            _remoteName = core.Name ?? "Dispositivo OwnTV";
            return new RemoteDeviceInfo(
                core.Name ?? "Dispositivo OwnTV",
                core.App ?? "?",
                core.Payload,
                core.Device,
                core.Session);
        }

        var uri = BuildUri(endpoint, SyncProtocol.HelloPath);
        if (!string.IsNullOrEmpty(credential))
        {
            uri = $"{uri}?credential={Uri.EscapeDataString(credential)}";
        }

        using var legacyResponse = await _http.GetAsync(uri, ct).ConfigureAwait(false);
        if (legacyResponse.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException("O dispositivo remoto não está em modo de emparelhamento.");
        }

        legacyResponse.EnsureSuccessStatusCode();

        var dto = await legacyResponse.Content.ReadFromJsonAsync<HelloDto>(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Resposta de hello vazia.");

        if (string.IsNullOrWhiteSpace(dto.DeviceId) || string.IsNullOrWhiteSpace(dto.SessionPassword))
        {
            throw new InvalidOperationException("Resposta de hello inválida.");
        }

        return new RemoteDeviceInfo(
            dto.Name ?? "Dispositivo OwnTV",
            dto.AppVersion ?? "?",
            dto.PayloadVersion,
            dto.DeviceId,
            dto.SessionPassword);
    }

    public async Task<PairingResult> PairAsync(
        DeviceEndpoint endpoint,
        string pin,
        string myDeviceId,
        string myName,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);

        if (_mode == SyncProtocolMode.Core)
        {
            var form = $"name={Uri.EscapeDataString(myName)}&id={Uri.EscapeDataString(myDeviceId)}";
            using var coreRequest = new HttpRequestMessage(HttpMethod.Post, BuildUri(endpoint, SyncProtocol.CorePairPath));
            coreRequest.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, pin);
            coreRequest.Headers.TryAddWithoutValidation(
                SyncProtocol.SchemaHeader,
                SyncProtocol.CorePayloadVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
            coreRequest.Content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded");

            using var coreResponse = await _http.SendAsync(coreRequest, ct).ConfigureAwait(false);
            if (coreResponse.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                throw new InvalidOperationException("PIN inválido ou expirado.");
            }

            coreResponse.EnsureSuccessStatusCode();
            var core = await coreResponse.Content.ReadFromJsonAsync<CorePairDto>(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Resposta de emparelhamento vazia.");
            if (string.IsNullOrWhiteSpace(core.Secret))
            {
                throw new InvalidOperationException("O dispositivo remoto não devolveu um segredo.");
            }

            return new PairingResult(
                core.Secret,
                string.IsNullOrWhiteSpace(_remoteDeviceId) ? endpoint.DeviceId : _remoteDeviceId,
                string.IsNullOrWhiteSpace(_remoteName) ? endpoint.DeviceId : _remoteName);
        }

        var request = new PairRequestDto
        {
            Pin = pin,
            DeviceId = myDeviceId,
            Name = myName,
            Port = _myPort
        };

        var body = JsonSerializer.SerializeToUtf8Bytes(
            request,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var uri = HttpPairingClient.BuildUri(endpoint, SyncProtocol.PairPath);
        using var response = await _http.PostAsync(uri, content, ct).ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException(
                $"PIN inválido ou expirado. {(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim()}");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Emparelhamento recusado ({(int)response.StatusCode}): " +
                (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim());
        }

        response.EnsureSuccessStatusCode();

        var dto = await response.Content.ReadFromJsonAsync<PairResponseDto>(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Resposta de emparelhamento vazia.");

        if (string.IsNullOrWhiteSpace(dto.Secret))
        {
            throw new InvalidOperationException("O dispositivo remoto não devolveu um segredo.");
        }

        return new PairingResult(dto.Secret, dto.DeviceId ?? endpoint.DeviceId, dto.Name ?? "Dispositivo OwnTV");
    }

    private static void EnsureSchema(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues(SyncProtocol.SchemaHeader, out var values))
        {
            return;
        }

        if (!int.TryParse(values.FirstOrDefault(), out var schema) || schema != SyncProtocol.CorePayloadVersion)
        {
            throw new InvalidOperationException($"Schema de backup incompatível: {values.FirstOrDefault()}.");
        }
    }

    public static string BuildUri(DeviceEndpoint endpoint, string path)
    {
        var host = endpoint.Address.Contains(':') && !endpoint.Address.StartsWith('[')
            ? $"[{endpoint.Address}]"
            : endpoint.Address;

        return $"http://{host}:{endpoint.Port}{path}";
    }

    private sealed class HelloDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("appVersion")]
        public string? AppVersion { get; set; }

        [JsonPropertyName("payloadVersion")]
        public int PayloadVersion { get; set; }

        [JsonPropertyName("deviceId")]
        public string? DeviceId { get; set; }

        [JsonPropertyName("sessionPassword")]
        public string? SessionPassword { get; set; }
    }

    private sealed class CoreHelloDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("app")]
        public string? App { get; set; }

        [JsonPropertyName("payload")]
        public int Payload { get; set; }

        [JsonPropertyName("device")]
        public string? Device { get; set; }

        [JsonPropertyName("session")]
        public string? Session { get; set; }
    }

    private sealed class CorePairDto
    {
        [JsonPropertyName("secret")]
        public string? Secret { get; set; }
    }

    private sealed class PairRequestDto
    {
        [JsonPropertyName("pin")]
        public string Pin { get; set; } = string.Empty;

        [JsonPropertyName("deviceId")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("port")]
        public int Port { get; set; }
    }

    private sealed class PairResponseDto
    {
        [JsonPropertyName("secret")]
        public string? Secret { get; set; }

        [JsonPropertyName("deviceId")]
        public string? DeviceId { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }
}
