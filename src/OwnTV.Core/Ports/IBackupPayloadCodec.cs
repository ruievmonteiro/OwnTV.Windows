namespace OwnTV.Core.Ports;

public enum BackupFormat
{
    PlainContainer,
    EncryptedContainer,

    /// <summary>Unencrypted ZIP container written by OwnTV_Core.</summary>
    ZipContainer,
    LegacyJson,
    Unknown
}

public enum BackupSection
{
    Favorites,
    History,
    Resume,
    Customize,
    ManualReorder,
    Playlists,
    Settings
}

public sealed record Fact(
    string EntityKey,
    string Json,
    long UpdatedAtUtcMs,
    string DeviceId,
    bool Deleted);

public sealed record SectionData(BackupSection Section, IReadOnlyList<Fact> Facts);

public sealed record BackupPayload(
    int SchemaVersion,
    IReadOnlyDictionary<BackupSection, SectionData> Sections,
    IReadOnlyDictionary<string, byte[]> Assets);

/// <summary>
/// Container port owned by Core and implemented by OwnTV.Backup.Own.
/// Sync.Local and the UI consume only this abstraction.
/// </summary>
public interface IBackupPayloadCodec
{
    BackupFormat Probe(ReadOnlySpan<byte> head);
    Task<BackupPayload> ReadAsync(Stream source, string? password, CancellationToken ct);
    Task WriteAsync(BackupPayload payload, Stream destination, string? password, CancellationToken ct);
}
