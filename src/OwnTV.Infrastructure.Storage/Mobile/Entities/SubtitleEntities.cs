namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>One cached external subtitle file, shared device-wide.</summary>
public sealed class SubtitleCacheEntity
{
    public long Id { get; set; }

    /// <summary>"OPENSUB" or "LOCAL".</summary>
    public string Source { get; set; } = string.Empty;

    public long? OpenSubFileId { get; set; }
    public string? Language { get; set; }
    public string? LanguageName { get; set; }
    public string? ReleaseName { get; set; }
    public string? Format { get; set; }
    public bool HearingImpaired { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string CachedPath { get; set; } = string.Empty;
    public long LastUsedAt { get; set; }
}

/// <summary>The remembered active subtitle for one profile and content item.</summary>
public sealed class SubtitleSelectionEntity
{
    public long ProfileId { get; set; }
    public string ContentKey { get; set; } = string.Empty;
    public long? CacheId { get; set; }
    public bool Off { get; set; }
    public long UpdatedAt { get; set; }
}

/// <summary>Saved timing offset for a profile, content item and exact subtitle release.</summary>
public sealed class SubtitleTimingEntity
{
    public long ProfileId { get; set; }
    public string ContentKey { get; set; } = string.Empty;
    public string SubtitleKey { get; set; } = string.Empty;
    public int OffsetMs { get; set; }
    public long UpdatedAt { get; set; }
}

/// <summary>Links a cached subtitle to the movie/episode it was downloaded for.</summary>
public sealed class SubtitleLinkEntity
{
    public long ProfileId { get; set; }
    public string ContentKey { get; set; } = string.Empty;
    public long CacheId { get; set; }

    /// <summary>"MOVIE" or "SERIES".</summary>
    public string MediaType { get; set; } = string.Empty;

    public string ContentTitle { get; set; } = string.Empty;
    public long AddedAt { get; set; }
}
