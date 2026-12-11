namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>A favorite content item, scoped to a profile.</summary>
public sealed class FavoriteEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public MediaType MediaType { get; set; }
    public long ItemId { get; set; }
    public long AddedAt { get; set; }
}

/// <summary>A watched content item, scoped to a profile.</summary>
public sealed class WatchHistoryEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public MediaType MediaType { get; set; }
    public long ItemId { get; set; }
    public long WatchedAt { get; set; }
}

/// <summary>Resume position for a content item, scoped to a profile.</summary>
public sealed class PlaybackProgressEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public MediaType MediaType { get; set; }
    public long ItemId { get; set; }
    public long PositionMs { get; set; }
    public long DurationMs { get; set; }
    public long UpdatedAt { get; set; }
}

/// <summary>Per-profile manual ordering of one item inside a category or the favorites list.</summary>
public sealed class ContentOrderEntity
{
    public const string FavoriteContext = "__fav__";

    public long Id { get; set; }
    public long ProfileId { get; set; }
    public MediaType MediaType { get; set; }
    public string ContextKey { get; set; } = string.Empty;
    public long ItemId { get; set; }
    public int Position { get; set; }
}

/// <summary>Per-profile, per-item playback preferences (zoom and volume).</summary>
public sealed class PlaybackPrefsEntity
{
    public long ProfileId { get; set; }
    public string ContentKey { get; set; } = string.Empty;
    public string? ZoomMode { get; set; }
    public int? VolumeBoost { get; set; }
    public long UpdatedAt { get; set; }
    public long SourceId { get; set; } = -1;
    public string? AudioLang { get; set; }
    public string? SubtitleLang { get; set; }
}

/// <summary>Device-wide facts about a stream: engine pin, audio-only and A/V delay.</summary>
public sealed class PlaybackQuirkEntity
{
    public string ContentKey { get; set; } = string.Empty;
    public long SourceId { get; set; }
    public string MediaType { get; set; } = string.Empty;
    public string? EnginePin { get; set; }
    public bool? AudioOnly { get; set; }
    public int? AudioDelayMs { get; set; }
    public long UpdatedAt { get; set; }
}

/// <summary>Membership of one content item in a user-defined combined category.</summary>
public sealed class CustomCategoryMemberEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public MediaType MediaType { get; set; }
    public string ContextKey { get; set; } = string.Empty;
    public long ItemId { get; set; }
    public int Position { get; set; }
}

/// <summary>A user-data deletion remembered so it survives a sync.</summary>
public sealed class UserDataTombstoneEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Identity { get; set; } = string.Empty;
    public long DeletedAt { get; set; }
}

/// <summary>A movie or episode download and its progress.</summary>
public sealed class DownloadEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public MediaType MediaType { get; set; }
    public long ItemId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? PosterUrl { get; set; }
    public string StreamUrl { get; set; } = string.Empty;
    public string? FilePath { get; set; }
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public long DownloadedBytes { get; set; }
    public long TotalBytes { get; set; }
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public DownloadReason? Reason { get; set; }
    public int? HttpCode { get; set; }
}

/// <summary>Per-profile presentation order for a series' seasons and episodes.</summary>
public sealed class SeriesSortOrderEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public long SeriesId { get; set; }
    public bool SeasonsDescending { get; set; }
    public bool EpisodesDescending { get; set; }
}
