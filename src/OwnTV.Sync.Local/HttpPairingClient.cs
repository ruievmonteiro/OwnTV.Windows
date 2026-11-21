using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

/// <summary>PIN handshake against a peer's local sync endpoint.</summary>
public sealed class HttpPairingClient : IPairingClient
{
    private readonly HttpClient _http;
    private readonly int _myPort;

    public HttpPairingClient(HttpClient? http = null, int myPort = SyncProtocol.DefaultPort)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _myPort = myPort;
    }

    public async Task<RemoteDeviceInfo> HelloAsync(DeviceEndpoint endpoint, string credential, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        var uri = BuildUri(endpoint, SyncProtocol.HelloPath);
        if (!string.IsNullOrEmpty(credential))
        {
            uri = $"{uri}?credential={Uri.EscapeDataString(credential)}";
        }

        using var response = await _http.GetAsync(uri, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException("O dispositivo remoto não está em modo de emparelhamento.");
        }

        response.EnsureSuccessStatusCode();

        var dto = await response.Content.ReadFromJsonAsync<HelloDto>(ct).ConfigureAwait(false)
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
