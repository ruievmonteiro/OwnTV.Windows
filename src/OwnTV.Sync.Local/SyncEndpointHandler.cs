using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Core.Ports;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

public readonly record struct SyncHttpResponse(int StatusCode, string ContentType, byte[] Body)
{
    public static SyncHttpResponse Json<T>(T value) =>
        new(200, "application/json", JsonSerializer.SerializeToUtf8Bytes(value));

    public static SyncHttpResponse Empty(int statusCode = 204) =>
        new(statusCode, "text/plain", []);

    public static SyncHttpResponse Error(int statusCode, string message) =>
        new(statusCode, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message));
}

public sealed record SyncHttpRequest(
    string Method,
    string Path,
    string RawTarget,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body,
    string RemoteAddress);

/// <summary>
/// Server side of the Local Sync protocol. Pairing is open only while a PIN window is active;
/// every other route requires an HMAC signature from a paired device with a fresh nonce.
/// </summary>
public sealed class SyncEndpointHandler
{
    public const string AppVersion = "0.2.0";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly IDeviceIdentity _identity;
    private readonly ISyncStateStore _state;
    private readonly ISyncPayloadStore _payloads;
    private readonly IBackupPayloadCodec _codec;
    private readonly IRequestSigner _signer;
    private readonly PairingState _pairing;
    private readonly TimeProvider _time;

    public SyncEndpointHandler(
        IDeviceIdentity identity,
        ISyncStateStore state,
        ISyncPayloadStore payloads,
        IBackupPayloadCodec codec,
        IRequestSigner signer,
        PairingState pairing,
        TimeProvider? time = null)
    {
        _identity = identity;
        _state = state;
        _payloads = payloads;
        _codec = codec;
        _signer = signer;
        _pairing = pairing;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Set by the server once the listener is bound.</summary>
    public int Port { get; set; } = SyncProtocol.DefaultPort;

    public long GapMs { get; set; } = 60_000;

    public async Task<SyncHttpResponse> HandleAsync(SyncHttpRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.Method switch
        {
            "GET" when request.Path == SyncProtocol.HelloPath => Hello(),
            "POST" when request.Path == SyncProtocol.PairPath => await PairAsync(request, ct).ConfigureAwait(false),
            "POST" when request.Path == SyncProtocol.NegotiatePath => await NegotiateAsync(request, ct).ConfigureAwait(false),
            "GET" when request.Path == SyncProtocol.ExportPath => await ExportAsync(request, ct).ConfigureAwait(false),
            "POST" when request.Path == SyncProtocol.ImportPath => await ImportAsync(request, ct).ConfigureAwait(false),
            "POST" when request.Path == SyncProtocol.DisablePath => await DisableAsync(request, ct).ConfigureAwait(false),
            _ => SyncHttpResponse.Error(404, "not found")
        };
    }

    private SyncHttpResponse Hello()
    {
        if (!_pairing.IsActive)
        {
            return SyncHttpResponse.Error(403, "pairing window is closed");
        }

        return SyncHttpResponse.Json(new HelloResponse(
            _identity.Name,
            AppVersion,
            SyncProtocol.Version,
            _identity.DeviceId,
            _pairing.SessionSecret));
    }

    private async Task<SyncHttpResponse> PairAsync(SyncHttpRequest request, CancellationToken ct)
    {
        if (!_pairing.IsActive)
        {
            return SyncHttpResponse.Error(403, "pairing window is closed");
        }

        PairRequest? dto;
        try
        {
            dto = JsonSerializer.Deserialize<PairRequest>(request.Body, Json);
        }
        catch (JsonException)
        {
            return SyncHttpResponse.Error(400, "invalid body");
        }

        if (dto is null ||
            string.IsNullOrWhiteSpace(dto.DeviceId) ||
            string.IsNullOrWhiteSpace(dto.Name) ||
            dto.Port is < 1 or > 65_535 ||
            string.IsNullOrWhiteSpace(dto.Pin))
        {
            return SyncHttpResponse.Error(400, "invalid pairing request");
        }

        if (!_pairing.Validate(dto.Pin))
        {
            return SyncHttpResponse.Error(403, "invalid pin");
        }

        _pairing.Stop();

        var secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var address = NormalizeAddress(request.RemoteAddress);
        await _state.UpsertPairedAsync(
            new PairedDevice(
                dto.DeviceId,
                dto.Name,
                secret,
                address,
                dto.Port,
                _time.GetUtcNow()),
            ct).ConfigureAwait(false);

        return SyncHttpResponse.Json(new PairResponse(secret, _identity.DeviceId, _identity.Name));
    }

    private async Task<SyncHttpResponse> NegotiateAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var caller = await AuthenticateAsync(request, ct).ConfigureAwait(false);
        if (caller is null)
        {
            return Unauthorized();
        }

        return SyncHttpResponse.Json(new CapabilitiesResponse(
            SyncProtocol.Version,
            Enum.GetValues<BackupSection>().Select(section => section.ToString()).ToArray(),
            Port,
            GapMs));
    }

