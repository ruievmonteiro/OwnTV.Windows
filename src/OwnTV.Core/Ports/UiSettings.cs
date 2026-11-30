using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

/// <summary>Desktop shell preferences that do not belong to the player overlay.</summary>
public sealed record UiPreferences(int ScalePercent, bool HideGuideChannelsWithoutEpg = true)
{
    public const int MinScalePercent = 80;
    public const int MaxScalePercent = 150;

    public static UiPreferences Default { get; } = new(100, true);

    public double Scale => ScalePercent / 100d;
}

public interface IUiSettingsStore
{
    Task<UiPreferences> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(UiPreferences preferences, CancellationToken ct = default);
}

/// <summary>A channel recently opened by the user, used by the Home carousel.</summary>
public sealed record WatchHistoryEntry(
    string Key,
    string Name,
    string? Category,
    string? LogoUrl,
    DateTimeOffset WatchedAtUtc);

public interface IWatchHistoryStore
{
    Task RecordAsync(Channel channel, string? category, DateTimeOffset watchedAtUtc, CancellationToken ct = default);

    Task<IReadOnlyList<WatchHistoryEntry>> ListAsync(int limit, CancellationToken ct = default);

    Task RemoveAsync(string key, CancellationToken ct = default);

    Task ClearAsync(CancellationToken ct = default);
}
