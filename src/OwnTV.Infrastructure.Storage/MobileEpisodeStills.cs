using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>OwnTV Mobile <c>EpisodeStills</c>: don't reuse show artwork or shared provider pictures as per-episode stills.</summary>
public static class MobileEpisodeStills
{
    public static IReadOnlyList<EpisodeEntity> KeepOwn(IReadOnlyList<EpisodeEntity> episodes, ISet<string>? showArt = null)
    {
        ArgumentNullException.ThrowIfNull(episodes);
        var art = showArt ?? new HashSet<string>(StringComparer.Ordinal);
        var uses = episodes
            .Where(e => e.ImageUrl is not null)
            .GroupBy(e => e.ImageUrl!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var output = new List<EpisodeEntity>(episodes.Count);
        foreach (var episode in episodes)
        {
            var copy = MobileEpisodeMerge.Copy(episode);
            if (copy.ImageUrl is null)
            {
                output.Add(copy);
                continue;
            }

            var url = copy.ImageUrl;
            if (uses.GetValueOrDefault(url, 0) > 1 || art.Contains(url))
            {
                copy.ImageUrl = null;
            }

            output.Add(copy);
        }

        return output;
    }

    public static string? UrlOrNull(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : null;
    }
}
