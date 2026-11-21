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

public interface IChannelQuery
{
    IAsyncEnumerable<Channel> StreamAsync(ChannelFilter filter, CancellationToken ct);
}

public interface IProgrammeQuery
{
    IAsyncEnumerable<Programme> StreamAsync(GuideWindow window, CancellationToken ct);
}
