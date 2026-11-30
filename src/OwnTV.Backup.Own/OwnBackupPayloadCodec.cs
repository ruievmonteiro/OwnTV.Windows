using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Core.Ports;

namespace OwnTV.Backup.Own;

/// <summary>
/// .own container port. Writes the canonical OwnTV_Core layout; reads Core containers, the
/// earlier Windows "OWNTVENC1" boxes and legacy bare JSON.
///
/// Core (encrypted):
///   "OWNTVBK1" | int32 BE header length | UTF-8 JSON header (scheme/kdf/iterations/salt) |
///   iv(12) || AES-256-GCM(ZIP, tag 16), PBKDF2-SHA256 210k, no AAD
/// Core (plain): an ordinary ZIP with backup.json at its root.
///
/// Windows legacy (read-only): "OWNTVBK1" | int32 LE body length | UTF-8 JSON, and
///   "OWNTVENC1" | version | iterations | salt | nonce | length | AES-256-GCM(JSON).
/// </summary>
public sealed class OwnBackupPayloadCodec : IBackupPayloadCodec
{
    private const int KeySizeBytes = 32;
    private const int SaltSizeBytes = 16;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int DefaultIterations = 100_000;
    private const int CoreIterations = 210_000;
    private const int MinIterations = 10_000;
    private const int MaxIterations = 2_000_000;
    private const int CoreMaxHeaderBytes = 8 * 1024;
    private const int ContainerVersion = 1;
    private const string CoreContainerScheme = "container-aes-gcm";
    private const string CoreKdf = "PBKDF2WithHmacSHA256";

    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly int EncryptedHeaderLength =
        FormatConstants.EncryptedMagic.Length + 4 + 4 + SaltSizeBytes + NonceSizeBytes + 4;

    public BackupFormat Probe(ReadOnlySpan<byte> head)
    {
        if (StartsWith(head, FormatConstants.Magic))
        {
            // Both formats share the magic and put JSON at offset 12. Core's header starts with
            // {"scheme":...; the Windows body with {"schemaVersion":... . Byte 19 ('e' vs 'a')
            // separates them. Short heads fall back to the Windows reading for compatibility.
            if (head.Length >= 20 && head[19] == (byte)'e')
            {
                return BackupFormat.EncryptedContainer;
            }

            return BackupFormat.PlainContainer;
        }

        if (StartsWith(head, FormatConstants.EncryptedMagic))
        {
            return BackupFormat.EncryptedContainer;
        }

        if (head.Length >= ZipMagic.Length && head[..ZipMagic.Length].SequenceEqual(ZipMagic))
        {
            return BackupFormat.ZipContainer;
        }

        foreach (var value in head)
        {
            if (value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            return value is (byte)'{' or (byte)'[' ? BackupFormat.LegacyJson : BackupFormat.Unknown;
        }

        return BackupFormat.Unknown;
    }

    public async Task<BackupPayload> ReadAsync(Stream source, string? password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);

        // 20 bytes are enough to tell Core's {"scheme":... header from the Windows body's
        // {"schemaVersion":... . Every reader below consumes the bytes it needs from this buffer.
        var probeLength = Math.Max(20, FormatConstants.EncryptedMagic.Length);
        var head = new byte[probeLength];
        var headRead = 0;
        while (headRead < probeLength)
        {
            var read = await source.ReadAsync(head.AsMemory(headRead), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            headRead += read;
        }

        var format = Probe(head.AsSpan(0, headRead));

        return format switch
        {
            BackupFormat.PlainContainer => await ReadPlainAsync(source, head, headRead, ct).ConfigureAwait(false),
            BackupFormat.EncryptedContainer => headRead >= 20 && head[19] == (byte)'e'
                ? await ReadCoreEncryptedAsync(source, head, headRead, password, ct).ConfigureAwait(false)
                : await ReadEncryptedAsync(source, head, headRead, password, ct).ConfigureAwait(false),
            BackupFormat.ZipContainer => await ReadZipAsync(source, head, headRead, ct).ConfigureAwait(false),
            BackupFormat.LegacyJson => await ReadLegacyAsync(source, head, headRead, ct).ConfigureAwait(false),
            _ => throw new InvalidDataException("Not an OwnTV .own container.")
        };
    }

    public async Task WriteAsync(BackupPayload payload, Stream destination, string? password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(destination);

        var coreShape = IsCorePayload(payload);
        var body = coreShape
            ? CoreBackupJson.ToJson(payload)
            : WriteFactEnvelope(payload);
        if (body.Length is <= 0 or > FormatConstants.MaxBodyBytes)
        {
            throw new InvalidDataException($"Invalid payload length: {body.Length}.");
        }

        using var zipStream = new MemoryStream();
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var entry = archive.CreateEntry(FormatConstants.BackupEntry, CompressionLevel.Fastest).Open())
            {
                await entry.WriteAsync(body, ct).ConfigureAwait(false);
            }

            foreach (var (name, bytes) in payload.Assets)
            {
                AssetPaths.Validate(name);
                using var entry = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                await entry.WriteAsync(bytes, ct).ConfigureAwait(false);
            }
        }

