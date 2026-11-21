namespace OwnTV.Core.Ports;

/// <summary>User-level Local Sync preferences. Persisted in the settings table.</summary>
public sealed record SyncPreferences(
    bool AutoSyncEnabled,
    int Port,
    long GapMs,
    IReadOnlySet<BackupSection> Sections)
{
    public static SyncPreferences Default { get; } = new(
        AutoSyncEnabled: false,
        Port: 8710,
        GapMs: 60_000,
        Sections: Enum.GetValues<BackupSection>().ToHashSet());
}

public interface ISyncSettingsStore
{
    Task<SyncPreferences> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(SyncPreferences preferences, CancellationToken ct);
}
