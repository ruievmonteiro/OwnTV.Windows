using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

/// <summary>Read side of the video library.</summary>
public interface IVodQuery
{
    Task<IReadOnlyList<VodCategoryInfo>> ListCategoriesAsync(
        VodKind kind, bool kidsOnly = false, CancellationToken ct = default);

    Task<IReadOnlyList<VodTitle>> ListAsync(VodFilter filter, CancellationToken ct = default);

    Task<int> CountAsync(
        VodKind kind, string category, string search, bool kidsOnly = false, CancellationToken ct = default);

    /// <summary>Counts VOD categories and titles matching a pattern, ignoring the saved filter.</summary>
    Task<VodFilterCounts> CountMatchingCategoriesAsync(string? pattern, CancellationToken ct = default);

    Task<VodTitle?> GetAsync(VodKey key, CancellationToken ct = default);

    Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(VodKey seriesKey, CancellationToken ct = default);

    Task<long> GetEpisodesSyncedAtAsync(VodKey seriesKey, CancellationToken ct = default);

    Task<VodEpisode?> GetEpisodeAsync(string nativeId, CancellationToken ct = default);
}

/// <summary>Import side of the video library. Replaces the titles of one source atomically.</summary>
public interface IVodWriter
{
    Task<VodImportResult> ReplaceSourceAsync(
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct = default);

    /// <summary>Adds or refreshes episodes of an already imported series.</summary>
    Task UpsertEpisodesAsync(long sourceId, IReadOnlyList<VodEpisode> episodes, CancellationToken ct = default);

    Task DeleteEpisodesAsync(VodKey seriesKey, IReadOnlyList<string> nativeIds, CancellationToken ct = default);

    Task MarkEpisodesSyncedAsync(VodKey seriesKey, long atMs, CancellationToken ct = default);

    Task DeleteSourceAsync(long sourceId, CancellationToken ct = default);
}

public sealed record VodCatalogBatch(
    IReadOnlyList<VodTitle> Titles,
    IReadOnlyList<VodEpisode> Episodes,
    IReadOnlyList<string> Warnings)
{
    public VodCatalogBatch(IReadOnlyList<VodTitle> titles, IReadOnlyList<VodEpisode> episodes)
        : this(titles, episodes, [])
    {
    }
}

/// <summary>VOD rows written by an import, plus non-fatal catalogue problems worth showing.</summary>
public sealed record VodImportResult(
    int Titles,
    int Episodes,
    int Categories,
    IReadOnlyList<string> Warnings)
{
    public VodImportResult(int titles, int episodes, int categories)
        : this(titles, episodes, categories, [])
    {
    }
}

public sealed record VodFilterCounts(int Categories, int Titles);

public sealed record VodImportRequest(
    string SourceName,
    VodKind Kind,
    bool ReplaceExisting = true,
    IProgress<PlaylistImportProgress>? Progress = null,
    Stream? Content = null,
    string? FilePath = null,
    bool PruneMissing = true);

/// <summary>Imports movies or series from a provider into the local VOD catalog.</summary>
public interface IVodImporter
{
    Task<VodImportResult> ImportAsync(VodImportRequest request, CancellationToken ct = default);
}

/// <summary>Stalker VOD endpoints. Kept separate from the live-channel portal source.</summary>
public interface IStalkerVodSource : IDisposable
{
    string PortalUrl { get; }

    Task<VodCatalogBatch> ListAsync(VodKind kind, CancellationToken ct = default);

    /// <summary>Walks the VOD and series catalogues in one pass, splitting shows found among films.</summary>
    Task<VodCatalogBatch> ListAllAsync(
        CancellationToken ct = default,
        IProgress<PlaylistImportProgress>? progress = null);

    /// <summary>Reads one show's episodes on demand, as the mobile core does when a show is opened.</summary>
    Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(string nativeId, CancellationToken ct = default);

