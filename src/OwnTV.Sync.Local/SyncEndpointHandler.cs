using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Core.Ports;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

public readonly record struct SyncHttpResponse(int StatusCode, string ContentType, byte[] Body, string? Schema = null)
{
    public static SyncHttpResponse Json<T>(T value) =>
        new(200, "application/json", JsonSerializer.SerializeToUtf8Bytes(value));

    public static SyncHttpResponse JsonCore<T>(T value) =>
        new(200, "application/json", JsonSerializer.SerializeToUtf8Bytes(value), SyncProtocol.CorePayloadVersion.ToString(CultureInfo.InvariantCulture));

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

    /// <summary>Wire contract advertised in responses; the handler serves both route sets.</summary>
    public SyncProtocolMode Mode { get; set; } = SyncProtocolMode.Core;

    public long GapMs { get; set; } = SyncPreferences.CoreDefaultGapMs;

    /// <summary>Sections this device is willing to sync; set from the saved preferences.</summary>
    public IReadOnlySet<BackupSection> Sections { get; set; } = Enum.GetValues<BackupSection>().ToHashSet();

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

            // OwnTV_Core routes. Served alongside the legacy ones so one Windows build can
            // interoperate with both generations during the transition.
            "GET" when request.Path == SyncProtocol.CoreHelloPath => await CoreHelloAsync(request, ct).ConfigureAwait(false),
            "POST" when request.Path == SyncProtocol.CorePairPath => await CorePairAsync(request, ct).ConfigureAwait(false),
            "GET" when request.Path == SyncProtocol.CoreBackupDownloadPath => await CoreManualExportAsync(request, ct).ConfigureAwait(false),
            "POST" when request.Path == SyncProtocol.CoreBackupUploadPath => await CoreManualImportAsync(request, ct).ConfigureAwait(false),
            "POST" when request.Path == SyncProtocol.CoreAutoSyncAskPath => await CoreAutoSyncAskAsync(request, ct).ConfigureAwait(false),
            "GET" when request.Path == SyncProtocol.CoreAutoHelloPath => await CoreAutoHelloAsync(request, ct).ConfigureAwait(false),
            "GET" when request.Path == SyncProtocol.CoreAutoExportPath => await CoreExportAsync(request, ct).ConfigureAwait(false),
            "POST" when request.Path == SyncProtocol.CoreAutoImportPath => await CoreImportAsync(request, ct).ConfigureAwait(false),
            "POST" when request.Path == SyncProtocol.CoreAutoNoticePath => await CoreNoticeAsync(request, ct).ConfigureAwait(false),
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

    private async Task<SyncHttpResponse> CoreHelloAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var credential = CredentialOf(request);
        if (string.IsNullOrWhiteSpace(credential) || !await KnownCredentialAsync(credential, ct).ConfigureAwait(false))
        {
            return SyncHttpResponse.Error(401, "unauthorized");
        }

        return SyncHttpResponse.JsonCore(new CoreHelloResponse(
            _identity.Name,
            AppVersion,
            SyncProtocol.CorePayloadVersion,
            _identity.DeviceId,
            _pairing.HostingSecret));
    }

    private async Task<SyncHttpResponse> CorePairAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var pin = CredentialOf(request);
        if (!_pairing.IsActive || string.IsNullOrWhiteSpace(pin) || !_pairing.Validate(pin))
        {
            return SyncHttpResponse.Error(401, "invalid pin");
        }

        var fields = ParseForm(request.Body);
        var name = fields.GetValueOrDefault("name") ?? string.Empty;
        var deviceId = fields.GetValueOrDefault("id") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(name))
        {
            return SyncHttpResponse.Error(400, "invalid pairing request");
        }

        _pairing.Stop();

        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        // Core pairs on the companion port. The auto listener has a different port and is only
        // advertised after an agreement; a paired device recorded with 8090 cannot reach /backup.own.
        var port = int.TryParse(fields.GetValueOrDefault("port"), out var parsed) && parsed is > 0 and <= 65_535
            ? parsed
            : SyncProtocol.CoreManualPort;
        await _state.UpsertPairedAsync(
            new PairedDevice(deviceId, name, secret, NormalizeAddress(request.RemoteAddress), port, _time.GetUtcNow()),
            ct).ConfigureAwait(false);

        // No agreement here: Core only records one after /sync/auto-sync, when the person on this
        // device has accepted. Pairing alone must not open the signed 8090 listener.
        return SyncHttpResponse.JsonCore(new CorePairResponse(secret));
    }

    private async Task<SyncHttpResponse> CoreManualExportAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var credential = CredentialOf(request);
        if (string.IsNullOrWhiteSpace(credential) || !await KnownCredentialAsync(credential, ct).ConfigureAwait(false))
        {
            return SyncHttpResponse.Error(401, "unauthorized");
        }

        var payload = await _payloads.ExportAsync(ct).ConfigureAwait(false);
        await using var buffer = new MemoryStream();
        // The key handed out by /sync/hello must open what /backup.own serves.
        await _codec.WriteAsync(payload, buffer, _pairing.HostingSecret, ct).ConfigureAwait(false);
        return new SyncHttpResponse(200, "application/octet-stream", buffer.ToArray());
    }

    private async Task<SyncHttpResponse> CoreManualImportAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var credential = CredentialOf(request);
        if (string.IsNullOrWhiteSpace(credential) || !await KnownCredentialAsync(credential, ct).ConfigureAwait(false))
        {
            return SyncHttpResponse.Error(401, "unauthorized");
        }

        try
        {
            var bytes = DecodeDataUrl(request.Body);
            await using var body = new MemoryStream(bytes, writable: false);
            // Core seals a pushed container with the pairing secret, which is also the credential.
            var payload = await _codec.ReadAsync(body, credential, ct).ConfigureAwait(false);
            await _payloads.ApplyAsync(payload, ct).ConfigureAwait(false);
            return SyncHttpResponse.JsonCore(new { items = payload.Sections.Values.Sum(section => section.Facts.Count) });
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
        {
            return SyncHttpResponse.Error(400, "invalid payload");
        }
    }

    /// <summary>
    /// Core's consent step: a paired device asks for automatic sync on the companion port. Until the
    /// Windows shell has a consent sheet, an already paired caller is granted; the agreement still
    /// gates every signed request on 8090.
    /// </summary>
    private async Task<SyncHttpResponse> CoreAutoSyncAskAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var credential = CredentialOf(request);
        var device = await PairedByCredentialAsync(credential, ct).ConfigureAwait(false);
        if (device is null)
        {
            return SyncHttpResponse.Error(401, "unauthorized");
        }

        CoreAutoSyncAskRequest? ask;
        try
        {
            ask = JsonSerializer.Deserialize<CoreAutoSyncAskRequest>(request.Body, Json);
        }
        catch (JsonException)
        {
            return SyncHttpResponse.Error(400, "invalid body");
        }

        var sections = (ask?.Sections ?? [])
            .Select(name => SyncProtocol.TryParseSection(name, out var parsed) ? parsed : (BackupSection?)null)
            .Where(section => section is not null)
            .Select(section => section!.Value)
            .ToHashSet();
        if (sections.Count == 0)
        {
            sections = Sections.Count > 0 ? Sections.ToHashSet() : SyncPreferences.CoreDefaultSections.ToHashSet();
        }

        await _state.UpsertAgreementAsync(
            new AutoSyncAgreement(
                device.DeviceId,
                sections.Select(SyncProtocol.ToCoreSectionName).ToHashSet(StringComparer.Ordinal),
                0,
                ask?.Profile ?? string.Empty,
                GapMs,
                0,
                0,
                0),
            ct).ConfigureAwait(false);

        return SyncHttpResponse.JsonCore(new CoreAutoSyncAskResponse(
            true,
            Sections.Select(SyncProtocol.ToCoreSectionName).ToArray(),
            SyncProtocol.CoreAutoSyncPort,
            _identity.Name));
    }

    private async Task<SyncHttpResponse> CoreAutoHelloAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var caller = await AuthenticateCoreAsync(request, ct).ConfigureAwait(false);
        if (caller is null)
        {
            return SyncHttpResponse.Error(401, "unauthorized");
        }

        var agreement = await _state.GetAgreementAsync(caller.DeviceId, ct).ConfigureAwait(false);
        if (agreement is null || agreement.Sections.Count == 0)
        {
            return SyncHttpResponse.Error(403, "no-agreement");
        }

        return SyncHttpResponse.JsonCore(new CoreAutoHelloResponse(
            caller.DeviceId,
            caller.Name,
            agreement.Sections.ToArray(),
            SyncProtocol.CoreAutoSyncPort));
    }

    private async Task<SyncHttpResponse> CoreExportAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var caller = await AuthenticateCoreAsync(request, ct).ConfigureAwait(false);
        if (caller is null)
        {
            return SyncHttpResponse.Error(401, "unauthorized");
        }

        var agreement = await _state.GetAgreementAsync(caller.DeviceId, ct).ConfigureAwait(false);
        if (agreement is null)
        {
            return SyncHttpResponse.Error(403, "no-agreement");
        }

        var payload = LimitSections(await _payloads.ExportAsync(ct).ConfigureAwait(false), agreement.Sections);
        await using var buffer = new MemoryStream();
        await _codec.WriteAsync(payload, buffer, caller.Secret, ct).ConfigureAwait(false);
        return new SyncHttpResponse(200, "application/octet-stream", buffer.ToArray());
    }

    private async Task<SyncHttpResponse> CoreImportAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var caller = await AuthenticateCoreAsync(request, ct).ConfigureAwait(false);
        if (caller is null)
        {
            return SyncHttpResponse.Error(401, "unauthorized");
        }

        var agreement = await _state.GetAgreementAsync(caller.DeviceId, ct).ConfigureAwait(false);
        if (agreement is null)
        {
            return SyncHttpResponse.Error(403, "no-agreement");
        }

        try
        {
            await using var body = new MemoryStream(request.Body, writable: false);
            var payload = await _codec.ReadAsync(body, caller.Secret, ct).ConfigureAwait(false);
            await _payloads.ApplyAsync(LimitSections(payload, agreement.Sections), ct).ConfigureAwait(false);
            return SyncHttpResponse.JsonCore(new { items = payload.Sections.Values.Sum(section => section.Facts.Count) });
        }
        catch (InvalidDataException)
        {
            return SyncHttpResponse.Error(400, "invalid payload");
        }
    }

    private async Task<SyncHttpResponse> CoreNoticeAsync(SyncHttpRequest request, CancellationToken ct)
    {
        var caller = await AuthenticateCoreAsync(request, ct).ConfigureAwait(false);
        if (caller is null)
        {
            return SyncHttpResponse.Error(401, "unauthorized");
        }

        await _state.RemoveAgreementAsync(caller.DeviceId, ct).ConfigureAwait(false);
        return SyncHttpResponse.Empty();
    }

    private async Task<PairedDevice?> AuthenticateCoreAsync(SyncHttpRequest request, CancellationToken ct)
    {
        if (!request.Headers.TryGetValue(SyncProtocol.CoreDeviceHeader, out var deviceId) ||
            !request.Headers.TryGetValue(SyncProtocol.CoreTimeHeader, out var timeText) ||
            !request.Headers.TryGetValue(SyncProtocol.CoreNonceHeader, out var nonce) ||
            !request.Headers.TryGetValue(SyncProtocol.CoreSignatureHeader, out var signature) ||
            string.IsNullOrWhiteSpace(deviceId) ||
            string.IsNullOrWhiteSpace(nonce) ||
            string.IsNullOrWhiteSpace(signature) ||
            !long.TryParse(timeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var time))
        {
            return null;
        }

        var device = await _state.GetPairedAsync(deviceId, ct).ConfigureAwait(false);
        if (device is null || !_signer.IsWithinWindow(time, _time.GetUtcNow().ToUnixTimeMilliseconds()))
        {
            return null;
        }

        var expected = _signer.SignCore(device.Secret, request.Method, request.Path, time, nonce, request.Body);
        if (!HmacRequestSigner.FixedTimeEquals(expected, signature))
        {
            return null;
        }

        return await _state.TryRememberNonceAsync(nonce, _time.GetUtcNow().ToUnixTimeMilliseconds(), ct).ConfigureAwait(false)
            ? device
            : null;
    }

    private async Task<bool> KnownCredentialAsync(string credential, CancellationToken ct) =>
        _pairing.Validate(credential) ||
        (await PairedByCredentialAsync(credential, ct).ConfigureAwait(false)) is not null;

    private async Task<PairedDevice?> PairedByCredentialAsync(string credential, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credential))
        {
            return null;
        }

        var paired = await _state.ListPairedAsync(ct).ConfigureAwait(false);
        return paired.FirstOrDefault(device => HmacRequestSigner.FixedTimeEquals(device.Secret, credential));
    }

    private static BackupPayload LimitSections(BackupPayload payload, IEnumerable<string> names)
    {
        var allowed = names
            .Select(name => SyncProtocol.TryParseSection(name, out var parsed) ? parsed : (BackupSection?)null)
            .Where(section => section is not null)
            .Select(section => section!.Value)
            .ToHashSet();

        var sections = payload.Sections
            .Where(section => allowed.Contains(section.Key))
            .ToDictionary(section => section.Key, section => section.Value);
        return new BackupPayload(payload.SchemaVersion, sections, payload.Assets);
    }

    private static string CredentialOf(SyncHttpRequest request)
    {
        if (request.Headers.TryGetValue(SyncProtocol.CredentialHeader, out var header) && !string.IsNullOrWhiteSpace(header))
        {
            return header;
        }

        var query = request.RawTarget.Contains('?')
            ? request.RawTarget[(request.RawTarget.IndexOf('?') + 1)..]
            : string.Empty;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2 && parts[0] == "pin")
            {
                return Uri.UnescapeDataString(parts[1]);
            }
        }

        return string.Empty;
    }

    private static Dictionary<string, string> ParseForm(byte[] body)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in Encoding.UTF8.GetString(body).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2)
            {
                result[Uri.UnescapeDataString(parts[0])] = Uri.UnescapeDataString(parts[1]);
            }
        }

        return result;
    }

    private static byte[] DecodeDataUrl(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body).Trim();
        var comma = text.IndexOf(',');
        if (!text.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || comma < 0)
        {
            return body;
        }

        var payload = text[(comma + 1)..];
        return text[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            ? Convert.FromBase64String(payload)
            : Encoding.UTF8.GetBytes(payload);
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

    private sealed record CoreHelloResponse(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("app")] string App,
        [property: JsonPropertyName("payload")] int Payload,
        [property: JsonPropertyName("device")] string Device,
        [property: JsonPropertyName("session")] string Session);

    private sealed record CorePairResponse(
        [property: JsonPropertyName("secret")] string Secret);

    private sealed record CoreAutoHelloResponse(
        [property: JsonPropertyName("device")] string Device,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("sections")] string[] Sections,
        [property: JsonPropertyName("port")] int Port);

    private sealed class CoreAutoSyncAskRequest
    {
        [JsonPropertyName("sections")]
        public string[] Sections { get; set; } = [];

        [JsonPropertyName("profile")]
        public string? Profile { get; set; }
    }

    private sealed record CoreAutoSyncAskResponse(
        [property: JsonPropertyName("accepted")] bool Accepted,
        [property: JsonPropertyName("sections")] string[] Sections,
        [property: JsonPropertyName("autoPort")] int AutoPort,
        [property: JsonPropertyName("profile")] string Profile);

    private sealed record CapabilitiesResponse(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("sections")] string[] Sections,
        [property: JsonPropertyName("autoSyncPort")] int AutoSyncPort,
        [property: JsonPropertyName("gapMs")] long GapMs);
}