        var zip = zipStream.ToArray();
        if (string.IsNullOrWhiteSpace(password))
        {
            await destination.WriteAsync(zip, ct).ConfigureAwait(false);
        }
        else
        {
            var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
            var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
            var header = Encoding.UTF8.GetBytes(
                $"{{\"scheme\":\"{CoreContainerScheme}\",\"kdf\":\"{CoreKdf}\"," +
                $"\"iterations\":{CoreIterations},\"salt\":\"{Convert.ToBase64String(salt)}\"}}");
            var headerLength = new byte[FormatConstants.HeaderLengthSize];
            BinaryPrimitives.WriteInt32BigEndian(headerLength, header.Length);

            var key = Rfc2898DeriveBytes.Pbkdf2(
                password, salt, CoreIterations, HashAlgorithmName.SHA256, KeySizeBytes);
            var cipher = new byte[zip.Length + TagSizeBytes];
            using (var aes = new AesGcm(key, TagSizeBytes))
            {
                aes.Encrypt(nonce, zip, cipher.AsSpan(0, zip.Length), cipher.AsSpan(zip.Length));
            }

            await destination.WriteAsync(Encoding.ASCII.GetBytes(FormatConstants.Magic), ct).ConfigureAwait(false);
            await destination.WriteAsync(headerLength, ct).ConfigureAwait(false);
            await destination.WriteAsync(header, ct).ConfigureAwait(false);
            await destination.WriteAsync(nonce, ct).ConfigureAwait(false);
            await destination.WriteAsync(cipher, ct).ConfigureAwait(false);
        }