    /// <summary>
    /// Resolves one stored cmd to a playable URL via create_link. Direct-play cmds are returned
    /// as-is, except for series episodes (<paramref name="isEpisode"/>), which always resolve; an
    /// episode's number (<paramref name="episodeNumber"/>, from its catalog record) is minted into
    /// the create_link as <c>series=&lt;ep&gt;</c>, as in the Core. For a film, its native portal id
    /// (<paramref name="movieId"/>) triggers the Core file lookup before create_link.
    /// </summary>
    Task<string> ResolveStreamUrlAsync(string cmd, CancellationToken ct = default, bool isEpisode = false, int? episodeNumber = null, string? movieId = null);
}

/// <summary>Optional TMDB enrichment for movie and series posters, cast and trailers.</summary>
public interface ITmdbVodClient
{
    Task<VodMetadata?> FindAsync(string title, int? year, VodKind kind, CancellationToken ct = default);
}

/// <summary>Background queue for offline copies of VOD streams.</summary>
public interface IVodDownloadService
{
    event EventHandler? Changed;

    IReadOnlyList<VodDownload> Downloads { get; }

    Task<VodDownload> EnqueueAsync(
        string itemKey,
        string title,
        string url,
        CancellationToken ct = default,
        string? provider = null);

    Task PauseAsync(long id, CancellationToken ct = default);

    Task ResumeAsync(long id, CancellationToken ct = default);

    Task DeleteAsync(long id, CancellationToken ct = default);
}

/// <summary>Per-profile library state: favourites, resume positions, hidden titles and metadata.</summary>
public interface IVodLibraryStore
{
    Task<IReadOnlySet<string>> ListFavoritesAsync(long profileId, VodKind kind, CancellationToken ct = default);

    Task SetFavoriteAsync(long profileId, VodKind kind, string itemKey, bool favorite, CancellationToken ct = default);

    Task<IReadOnlySet<string>> ListHiddenAsync(long profileId, CancellationToken ct = default);

    Task SetHiddenAsync(long profileId, string itemKey, bool hidden, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, VodProgress>> ListProgressAsync(long profileId, CancellationToken ct = default);

    Task<VodProgress?> GetProgressAsync(long profileId, string itemKey, CancellationToken ct = default);

    Task SaveProgressAsync(VodProgress progress, CancellationToken ct = default);

    Task ClearProgressAsync(long profileId, string itemKey, CancellationToken ct = default);

    Task<IReadOnlyList<string>> ListHistoryAsync(long profileId, VodKind kind, int limit, CancellationToken ct = default);

    Task RecordHistoryAsync(long profileId, VodKind kind, string itemKey, CancellationToken ct = default);

    Task RemoveHistoryAsync(long profileId, string itemKey, CancellationToken ct = default);

    Task ClearHistoryAsync(long profileId, VodKind kind, CancellationToken ct = default);

    Task<VodMetadata?> GetMetadataAsync(string itemKey, CancellationToken ct = default);

    /// <summary>Bulk read used by the library grid to avoid one query per card.</summary>
    Task<IReadOnlyDictionary<string, VodMetadata>> ListMetadataAsync(
        IReadOnlyCollection<string> itemKeys,
        CancellationToken ct = default);

    Task SaveMetadataAsync(VodMetadata metadata, CancellationToken ct = default);

    Task<IReadOnlySet<string>> ListLockedCategoriesAsync(CancellationToken ct = default);

    Task SetCategoryLockedAsync(string category, bool locked, CancellationToken ct = default);

    Task<string?> GetSettingAsync(string key, CancellationToken ct = default);

    Task SetSettingAsync(string key, string? value, CancellationToken ct = default);
}

public interface IVodDownloadStore
{
    Task<IReadOnlyList<VodDownload>> ListAsync(CancellationToken ct = default);

    Task<VodDownload?> GetAsync(long id, CancellationToken ct = default);

    Task<VodDownload> AddAsync(VodDownload download, CancellationToken ct = default);

    Task UpdateAsync(VodDownload download, CancellationToken ct = default);

    Task DeleteAsync(long id, CancellationToken ct = default);
}
