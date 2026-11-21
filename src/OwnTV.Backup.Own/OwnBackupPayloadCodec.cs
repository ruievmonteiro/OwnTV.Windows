using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Core.Ports;

namespace OwnTV.Backup.Own;

/// <summary>
/// Full M3 implementation of the .own container.
///
/// Plain (also the M2 sync wire format):
///   "OWNTVBK1" | int32 LE body length | UTF-8 JSON
///
/// Encrypted:
///   "OWNTVENC1" | int32 LE version | int32 LE PBKDF2 iterations | 16-byte salt |
///   12-byte nonce | int32 LE ciphertext length | AES-256-GCM ciphertext + tag
///
/// Legacy JSON is accepted on read (no header) and never written.
/// Assets travel as base64 in the JSON body and are path-validated on both sides.
/// </summary>
public sealed class OwnBackupPayloadCodec : IBackupPayloadCodec
{
    private const int KeySizeBytes = 32;
    private const int SaltSizeBytes = 16;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int DefaultIterations = 100_000;
    private const int MinIterations = 10_000;
    private const int MaxIterations = 2_000_000;
    private const int ContainerVersion = 1;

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
            return BackupFormat.PlainContainer;
        }

        if (StartsWith(head, FormatConstants.EncryptedMagic))
        {
            return BackupFormat.EncryptedContainer;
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

        // Read only the longest magic. Reading more would consume body bytes that the
        // plain-container path cannot put back; the helpers top up their own headers.
        var probeLength = Math.Max(FormatConstants.Magic.Length, FormatConstants.EncryptedMagic.Length);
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
            BackupFormat.EncryptedContainer => await ReadEncryptedAsync(source, head, headRead, password, ct).ConfigureAwait(false),
            BackupFormat.LegacyJson => await ReadLegacyAsync(source, head, headRead, ct).ConfigureAwait(false),
            _ => throw new InvalidDataException("Not an OwnTV .own container.")
        };
    }

    public async Task WriteAsync(BackupPayload payload, Stream destination, string? password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(destination);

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

        var body = JsonSerializer.SerializeToUtf8Bytes(dto, Json);
        if (body.Length is <= 0 or > FormatConstants.MaxBodyBytes)
        {
            throw new InvalidDataException($"Invalid payload length: {body.Length}.");
        }

        if (string.IsNullOrEmpty(password))
        {
            var header = new byte[FormatConstants.Magic.Length + FormatConstants.HeaderLengthSize];
            Encoding.ASCII.GetBytes(FormatConstants.Magic, header.AsSpan(0, FormatConstants.Magic.Length));
            BinaryPrimitives.WriteInt32LittleEndian(
                header.AsSpan(FormatConstants.Magic.Length), body.Length);

            await destination.WriteAsync(header, ct).ConfigureAwait(false);
            await destination.WriteAsync(body, ct).ConfigureAwait(false);
        }
        else
        {
            var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
            var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
            var header = new byte[EncryptedHeaderLength];
            var offset = 0;

            Encoding.ASCII.GetBytes(FormatConstants.EncryptedMagic, header.AsSpan(offset));
            offset += FormatConstants.EncryptedMagic.Length;
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(offset), ContainerVersion);
            offset += 4;
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(offset), DefaultIterations);
            offset += 4;
            salt.CopyTo(header.AsSpan(offset));
            offset += SaltSizeBytes;
            nonce.CopyTo(header.AsSpan(offset));
            offset += NonceSizeBytes;
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(offset), body.Length + TagSizeBytes);

            var key = Rfc2898DeriveBytes.Pbkdf2(
                password, salt, DefaultIterations, HashAlgorithmName.SHA256, KeySizeBytes);
            var cipher = new byte[body.Length + TagSizeBytes];
            using (var aes = new AesGcm(key, TagSizeBytes))
            {
                aes.Encrypt(nonce, body, cipher.AsSpan(0, body.Length), cipher.AsSpan(body.Length), header);
            }

            await destination.WriteAsync(header, ct).ConfigureAwait(false);
            await destination.WriteAsync(cipher, ct).ConfigureAwait(false);
        }

        await destination.FlushAsync(ct).ConfigureAwait(false);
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

        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(FormatConstants.Magic.Length));
        var body = new byte[ValidateLength(length)];
        await source.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return Deserialize(body);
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
