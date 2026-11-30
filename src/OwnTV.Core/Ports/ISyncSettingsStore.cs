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
    /// <summary>Core 1.0.72 defaults: the viewer's own data, every six hours.</summary>
    public static IReadOnlySet<BackupSection> CoreDefaultSections { get; } = new HashSet<BackupSection>
    {
        BackupSection.Favorites,
        BackupSection.History,
        BackupSection.Resume,
        BackupSection.Customize,
        BackupSection.ManualReorder
    };

    public const long CoreDefaultGapMs = 6 * 60 * 60 * 1000L;

    public static SyncPreferences Default { get; } = new(
        AutoSyncEnabled: false,
        Port: 8089,
        GapMs: CoreDefaultGapMs,
        Sections: CoreDefaultSections,
        Protocol: SyncProtocolMode.Core);
}

public interface ISyncSettingsStore
{
    Task<SyncPreferences> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(SyncPreferences preferences, CancellationToken ct);
}
