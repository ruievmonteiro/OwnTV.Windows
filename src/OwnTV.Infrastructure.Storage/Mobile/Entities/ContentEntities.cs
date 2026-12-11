namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>A category/folder within a source for one media type.</summary>
public sealed class CategoryEntity
{
    public long Id { get; set; }
    public long SourceId { get; set; }
    public MediaType MediaType { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? RemoteId { get; set; }
    public int SortOrder { get; set; }
}

/// <summary>A live channel belonging to a source (and optionally a category).</summary>
public sealed class ChannelEntity
{
    private string _name = string.Empty;

    public long Id { get; set; }
    public long SourceId { get; set; }
    public long? CategoryId { get; set; }

    public string Name
    {
        get => _name;
        set
        {
            _name = value ?? string.Empty;
            NameKey = MobileText.NameKey(_name);
        }
    }

    public string? LogoUrl { get; set; }
    public string StreamUrl { get; set; } = string.Empty;
    public string? EpgChannelId { get; set; }
    public int? Number { get; set; }
    public string? RemoteId { get; set; }
    public int SortOrder { get; set; }
    public bool Catchup { get; set; }
    public int CatchupDays { get; set; }
    public string? CatchupSource { get; set; }
    public string? CatchupType { get; set; }
    public string? HttpHeaders { get; set; }
    public string? DrmConfig { get; set; }
    public string? ManifestType { get; set; }
    public string? DirectSource { get; set; }
    public int ContentHash { get; set; }
    public int CatchupCorrectionMin { get; set; }
    public string? ProviderName { get; set; }

    /// <summary>Folded <see cref="Name"/> used for A–Z sorting and search.</summary>
    public string NameKey { get; set; } = string.Empty;

    /// <summary>The name guide matching compares: the provider's own, not the cleaned display name.</summary>
    public string MatchName => ProviderName ?? Name;
}

/// <summary>A movie belonging to a source (and optionally a category).</summary>
public sealed class MovieEntity
{
    private string _name = string.Empty;

    public long Id { get; set; }
    public long SourceId { get; set; }
    public long? CategoryId { get; set; }

    public string Name
    {
        get => _name;
        set
        {
            _name = value ?? string.Empty;
            NameKey = MobileText.NameKey(_name);
        }
    }

    public string? PosterUrl { get; set; }
    public string? BackdropUrl { get; set; }
    public int? Year { get; set; }
    public double? Rating { get; set; }
    public int? DurationSecs { get; set; }
    public string? Plot { get; set; }
    public string StreamUrl { get; set; } = string.Empty;
    public string? ContainerExt { get; set; }
    public string? RemoteId { get; set; }
    public long? AddedAt { get; set; }
    public int SortOrder { get; set; }
    public string? HttpHeaders { get; set; }
    public string? DrmConfig { get; set; }
    public string? ManifestType { get; set; }
    public int ContentHash { get; set; }
    public string CanonicalTitle { get; set; } = string.Empty;
    public string TitleSignature { get; set; } = string.Empty;
    public int? ParsedYear { get; set; }
    public string? ProviderLanguage { get; set; }
    public int QualityRank { get; set; }
    public string? AdvertisedCapabilities { get; set; }

    /// <summary>Folded <see cref="Name"/> used for A–Z sorting and search.</summary>
    public string NameKey { get; set; } = string.Empty;
}

/// <summary>A series belonging to a source (and optionally a category).</summary>
public sealed class SeriesEntity
{
    private string _name = string.Empty;

    public long Id { get; set; }
    public long SourceId { get; set; }
    public long? CategoryId { get; set; }

    public string Name
    {
        get => _name;
        set
        {
            _name = value ?? string.Empty;
            NameKey = MobileText.NameKey(_name);
        }
    }

    public string? PosterUrl { get; set; }
    public string? BackdropUrl { get; set; }
    public int? Year { get; set; }
    public double? Rating { get; set; }
    public string? Plot { get; set; }
    public string? RemoteId { get; set; }
    public int SortOrder { get; set; }
    public int ContentHash { get; set; }
    public long? AddedAt { get; set; }
    public long EpisodesSyncedAt { get; set; }
    public string CanonicalTitle { get; set; } = string.Empty;
    public string TitleSignature { get; set; } = string.Empty;
    public int? ParsedYear { get; set; }
    public string? ProviderLanguage { get; set; }
    public int QualityRank { get; set; }
    public string? AdvertisedCapabilities { get; set; }

    /// <summary>Folded <see cref="Name"/> used for A–Z sorting and search.</summary>
    public string NameKey { get; set; } = string.Empty;
}

/// <summary>A season of a series.</summary>
public sealed class SeasonEntity
{
    public long Id { get; set; }
    public long SeriesId { get; set; }
    public int SeasonNumber { get; set; }
    public string? Name { get; set; }
    public string? RemoteId { get; set; }
}

/// <summary>An episode of a series.</summary>
public sealed class EpisodeEntity
{
    public long Id { get; set; }
    public long SeriesId { get; set; }
    public long? SeasonId { get; set; }
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Plot { get; set; }
    public string StreamUrl { get; set; } = string.Empty;
    public int? DurationSecs { get; set; }
    public string? ContainerExt { get; set; }
    public string? RemoteId { get; set; }
    public string? HttpHeaders { get; set; }
    public string? DrmConfig { get; set; }
    public string? ManifestType { get; set; }
    public long? AirDateMs { get; set; }
    public string? ImageUrl { get; set; }
}

/// <summary>What a resync needs to know about a row it already holds.</summary>
public sealed record ContentHashProjection(long Id, string RemoteId, int ContentHash, int SortOrder);
