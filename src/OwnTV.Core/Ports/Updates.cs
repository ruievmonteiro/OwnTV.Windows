namespace OwnTV.Core.Ports;

/// <summary>A downloadable file attached to a GitHub release.</summary>
public sealed record UpdateAsset(string Name, Uri Url, long SizeBytes);

/// <summary>The latest public release, independent of whether it is newer than the running app.</summary>
public sealed record UpdateInfo(
    string Version,
    string TagName,
    string? Name,
    string? Notes,
    string PageUrl,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<UpdateAsset> Assets);

/// <summary>Persisted update preferences and retry state.</summary>
public sealed record UpdateSettings(
    bool AutoCheckEnabled,
    long LastCheckUtcMs,
    string? SkippedVersion)
{
    public static UpdateSettings Default => new(true, 0, null);
}

public interface IUpdateSettingsStore
{
    Task<UpdateSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(UpdateSettings settings, CancellationToken ct);
}

/// <summary>Read-only release feed. Returns null when the repository has no public releases.</summary>
public interface IUpdateSource
{
    Task<UpdateInfo?> CheckAsync(CancellationToken ct = default);
}
