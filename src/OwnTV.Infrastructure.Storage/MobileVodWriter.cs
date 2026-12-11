using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Mobile-parity VOD writer. Legacy <c>vod_titles(kind=Movie/Series)</c> + <c>vod_episodes</c> maps
/// to <c>movies</c>, <c>series</c>, <c>seasons</c>, <c>episodes</c>. Source + remote id preserves
/// integer ids; conflict updates never recreate them. Legacy-only data is kept in versioned
/// <c>windows_movie_extensions</c>, <c>windows_series_extensions</c>, <c>windows_episode_extensions</c>.
/// All operations are atomic and composable in an outer <see cref="MobileTransactions" />.
/// </summary>
public sealed class MobileVodWriter(MobileDatabase database) : OwnTV.Core.Ports.IVodWriter
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public Task<VodImportResult> ReplaceSourceAsync(
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct = default) =>
        RunAtomicAsync((connection, token) => ReplaceSourceCoreAsync(connection, sourceId, providerName, titles, episodes, token), ct);

    /// <summary>VOD-only replacement on an existing transaction/connection; caller owns outer commit.</summary>
    public Task<VodImportResult> ReplaceSourceOnConnectionAsync(
        SqliteConnection connection,
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct = default) =>
        ReplaceSourceCoreAsync(connection, sourceId, providerName, titles, episodes, ct);

    private static async Task<VodImportResult> ReplaceSourceCoreAsync(
        SqliteConnection connection,
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(episodes);
        await DeleteSourceCoreAsync(connection, sourceId, ct).ConfigureAwait(false);
        await WriteTitlesAsync(connection, sourceId, providerName, titles, ct).ConfigureAwait(false);
        await WriteEpisodesAsync(connection, sourceId, episodes, ct).ConfigureAwait(false);
        return Result(titles, episodes);
    }

    public Task<VodImportResult> UpsertSourceAsync(
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct = default,
        bool prune = true,
        bool pruneEpisodes = true) =>
        RunAtomicAsync((connection, token) => UpsertSourceCoreAsync(connection, sourceId, providerName, titles, episodes, token, prune, pruneEpisodes), ct);

    /// <summary>Full VOD upsert on an existing transaction/connection; caller owns outer commit.</summary>
    public Task<VodImportResult> UpsertSourceOnConnectionAsync(
        SqliteConnection connection,
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct = default,
        bool prune = true,
        bool pruneEpisodes = true) =>
        UpsertSourceCoreAsync(connection, sourceId, providerName, titles, episodes, ct, prune, pruneEpisodes);

    private static async Task<VodImportResult> UpsertSourceCoreAsync(
        SqliteConnection connection,
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct,
        bool prune,
        bool pruneEpisodes)
    {
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(episodes);
        await WriteTitlesAsync(connection, sourceId, providerName, titles, ct).ConfigureAwait(false);
        await WriteEpisodesAsync(connection, sourceId, episodes, ct).ConfigureAwait(false);
        if (prune) { await PruneAsync(connection, sourceId, titles, episodes, ct, pruneEpisodes).ConfigureAwait(false); }
        return Result(titles, episodes);
    }

    public Task<VodImportResult> UpsertTitleSectionAsync(
        long sourceId,
        string providerName,
        VodKind kind,
        IReadOnlyList<VodTitle> titles,
        CancellationToken ct = default,
        bool prune = true) =>
        RunAtomicAsync(async (connection, token) =>
        {
            var sectionTitles = titles.Where(title => title.Kind == kind).ToList();
            await WriteTitlesAsync(connection, sourceId, providerName, sectionTitles, token).ConfigureAwait(false);
            if (prune)
            {
                await PruneTitleSectionAsync(connection, sourceId, kind, sectionTitles.Select(title => title.Key.NativeId).ToArray(), token).ConfigureAwait(false);
            }

            return new VodImportResult(sectionTitles.Count, 0, sectionTitles.Select(title => title.CategoryName).Distinct(StringComparer.Ordinal).Count());
        }, ct);

    public Task UpsertEpisodesAsync(long sourceId, IReadOnlyList<VodEpisode> episodes, CancellationToken ct = default) =>
        RunAtomicAsync((connection, token) => WriteEpisodesAsync(connection, sourceId, episodes, token), ct);

    public async Task InvalidateEpisodeCachesAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("UPDATE series SET episodesSyncedAt = 0 WHERE sourceId = $source").Bind("$source", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkEpisodesSyncedAsync(VodKey seriesKey, long atMs, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection
            .Command("UPDATE series SET episodesSyncedAt = $at WHERE sourceId = $source AND remoteId = $remote")
            .Bind("$at", atMs).Bind("$source", seriesKey.SourceId).Bind("$remote", seriesKey.NativeId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public Task DeleteEpisodesAsync(VodKey seriesKey, IReadOnlyList<string> nativeIds, CancellationToken ct = default) =>
        RunAtomicAsync(async (connection, token) =>
        {
            if (nativeIds.Count == 0)
            {
                return;
            }

            var seriesId = await FindSeriesIdAsync(connection, seriesKey.SourceId, seriesKey.NativeId, token).ConfigureAwait(false);
            if (seriesId is null)
            {
                return;
            }

            foreach (var nativeId in nativeIds.Distinct(StringComparer.Ordinal))
            {
                await using var command = connection.Command("DELETE FROM episodes WHERE seriesId = $series AND remoteId = $remote")
                    .Bind("$series", seriesId.Value).Bind("$remote", nativeId);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct);

    public Task DeleteSourceAsync(long sourceId, CancellationToken ct = default) =>
        RunAtomicAsync((connection, token) => DeleteSourceCoreAsync(connection, sourceId, token), ct);

    private async Task<T> RunAtomicAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> body, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, body, ct).ConfigureAwait(false);
    }

    private async Task RunAtomicAsync(Func<SqliteConnection, CancellationToken, Task> body, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, body, ct).ConfigureAwait(false);
    }

    private static VodImportResult Result(IReadOnlyList<VodTitle> titles, IReadOnlyList<VodEpisode> episodes) =>
        new(titles.Count, episodes.Count, titles.Select(title => title.CategoryName).Distinct(StringComparer.Ordinal).Count());

    private static async Task WriteTitlesAsync(
        SqliteConnection connection,
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        CancellationToken ct)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var order = 0;
        foreach (var title in titles)
        {
            var currentOrder = order++;
            var categoryId = await EnsureCategoryAsync(connection, sourceId, title.Kind, title.CategoryName, currentOrder, title.CategoryRemoteId, title.CategorySortOrder, ct).ConfigureAwait(false);
            var remoteId = title.Key.NativeId;
            var nameKey = CatalogConversions.NameKey(title.Name);
            var nameSearch = CatalogConversions.NameSearch(title.Name);
            var sortKey = CatalogConversions.LegacySortKey(title.Name);
            var addedAt = title.AddedAtMs == 0 ? nowMs : title.AddedAtMs;
            var effectiveProviderName = string.IsNullOrWhiteSpace(title.ProviderName) ? providerName : title.ProviderName;

            if (title.Kind == VodKind.Movie)
            {
                await WriteMovieAsync(connection, sourceId, title, categoryId, remoteId, nameKey, nameSearch, sortKey, currentOrder, addedAt, effectiveProviderName, ct).ConfigureAwait(false);
            }
            else
            {
                await WriteSeriesAsync(connection, sourceId, title, categoryId, remoteId, nameKey, nameSearch, sortKey, currentOrder, addedAt, effectiveProviderName, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task WriteMovieAsync(
        SqliteConnection connection, long sourceId, VodTitle title, long? categoryId, string remoteId,
        string nameKey, string nameSearch, string sortKey, int sortOrder, long addedAt, string? providerName, CancellationToken ct)
    {
        _ = nameKey; // ChannelEntity-style setter derives it on Name; MovieEntity.Name sets NameKey.
        var existingId = await FindMovieIdAsync(connection, sourceId, remoteId, ct).ConfigureAwait(false);
        var existing = existingId is null ? null : await MovieDao.GetByIdAsync(connection, existingId.Value, ct).ConfigureAwait(false);
        var entity = existing ?? new MovieEntity();

        entity.SourceId = sourceId;
        entity.CategoryId = categoryId;
        entity.Name = title.Name;
        entity.PosterUrl = title.PosterUrl;
        entity.BackdropUrl = title.BackdropUrl;
        entity.Year = title.Year;
        entity.Rating = title.Rating;
        entity.DurationSecs = title.DurationSecs;
        entity.Plot = title.Plot;
        entity.StreamUrl = title.StreamUrl;
        entity.RemoteId = remoteId;
        entity.AddedAt = addedAt;
        entity.SortOrder = sortOrder;
        entity.ContentHash = MobileContentHash.Movie(entity);
        // Never invent provider canonical metadata; preserve it on update; Room requires NOT NULL only.
        entity.CanonicalTitle = existing?.CanonicalTitle ?? string.Empty;
        entity.TitleSignature = existing?.TitleSignature ?? string.Empty;
        entity.ParsedYear = existing?.ParsedYear ?? title.Year;
        entity.ProviderLanguage = existing?.ProviderLanguage;
        entity.QualityRank = existing?.QualityRank ?? 0;
        entity.AdvertisedCapabilities = existing?.AdvertisedCapabilities;
        entity.ContainerExt = title.ContainerExt ?? existing?.ContainerExt;
        entity.HttpHeaders = title.HttpHeaders ?? existing?.HttpHeaders;
        entity.DrmConfig = title.DrmConfig ?? existing?.DrmConfig;
        entity.ManifestType = title.ManifestType ?? existing?.ManifestType;
        entity.ContentHash = MobileContentHash.Movie(entity); // contentHash after preserved provider fields.

        long id;
        if (existing is null)
        {
            id = (await MovieDao.InsertAllNormalizedAsync(connection, [entity], ct).ConfigureAwait(false))[0];
        }
        else
        {
            await MovieDao.UpdateAllNormalizedAsync(connection, [entity], ct).ConfigureAwait(false);
            id = existing.Id;
        }

        await UpsertMovieExtensionAsync(connection, id, nameSearch, sortKey, providerName, title.GenresJson, ct).ConfigureAwait(false);
    }

    private static async Task WriteSeriesAsync(
        SqliteConnection connection, long sourceId, VodTitle title, long? categoryId, string remoteId,
        string nameKey, string nameSearch, string sortKey, int sortOrder, long addedAt, string? providerName, CancellationToken ct)
    {
        _ = nameKey; // SeriesEntity.Name sets nameKey on Name.
        var existing = await SeriesDao.FindSeriesByRemoteAsync(connection, sourceId, remoteId, ct).ConfigureAwait(false);
        var entity = existing ?? new SeriesEntity();

        entity.SourceId = sourceId;
        entity.CategoryId = categoryId;
        entity.Name = title.Name;
        entity.PosterUrl = title.PosterUrl;
        entity.BackdropUrl = title.BackdropUrl;
        entity.Year = title.Year;
        entity.Rating = title.Rating;
        entity.Plot = title.Plot;
        entity.RemoteId = remoteId;
        entity.SortOrder = sortOrder;
        entity.AddedAt = addedAt;
        entity.EpisodesSyncedAt = existing?.EpisodesSyncedAt ?? 0; // invalidation is explicit, not accidental.
        entity.CanonicalTitle = existing?.CanonicalTitle ?? string.Empty; // no invented canonical title.
        entity.TitleSignature = existing?.TitleSignature ?? string.Empty;
        entity.ParsedYear = existing?.ParsedYear ?? title.Year;
        entity.ProviderLanguage = existing?.ProviderLanguage;
        entity.QualityRank = existing?.QualityRank ?? 0;
        entity.AdvertisedCapabilities = existing?.AdvertisedCapabilities;
        entity.ContentHash = MobileContentHash.Series(entity);

        long id;
        if (existing is null)
        {
            id = (await SeriesDao.InsertSeriesNormalizedAsync(connection, [entity], ct).ConfigureAwait(false))[0];
        }
        else
        {
            await SeriesDao.UpdateSeriesNormalizedAsync(connection, [entity], ct).ConfigureAwait(false);
            id = existing.Id;
        }

        await UpsertSeriesExtensionAsync(connection, id, nameSearch, sortKey, providerName, title.StreamUrl, ct).ConfigureAwait(false);
    }

    private static async Task WriteEpisodesAsync(SqliteConnection connection, long sourceId, IReadOnlyList<VodEpisode> episodes, CancellationToken ct)
    {
        var preparedEpisodes = await ApplyEpisodeStillsAsync(connection, sourceId, episodes, ct).ConfigureAwait(false);
        foreach (var item in preparedEpisodes)
        {
            var seriesId = await FindSeriesIdAsync(connection, sourceId, item.SeriesKey.NativeId, ct).ConfigureAwait(false);
            if (seriesId is null)
            {
                throw new InvalidOperationException($"Series '{item.SeriesKey.NativeId}' does not exist for source {sourceId}.");
            }

            var seasonId = await EnsureSeasonAsync(connection, seriesId.Value, item.SeasonNumber, ct).ConfigureAwait(false);
            var nameSearch = CatalogConversions.NameSearch(item.Name);
            var sortKey = item.SeasonNumber.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + "." +
                          item.EpisodeNumber.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
            var airDateMs = CatalogConversions.AirDateToUnixMs(item.AirDate);
            var airDateOriginal = string.IsNullOrWhiteSpace(item.AirDate) ? null : item.AirDate;
            var remoteId = string.IsNullOrWhiteSpace(item.NativeId) ? null : item.NativeId;

            long? existingId = null;
            long? existingAirDateMs = null;
            if (remoteId is not null)
            {
                await using var find = connection.Command("SELECT id, airDateMs FROM episodes WHERE seriesId = $series AND remoteId = $remote LIMIT 1")
                    .Bind("$series", seriesId.Value).Bind("$remote", remoteId);
                await using var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    existingId = reader.GetInt64(0);
                    existingAirDateMs = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                }
            }
            else
            {
                await using var find = connection.Command("""
                    SELECT id, airDateMs FROM episodes WHERE seriesId = $series
                      AND (remoteId IS NULL OR remoteId = '')
                      AND seasonNumber = $season AND episodeNumber = $episode LIMIT 1
                    """).Bind("$series", seriesId.Value).Bind("$season", item.SeasonNumber).Bind("$episode", item.EpisodeNumber);
                await using var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    existingId = reader.GetInt64(0);
                    existingAirDateMs = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                }
            }

            airDateMs ??= existingAirDateMs; // incoming null never blanks an existing date.
            if (existingId is null)
            {
                await using var insert = connection.Command("""
                    INSERT INTO episodes (
                        seriesId, seasonId, seasonNumber, episodeNumber, name, plot, streamUrl, durationSecs,
                        remoteId, airDateMs, imageUrl, containerExt, httpHeaders, drmConfig, manifestType)
                    VALUES ($series, $season, $seasonNumber, $episodeNumber, $name, $plot, $stream, $duration,
                        $remote, $airDateMs, $imageUrl, $containerExt, $httpHeaders, $drmConfig, $manifestType)
                    RETURNING id;
                    """)
                    .Bind("$series", seriesId.Value).Bind("$season", seasonId)
                    .Bind("$seasonNumber", item.SeasonNumber).Bind("$episodeNumber", item.EpisodeNumber)
                    .Bind("$name", item.Name).Bind("$plot", item.Plot).Bind("$stream", item.StreamUrl)
                    .Bind("$duration", item.DurationSecs).Bind("$remote", remoteId).Bind("$airDateMs", airDateMs)
                    .Bind("$imageUrl", item.StillUrl)
                    .Bind("$containerExt", item.ContainerExt)
                    .Bind("$httpHeaders", item.HttpHeaders)
                    .Bind("$drmConfig", item.DrmConfig)
                    .Bind("$manifestType", item.ManifestType);
                var newId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
                await UpsertEpisodeExtensionAsync(connection, newId, nameSearch, sortKey, airDateOriginal, ct).ConfigureAwait(false);
                continue;
            }

            await using (var update = connection.Command("""
                UPDATE episodes SET seasonId = $season, seasonNumber = $seasonNumber, episodeNumber = $episodeNumber,
                    name = $name, plot = $plot, streamUrl = $stream, durationSecs = $duration,
                    airDateMs = $airDateMs, imageUrl = $imageUrl,
                    containerExt = COALESCE($containerExt, containerExt),
                    httpHeaders = COALESCE($httpHeaders, httpHeaders),
                    drmConfig = COALESCE($drmConfig, drmConfig),
                    manifestType = COALESCE($manifestType, manifestType)
                WHERE id = $id;
                """)
                .Bind("$id", existingId.Value).Bind("$season", seasonId).Bind("$seasonNumber", item.SeasonNumber)
                .Bind("$episodeNumber", item.EpisodeNumber).Bind("$name", item.Name).Bind("$plot", item.Plot)
                .Bind("$stream", item.StreamUrl).Bind("$duration", item.DurationSecs).Bind("$airDateMs", airDateMs)
                .Bind("$imageUrl", item.StillUrl)
                .Bind("$containerExt", item.ContainerExt)
                .Bind("$httpHeaders", item.HttpHeaders)
                .Bind("$drmConfig", item.DrmConfig)
                .Bind("$manifestType", item.ManifestType))
            { await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }

            await UpsertEpisodeExtensionAsync(connection, existingId.Value, nameSearch, sortKey, airDateOriginal, ct).ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<VodEpisode>> ApplyEpisodeStillsAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct)
    {
        if (episodes.Count == 0)
        {
            return episodes;
        }

        var prepared = new List<VodEpisode>();
        foreach (var group in episodes.GroupBy(episode => episode.SeriesKey.NativeId, StringComparer.Ordinal))
        {
            var seriesRemoteId = group.Key;
            var seriesId = await FindSeriesIdAsync(connection, sourceId, seriesRemoteId, ct).ConfigureAwait(false);
            var seriesEpisodes = group.ToList();
            if (seriesId is null)
            {
                prepared.AddRange(seriesEpisodes); // caller reports missing series; don't hide it.
                continue;
            }

            var showArt = new HashSet<string>(StringComparer.Ordinal);
            await using (var find = connection.Command("SELECT posterUrl, backdropUrl FROM series WHERE id = $id").Bind("$id", seriesId.Value))
            await using (var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (!reader.IsDBNull(0) && reader.GetString(0).Length > 0) { showArt.Add(reader.GetString(0)); }
                    if (!reader.IsDBNull(1) && reader.GetString(1).Length > 0) { showArt.Add(reader.GetString(1)); }
                }
            }

            prepared.AddRange(MobileEpisodeStills.KeepOwnVod(seriesEpisodes, showArt));
        }

        return prepared;
    }

    private static async Task PruneAsync(SqliteConnection connection, long sourceId, IReadOnlyList<VodTitle> titles, IReadOnlyList<VodEpisode> episodes, CancellationToken ct, bool pruneEpisodes = true)
    {
        // Legacy UpsertSourceAsync.PruneAsync has NO catalog-shrink guard. Kinds absent from incoming
        // titles are untouched. `PruneTitleSectionAsync` is the separate guarded per-kind operation.
        if (titles.Any(title => title.Kind == VodKind.Movie))
        {
            await PruneKindAsync(connection, sourceId, VodKind.Movie, titles.Where(title => title.Kind == VodKind.Movie).Select(title => title.Key.NativeId).ToArray(), ct).ConfigureAwait(false);
        }

        var incomingSeriesRemoteIds = titles.Where(title => title.Kind == VodKind.Series).Select(title => title.Key.NativeId).Distinct(StringComparer.Ordinal).ToList();
        if (incomingSeriesRemoteIds.Count == 0)
        {
            return;
        }

        await PruneKindAsync(connection, sourceId, VodKind.Series, incomingSeriesRemoteIds, ct).ConfigureAwait(false);
        if (!pruneEpisodes)
        {
            return; // title-section/series sync; episodes are untouched unless explicitly supplied + pruned.
        }

        foreach (var seriesRemoteId in incomingSeriesRemoteIds)
        {
            var seriesId = await FindSeriesIdAsync(connection, sourceId, seriesRemoteId, ct).ConfigureAwait(false);
            if (seriesId is null) { continue; }

            var incomingForSeries = episodes.Where(episode => episode.SeriesKey.NativeId == seriesRemoteId).ToList();
            var incomingKeys = incomingForSeries.Select(episode =>
                string.IsNullOrWhiteSpace(episode.NativeId)
                    ? $"s{episode.SeasonNumber}e{episode.EpisodeNumber}"
                    : episode.NativeId!).ToHashSet(StringComparer.Ordinal);

            var existingRows = new List<(long Id, string? RemoteId, int Season, int Episode)>();
            await using (var read = connection.Command("SELECT id, remoteId, seasonNumber, episodeNumber FROM episodes WHERE seriesId = $series").Bind("$series", seriesId.Value))
            await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    existingRows.Add((
                        reader.GetInt64(0),
                        reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.GetInt32(2),
                        reader.GetInt32(3)));
                }
            }

            var staleIds = existingRows.Where(row =>
                !incomingKeys.Contains(string.IsNullOrWhiteSpace(row.RemoteId) ? $"s{row.Season}e{row.Episode}" : row.RemoteId!)).Select(row => row.Id).ToList();
            foreach (var id in staleIds)
            {
                await using var delete = connection.Command("DELETE FROM episodes WHERE id = $id").Bind("$id", id);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task PruneKindAsync(SqliteConnection connection, long sourceId, VodKind kind, IReadOnlyList<string> incomingNativeIds, CancellationToken ct)
    {
        var table = kind == VodKind.Movie ? "movies" : "series";
        var incoming = incomingNativeIds.ToHashSet(StringComparer.Ordinal);
        var existing = new List<(long Id, string RemoteId)>();
        await using (var read = connection.Command($"SELECT id, remoteId FROM `{table}` WHERE sourceId = $source AND remoteId IS NOT NULL").Bind("$source", sourceId))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) { existing.Add((reader.GetInt64(0), reader.GetString(1))); }
        }

        var stale = existing.Where(row => !incoming.Contains(row.RemoteId)).Select(row => row.Id).ToList();
        if (!MobileCatalogShrink.ShouldPrune(existing.Count, stale.Count)) { return; } // Mobile CatalogShrink
        foreach (var id in stale)
        {
            await using var delete = connection.Command($"DELETE FROM `{table}` WHERE id = $id").Bind("$id", id);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task PruneTitleSectionAsync(SqliteConnection connection, long sourceId, VodKind kind, IReadOnlyList<string> incomingNativeIds, CancellationToken ct)
    {
        var table = kind == VodKind.Movie ? "movies" : "series";
        var incoming = incomingNativeIds.ToHashSet(StringComparer.Ordinal);
        var existing = new List<(long Id, string RemoteId)>();
        await using (var read = connection.Command($"SELECT id, remoteId FROM `{table}` WHERE sourceId = $source AND remoteId IS NOT NULL").Bind("$source", sourceId))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) { existing.Add((reader.GetInt64(0), reader.GetString(1))); }
        }

        var stale = existing.Where(row => !incoming.Contains(row.RemoteId)).ToList();
        if (!MobileCatalogShrink.ShouldPrune(existing.Count, stale.Count))
        {
            return; // OwnTV Mobile/Catalog catalog-shrink guard for per-kind replace.
        }

        foreach (var row in stale)
        {
            await using var delete = connection.Command($"DELETE FROM `{table}` WHERE id = $id").Bind("$id", row.Id);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task DeleteSourceCoreAsync(SqliteConnection connection, long sourceId, CancellationToken ct)
    {
        await using (var episodes = connection.Command("DELETE FROM episodes WHERE seriesId IN (SELECT id FROM series WHERE sourceId = $source)").Bind("$source", sourceId))
        { await episodes.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
        await using (var seasons = connection.Command("DELETE FROM seasons WHERE seriesId IN (SELECT id FROM series WHERE sourceId = $source)").Bind("$source", sourceId))
        { await seasons.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
        await using (var series = connection.Command("DELETE FROM series WHERE sourceId = $source").Bind("$source", sourceId))
        { await series.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
        await using (var movies = connection.Command("DELETE FROM movies WHERE sourceId = $source").Bind("$source", sourceId))
        { await movies.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
    }

    private static async Task<long?> FindMovieIdAsync(SqliteConnection connection, long sourceId, string remoteId, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT id FROM movies WHERE sourceId = $source AND remoteId = $remote LIMIT 1")
            .Bind("$source", sourceId).Bind("$remote", remoteId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long?> FindSeriesIdAsync(SqliteConnection connection, long sourceId, string remoteId, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT id FROM series WHERE sourceId = $source AND remoteId = $remote LIMIT 1")
            .Bind("$source", sourceId).Bind("$remote", remoteId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long?> EnsureCategoryAsync(
        SqliteConnection connection,
        long sourceId,
        VodKind kind,
        string name,
        int sortOrder,
        string? remoteId,
        int? categorySortOrder,
        CancellationToken ct)
    {
        var key = name ?? string.Empty;
        var remoteKey = string.IsNullOrWhiteSpace(remoteId) ? key : remoteId.Trim();
        var mediaType = kind == VodKind.Movie ? "MOVIE" : "SERIES";
        await using (var find = connection.Command("""
            SELECT id FROM categories
            WHERE sourceId = $source AND mediaType = $type AND (remoteId = $remote OR name = $name OR remoteId = $name)
            ORDER BY id LIMIT 1
            """).Bind("$source", sourceId).Bind("$type", mediaType).Bind("$remote", remoteKey).Bind("$name", key))
        {
            var existing = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (existing is not null and not DBNull)
            {
                var existingId = Convert.ToInt64(existing, System.Globalization.CultureInfo.InvariantCulture);
                if (categorySortOrder is { } providerOrder)
                {
                    await using var updateOrder = connection.Command("UPDATE categories SET sortOrder = $sortOrder WHERE id = $id")
                        .Bind("$sortOrder", providerOrder).Bind("$id", existingId);
                    await updateOrder.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                return existingId;
            }
        }

        await using (var insert = connection.Command("""
            INSERT INTO categories (sourceId, mediaType, name, remoteId, sortOrder) VALUES ($source, $type, $name, $remote, $sortOrder)
            ON CONFLICT(sourceId, mediaType, remoteId) DO NOTHING;
            """).Bind("$source", sourceId).Bind("$type", mediaType).Bind("$name", key).Bind("$remote", remoteKey).Bind("$sortOrder", categorySortOrder ?? sortOrder))
        { await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }

        await using var select = connection.Command("""
            SELECT id FROM categories
            WHERE sourceId = $source AND mediaType = $type AND (remoteId = $remote OR name = $name OR remoteId = $name)
            ORDER BY id LIMIT 1
            """).Bind("$source", sourceId).Bind("$type", mediaType).Bind("$remote", remoteKey).Bind("$name", key);
        var id = await select.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return id is null or DBNull ? null : Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long?> EnsureSeasonAsync(SqliteConnection connection, long seriesId, int seasonNumber, CancellationToken ct)
    {
        await using (var find = connection.Command("SELECT id FROM seasons WHERE seriesId = $series AND seasonNumber = $season LIMIT 1")
            .Bind("$series", seriesId).Bind("$season", seasonNumber))
        {
            var existing = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (existing is not null and not DBNull) { return Convert.ToInt64(existing, System.Globalization.CultureInfo.InvariantCulture); }
        }

        await using (var insert = connection.Command("INSERT INTO seasons (seriesId, seasonNumber, name, remoteId) VALUES ($series, $season, $name, NULL)")
            .Bind("$series", seriesId).Bind("$season", seasonNumber).Bind("$name", seasonNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        { await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }

        await using var id = connection.Command("SELECT id FROM seasons WHERE seriesId = $series AND seasonNumber = $season")
            .Bind("$series", seriesId).Bind("$season", seasonNumber);
        var value = await id.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task UpsertMovieExtensionAsync(SqliteConnection connection, long id, string nameSearch, string sortKey, string? providerName, string? genresJson, CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT INTO windows_movie_extensions (movieId, nameSearch, sortKey, providerName, genresJson)
            VALUES ($id, $nameSearch, $sortKey, $providerName, $genresJson)
            ON CONFLICT(movieId) DO UPDATE SET nameSearch=excluded.nameSearch, sortKey=excluded.sortKey, providerName=excluded.providerName, genresJson=excluded.genresJson
            """).Bind("$id", id).Bind("$nameSearch", nameSearch).Bind("$sortKey", sortKey).Bind("$providerName", providerName).Bind("$genresJson", genresJson);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertSeriesExtensionAsync(SqliteConnection connection, long id, string nameSearch, string sortKey, string? providerName, string? streamUrl, CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT INTO windows_series_extensions (seriesId, nameSearch, sortKey, providerName, streamUrl)
            VALUES ($id, $nameSearch, $sortKey, $providerName, $streamUrl)
            ON CONFLICT(seriesId) DO UPDATE SET nameSearch=excluded.nameSearch, sortKey=excluded.sortKey, providerName=excluded.providerName, streamUrl=excluded.streamUrl
            """).Bind("$id", id).Bind("$nameSearch", nameSearch).Bind("$sortKey", sortKey).Bind("$providerName", providerName).Bind("$streamUrl", streamUrl);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertEpisodeExtensionAsync(SqliteConnection connection, long id, string nameSearch, string sortKey, string? airDateOriginal, CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT INTO windows_episode_extensions (episodeId, nameSearch, sortKey, airDateOriginal)
            VALUES ($id, $nameSearch, $sortKey, $airDateOriginal)
            ON CONFLICT(episodeId) DO UPDATE SET nameSearch=excluded.nameSearch, sortKey=excluded.sortKey, airDateOriginal=COALESCE(excluded.airDateOriginal, windows_episode_extensions.airDateOriginal)
            """).Bind("$id", id).Bind("$nameSearch", nameSearch).Bind("$sortKey", sortKey).Bind("$airDateOriginal", airDateOriginal);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

}
