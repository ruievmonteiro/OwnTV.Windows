namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>One resolved TMDB object, keyed by a stable content identity.</summary>
public sealed class MetadataCacheEntity
{
    public string Key { get; set; } = string.Empty;
    public int TmdbId { get; set; }
    public string? ImdbId { get; set; }
    public string Type { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int? Year { get; set; }
    public string? Overview { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public double? Rating { get; set; }
    public string? GenresJson { get; set; }
    public string? CastJson { get; set; }
    public string? TrailerKey { get; set; }
    public string? LogoPath { get; set; }
    public long UpdatedAt { get; set; }
    public string? AirDate { get; set; }
    public string? OriginalLanguage { get; set; }
}

/// <summary>Local content item to resolved TMDB id (null id = negative cache).</summary>
public sealed class MetadataMatchEntity
{
    public string LocalKey { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public int? TmdbId { get; set; }
    public double Confidence { get; set; }
    public long UpdatedAt { get; set; }
}
