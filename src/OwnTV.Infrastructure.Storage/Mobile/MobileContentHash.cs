namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>One accumulated M3U episode used in Mobile's <c>episodesHash</c>.</summary>
public sealed record MobileM3uEpisodeHashInput(
    int Season,
    int Episode,
    string Title,
    string StreamUrl,
    string? HttpHeaders = null,
    string? DrmConfig = null,
    string? ManifestType = null,
    string? Logo = null);

/// <summary>
/// OwnTV Mobile <c>computeContentHash</c> for Channel/Movie/Series. Hash semantics match Kotlin
/// <c>java.util.Objects.hash</c>; fields outside Mobile's provider-content hash (ordering, local
/// ids, timestamps on output) are intentionally not included.
/// </summary>
public static class MobileContentHash
{
    public static int Channel(ChannelEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        var baseHash = KotlinJavaHash.Hash(
            entity.SourceId,
            entity.CategoryId,
            entity.Name,
            entity.LogoUrl,
            entity.StreamUrl,
            entity.EpgChannelId,
            entity.Number,
            entity.RemoteId,
            entity.Catchup,
            entity.CatchupDays,
            entity.CatchupSource);

        int withV43;
        if (entity.CatchupType is null &&
            entity.HttpHeaders is null &&
            entity.DrmConfig is null &&
            entity.ManifestType is null &&
            entity.DirectSource is null)
        {
            withV43 = baseHash;
        }
        else
        {
            var withV26 = KotlinJavaHash.Hash(baseHash, entity.CatchupType, entity.HttpHeaders);
            var withDrm = entity.DrmConfig is null ? withV26 : KotlinJavaHash.Hash(withV26, entity.DrmConfig);
            withV43 = entity.ManifestType is null && entity.DirectSource is null
                ? withDrm
                : KotlinJavaHash.Hash(withDrm, entity.ManifestType, entity.DirectSource);
        }

        var withV49 = entity.CatchupCorrectionMin == 0
            ? withV43
            : KotlinJavaHash.Hash(withV43, entity.CatchupCorrectionMin);
        return entity.ProviderName is null ? withV49 : KotlinJavaHash.Hash(withV49, entity.ProviderName);
    }

    public static int Movie(MovieEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        var baseHash = KotlinJavaHash.Hash(
            entity.SourceId,
            entity.CategoryId,
            entity.Name,
            entity.PosterUrl,
            entity.BackdropUrl,
            entity.Year,
            entity.Rating,
            entity.DurationSecs,
            entity.Plot,
            entity.StreamUrl,
            entity.ContainerExt,
            entity.RemoteId,
            entity.AddedAt);

        if (entity.HttpHeaders is null && entity.DrmConfig is null && entity.ManifestType is null)
        {
            return baseHash;
        }

        var withHeaders = KotlinJavaHash.Hash(baseHash, entity.HttpHeaders);
        var withDrm = entity.DrmConfig is null ? withHeaders : KotlinJavaHash.Hash(withHeaders, entity.DrmConfig);
        return entity.ManifestType is null ? withDrm : KotlinJavaHash.Hash(withDrm, entity.ManifestType);
    }

    public static int Series(SeriesEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        return KotlinJavaHash.Hash(
            entity.SourceId,
            entity.CategoryId,
            entity.Name,
            entity.PosterUrl,
            entity.BackdropUrl,
            entity.Year,
            entity.Rating,
            entity.Plot,
            entity.RemoteId,
            entity.AddedAt);
    }

    /// <summary>Mobile M3U <c>episodesHash</c> for one accumulated show.</summary>
    public static int M3uEpisodesHash(IEnumerable<MobileM3uEpisodeHashInput> episodes)
    {
        ArgumentNullException.ThrowIfNull(episodes);

        var acc = 0;
        foreach (var episode in episodes)
        {
            var baseHash = KotlinJavaHash.Hash(episode.Season, episode.Episode, episode.Title, episode.StreamUrl);
            var withHeaders = episode.HttpHeaders is null ? baseHash : KotlinJavaHash.Hash(baseHash, episode.HttpHeaders);
            var withDrm = episode.DrmConfig is null ? withHeaders : KotlinJavaHash.Hash(withHeaders, episode.DrmConfig);
            var withManifest = episode.ManifestType is null ? withDrm : KotlinJavaHash.Hash(withDrm, episode.ManifestType);
            var withLogo = episode.Logo is null ? withManifest : KotlinJavaHash.Hash(withManifest, episode.Logo);
            acc = unchecked(31 * acc + withLogo);
        }

        return acc;
    }

    /// <summary>Mobile M3U series total: <c>Objects.hash(Series.computeContentHash, sortOrder, episodesHash)</c>.</summary>
    public static int M3uSeries(SeriesEntity entity, int sortOrder, IEnumerable<MobileM3uEpisodeHashInput> episodes)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return KotlinJavaHash.Hash(Series(entity), sortOrder, M3uEpisodesHash(episodes));
    }
}
