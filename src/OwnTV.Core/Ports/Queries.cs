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

public interface IChannelQuery
{
    IAsyncEnumerable<Channel> StreamAsync(ChannelFilter filter, CancellationToken ct);
}

public interface IProgrammeQuery
{
    IAsyncEnumerable<Programme> StreamAsync(GuideWindow window, CancellationToken ct);
}

public interface ICategoryQuery
{
    Task<IReadOnlyList<Category>> ListAsync(long? sourceId, CancellationToken ct);
}

public interface ICatalogStats
{
    Task<CatalogCounts> GetCountsAsync(CancellationToken ct);
}
