using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Vod;

/// <summary>Outcome of resolving a Home item key to a catalog title or a series episode.</summary>
public enum VodTargetStatus
{
    /// <summary>No title or verified series episode exists for the key.</summary>
    NotFound,

    /// <summary>The key identifies exactly one title or one series episode.</summary>
    Resolved,

    /// <summary>More than one series candidate contains the referenced episode.</summary>
    Ambiguous,

    /// <summary>
    /// A candidate series exists, but its episode cache was never completely populated
    /// (<c>episodesSyncedAt &lt;= 0</c>), so the absent episode cannot be treated as missing.
    /// </summary>
    IncompleteCache
}

/// <summary>
/// Resolved target for a Home item key. <see cref="Episode"/> is null for a direct title key;
/// when set, <see cref="Title"/> is the parent series and its key is the favorite/playback target.
/// </summary>
public sealed record VodTarget(
    VodTargetStatus Status,
    VodTitle? Title = null,
    VodEpisode? Episode = null)
{
    public bool IsResolved => Status == VodTargetStatus.Resolved && Title is not null;
}

/// <summary>
/// Single resolver from Home item keys to catalog targets. Uses only read operations on
/// <see cref="IVodQuery"/>. An exact title key always wins before any episode split; otherwise
/// every split of the native id after the source separator is checked, and a parent is accepted
/// only when its cached episode list actually contains the remaining episode id and no other
/// series candidate also matches.
/// </summary>
public sealed class VodTargetResolver(IVodQuery query)
{
    private readonly IVodQuery _query = query ?? throw new ArgumentNullException(nameof(query));

    public async Task<VodTarget> ResolveAsync(string itemKey, CancellationToken ct = default)
    {
        if (!VodKey.TryParse(itemKey, out var key))
        {
            return new VodTarget(VodTargetStatus.NotFound);
        }

        var exact = await _query.GetAsync(key, ct).ConfigureAwait(false);
        if (exact is not null)
        {
            return new VodTarget(VodTargetStatus.Resolved, exact);
        }

        var matches = new List<(VodTitle Series, VodEpisode Episode)>();
        var incompleteCandidate = false;
        var nativeId = key.NativeId;

        // The source id stays untouched; only boundaries inside the native id are candidates.
        for (var split = 1; split < nativeId.Length - 1; split++)
        {
            if (nativeId[split] != ':')
            {
                continue;
            }

            var seriesKey = new VodKey(key.SourceId, nativeId[..split]);
            var series = await _query.GetAsync(seriesKey, ct).ConfigureAwait(false);
            if (series is null || series.Kind != VodKind.Series)
            {
                continue;
            }

            var episodeId = nativeId[(split + 1)..];
            var episodes = await _query.ListEpisodesAsync(seriesKey, ct).ConfigureAwait(false);
            var episode = episodes.FirstOrDefault(item =>
                string.Equals(item.NativeId, episodeId, StringComparison.Ordinal));
            if (episode is not null)
            {
                matches.Add((series, episode));
                if (matches.Count > 1)
                {
                    return new VodTarget(VodTargetStatus.Ambiguous);
                }

                continue;
            }

            if (incompleteCandidate)
            {
                continue;
            }

            // A zero sync stamp means the episode cache is incomplete; absence from it cannot
            // prove that the episode does not exist.
            var syncedAt = await _query.GetEpisodesSyncedAtAsync(seriesKey, ct).ConfigureAwait(false);
            if (syncedAt <= 0)
            {
                incompleteCandidate = true;
            }
        }

        if (matches.Count == 1)
        {
            var (series, episode) = matches[0];
            return new VodTarget(VodTargetStatus.Resolved, series, episode);
        }

        return incompleteCandidate
            ? new VodTarget(VodTargetStatus.IncompleteCache)
            : new VodTarget(VodTargetStatus.NotFound);
    }
}
