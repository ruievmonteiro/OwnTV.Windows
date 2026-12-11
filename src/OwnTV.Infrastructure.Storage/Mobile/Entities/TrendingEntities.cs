namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>Persisted result of the most recent completed Trending refresh for one source.</summary>
public sealed class TrendingSnapshotEntity
{
    public long SourceId { get; set; }
    public TrendingSnapshotStatus Status { get; set; }
    public string MetadataLanguage { get; set; } = string.Empty;
    public long RefreshedAt { get; set; }
    public long CandidateFetchedAt { get; set; }
    public string GenerationId { get; set; } = string.Empty;
    public int ItemCount { get; set; }
    public int MatchedItemCount { get; set; }
    public long LastAttemptAt { get; set; }

    public TrendingAttemptStatus LastAttemptStatus { get; set; } = TrendingAttemptStatus.Never;

    public string? FailureStage { get; set; }
}

/// <summary>One exact, provider-playable item selected for a source snapshot.</summary>
public sealed class TrendingItemEntity
{
    public long SourceId { get; set; }
    public int Position { get; set; }
    public int TmdbId { get; set; }
    public MediaType MediaType { get; set; }
    public int TrendingRank { get; set; }
    public long ProviderItemId { get; set; }
    public string? ProviderRemoteId { get; set; }
    public string ProviderStableKey { get; set; } = string.Empty;
    public string ProviderRawName { get; set; } = string.Empty;
    public string CanonicalTitle { get; set; } = string.Empty;
    public string? ProviderLanguage { get; set; }
    public string? AdvertisedQuality { get; set; }
    public string? AdvertisedCapabilities { get; set; }
    public string LocalizedTitle { get; set; } = string.Empty;
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public string? Overview { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public double? Rating { get; set; }
    public string? TrailerKey { get; set; }
    public string GenerationId { get; set; } = string.Empty;
    public long RefreshedAt { get; set; }
}

/// <summary>Snapshot plus its items, as Home consumes them.</summary>
public sealed record TrendingSnapshot(
    TrendingSnapshotEntity State,
    IReadOnlyList<TrendingItemEntity> Items);
