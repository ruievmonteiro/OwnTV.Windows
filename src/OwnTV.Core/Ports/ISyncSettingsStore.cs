namespace OwnTV.Core.Ports;

/// <summary>Which Local Sync wire contract a peer speaks.</summary>
public enum SyncProtocolMode
{
    /// <summary>Legacy Windows v1 endpoints and container.</summary>
    Legacy,

    /// <summary>Canonical OwnTV_Core endpoints and container.</summary>
    Core
}

/// <summary>User-level Local Sync preferences. Persisted in the settings table.</summary>
public sealed record SyncPreferences(
    bool AutoSyncEnabled,
    int Port,
    long GapMs,
    IReadOnlySet<BackupSection> Sections,
    SyncProtocolMode Protocol = SyncProtocolMode.Core)
{
    public static SyncPreferences Default { get; } = new(
        AutoSyncEnabled: false,
        Port: 8710,
        GapMs: 60_000,
        Sections: Enum.GetValues<BackupSection>().ToHashSet(),
        Protocol: SyncProtocolMode.Core);
}

public interface ISyncSettingsStore
{
    Task<SyncPreferences> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(SyncPreferences preferences, CancellationToken ct);
}
