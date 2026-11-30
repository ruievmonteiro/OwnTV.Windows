namespace OwnTV.Core.Domain;

/// <summary>
/// The order a show is watched in: regular seasons in turn, then Specials (season 0) after the
/// last of them. Mirrors Core 1.0.72's <c>EpisodeOrder</c>: sorting by season put Specials first,
/// so Play on an untouched show opened a years-later special instead of S1 E1.
/// </summary>
public static class EpisodeOrder
{
    private static int Rank(int season) => season == 0 ? int.MaxValue : season;

    public static IReadOnlyList<VodEpisode> Sort(IEnumerable<VodEpisode> episodes) => episodes
        .OrderBy(episode => Rank(episode.SeasonNumber))
        .ThenBy(episode => episode.EpisodeNumber)
        .ThenBy(episode => episode.Name, StringComparer.CurrentCulture)
        .ToArray();

    /// <summary>The season a show opens on: the first regular season, or Specials if that is all.</summary>
    public static int? OpeningSeason(IEnumerable<int> seasons)
    {
        var values = seasons.Where(season => season >= 0).ToArray();
        return values.Length == 0 ? null : values.MinBy(Rank);
    }

    /// <summary>The season after <paramref name="season"/> in watching order, skipping gaps.</summary>
    public static int? NextSeason(IEnumerable<int> seasons, int season)
    {
        var values = seasons.Where(value => value >= 0).Distinct().ToArray();
        var later = values.Where(value => Rank(value) > Rank(season)).ToArray();
        return later.Length == 0 ? null : later.MinBy(Rank);
    }

    /// <summary>True when this episode belongs to the Specials bucket.</summary>
    public static bool IsSpecial(VodEpisode episode) => episode.SeasonNumber == 0;
}
