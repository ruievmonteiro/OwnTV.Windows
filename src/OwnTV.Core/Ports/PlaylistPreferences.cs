using System.Globalization;
using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

/// <summary>When a playlist is refreshed automatically. Mirrors the mobile playlist picker.</summary>
public enum PlaylistRefreshMode
{
    Off,
    Startup,
    Hours6,
    Hours12,
    Manual,
}

/// <summary>One playlist's refresh choice, stored as a single string like the mobile app's.</summary>
public sealed record PlaylistRefresh(PlaylistRefreshMode Mode = PlaylistRefreshMode.Off, int ManualDays = 7)
{
    public const int MinManualDays = 1;
    public const int MaxManualDays = 99;
    public const int DefaultManualDays = 7;

    public static PlaylistRefresh Off { get; } = new();

    /// <summary>How stale the playlist may get before a timed refresh; null when there is no timer.</summary>
    public TimeSpan? Threshold => Mode switch
    {
        PlaylistRefreshMode.Hours6 => TimeSpan.FromHours(6),
        PlaylistRefreshMode.Hours12 => TimeSpan.FromHours(12),
        PlaylistRefreshMode.Manual => TimeSpan.FromDays(Math.Clamp(ManualDays, MinManualDays, MaxManualDays)),
        _ => null,
    };

    public string Serialize() => Mode == PlaylistRefreshMode.Manual
        ? string.Concat("MANUAL:", Math.Clamp(ManualDays, MinManualDays, MaxManualDays).ToString(CultureInfo.InvariantCulture))
        : Mode.ToString().ToUpperInvariant();

    public static PlaylistRefresh Parse(string? raw)
    {
        var value = raw?.Trim().ToUpperInvariant() ?? string.Empty;
        // Older backups used fixed intervals; keep reading them as the equivalent day count.
        if (value is "HOURS_24" or "HOURS24")
        {
            return new PlaylistRefresh(PlaylistRefreshMode.Manual, 1);
        }

        if (value is "HOURS_48" or "HOURS48")
        {
            return new PlaylistRefresh(PlaylistRefreshMode.Manual, 2);
        }

        if (value is "DAYS_7" or "DAYS7")
        {
            return new PlaylistRefresh(PlaylistRefreshMode.Manual, DefaultManualDays);
        }

        var parts = value.Split(':');
        if (Enum.TryParse(parts[0].Replace("_", string.Empty), ignoreCase: true, out PlaylistRefreshMode mode) &&
            Enum.IsDefined(mode))
        {
            var days = parts.Length > 1 &&
                       int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Clamp(parsed, MinManualDays, MaxManualDays)
                : DefaultManualDays;
            return new PlaylistRefresh(mode, days);
        }

        return Off;
    }
}

/// <summary>Per-install playlist choices: the active list and each list's refresh schedule.</summary>
public sealed record PlaylistPreferences(
    long DefaultSourceId = -1,
    IReadOnlyDictionary<long, PlaylistRefresh>? RefreshBySource = null)
{
    public static PlaylistPreferences Default { get; } = new();

    public PlaylistRefresh RefreshFor(long sourceId) =>
        RefreshBySource?.GetValueOrDefault(sourceId) ?? PlaylistRefresh.Off;
}

public interface IPlaylistPreferencesStore
{
    Task<PlaylistPreferences> LoadAsync(CancellationToken ct = default);

    /// <summary>-1 means no default playlist.</summary>
    Task SetDefaultSourceAsync(long sourceId, CancellationToken ct = default);

    Task SetRefreshAsync(long sourceId, PlaylistRefresh refresh, CancellationToken ct = default);

    Task<ChannelNameCleanupSettings> GetNameCleanupAsync(long sourceId, CancellationToken ct = default);

    Task SetNameCleanupAsync(long sourceId, ChannelNameCleanupSettings settings, CancellationToken ct = default);

    Task RemoveSourceAsync(long sourceId, CancellationToken ct = default);
}