        await destination.FlushAsync(ct).ConfigureAwait(false);
    }

    private static bool IsCorePayload(BackupPayload payload) =>
        payload.SchemaVersion >= 21 ||
        payload.Sections.Values.Any(section => section.Facts.Any(fact =>
            fact.EntityKey.StartsWith("core:", StringComparison.Ordinal)));

    private static byte[] WriteFactEnvelope(BackupPayload payload)
    {
        var dto = new ContainerDto
        {
            SchemaVersion = payload.SchemaVersion,
            Sections = payload.Sections.ToDictionary(
                pair => pair.Key.ToString(),
                pair => new SectionDto
                {
                    Facts = pair.Value.Facts
                        .Select(fact => new FactDto
                        {
                            Key = fact.EntityKey,
                            Json = fact.Json,
                            Ms = fact.UpdatedAtUtcMs,
                            Device = fact.DeviceId,
                            Deleted = fact.Deleted
                        })
                        .ToArray()
                },
                StringComparer.Ordinal),
            Assets = payload.Assets.ToDictionary(
                pair =>
                {
                    AssetPaths.Validate(pair.Key);
                    return pair.Key;
                },
                pair => Convert.ToBase64String(pair.Value),
                StringComparer.Ordinal)
        };

        return JsonSerializer.SerializeToUtf8Bytes(dto, Json);
    }

    private async Task<BackupPayload> ReadPlainAsync(Stream source, byte[] head, int headRead, CancellationToken ct)
    {
        var headerLength = FormatConstants.Magic.Length + FormatConstants.HeaderLengthSize;
        var header = new byte[headerLength];
        head.AsSpan(0, Math.Min(headRead, headerLength)).CopyTo(header);
        if (headRead < headerLength)
        {
            await source.ReadExactlyAsync(header.AsMemory(headRead, headerLength - headRead), ct)
                .ConfigureAwait(false);
        }

        var length = ValidateLength(BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(FormatConstants.Magic.Length)));
        var body = await ReadRemainderAsync(source, head, headRead, headerLength, ct).ConfigureAwait(false);
        if (body.Length != length)
        {
            throw new InvalidDataException($"Invalid .own body length: {body.Length}.");
        }

        return Deserialize(body);
    }

    private async Task<BackupPayload> ReadZipAsync(Stream source, byte[] head, int headRead, CancellationToken ct)
    {
        var zip = await ReadRemainderAsync(source, head, headRead, 0, ct).ConfigureAwait(false);
        return await DeserializeZipAsync(zip, ct).ConfigureAwait(false);
    }

    private static async Task<BackupPayload> DeserializeZipAsync(byte[] zip, CancellationToken ct)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        var entry = archive.GetEntry(FormatConstants.BackupEntry)
            ?? throw new InvalidDataException("Not an OwnTV .own container.");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        var json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var asset in archive.Entries)
        {
            if (asset.FullName == FormatConstants.BackupEntry)
            {
                continue;
            }

            AssetPaths.Validate(asset.FullName);
            using var content = asset.Open();
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct).ConfigureAwait(false);
            assets[asset.FullName] = buffer.ToArray();
        }

        var payload = Deserialize(Encoding.UTF8.GetBytes(json));
        if (assets.Count == 0)
        {
            return payload;
        }

        var merged = new Dictionary<string, byte[]>(payload.Assets, StringComparer.Ordinal);
        foreach (var asset in assets)
        {
            merged[asset.Key] = asset.Value;
        }

        return payload with { Assets = merged };
    }

    private async Task<BackupPayload> ReadCoreEncryptedAsync(
        Stream source,
        byte[] head,
        int headRead,
        string? password,
        CancellationToken ct)
    {
        var headerLength = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(FormatConstants.Magic.Length));
        if (headerLength is <= 0 or > CoreMaxHeaderBytes)
        {
            throw new InvalidDataException($"Corrupt .own header: {headerLength} bytes.");
        }

        var header = new byte[headerLength];
        var available = Math.Min(headRead - (FormatConstants.Magic.Length + FormatConstants.HeaderLengthSize), headerLength);
        head.AsSpan(FormatConstants.Magic.Length + FormatConstants.HeaderLengthSize, available).CopyTo(header);
        if (available < headerLength)
        {
            await source.ReadExactlyAsync(header.AsMemory(available, headerLength - available), ct)
                .ConfigureAwait(false);
        }

        var (iterations, salt) = ParseCoreHeader(header);
        var blob = await ReadAllAsync(source, ct).ConfigureAwait(false);
        if (blob.Length <= NonceSizeBytes + TagSizeBytes)
        {
            throw new InvalidDataException("Truncated encrypted .own container.");
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidDataException("This .own backup is encrypted; a password is required.");
        }

        var key = Rfc2898DeriveBytes.Pbkdf2(
            password, salt, iterations, HashAlgorithmName.SHA256, KeySizeBytes);
        var zip = new byte[blob.Length - NonceSizeBytes - TagSizeBytes];
        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(
                blob.AsSpan(0, NonceSizeBytes),
                blob.AsSpan(NonceSizeBytes, zip.Length),
                blob.AsSpan(NonceSizeBytes + zip.Length, TagSizeBytes),
                zip);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new InvalidDataException("Wrong password or corrupted .own backup.");
        }

        return await DeserializeZipAsync(zip, ct).ConfigureAwait(false);
    }

    private static (int Iterations, byte[] Salt) ParseCoreHeader(byte[] header)
    {
        using var document = JsonDocument.Parse(header);
        var root = document.RootElement;
        if (!root.TryGetProperty("scheme", out var scheme) ||
            scheme.GetString() != CoreContainerScheme ||
            !root.TryGetProperty("kdf", out var kdf) ||
            kdf.GetString() != CoreKdf)
        {
            throw new InvalidDataException("Unsupported .own container scheme.");
        }

        var iterations = root.TryGetProperty("iterations", out var value) && value.TryGetInt32(out var parsed)
            ? parsed
            : CoreIterations;
        if (iterations is < MinIterations or > MaxIterations)
        {
            throw new InvalidDataException($"Unsupported PBKDF2 iteration count: {iterations}.");
        }

        var salt = root.TryGetProperty("salt", out var saltValue)
            ? Convert.FromBase64String(saltValue.GetString() ?? string.Empty)
            : [];
        if (salt.Length != SaltSizeBytes)
        {
            throw new InvalidDataException("Corrupt .own salt.");
        }

        return (iterations, salt);
    }

    private async Task<BackupPayload> ReadEncryptedAsync(
        Stream source,
        byte[] head,
        int headRead,
        string? password,
        CancellationToken ct)
    {
        var header = new byte[EncryptedHeaderLength];
        head.AsSpan(0, Math.Min(headRead, header.Length)).CopyTo(header);
        if (headRead < header.Length)
        {
            await source.ReadExactlyAsync(header.AsMemory(headRead, header.Length - headRead), ct)
                .ConfigureAwait(false);
        }

        var offset = FormatConstants.EncryptedMagic.Length;
        var version = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset));
        offset += 4;
        var iterations = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset));
        offset += 4;

        if (version != ContainerVersion)
        {
            throw new InvalidDataException($"Unsupported .own container version: {version}.");
        }

        if (iterations is < MinIterations or > MaxIterations)
        {
            throw new InvalidDataException($"Unsupported PBKDF2 iteration count: {iterations}.");
        }

        var salt = header.AsSpan(offset, SaltSizeBytes).ToArray();
        offset += SaltSizeBytes;
        var nonce = header.AsSpan(offset, NonceSizeBytes).ToArray();
        offset += NonceSizeBytes;
        var cipherLength = ValidateLength(BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset)));
        if (cipherLength <= TagSizeBytes)
        {
            throw new InvalidDataException("Invalid encrypted payload length.");
        }

        var cipher = new byte[cipherLength];
        await source.ReadExactlyAsync(cipher, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidDataException("This .own backup is encrypted; a password is required.");
        }

        var key = Rfc2898DeriveBytes.Pbkdf2(
            password, salt, iterations, HashAlgorithmName.SHA256, KeySizeBytes);
        var body = new byte[cipher.Length - TagSizeBytes];
        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(
                nonce,
                cipher.AsSpan(0, body.Length),
                cipher.AsSpan(body.Length),
                body,
                header);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new InvalidDataException("Wrong password or corrupted .own backup.");
        }

        return Deserialize(body);
    }

    private async Task<BackupPayload> ReadLegacyAsync(Stream source, byte[] head, int headRead, CancellationToken ct)
    {
        using var body = new MemoryStream();
        body.Write(head.AsSpan(0, headRead));
        await source.CopyToAsync(body, ct).ConfigureAwait(false);
        if (body.Length > FormatConstants.MaxBodyBytes)
        {
            throw new InvalidDataException($"Invalid payload length: {body.Length}.");
        }

        return Deserialize(body.ToArray());
    }

    private static BackupPayload Deserialize(byte[] body)
    {
        if (CoreBackupJson.IsCoreShape(body))
        {
            return CoreBackupJson.FromJson(body);
        }

        var dto = JsonSerializer.Deserialize<ContainerDto>(body, Json)
            ?? throw new InvalidDataException("Empty .own payload.");

        var sections = new Dictionary<BackupSection, SectionData>();
        foreach (var (name, section) in dto.Sections ?? [])
        {
            if (!Enum.TryParse<BackupSection>(name, ignoreCase: true, out var parsed))
            {
                continue;
            }

            var facts = section.Facts
                .Select(fact => new Fact(fact.Key, fact.Json, fact.Ms, fact.Device, fact.Deleted))
                .ToArray();
            sections[parsed] = new SectionData(parsed, facts);
        }

        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, base64) in dto.Assets ?? [])
        {
            AssetPaths.Validate(name);
            assets[name] = Convert.FromBase64String(base64);
        }

        return new BackupPayload(dto.SchemaVersion, sections, assets);
    }

    private static async Task<byte[]> ReadRemainderAsync(
        Stream source,
        byte[] head,
        int headRead,
        int consumed,
        CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        buffer.Write(head, consumed, headRead - consumed);
        await source.CopyToAsync(buffer, ct).ConfigureAwait(false);
        if (buffer.Length > FormatConstants.MaxBodyBytes)
        {
            throw new InvalidDataException($"Invalid payload length: {buffer.Length}.");
        }

        return buffer.ToArray();
    }

    private static async Task<byte[]> ReadAllAsync(Stream source, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, ct).ConfigureAwait(false);
        if (buffer.Length > FormatConstants.MaxBodyBytes)
        {
            throw new InvalidDataException($"Invalid payload length: {buffer.Length}.");
        }

        return buffer.ToArray();
    }

    private static int ValidateLength(int length) =>
        length is <= 0 or > FormatConstants.MaxBodyBytes
            ? throw new InvalidDataException($"Invalid payload length: {length}.")
            : length;

    private static bool StartsWith(ReadOnlySpan<byte> head, string magic)
    {
        if (head.Length < magic.Length)
        {
            return false;
        }

        Span<byte> expected = stackalloc byte[magic.Length];
        Encoding.ASCII.GetBytes(magic, expected);
        return head[..magic.Length].SequenceEqual(expected);
    }

    private sealed class ContainerDto
    {
        public int SchemaVersion { get; set; } = 1;

        public Dictionary<string, SectionDto>? Sections { get; set; }

        public Dictionary<string, string>? Assets { get; set; }
    }

    private sealed class SectionDto
    {
        public FactDto[] Facts { get; set; } = [];
    }

    private sealed class FactDto
    {
        public string Key { get; set; } = string.Empty;

        public string Json { get; set; } = "{}";

        public long Ms { get; set; }

        public string Device { get; set; } = string.Empty;

        public bool Deleted { get; set; }
    }
}
