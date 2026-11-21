using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Core.Ports;

namespace OwnTV.Backup.Own;

/// <summary>
/// M2 wire implementation of the .own container: magic + little-endian JSON length + JSON.
/// Encryption and asset round-trip hardening land in M3.
/// </summary>
public sealed class OwnBackupPayloadCodec : IBackupPayloadCodec
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public BackupFormat Probe(ReadOnlySpan<byte> head)
    {
        Span<byte> magic = stackalloc byte[FormatConstants.Magic.Length];
        Encoding.ASCII.GetBytes(FormatConstants.Magic, magic);
        return head.Length >= magic.Length && head[..magic.Length].SequenceEqual(magic)
            ? BackupFormat.PlainContainer
            : BackupFormat.Unknown;
    }

    public async Task<BackupPayload> ReadAsync(Stream source, string? password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);

        var header = new byte[FormatConstants.Magic.Length + FormatConstants.HeaderLengthSize];
        await source.ReadExactlyAsync(header, ct).ConfigureAwait(false);

        if (Probe(header) != BackupFormat.PlainContainer)
        {
            throw new InvalidDataException("Not an OwnTV .own container.");
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(FormatConstants.Magic.Length));
        if (length is <= 0 or > 64 * 1024 * 1024)
        {
            throw new InvalidDataException($"Invalid payload length: {length}.");
        }

        var buffer = new byte[length];
        await source.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);

        var dto = JsonSerializer.Deserialize<ContainerDto>(buffer, Json)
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
            assets[name] = Convert.FromBase64String(base64);
        }

        return new BackupPayload(dto.SchemaVersion, sections, assets);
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
                pair => pair.Key,
                pair => Convert.ToBase64String(pair.Value),
                StringComparer.Ordinal)
        };

        var body = JsonSerializer.SerializeToUtf8Bytes(dto, Json);
        var header = new byte[FormatConstants.Magic.Length + FormatConstants.HeaderLengthSize];
        Encoding.ASCII.GetBytes(FormatConstants.Magic, header.AsSpan(0, FormatConstants.Magic.Length));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(FormatConstants.Magic.Length), body.Length);

        await destination.WriteAsync(header, ct).ConfigureAwait(false);
        await destination.WriteAsync(body, ct).ConfigureAwait(false);
        await destination.FlushAsync(ct).ConfigureAwait(false);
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
