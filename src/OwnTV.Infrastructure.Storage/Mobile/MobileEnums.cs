namespace OwnTV.Infrastructure.Storage.Mobile;

// Enums mirror OwnTV_Core's persisted enums. Members are PascalCase in C#, but the database stores
// the exact Kotlin names (or, for HlsSupport, the pinned integer code). MobileConverters owns that
// translation and must stay the only place that knows it.

public enum MediaType { Live, Movie, Series, Episode }

public enum SourceType { M3u, Xtream, LocalBackup, Stalker, Jellyfin }

public enum HlsSupport { Unknown, Supported, Unsupported }

public enum DownloadStatus { Queued, Running, Paused, Completed, Failed }

public enum DownloadReason
{
    AccountBusy,
    Refused,
    NotFound,
    ServerError,
    HttpError,
    ConnectionLost,
    FolderUnavailable,
    NoSpace,
    FileTooLarge,
    WaitingForWatching,
    PausedForWatching,
}

public enum RecordingStatus { Scheduled, Recording, Completed, Failed, Missed, Cancelled }

public enum RecordingFailure
{
    None,
    NoSpace,
    NoConnection,
    Clash,
    Network,
    StreamUnavailable,
    ChannelGone,
    MeteredConnection,
    Encrypted,
    DrmProtected,
    Unknown,
}

public enum TvProviderSurface { WatchNext, RecentLive }

public enum TrendingSnapshotStatus { NeverBuilt, BelowThreshold, Eligible }

public enum TrendingAttemptStatus { Never, Success, BelowThreshold, Failed }

