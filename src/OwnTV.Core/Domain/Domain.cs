namespace OwnTV.Core.Domain;

public readonly record struct ChannelId(long SourceId, string NativeId);

public enum EpgSyncStatus
{
    NotSynced = 0,
    Connecting = 1,
    Synced = 2,
    Failed = 3,
    DisabledNoChannels = 4
}

public sealed record Source(
    long Id,
    string Name,
    string Kind,
    string? Url,
    DateTimeOffset UpdatedAtUtc,
    string? ImportOrigin = null,
    bool EpgEnabled = true,
    int EpgRefreshHours = 6,
    bool EpgUseLogos = true,
    DateTimeOffset? EpgLastSyncUtc = null,
    EpgSyncStatus EpgStatus = EpgSyncStatus.NotSynced,
    int EpgChannels = 0,
    int EpgProgrammes = 0,
    string? Username = null,
    string? Password = null,
    string? UserAgent = null,
    string? Referer = null,
    bool PreferHls = false,
    int CatchupDays = 0,
    bool CatchupPreferHls = false,
    string? ServerTimeZone = null,
    int GiveUpMs = 0,
    bool SyncLive = true,
    bool SyncMovies = true,
    bool SyncSeries = true);

public sealed record Category(long Id, long SourceId, string Name);

public sealed record Channel(
    ChannelId Id,
    string Name,
    long CategoryId,
    string StreamUrl,
    string? LogoUrl,
    bool IsRadio,
    bool Catchup = false,
    int CatchupDays = 0,
    string? CatchupSource = null,
    string? CatchupType = null,
    int CatchupCorrectionMin = 0,
    string? EpgChannelId = null,
    string? DirectSource = null,
    string? DrmScheme = null,
    /// <summary>Per-channel <c>Key: Value</c> headers from the playlist entry (M3U EXTVLCOPT), if any.</summary>
    string? HttpHeaders = null);

public sealed record Programme(
    string ChannelKey,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    string Title,
    string? Description,
    string? CatchupUrl,
    long SourceId = 0);

public sealed record Profile(long Id, string Name, bool IsKids, string? PinHash);

/// <summary>
/// Version stamp attached to every synchronised fact.
/// <see cref="Deleted"/> = true marks a tombstone.
/// </summary>
public readonly record struct EntityVersion(long UpdatedAtUtcMs, string DeviceId, bool Deleted);
