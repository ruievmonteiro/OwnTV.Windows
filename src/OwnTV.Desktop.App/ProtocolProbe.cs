using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OwnTV.Backup.Own;
using OwnTV.Core.Ports;
using OwnTV.Sync.Local;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Desktop.App;

/// <summary>
/// Read-only protocol rehearsal against an already paired OwnTV_Core peer. Only GET routes are
/// used (/sync/hello and /backup.own); nothing is paired, agreed, imported or written on the peer.
/// Captures are sanitised before they reach disk: credentials and session keys are replaced by
/// one-way hashes and the backup is stored as a short encrypted prefix, never as a full container.
/// </summary>
public static class ProtocolProbe
{
    private const string FixtureVersion = "core-1.0.72";
    private const int PrefixBytes = 256;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static int Run(AppServices services, string[] args)
    {
        var lines = new List<string>();
        if (services.Preferences.Protocol != SyncProtocolMode.Core)
        {
            lines.Add("protocol_probe_failed=legacy mode; switch sync.protocol to Core first");
            WriteSummary(args, lines);
            return 1;
        }

        var selector = args.Length > 1 && !string.IsNullOrWhiteSpace(args[1]) ? args[1] : "all";
        var root = args.Length > 2 && !string.IsNullOrWhiteSpace(args[2])
            ? args[2]
            : Path.Combine(AppPaths.DataRoot, "fixtures", FixtureVersion);
        Directory.CreateDirectory(root);

        var devices = services.SyncState.ListPairedAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (!string.Equals(selector, "all", StringComparison.OrdinalIgnoreCase))
        {
            devices = devices.Where(device => string.Equals(device.DeviceId, selector, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        if (devices.Count == 0)
        {
            lines.Add($"protocol_probe_failed=no paired device for selector={selector}");
            WriteSummary(args, lines);
            return 1;
        }

        var failed = false;
        foreach (var device in devices)
        {
            try
            {
                var fixture = ProbeAsync(services, device, CancellationToken.None).GetAwaiter().GetResult();
                var directory = Path.Combine(root, Sanitize(device.DeviceId));
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "probe.json");
                File.WriteAllText(
                    path,
                    fixture.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                    new UTF8Encoding(false));

                var hello = fixture["hello"]!.AsObject();
                var backup = fixture["backup"]!.AsObject();
                var header = backup["header"]!.AsObject();
                lines.Add($"device={device.Name} id={device.DeviceId} endpoint={fixture["device"]!["probedPort"]}");
                lines.Add($"hello_status={hello["status"]} payload={hello["sanitizedBody"]!["payload"]} app={hello["sanitizedBody"]!["app"]} session={hello["sanitizedBody"]!["session"]}");
                lines.Add($"backup_status={backup["status"]} format={backup["format"]} scheme={header["scheme"]} kdf={header["kdf"]} iterations={header["iterations"]} length={backup["length"]} sha256={backup["sha256"]}");
                lines.Add($"signature={fixture["signature"]!["canonical"]} lowerHex64={fixture["signature"]!["isLowerHex64"]}");
                lines.Add($"fixture={path}");
            }
            catch (Exception ex)
            {
                failed = true;
                lines.Add($"probe_failed={device.Name} id={device.DeviceId} error={ex.Message}");
            }
        }

        WriteSummary(args, lines);
        return failed ? 1 : 0;
    }

    private static async Task<JsonObject> ProbeAsync(AppServices services, PairedDevice device, CancellationToken ct)
    {
        var port = device.Port is SyncProtocol.DefaultPort or SyncProtocol.CoreAutoSyncPort
            ? SyncProtocol.CoreManualPort
            : device.Port;
        var endpoint = new DeviceEndpoint(device.Address, port, device.DeviceId);
        var schema = SyncProtocol.CorePayloadVersion.ToString(CultureInfo.InvariantCulture);

        using var helloRequest = new HttpRequestMessage(HttpMethod.Get, HttpPairingClient.BuildUri(endpoint, SyncProtocol.CoreHelloPath));
        helloRequest.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, device.Secret);
        helloRequest.Headers.TryAddWithoutValidation(SyncProtocol.SchemaHeader, schema);
        using var helloResponse = await Http.SendAsync(helloRequest, ct).ConfigureAwait(false);
        var helloStatus = (int)helloResponse.StatusCode;
        var helloHeaders = ReadHeaders(helloResponse);
        var helloText = await helloResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        helloResponse.EnsureSuccessStatusCode();

        var body = JsonNode.Parse(helloText) as JsonObject
            ?? throw new InvalidDataException("Empty /sync/hello response.");
        var session = body["session"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(session))
        {
            throw new InvalidDataException("/sync/hello did not return a session key.");
        }

        var sessionHash = Hash(session);
        var sanitized = new JsonObject();
        foreach (var property in body)
        {
            sanitized[property.Key] = property.Value?.DeepClone();
        }

        sanitized["session"] = sessionHash;
        var requestHeaders = new JsonObject
        {
            [SyncProtocol.CredentialHeader.ToLowerInvariant()] = "<redacted>",
            [SyncProtocol.SchemaHeader.ToLowerInvariant()] = schema
        };

        using var backupRequest = new HttpRequestMessage(
            HttpMethod.Get,
            HttpPairingClient.BuildUri(endpoint, SyncProtocol.CoreBackupDownloadPath));
        backupRequest.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, device.Secret);
        using var backupResponse = await Http.SendAsync(backupRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var backupStatus = (int)backupResponse.StatusCode;
        var backupHeaders = ReadHeaders(backupResponse);
        backupResponse.EnsureSuccessStatusCode();
        var bytes = await backupResponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var prefix = bytes.AsSpan(0, Math.Min(PrefixBytes, bytes.Length)).ToArray();

        var signer = new HmacRequestSigner();
        const long sampleTime = 1_700_000_000_000;
        const string sampleNonce = "00000000000000000000000000000001";
        var canonical = string.Join(
            '|',
            "GET",
            SyncProtocol.CoreAutoHelloPath,
            sampleTime.ToString(CultureInfo.InvariantCulture),
            sampleNonce,
            Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty)));
        var signature = signer.SignCore(
            device.Secret,
            "GET",
            SyncProtocol.CoreAutoHelloPath,
            sampleTime,
            sampleNonce,
            []);
        var lowerHex64 = signature.Length == 64 &&
            signature.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

