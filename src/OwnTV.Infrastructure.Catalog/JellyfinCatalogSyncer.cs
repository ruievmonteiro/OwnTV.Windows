using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>Outcome of one Jellyfin catalog sync + progress pull.</summary>
public sealed record JellyfinSyncResult(
    long SourceId,
    int Movies,
    int Series,
    int Episodes,
    int ProgressRowsApplied,
    int HistoryRowsApplied);

/// <summary>
/// Jellyfin catalog sync (Core <c>JellyfinSyncer</c> + <c>JellyfinProgress.pull</c>), reusing the
/// existing atomic promotion seam: every page is fetched first with the client's strict paging
/// rules, so a failed or cancelled fetch promotes nothing; promotion itself is one transaction
/// (<see cref="MobileCatalogUnitOfWork"/>), idempotent by source+remote id, pruning only this
/// source's stale VOD/episode rows behind the shared shrink guard. The progress pull then
/// applies Core's newer-wins/tombstone rules for the one captured profile (kids profiles are
/// skipped) in a single transaction. The session/token is resolved from the 15.1 vault at sync
/// start and never persisted or logged.
/// </summary>
public sealed class JellyfinCatalogSyncer(
    MobileDatabase database,
    IJellyfinClient client,
    IRemoteServerConfigStore configs,
    ICredentialStore credentials)
{
    // Core JellyfinProgress UPSERT ... WHERE excluded.updatedAt > existing.updatedAt (newer wins).
    private const string UpsertProgressSql = """
        INSERT INTO playback_progress (profileId, mediaType, itemId, positionMs, durationMs, updatedAt)
        VALUES ($profileId, $mediaType, $itemId, $positionMs, $durationMs, $updatedAt)
        ON CONFLICT(profileId, mediaType, itemId) DO UPDATE SET
            positionMs = excluded.positionMs, durationMs = excluded.durationMs, updatedAt = excluded.updatedAt
        WHERE excluded.updatedAt > playback_progress.updatedAt
        """;

    private const string UpsertHistorySql = """
        INSERT INTO watch_history (profileId, mediaType, itemId, watchedAt) VALUES ($profileId, $mediaType, $itemId, $at)
        ON CONFLICT(profileId, mediaType, itemId) DO UPDATE SET watchedAt = excluded.watchedAt
        WHERE excluded.watchedAt > watch_history.watchedAt
        """;

    public async Task<JellyfinSyncResult> SyncAsync(
        long profileId, string configId, CancellationToken ct = default)
    {
        var config = await configs.GetAsync(profileId, configId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Remote server {configId} does not exist in profile {profileId}.");
        if (config.Kind != RemoteServerKind.Jellyfin)
        {
            throw new InvalidOperationException($"Remote server {configId} is not a Jellyfin source.");
        }

        var token = await credentials.GetAsync(config.CredentialTarget, ct).ConfigureAwait(false)
            ?? throw new CredentialMissingException(config.Kind, profileId, configId);
        var session = new JellyfinSession(
            config.UserId ?? throw new InvalidOperationException("Jellyfin config is missing its user id."),
            token,
            config.DeviceId);
        var serverUrl = config.ServerUrl ?? throw new InvalidOperationException("Jellyfin config is missing its server URL.");

        // ---- fetch everything first (strict paging; nothing promoted on failure/cancel) ----
        var libraries = await client.GetLibrariesAsync(serverUrl, session, ct).ConfigureAwait(false);
        var titles = new List<VodTitle>();
        var episodes = new List<VodEpisode>();
        foreach (var library in RelevantLibraries(libraries, "movies"))
        {
            var movies = await client.GetItemsAsync(serverUrl, session, library.Id, "Movie", ct).ConfigureAwait(false);
            titles.AddRange(movies.Select(item => ToTitle(serverUrl, item, VodKind.Movie, library)));
        }

        var seriesCount = 0;
        foreach (var library in RelevantLibraries(libraries, "tvshows"))
        {
            var shows = await client.GetItemsAsync(serverUrl, session, library.Id, "Series", ct).ConfigureAwait(false);
            seriesCount += shows.Count;
            titles.AddRange(shows.Select(item => ToTitle(serverUrl, item, VodKind.Series, library)));
            foreach (var show in shows)
            {
                var showEpisodes = await client.GetEpisodesAsync(serverUrl, session, show.Id, ct).ConfigureAwait(false);
                episodes.AddRange(showEpisodes
                    .Where(item => item.Index is not null && item.ParentIndex is not null)
                    .Select(item => ToEpisode(serverUrl, show, item)));
            }
        }

        // ---- promote atomically (existing importer seam; shrink-guarded prune inside) ----
        var descriptor = new CatalogSourceDescriptor(
            Name: new Uri(serverUrl).Host,
            Kind: "jellyfin",
            Url: serverUrl,
            Username: config.UserId,
            Password: null,
            PreserveProviderConfig: true,
            SyncLive: false,
            SyncMovies: true,
            SyncSeries: true);
        var promotion = await MobileCatalogUnitOfWork.PromoteSourceAsync(
            database,
            descriptor,
            liveChannels: null,
            vodTitles: titles,
            vodEpisodes: episodes,
            ct,
            replaceVod: false,
            pruneVod: true,
            replaceLive: false,
            preserveProviderConfig: true,
            profileIds: [profileId],
            pruneEpisodes: true).ConfigureAwait(false);

        // ---- progress pull for the captured profile only ----------------------------------
        var (progressRows, historyRows) = await PullProgressAsync(
            profileId, promotion.SourceId, serverUrl, session, ct).ConfigureAwait(false);
        return new JellyfinSyncResult(
            promotion.SourceId, titles.Count(t => t.Kind == VodKind.Movie), seriesCount, episodes.Count,
            progressRows, historyRows);
    }

    private async Task<(int Progress, int History)> PullProgressAsync(
        long profileId, long sourceId, string serverUrl, JellyfinSession session, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        if (await IsKidsProfileAsync(connection, profileId, ct).ConfigureAwait(false))
        {
            return (0, 0);
        }

        var watched = await client.GetWatchedItemsAsync(serverUrl, session, "Movie,Episode", "IsPlayed", ct)
            .ConfigureAwait(false);
        var resumable = await client.GetWatchedItemsAsync(serverUrl, session, "Movie,Episode", "IsResumable", ct)
            .ConfigureAwait(false);
        var pulled = watched.Concat(resumable)
            .GroupBy(item => item.Id, StringComparer.Ordinal)
            .Select(group => group.MaxBy(item => item.UserData?.LastPlayedAtMs ?? 0))
            .Where(item => item is not null && item.UserData?.LastPlayedAtMs is not null)
            .ToList();
        if (pulled.Count == 0)
        {
            return (0, 0);
        }

        var movieRows = await RemoteRowIdsAsync(connection, sourceId, "movies", ct).ConfigureAwait(false);
        var episodeRows = await EpisodeRowIdsAsync(connection, sourceId, ct).ConfigureAwait(false);

        var mapped = new List<JellyfinPulledProgress>();
        var identityByRow = new Dictionary<(JellyfinPullKind, long), string>();
        foreach (var item in pulled)
        {
            if (item is null || item.UserData is not { } data)
            {
                continue;
            }

            var at = data.LastPlayedAtMs!.Value;
            var length = (item.DurationSecs ?? 0) * 1000L;
            var isWatched = data.Played && data.PositionMs <= 0;
            var duration = isWatched ? Math.Max(length, 1) : length;
            var position = isWatched ? duration : data.PositionMs;
            if (item.Type == "Movie" && movieRows.TryGetValue(item.Id, out var movieId))
            {
                mapped.Add(new JellyfinPulledProgress(JellyfinPullKind.Movie, movieId, null, position, duration, at));
                identityByRow[(JellyfinPullKind.Movie, movieId)] = new VodKey(sourceId, item.Id).Value;
            }
            else if (item.Type == "Episode" && episodeRows.TryGetValue(item.Id, out var episode))
            {
                mapped.Add(new JellyfinPulledProgress(
                    JellyfinPullKind.Episode, episode.Id, episode.SeriesId, position, duration, at));
                identityByRow[(JellyfinPullKind.Episode, episode.Id)] =
                    new VodKey(sourceId, item.SeriesId ?? string.Empty).Value + ":" + item.Id;
            }
        }

        var storedProgress = await StoredTimesAsync(connection, profileId, progress: true, ct).ConfigureAwait(false);
        var storedHistory = await StoredTimesAsync(connection, profileId, progress: false, ct).ConfigureAwait(false);

        // Tombstones are prefetched so the planner's synchronous predicate stays a lookup.
        var tombstones = (await TombstoneDao.GetAllOnceAsync(connection, ct).ConfigureAwait(false))
            .Where(row => row.ProfileId == profileId)
            .ToDictionary(row => (row.Kind, row.Identity), row => row.DeletedAt);
        var plan = JellyfinProgressPlanner.PlanPull(
            mapped,
            storedProgress,
            storedHistory,
            savesHistory: _ => true, // no per-profile history switch on Windows yet (14.2 blocked item)
            deletedSince: (kind, pullKind, itemId, at) =>
                identityByRow.TryGetValue((pullKind, itemId), out var identity)
                && tombstones.TryGetValue((kind, identity), out var deletedAt)
                && deletedAt >= at);

        return await ApplyPullAsync(connection, profileId, plan, ct).ConfigureAwait(false);
    }

    private static async Task<(int Progress, int History)> ApplyPullAsync(
        SqliteConnection connection,
        long profileId,
        (IReadOnlyList<JellyfinPulledProgress> Progress, IReadOnlyList<(JellyfinPullKind Kind, long ItemId, long AtMs)> History) plan,
        CancellationToken ct)
    {
        if (plan.Progress.Count == 0 && plan.History.Count == 0)
        {
            return (0, 0);
        }

        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            foreach (var row in plan.Progress)
            {
                await using var command = conn.Command(UpsertProgressSql)
                    .Bind("$profileId", profileId)
                    .Bind("$mediaType", row.Kind.ToString().ToUpperInvariant())
                    .Bind("$itemId", row.ItemId)
                    .Bind("$positionMs", row.PositionMs)
                    .Bind("$durationMs", row.DurationMs)
                    .Bind("$updatedAt", row.AtMs);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            foreach (var (kind, itemId, at) in plan.History)
            {
                await using var command = conn.Command(UpsertHistorySql)
                    .Bind("$profileId", profileId)
                    .Bind("$mediaType", kind.ToString().ToUpperInvariant())
                    .Bind("$itemId", itemId)
                    .Bind("$at", at);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            return (plan.Progress.Count, plan.History.Count);
        }, ct).ConfigureAwait(false);
    }

    private static async Task<bool> IsKidsProfileAsync(
        SqliteConnection connection, long profileId, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT isKids FROM profiles WHERE id = $id")
            .Bind("$id", profileId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is not null and not DBNull && Convert.ToInt64(value) != 0;
    }

    private static async Task<Dictionary<string, long>> RemoteRowIdsAsync(
        SqliteConnection connection, long sourceId, string table, CancellationToken ct)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var command = connection.Command(
            $"SELECT id, remoteId FROM {table} WHERE sourceId = $source AND remoteId IS NOT NULL")
            .Bind("$source", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result[reader.GetString(1)] = reader.GetInt64(0);
        }

        return result;
    }

    private static async Task<Dictionary<string, (long Id, long SeriesId)>> EpisodeRowIdsAsync(
        SqliteConnection connection, long sourceId, CancellationToken ct)
    {
        var result = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        await using var command = connection.Command("""
            SELECT e.id, e.remoteId, e.seriesId FROM episodes e
            JOIN series s ON s.id = e.seriesId
            WHERE s.sourceId = $source AND e.remoteId IS NOT NULL
            """).Bind("$source", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result[reader.GetString(1)] = (reader.GetInt64(0), reader.GetInt64(2));
        }

        return result;
    }

    private static async Task<Dictionary<(JellyfinPullKind, long), long>> StoredTimesAsync(
        SqliteConnection connection, long profileId, bool progress, CancellationToken ct)
    {
        var result = new Dictionary<(JellyfinPullKind, long), long>();
        var sql = progress
            ? "SELECT mediaType, itemId, updatedAt FROM playback_progress WHERE profileId = $profile"
            : "SELECT mediaType, itemId, watchedAt FROM watch_history WHERE profileId = $profile";
        await using var command = connection.Command(sql).Bind("$profile", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var kind = reader.GetString(0) switch
            {
                "MOVIE" => JellyfinPullKind.Movie,
                "EPISODE" => JellyfinPullKind.Episode,
                "SERIES" => JellyfinPullKind.Series,
                _ => (JellyfinPullKind?)null,
            };
            if (kind is { } parsed)
            {
                result[(parsed, reader.GetInt64(1))] = reader.GetInt64(2);
            }
        }

        return result;
    }

    private static IEnumerable<JellyfinItem> RelevantLibraries(
        IReadOnlyList<JellyfinItem> libraries, string collection) =>
        libraries.Where(library =>
            library.CollectionType is null or "" or "mixed" or "unknown" || library.CollectionType == collection);

    private VodTitle ToTitle(string serverUrl, JellyfinItem item, VodKind kind, JellyfinItem library) => new(
        new VodKey(0, item.Id),
        kind,
        item.Name,
        library.Name,
        item.ItemUri,
        PosterUrl: client.GetImageUrl(serverUrl, item.Id, "Primary", item.PrimaryTag),
        BackdropUrl: client.GetImageUrl(serverUrl, item.Id, "Backdrop", item.BackdropTag),
        Year: item.Year,
        Rating: item.Rating,
        DurationSecs: item.DurationSecs,
        Plot: item.Overview,
        AddedAtMs: item.AddedAtMs ?? 0,
        ProviderName: new Uri(serverUrl).Host,
        CategoryRemoteId: library.Id);

    private VodEpisode ToEpisode(string serverUrl, JellyfinItem show, JellyfinItem item) => new(
        NativeId: item.Id,
        SeriesKey: new VodKey(0, show.Id),
        SeasonNumber: item.ParentIndex!.Value,
        EpisodeNumber: item.Index!.Value,
        Name: item.Name,
        StreamUrl: item.ItemUri,
        StillUrl: client.GetImageUrl(serverUrl, item.Id, "Primary", item.PrimaryTag),
        Plot: item.Overview,
        DurationSecs: item.DurationSecs,
        AirDate: item.AirDateMs is { } airDate
            ? DateTimeOffset.FromUnixTimeMilliseconds(airDate).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : null);

}