    private async Task<SyncHttpResponse> ExportAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var caller = await AuthenticateAsync(request, ct).ConfigureAwait(false);
        if (caller is null)
        {
            return Unauthorized();
        }

        var payload = await _payloads.ExportAsync(ct).ConfigureAwait(false);
        await using var buffer = new MemoryStream();
        await _codec.WriteAsync(payload, buffer, password: null, ct).ConfigureAwait(false);
        return new SyncHttpResponse(200, "application/octet-stream", buffer.ToArray());
    }

    private async Task<SyncHttpResponse> ImportAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var caller = await AuthenticateAsync(request, ct).ConfigureAwait(false);
        if (caller is null)
        {
            return Unauthorized();
        }

        BackupPayload payload;
        try
        {
            await using var body = new MemoryStream(request.Body, writable: false);
            payload = await _codec.ReadAsync(body, password: null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return SyncHttpResponse.Error(400, "invalid payload");
        }

        await _payloads.ApplyAsync(payload, ct).ConfigureAwait(false);
        return SyncHttpResponse.Empty();
    }

    private async Task<SyncHttpResponse> DisableAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var caller = await AuthenticateAsync(request, ct).ConfigureAwait(false);
        if (caller is null)
        {
            return Unauthorized();
        }

        await _state.RemoveAgreementAsync(caller.DeviceId, ct).ConfigureAwait(false);
        return SyncHttpResponse.Empty();
    }

    private async Task<PairedDevice?> AuthenticateAsync(SyncHttpRequest request, CancellationToken ct)
    {
        if (!request.Headers.TryGetValue(SyncProtocol.DeviceHeader, out var deviceId) ||
            !request.Headers.TryGetValue(SyncProtocol.TimeHeader, out var timeText) ||
            !request.Headers.TryGetValue(SyncProtocol.NonceHeader, out var nonce) ||
            !request.Headers.TryGetValue(SyncProtocol.SignatureHeader, out var signature) ||
            string.IsNullOrWhiteSpace(deviceId) ||
            string.IsNullOrWhiteSpace(nonce) ||
            string.IsNullOrWhiteSpace(signature) ||
            !long.TryParse(timeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var time))
        {
            return null;
        }

        var device = await _state.GetPairedAsync(deviceId, ct).ConfigureAwait(false);
        if (device is null)
        {
            return null;
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (!_signer.IsWithinWindow(time, now))
        {
            return null;
        }

        var expected = _signer.Sign(device.Secret, request.Method, request.RawTarget, time, nonce, request.Body);
        if (!HmacRequestSigner.FixedTimeEquals(expected, signature))
        {
            return null;
        }

        // Only burn the nonce after the signature checks out, so an unsigned probe cannot
        // invalidate a legitimate request.
        return await _state.TryRememberNonceAsync(nonce, now, ct).ConfigureAwait(false)
            ? device
            : null;
    }

    private static SyncHttpResponse Unauthorized() => SyncHttpResponse.Error(401, "unauthorized");

    private static string NormalizeAddress(string remoteAddress)
    {
        var address = remoteAddress.Split('%')[0];
        if (IPAddress.TryParse(address, out var parsed) && parsed.IsIPv4MappedToIPv6)
        {
            return parsed.MapToIPv4().ToString();
        }

        return address;
    }

    private sealed record HelloResponse(
        string Name,
        string AppVersion,
        int PayloadVersion,
        string DeviceId,
        string SessionPassword);

    private sealed class PairRequest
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

    private sealed record PairResponse(
        [property: JsonPropertyName("secret")] string Secret,
        [property: JsonPropertyName("deviceId")] string DeviceId,
        [property: JsonPropertyName("name")] string Name);

    private sealed record CapabilitiesResponse(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("sections")] string[] Sections,
        [property: JsonPropertyName("autoSyncPort")] int AutoSyncPort,
        [property: JsonPropertyName("gapMs")] long GapMs);
}
