using System.Runtime.CompilerServices;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Profiles;

/// <summary>
/// Decorates channel reads with the active profile's parental policy. Nothing is deleted: a switch
/// back to an adult profile restores every category on the next query.
/// </summary>
public sealed class KidsChannelQuery(IChannelQuery inner, ICategoryQuery categories, Func<bool> isKids)
    : IChannelQuery
{
    public async IAsyncEnumerable<Channel> StreamAsync(
        ChannelFilter filter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var hidden = await HiddenAsync(ct).ConfigureAwait(false);
        if (hidden.Count == 0)
        {
            await foreach (var channel in inner.StreamAsync(filter, ct).ConfigureAwait(false))
            {
                yield return channel;
            }

            yield break;
        }

        await foreach (var channel in inner.StreamAsync(filter, ct).ConfigureAwait(false))
        {
            if (channel.CategoryId is long category && hidden.Contains(category))
            {
                continue;
            }

            yield return channel;
        }
    }

    public Task<IReadOnlyList<string>> ListEpgKeysAsync(CancellationToken ct = default) =>
        inner.ListEpgKeysAsync(ct);

    public async Task<IReadOnlyList<GuideChannel>> ListGuideChannelsAsync(
        long? categoryId,
        string? search,
        CancellationToken ct = default)
    {
        var channels = await inner.ListGuideChannelsAsync(categoryId, search, ct).ConfigureAwait(false);
        var hidden = await HiddenAsync(ct).ConfigureAwait(false);
        return hidden.Count == 0
            ? channels
            : channels.Where(channel => !hidden.Contains(channel.CategoryId)).ToArray();
    }

    public Task<IReadOnlyList<string>> ListEpgKeysAsync(long sourceId, CancellationToken ct = default) =>
        inner.ListEpgKeysAsync(sourceId, ct);

    public Task<IReadOnlyDictionary<string, string>> ListStalkerChannelIdsAsync(
        long sourceId,
        CancellationToken ct = default) =>
        inner.ListStalkerChannelIdsAsync(sourceId, ct);

    private async Task<HashSet<long>> HiddenAsync(CancellationToken ct)
    {
        if (!isKids())
        {
            return [];
        }

        var all = await categories.ListAsync(null, ct).ConfigureAwait(false);
        return AdultCategoryClassifier.HiddenCategoryIds(all, isKids: true);
    }
}
