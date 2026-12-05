using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Vod;

/// <summary>
/// Reverse matching of TMDB Trending candidates against the local VOD catalog. Titles are compared
/// after <see cref="TitleNormalizer"/> so provider prefixes, quality tags and years do not defeat the
/// match; the year must agree for movies and may differ by one for series.
/// </summary>
public sealed class TrendingMatcher(IVodQuery query)
{
    /// <summary>Minimum number of provider-playable items before the snapshot is worth publishing.</summary>
    public const int MinEligibleItems = 4;

    public const int MaxTotal = 10;
    public const int MaxPerMediaType = 10;

    private const int SearchLimit = 80;
    private const double AcceptThreshold = 0.9;
    private const double ExactTitleScore = 1.0;

    private readonly IVodQuery _query = query;

    private sealed record Match(TrendingCandidate Candidate, VodTitle Title, double Confidence, int Quality);

    /// <summary>
    /// Returns up to <see cref="MaxTotal"/> items, balanced 50/50 between movies and series while both
    /// sides still have matches, in Trending rank order.
    /// </summary>
    public async Task<IReadOnlyList<TrendingItem>> MatchAsync(
        IReadOnlyList<TrendingCandidate> candidates,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var matches = new List<Match>();
        foreach (var candidate in candidates.OrderBy(item => item.Rank))
        {
            ct.ThrowIfCancellationRequested();
            var match = await FindBestAsync(candidate, ct).ConfigureAwait(false);
            if (match is not null)
            {
                matches.Add(match);
            }
        }

        // One provider title may satisfy several candidates (same movie in two languages); keep the
        // best one, then ensure the same TMDB id is never listed twice.
        var byKey = new Dictionary<string, Match>(StringComparer.Ordinal);
        foreach (var match in matches)
        {
            var key = match.Title.Key.Value;
            if (!byKey.TryGetValue(key, out var existing) || match.Confidence > existing.Confidence)
            {
                byKey[key] = match;
            }
        }

        var unique = new List<Match>();
        var seenTmdb = new HashSet<(VodKind, int)>();
        foreach (var match in byKey.Values
                     .OrderByDescending(item => item.Confidence)
                     .ThenByDescending(item => item.Quality)
                     .ThenBy(item => item.Candidate.Rank))
        {
            if (seenTmdb.Add((match.Candidate.Kind, match.Candidate.TmdbId)))
            {
                unique.Add(match);
            }
        }

        var selected = Balance(unique);
        return selected
            .Select((match, index) => new TrendingItem(
                index,
                match.Candidate.Kind,
                match.Title.Key.Value,
                match.Candidate.TmdbId,
                match.Title.Name,
                match.Candidate.Year ?? match.Title.Year,
                match.Candidate.PosterUrl,
                match.Candidate.BackdropUrl,
                match.Candidate.Overview,
                match.Candidate.Rating,
                null,
                TrendingRank: match.Candidate.Rank))
            .ToArray();
    }

    private static IReadOnlyList<Match> Balance(IReadOnlyList<Match> matches)
    {
        var movies = matches.Where(item => item.Candidate.Kind == VodKind.Movie).Take(MaxPerMediaType).ToList();
        var series = matches.Where(item => item.Candidate.Kind == VodKind.Series).Take(MaxPerMediaType).ToList();

        var target = MaxTotal / 2;
        var takeMovies = Math.Min(movies.Count, target);
        var takeSeries = Math.Min(series.Count, target);

        // If one side cannot fill its half, let the other side use the remaining slots.
        if (takeMovies < target)
        {
            takeSeries = Math.Min(series.Count, MaxTotal - takeMovies);
        }

        if (takeSeries < target)
        {
            takeMovies = Math.Min(movies.Count, MaxTotal - takeSeries);
        }

        var result = new List<Match>(MaxTotal);
        var movieItems = movies.Take(takeMovies).ToArray();
        var seriesItems = series.Take(takeSeries).ToArray();
        for (var i = 0; i < Math.Max(movieItems.Length, seriesItems.Length) && result.Count < MaxTotal; i++)
        {
            if (i < movieItems.Length)
            {
                result.Add(movieItems[i]);
            }

            if (i < seriesItems.Length && result.Count < MaxTotal)
            {
                result.Add(seriesItems[i]);
            }
        }

        return result;
    }

    private async Task<Match?> FindBestAsync(TrendingCandidate candidate, CancellationToken ct)
    {
        var queries = new List<string> { candidate.Title };
        if (!string.IsNullOrWhiteSpace(candidate.OriginalTitle) &&
            !string.Equals(candidate.OriginalTitle, candidate.Title, StringComparison.OrdinalIgnoreCase))
        {
            queries.Add(candidate.OriginalTitle);
        }

        var candidateTitle = TextSearch.Fold(TitleNormalizer.Normalize(candidate.Title).Query);
        var candidateOriginal = string.IsNullOrWhiteSpace(candidate.OriginalTitle)
            ? null
            : TextSearch.Fold(TitleNormalizer.Normalize(candidate.OriginalTitle).Query);

        Match? best = null;
        foreach (var search in queries)
        {
            ct.ThrowIfCancellationRequested();
            var filter = new VodFilter(
                candidate.Kind,
                Search: search,
                Sort: VodSort.Provider,
                ProfileId: 1,
                Offset: 0,
                Limit: SearchLimit,
                UnlockedCategories: null,
                KidsOnly: false);
            var titles = await _query.ListAsync(filter, ct).ConfigureAwait(false);
            foreach (var title in titles)
            {
                var normalized = TitleNormalizer.Normalize(title.Name);
                var folded = TextSearch.Fold(normalized.Query);
                if (folded.Length == 0)
                {
                    continue;
                }

                var titleMatches = string.Equals(folded, candidateTitle, StringComparison.Ordinal) ||
                                   (candidateOriginal is not null &&
                                    string.Equals(folded, candidateOriginal, StringComparison.Ordinal));
                if (!titleMatches)
                {
                    continue;
                }

                var rowYear = title.Year ?? normalized.Year;
                if (candidate.Year is { } expected && rowYear is { } actual)
                {
                    var difference = Math.Abs(expected - actual);
                    if (candidate.Kind == VodKind.Movie && difference != 0)
                    {
                        continue;
                    }

                    if (candidate.Kind == VodKind.Series && difference > 1)
                    {
                        continue;
                    }
                }

                var quality = TitleNormalizer.QualityRank(title.Name);
                var confidence = ExactTitleScore + (candidate.Year is not null && rowYear == candidate.Year ? 0.05 : 0);
                if (confidence < AcceptThreshold)
                {
                    continue;
                }

                if (best is null ||
                    confidence > best.Confidence ||
                    (Math.Abs(confidence - best.Confidence) < 0.001 && quality > best.Quality))
                {
                    best = new Match(candidate, title, confidence, quality);
                }
            }
        }

        return best;
    }
}