/// <summary>
/// Room <c>Converters</c> equivalent: enums are stored by their stable Kotlin names, except
/// <see cref="HlsSupport"/>, which keeps the historical 0/1/2 integer codes (0 = unknown).
/// </summary>
public static class MobileConverters
{
    public static string ToDb(MediaType value) => value switch
    {
        MediaType.Live => "LIVE",
        MediaType.Movie => "MOVIE",
        MediaType.Series => "SERIES",
        MediaType.Episode => "EPISODE",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static MediaType MediaTypeFromDb(string value) => value switch
    {
        "LIVE" => MediaType.Live,
        "MOVIE" => MediaType.Movie,
        "SERIES" => MediaType.Series,
        "EPISODE" => MediaType.Episode,
        _ => throw new InvalidOperationException($"Unknown MediaType '{value}'."),
    };

    public static string ToDb(SourceType value) => value switch
    {
        SourceType.M3u => "M3U",
        SourceType.Xtream => "XTREAM",
        SourceType.LocalBackup => "LOCAL_BACKUP",
        SourceType.Stalker => "STALKER",
        SourceType.Jellyfin => "JELLYFIN",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static SourceType SourceTypeFromDb(string value) => value switch
    {
        "M3U" => SourceType.M3u,
        "XTREAM" => SourceType.Xtream,
        "LOCAL_BACKUP" => SourceType.LocalBackup,
        "STALKER" => SourceType.Stalker,
        "JELLYFIN" => SourceType.Jellyfin,
        _ => throw new InvalidOperationException($"Unknown SourceType '{value}'."),
    };

    public static string ToDb(DownloadStatus value) => value switch
    {
        DownloadStatus.Queued => "QUEUED",
        DownloadStatus.Running => "RUNNING",
        DownloadStatus.Paused => "PAUSED",
        DownloadStatus.Completed => "COMPLETED",
        DownloadStatus.Failed => "FAILED",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static DownloadStatus DownloadStatusFromDb(string value) => value switch
    {
        "QUEUED" => DownloadStatus.Queued,
        "RUNNING" => DownloadStatus.Running,
        "PAUSED" => DownloadStatus.Paused,
        "COMPLETED" => DownloadStatus.Completed,
        "FAILED" => DownloadStatus.Failed,
        _ => throw new InvalidOperationException($"Unknown DownloadStatus '{value}'."),
    };

    public static string? ToDb(DownloadReason? value) => value switch
    {
        null => null,
        DownloadReason.AccountBusy => "ACCOUNT_BUSY",
        DownloadReason.Refused => "REFUSED",
        DownloadReason.NotFound => "NOT_FOUND",
        DownloadReason.ServerError => "SERVER_ERROR",
        DownloadReason.HttpError => "HTTP_ERROR",
        DownloadReason.ConnectionLost => "CONNECTION_LOST",
        DownloadReason.FolderUnavailable => "FOLDER_UNAVAILABLE",
        DownloadReason.NoSpace => "NO_SPACE",
        DownloadReason.FileTooLarge => "FILE_TOO_LARGE",
        DownloadReason.WaitingForWatching => "WAITING_FOR_WATCHING",
        DownloadReason.PausedForWatching => "PAUSED_FOR_WATCHING",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    /// <summary>Unknown names read back as null: a reason is an explanation, never worth a crash.</summary>
    public static DownloadReason? DownloadReasonFromDb(string? value) => value switch
    {
        null => null,
        "ACCOUNT_BUSY" => DownloadReason.AccountBusy,
        "REFUSED" => DownloadReason.Refused,
        "NOT_FOUND" => DownloadReason.NotFound,
        "SERVER_ERROR" => DownloadReason.ServerError,
        "HTTP_ERROR" => DownloadReason.HttpError,
        "CONNECTION_LOST" => DownloadReason.ConnectionLost,
        "FOLDER_UNAVAILABLE" => DownloadReason.FolderUnavailable,
        "NO_SPACE" => DownloadReason.NoSpace,
        "FILE_TOO_LARGE" => DownloadReason.FileTooLarge,
        "WAITING_FOR_WATCHING" => DownloadReason.WaitingForWatching,
        "PAUSED_FOR_WATCHING" => DownloadReason.PausedForWatching,
        _ => null,
    };

    public static string ToDb(RecordingStatus value) => value switch
    {
        RecordingStatus.Scheduled => "SCHEDULED",
        RecordingStatus.Recording => "RECORDING",
        RecordingStatus.Completed => "COMPLETED",
        RecordingStatus.Failed => "FAILED",
        RecordingStatus.Missed => "MISSED",
        RecordingStatus.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static RecordingStatus RecordingStatusFromDb(string value) => value switch
    {
        "SCHEDULED" => RecordingStatus.Scheduled,
        "RECORDING" => RecordingStatus.Recording,
        "COMPLETED" => RecordingStatus.Completed,
        "FAILED" => RecordingStatus.Failed,
        "MISSED" => RecordingStatus.Missed,
        "CANCELLED" => RecordingStatus.Cancelled,
        _ => throw new InvalidOperationException($"Unknown RecordingStatus '{value}'."),
    };

    public static string ToDb(RecordingFailure value) => value switch
    {
        RecordingFailure.None => "NONE",
        RecordingFailure.NoSpace => "NO_SPACE",
        RecordingFailure.NoConnection => "NO_CONNECTION",
        RecordingFailure.Clash => "CLASH",
        RecordingFailure.Network => "NETWORK",
        RecordingFailure.StreamUnavailable => "STREAM_UNAVAILABLE",
        RecordingFailure.ChannelGone => "CHANNEL_GONE",
        RecordingFailure.MeteredConnection => "METERED_CONNECTION",
        RecordingFailure.Encrypted => "ENCRYPTED",
        RecordingFailure.DrmProtected => "DRM_PROTECTED",
        RecordingFailure.Unknown => "UNKNOWN",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static RecordingFailure RecordingFailureFromDb(string value) => value switch
    {
        "NONE" => RecordingFailure.None,
        "NO_SPACE" => RecordingFailure.NoSpace,
        "NO_CONNECTION" => RecordingFailure.NoConnection,
        "CLASH" => RecordingFailure.Clash,
        "NETWORK" => RecordingFailure.Network,
        "STREAM_UNAVAILABLE" => RecordingFailure.StreamUnavailable,
        "CHANNEL_GONE" => RecordingFailure.ChannelGone,
        "METERED_CONNECTION" => RecordingFailure.MeteredConnection,
        "ENCRYPTED" => RecordingFailure.Encrypted,
        "DRM_PROTECTED" => RecordingFailure.DrmProtected,
        "UNKNOWN" => RecordingFailure.Unknown,
        _ => throw new InvalidOperationException($"Unknown RecordingFailure '{value}'."),
    };

    public static string ToDb(TvProviderSurface value) => value switch
    {
        TvProviderSurface.WatchNext => "WATCH_NEXT",
        TvProviderSurface.RecentLive => "RECENT_LIVE",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static TvProviderSurface TvProviderSurfaceFromDb(string value) => value switch
    {
        "WATCH_NEXT" => TvProviderSurface.WatchNext,
        "RECENT_LIVE" => TvProviderSurface.RecentLive,
        _ => throw new InvalidOperationException($"Unknown TvProviderSurface '{value}'."),
    };

    public static string ToDb(TrendingSnapshotStatus value) => value switch
    {
        TrendingSnapshotStatus.NeverBuilt => "NEVER_BUILT",
        TrendingSnapshotStatus.BelowThreshold => "BELOW_THRESHOLD",
        TrendingSnapshotStatus.Eligible => "ELIGIBLE",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static TrendingSnapshotStatus TrendingSnapshotStatusFromDb(string value) => value switch
    {
        "NEVER_BUILT" => TrendingSnapshotStatus.NeverBuilt,
        "BELOW_THRESHOLD" => TrendingSnapshotStatus.BelowThreshold,
        "ELIGIBLE" => TrendingSnapshotStatus.Eligible,
        _ => throw new InvalidOperationException($"Unknown TrendingSnapshotStatus '{value}'."),
    };

    public static string ToDb(TrendingAttemptStatus value) => value switch
    {
        TrendingAttemptStatus.Never => "NEVER",
        TrendingAttemptStatus.Success => "SUCCESS",
        TrendingAttemptStatus.BelowThreshold => "BELOW_THRESHOLD",
        TrendingAttemptStatus.Failed => "FAILED",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static TrendingAttemptStatus TrendingAttemptStatusFromDb(string value) => value switch
    {
        "NEVER" => TrendingAttemptStatus.Never,
        "SUCCESS" => TrendingAttemptStatus.Success,
        "BELOW_THRESHOLD" => TrendingAttemptStatus.BelowThreshold,
        "FAILED" => TrendingAttemptStatus.Failed,
        _ => throw new InvalidOperationException($"Unknown TrendingAttemptStatus '{value}'."),
    };

    public static int ToDb(HlsSupport value) => value switch
    {
        HlsSupport.Unknown => 0,
        HlsSupport.Supported => 1,
        HlsSupport.Unsupported => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    /// <summary>Unknown codes degrade to <see cref="HlsSupport.Unknown"/>, exactly like Room's converter.</summary>
    public static HlsSupport HlsSupportFromDb(int value) => value switch
    {
        1 => HlsSupport.Supported,
        2 => HlsSupport.Unsupported,
        _ => HlsSupport.Unknown,
    };
}
