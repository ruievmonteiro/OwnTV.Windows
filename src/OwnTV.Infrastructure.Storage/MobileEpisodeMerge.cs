using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Result of matching freshly fetched episodes against stored rows. Mobile <c>EpisodeMergePlan</c>.</summary>
public sealed record MobileEpisodeMergePlan(
    IReadOnlyList<EpisodeEntity> Inserts,
    IReadOnlyList<EpisodeEntity> Updates,
    IReadOnlyList<long> DeleteIds);

/// <summary>
/// OwnTV Mobile <c>planEpisodeMerge</c>: preserve integer row ids, match by provider <c>remoteId</c>
/// when non-blank else <c>(seasonNumber,episodeNumber)</c>, merge <c>airDateMs</c> nulls with existing,
/// skip no-op writes, remove stale + duplicate rows, insert with id 0.
/// </summary>
public static class MobileEpisodeMerge
{
    public const long EpisodeCacheTtlMs = 6 * 60 * 60 * 1000;

    public static bool ShouldRefreshEpisodes(
        int cachedCount,
        long episodesSyncedAt,
        long now,
        long ttlMs = EpisodeCacheTtlMs)
    {
        if (cachedCount <= 0)
        {
            return true;
        }

        if (episodesSyncedAt <= 0)
        {
            return true;
        }

        var age = now - episodesSyncedAt;
        return age < 0 || age >= ttlMs; // Mobile `age !in 0 until ttlMs`.
    }

    public static MobileEpisodeMergePlan Plan(IReadOnlyList<EpisodeEntity> existing, IReadOnlyList<EpisodeEntity> incoming)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(incoming);

        var byKey = new Dictionary<string, EpisodeEntity>(StringComparer.Ordinal);
        var duplicateIds = new List<long>();
        foreach (var row in existing)
        {
            var key = MergeKey(row);
            if (!byKey.TryAdd(key, row))
            {
                duplicateIds.Add(row.Id); // duplicate extra copy, never overwrite first.
            }
        }

        var inserts = new List<EpisodeEntity>();
        var updates = new List<EpisodeEntity>();
        var kept = new HashSet<long>();
        foreach (var row in incoming)
        {
            var key = MergeKey(row);
            if (!byKey.TryGetValue(key, out var current))
            {
                var insert = Copy(row);
                insert.Id = 0;
                inserts.Add(insert);
                continue;
            }

            kept.Add(current.Id);
            var merged = Copy(row);
            merged.Id = current.Id;
            merged.AirDateMs ??= current.AirDateMs; // provider cannot erase an existing (e.g. TMDB) date.
            if (!EpisodeEquals(merged, current))
            {
                updates.Add(merged);
            }
        }

        var deleteIds = duplicateIds
            .Concat(existing.Select(row => row.Id).Where(id => !kept.Contains(id) && !duplicateIds.Contains(id)))
            .Distinct()
            .ToList();

        return new MobileEpisodeMergePlan(inserts, updates, deleteIds);
    }

    public static string MergeKey(EpisodeEntity row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return string.IsNullOrWhiteSpace(row.RemoteId)
            ? $"s{row.SeasonNumber}e{row.EpisodeNumber}"
            : row.RemoteId!;
    }

    public static EpisodeEntity Copy(EpisodeEntity source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new EpisodeEntity
        {
            Id = source.Id,
            SeriesId = source.SeriesId,
            SeasonId = source.SeasonId,
            SeasonNumber = source.SeasonNumber,
            EpisodeNumber = source.EpisodeNumber,
            Name = source.Name,
            Plot = source.Plot,
            StreamUrl = source.StreamUrl,
            DurationSecs = source.DurationSecs,
            ContainerExt = source.ContainerExt,
            RemoteId = source.RemoteId,
            HttpHeaders = source.HttpHeaders,
            DrmConfig = source.DrmConfig,
            ManifestType = source.ManifestType,
            AirDateMs = source.AirDateMs,
            ImageUrl = source.ImageUrl,
        };
    }

    public static bool EpisodeEquals(EpisodeEntity left, EpisodeEntity right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        return left.Id == right.Id &&
            left.SeriesId == right.SeriesId &&
            left.SeasonId == right.SeasonId &&
            left.SeasonNumber == right.SeasonNumber &&
            left.EpisodeNumber == right.EpisodeNumber &&
            left.Name == right.Name &&
            left.Plot == right.Plot &&
            left.StreamUrl == right.StreamUrl &&
            left.DurationSecs == right.DurationSecs &&
            left.ContainerExt == right.ContainerExt &&
            left.RemoteId == right.RemoteId &&
            left.HttpHeaders == right.HttpHeaders &&
            left.DrmConfig == right.DrmConfig &&
            left.ManifestType == right.ManifestType &&
            left.AirDateMs == right.AirDateMs &&
            left.ImageUrl == right.ImageUrl;
    }
}