        var agreement = await services.SyncState.GetAgreementAsync(device.DeviceId, ct).ConfigureAwait(false);
        var sections = agreement?.Sections.OrderBy(section => section, StringComparer.Ordinal).ToArray() ?? [];

        return new JsonObject
        {
            ["fixtureVersion"] = FixtureVersion,
            ["capturedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["device"] = new JsonObject
            {
                ["id"] = device.DeviceId,
                ["name"] = device.Name,
                ["address"] = device.Address,
                ["storedPort"] = device.Port,
                ["probedPort"] = port
            },
            ["routes"] = new JsonObject
            {
                ["hello"] = SyncProtocol.CoreHelloPath,
                ["backup"] = SyncProtocol.CoreBackupDownloadPath,
                ["signaturePath"] = SyncProtocol.CoreAutoHelloPath
            },
            ["hello"] = new JsonObject
            {
                ["status"] = helloStatus,
                ["requestHeaders"] = requestHeaders,
                ["responseHeaders"] = helloHeaders,
                ["sanitizedBody"] = sanitized
            },
            ["backup"] = new JsonObject
            {
                ["status"] = backupStatus,
                ["responseHeaders"] = backupHeaders,
                ["format"] = new OwnBackupPayloadCodec().Probe(bytes).ToString(),
                ["header"] = ReadContainerHeader(bytes),
                ["length"] = bytes.Length,
                ["sha256"] = Hash(bytes),
                ["prefixBase64"] = Convert.ToBase64String(prefix)
            },
            ["signature"] = new JsonObject
            {
                ["canonical"] = canonical,
                ["algorithm"] = "HMAC-SHA256",
                ["isLowerHex64"] = lowerHex64
            },
            ["agreementSections"] = new JsonArray(sections.Select(section => (JsonNode?)JsonValue.Create(section)).ToArray())
        };
    }

    private static JsonObject ReadHeaders(HttpResponseMessage response)
    {
        var headers = new JsonObject();
        foreach (var header in response.Headers.Concat(response.Content.Headers).OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            headers[header.Key.ToLowerInvariant()] = string.Join(";", header.Value);
        }

        return headers;
    }

    private static JsonObject? ReadContainerHeader(byte[] bytes)
    {
        if (bytes.Length < 12)
        {
            return null;
        }

        var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8, 4));
        if (length is <= 0 or > 8192 || 12L + length > bytes.Length)
        {
            return null;
        }

        var root = JsonNode.Parse(Encoding.UTF8.GetString(bytes, 12, length)) as JsonObject;
        if (root is null)
        {
            return null;
        }

        var saltLength = 0;
        if (root["salt"] is JsonValue salt && salt.TryGetValue<string>(out var encoded))
        {
            saltLength = Convert.FromBase64String(encoded).Length;
        }

        return new JsonObject
        {
            ["scheme"] = root["scheme"]?.GetValue<string>() ?? string.Empty,
            ["kdf"] = root["kdf"]?.GetValue<string>() ?? string.Empty,
            ["iterations"] = root["iterations"]?.GetValue<int>() ?? 0,
            ["saltBytes"] = saltLength
        };
    }

    private static string Hash(string value) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Hash(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray());
    }

    private static void WriteSummary(string[] args, IReadOnlyList<string> lines)
    {
        var root = args.Length > 2 && !string.IsNullOrWhiteSpace(args[2])
            ? args[2]
            : Path.Combine(AppPaths.DataRoot, "fixtures", FixtureVersion);
        Directory.CreateDirectory(root);
        File.WriteAllLines(Path.Combine(root, "probe-summary.txt"), lines, new UTF8Encoding(false));
        foreach (var line in lines)
        {
            Console.WriteLine(line);
        }
    }
}
