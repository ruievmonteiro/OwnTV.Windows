using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

public sealed record ChannelFilter(
    long? SourceId,
    long? CategoryId,
    string? Search,
    int PageSize = 200,
    string? AfterKey = null);

public sealed record GuideWindow(
    IReadOnlyList<string> ChannelKeys,
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    int SlotMinutes = 15);

public sealed record CatalogCounts(int Sources, int Categories, int Channels);

/// <summary>How much catalog content one playlist has, used by the playlists list.</summary>
public sealed record SourceCounts(long SourceId, int Channels, int Movies, int Series);

/// <summary>
/// A channel row of the programme guide. <paramref name="EpgKey"/> is the EPG identity
/// stored in the catalog (the part of <c>native_id</c> before the separating '#').
/// </summary>
public sealed record GuideChannel(
    ChannelId Id,
    string Name,
    string EpgKey,
    long CategoryId,
    string? LogoUrl,
    string StreamUrl,
    bool IsRadio,
    string ProviderName = "",
    string CategoryName = "",
    string? DrmScheme = null);

public interface IChannelQuery
{
    IAsyncEnumerable<Channel> StreamAsync(ChannelFilter filter, CancellationToken ct);

    /// <summary>Distinct EPG keys (tvg-id) present in the catalog, without loading channels.</summary>
    Task<IReadOnlyList<string>> ListEpgKeysAsync(CancellationToken ct = default);

    /// <summary>
    /// Channels that can appear in the guide (those carrying an EPG key), optionally narrowed
    /// to one category or a name search. All matches are returned; the view virtualises rows.
    /// </summary>
    Task<IReadOnlyList<GuideChannel>> ListGuideChannelsAsync(
        long? categoryId,
        string? search,
        CancellationToken ct = default);

    /// <summary>EPG keys of a single catalog source.</summary>
    Task<IReadOnlyList<string>> ListEpgKeysAsync(long sourceId, CancellationToken ct = default);

    /// <summary>
    /// Maps Stalker channel ids to the EPG keys of one catalog source. The importer stores
    /// the id in <c>stream_url</c> and the EPG key as the <c>native_id</c> prefix, so the
    /// mapping can be recovered without contacting the portal.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> ListStalkerChannelIdsAsync(
        long sourceId,
        CancellationToken ct = default);
}

public interface IProgrammeQuery
{
    IAsyncEnumerable<Programme> StreamAsync(GuideWindow window, CancellationToken ct);

    /// <summary>Materialises a whole guide window (used by the grid's rows).</summary>
    Task<IReadOnlyList<Programme>> ListAsync(GuideWindow window, CancellationToken ct = default);
}

public interface ICategoryQuery
{
    Task<IReadOnlyList<Category>> ListAsync(long? sourceId, CancellationToken ct);

    /// <summary>Unfiltered categories, used when previewing a new regex rule.</summary>
    Task<IReadOnlyList<Category>> ListAllAsync(long? sourceId, CancellationToken ct);
}

public interface ICatalogStats
{
    Task<CatalogCounts> GetCountsAsync(CancellationToken ct);

    /// <summary>Counts visible to the library view: category regex, hidden items and locked categories apply.</summary>
    Task<IReadOnlyList<SourceCounts>> GetSourceCountsAsync(CancellationToken ct, long profileId = 1);
}
