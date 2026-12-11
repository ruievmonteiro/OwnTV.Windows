namespace OwnTV.Core.Domain;

/// <summary>Kind of a video-library title. Mirrors the Movies/Series split of the mobile app.</summary>
public enum VodKind
{
    Movie = 0,
    Series = 1
}

public enum VodSort
{
    Provider = 0,
    Name = 1,
    Rating = 2,
    Added = 3
}

/// <summary>Stable identity of a VOD title inside one catalog source.</summary>
public readonly record struct VodKey(long SourceId, string NativeId)
{
    public string Value => string.Concat(SourceId.ToString(System.Globalization.CultureInfo.InvariantCulture), ":", NativeId);

    public static VodKey Parse(string value) =>
        TryParse(value, out var key) ? key : throw new FormatException("Invalid VOD key: " + value);

    public static bool TryParse(string? value, out VodKey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var separator = value.IndexOf(':');
        if (separator <= 0 || separator == value.Length - 1 ||
            !long.TryParse(value.AsSpan(0, separator), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var sourceId))
        {
            return false;
        }

        key = new VodKey(sourceId, value[(separator + 1)..]);
        return true;
    }

    public override string ToString() => Value;
}

/// <summary>A movie or a series in the library, imported from a provider playlist.</summary>
public sealed record VodTitle(
    VodKey Key,
    VodKind Kind,
    string Name,
    string CategoryName,
    string StreamUrl,
    string? PosterUrl = null,
    string? BackdropUrl = null,
    int? Year = null,
    double? Rating = null,
    int? DurationSecs = null,
    string? Plot = null,
    string? GenresJson = null,
    long AddedAtMs = 0,
    string ProviderName = "",
    string? ContainerExt = null,
    string? HttpHeaders = null,
    string? DrmConfig = null,
    string? ManifestType = null,
    string? CategoryRemoteId = null,
    int? CategorySortOrder = null);

/// <summary>One episode of a series. <paramref name="NativeId"/> is unique inside the series.</summary>
public sealed record VodEpisode(
    string NativeId,
    VodKey SeriesKey,
    int SeasonNumber,
    int EpisodeNumber,
    string Name,
    string StreamUrl,
    string? StillUrl = null,
    string? Plot = null,
    int? DurationSecs = null,
    string? AirDate = null,
    string? ContainerExt = null,
    string? HttpHeaders = null,
    string? DrmConfig = null,
    string? ManifestType = null);

public sealed record VodCategoryInfo(string Name, string ProviderName, int Count, bool Locked = false);

/// <summary>Filters applied by the Movies/Series screens.</summary>
public static class VodCategoryKeys
{
    public const string All = "";
    public const string Favorites = "__favorites__";
    public const string History = "__history__";

    public static bool IsSpecial(string category) =>
        string.Equals(category, Favorites, StringComparison.Ordinal) ||
        string.Equals(category, History, StringComparison.Ordinal);
}

public sealed record VodFilter(
    VodKind Kind,
    string Category = "",
    string Search = "",
    VodSort Sort = VodSort.Provider,
    long ProfileId = 1,
    int Offset = 0,
    int Limit = 240,
    IReadOnlySet<string>? UnlockedCategories = null,
    bool KidsOnly = false,
    /// <summary>
    /// True only for the library's global search (All categories + typed term), which runs over
    /// the Room FTS4 index like Mobile's <c>searchListFts</c>. Category-scoped, Favorites and
    /// History searches keep the folded-LIKE substring semantics of Mobile's folder DAOs.
    /// </summary>
    bool GlobalSearch = false);

public enum VodSpecialCategory
{
    None = 0,
    All = 1,
    Favorites = 2,
    History = 3
}

/// <summary>Resume state of a title or episode, in milliseconds.</summary>
public sealed record VodProgress(
    long ProfileId,
    string ItemKey,
    long PositionMs,
    long DurationMs,
    long UpdatedAtMs);

/// <summary>TMDB (or provider) enrichment cached beside the catalog.</summary>
public sealed record VodMetadata(
    string ItemKey,
    string? TmdbId = null,
    string? TitleArtUrl = null,
    string? BackdropUrl = null,
    string? Overview = null,
    string? GenresJson = null,
    string? CastJson = null,
    string? TrailerKey = null,
    double? Rating = null,
    int? Year = null,
    long FetchedAtMs = 0,
    string? LogoUrl = null);

public enum VodDownloadState
{
    Queued = 0,
    Downloading = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4
}

public sealed record VodDownload(
    long Id,
    string ItemKey,
    string Title,
    string Url,
    string TargetPath,
    VodDownloadState State,
    string? Error = null,
    long BytesDone = 0,
    long? BytesTotal = null,
    long AddedAtMs = 0,
    string? Provider = null,
    long SpeedBytesPerSec = 0,
    long? EtaSeconds = null,
    int Connections = 1);
