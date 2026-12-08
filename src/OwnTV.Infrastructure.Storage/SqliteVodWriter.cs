using Microsoft.Data.Sqlite;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Replaces the VOD titles and episodes of one source in a single transaction.</summary>
public sealed class SqliteVodWriter(StorageDatabase database) : IVodWriter
{
    private readonly StorageDatabase _database = database;

    public async Task<VodImportResult> ReplaceSourceAsync(
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(episodes);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await ExecuteAsync(connection, transaction, "DELETE FROM vod_episodes WHERE source_id = $source;", sourceId, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "DELETE FROM vod_titles WHERE source_id = $source;", sourceId, ct).ConfigureAwait(false);

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await WriteTitlesAsync(connection, transaction, sourceId, providerName, titles, nowMs, upsert: false, ct).ConfigureAwait(false);
        await WriteEpisodesAsync(connection, transaction, sourceId, episodes, upsert: false, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        var categories = titles.Select(t => t.CategoryName).Distinct(StringComparer.Ordinal).Count();
        return new VodImportResult(titles.Count, episodes.Count, categories);
    }

    /// <summary>
    /// Stable upsert used on resync: existing rows keep their local identity and all per-title
    /// state keyed by native id (favourites, history, progress) survives; only vanished rows go.
    /// </summary>
    public async Task<VodImportResult> UpsertSourceAsync(
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct = default,
        bool prune = true)
    {
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(episodes);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await WriteTitlesAsync(connection, transaction, sourceId, providerName, titles, nowMs, upsert: true, ct).ConfigureAwait(false);
        await WriteEpisodesAsync(connection, transaction, sourceId, episodes, upsert: true, ct).ConfigureAwait(false);
        if (prune)
        {
            await PruneAsync(connection, transaction, sourceId, titles, episodes, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        var categories = titles.Select(t => t.CategoryName).Distinct(StringComparer.Ordinal).Count();
        return new VodImportResult(titles.Count, episodes.Count, categories);
    }

    public async Task UpsertEpisodesAsync(
        long sourceId,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(episodes);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await WriteEpisodesAsync(connection, transaction, sourceId, episodes, upsert: true, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Updates one VOD kind without touching the other kind, episodes, or unsynced source sections.</summary>
    public async Task<VodImportResult> UpsertTitleSectionAsync(
        long sourceId,
        string providerName,
        VodKind kind,
        IReadOnlyList<VodTitle> titles,
        CancellationToken ct = default,
        bool prune = true)
    {
        ArgumentNullException.ThrowIfNull(titles);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await WriteTitlesAsync(connection, transaction, sourceId, providerName, titles, nowMs, upsert: true, ct).ConfigureAwait(false);
        if (prune)
        {
            await PruneTitleSectionAsync(connection, transaction, sourceId, kind, titles.Select(title => title.Key.NativeId).ToArray(), ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        var categories = titles.Select(title => title.CategoryName).Distinct(StringComparer.Ordinal).Count();
        return new VodImportResult(titles.Count, 0, categories);
    }

    public async Task InvalidateEpisodeCachesAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE vod_titles
               SET episodes_synced_at = 0
             WHERE source_id = $source
               AND kind = $kind;
            """;
        command.Parameters.AddWithValue("$source", sourceId);
        command.Parameters.AddWithValue("$kind", (int)VodKind.Series);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkEpisodesSyncedAsync(VodKey seriesKey, long atMs, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE vod_titles
               SET episodes_synced_at = $at
             WHERE source_id = $source
               AND native_id = $native
               AND kind = $kind;
            """;
        command.Parameters.AddWithValue("$source", seriesKey.SourceId);
        command.Parameters.AddWithValue("$native", seriesKey.NativeId);
        command.Parameters.AddWithValue("$kind", (int)VodKind.Series);
        command.Parameters.AddWithValue("$at", atMs);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteEpisodesAsync(
        VodKey seriesKey,
        IReadOnlyList<string> nativeIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(nativeIds);
        if (nativeIds.Count == 0) return;

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        foreach (var nativeId in nativeIds.Distinct(StringComparer.Ordinal))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM vod_episodes
                WHERE source_id = $source AND series_native_id = $series AND native_id = $native;
                """;
            command.Parameters.AddWithValue("$source", seriesKey.SourceId);
            command.Parameters.AddWithValue("$series", seriesKey.NativeId);
            command.Parameters.AddWithValue("$native", nativeId);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task PruneTitleSectionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long sourceId,
        VodKind kind,
        IReadOnlyList<string> incomingNativeIds,
        CancellationToken ct)
    {
        var existing = new List<string>();
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT native_id FROM vod_titles WHERE source_id = $source AND kind = $kind;";
            read.Parameters.AddWithValue("$source", sourceId);
            read.Parameters.AddWithValue("$kind", (int)kind);
            await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existing.Add(reader.GetString(0));
            }
        }

        var incoming = incomingNativeIds.ToHashSet(StringComparer.Ordinal);
        var stale = existing.Where(nativeId => !incoming.Contains(nativeId)).ToArray();
        if (existing.Count > 100 && stale.Length > existing.Count * 0.5)
        {
            // Match OwnTV_Core's catalog-shrink guard; a suspicious partial panel response must not remove most content.
            return;
        }

        foreach (var nativeId in stale)
        {
            if (kind == VodKind.Series)
            {
                await using var episodes = connection.CreateCommand();
                episodes.Transaction = transaction;
                episodes.CommandText = "DELETE FROM vod_episodes WHERE source_id = $source AND series_native_id = $native;";
                episodes.Parameters.AddWithValue("$source", sourceId);
                episodes.Parameters.AddWithValue("$native", nativeId);
                await episodes.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var title = connection.CreateCommand();
            title.Transaction = transaction;
            title.CommandText = "DELETE FROM vod_titles WHERE source_id = $source AND kind = $kind AND native_id = $native;";
            title.Parameters.AddWithValue("$source", sourceId);
            title.Parameters.AddWithValue("$kind", (int)kind);
            title.Parameters.AddWithValue("$native", nativeId);
            await title.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task WriteTitlesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long sourceId,
        string providerName,
        IReadOnlyList<VodTitle> titles,
        long nowMs,
        bool upsert,
        CancellationToken ct)
    {
        var suffix = upsert
            ? """
              ON CONFLICT(source_id, native_id) DO UPDATE SET
                  kind = excluded.kind, name = excluded.name, name_search = excluded.name_search,
                  sort_key = excluded.sort_key, category_name = excluded.category_name,
                  stream_url = excluded.stream_url, poster_url = excluded.poster_url,
                  backdrop_url = excluded.backdrop_url, year = excluded.year, rating = excluded.rating,
                  duration_secs = excluded.duration_secs, plot = excluded.plot,
                  genres_json = excluded.genres_json, added_at_ms = excluded.added_at_ms,
                  provider_name = excluded.provider_name;
              """
            : ";";

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT INTO vod_titles (
                source_id, native_id, kind, name, name_search, sort_key, category_name, stream_url,
                poster_url, backdrop_url, year, rating, duration_secs, plot, genres_json, added_at_ms, provider_name)
            VALUES (
                $source, $native, $kind, $name, $search, $sort, $category, $stream,
                $poster, $backdrop, $year, $rating, $duration, $plot, $genres, $added, $provider)
            {suffix}
            """;
        Add(command, "$source", sourceId);

        foreach (var title in titles)
        {
            Add(command, "$native", title.Key.NativeId);
            Add(command, "$kind", (int)title.Kind);
            Add(command, "$name", title.Name);
            Add(command, "$search", TextSearch.Fold(title.Name));
            Add(command, "$sort", TextSearch.Fold(title.Name));
            Add(command, "$category", title.CategoryName ?? string.Empty);
            Add(command, "$stream", title.StreamUrl);
            Add(command, "$poster", (object?)title.PosterUrl ?? DBNull.Value);
            Add(command, "$backdrop", (object?)title.BackdropUrl ?? DBNull.Value);
            Add(command, "$year", (object?)title.Year ?? DBNull.Value);
            Add(command, "$rating", (object?)title.Rating ?? DBNull.Value);
            Add(command, "$duration", (object?)title.DurationSecs ?? DBNull.Value);
            Add(command, "$plot", (object?)title.Plot ?? DBNull.Value);
            Add(command, "$genres", (object?)title.GenresJson ?? DBNull.Value);
            Add(command, "$added", title.AddedAtMs == 0 ? nowMs : title.AddedAtMs);
            Add(command, "$provider", string.IsNullOrWhiteSpace(title.ProviderName) ? providerName : title.ProviderName);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task WriteEpisodesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long sourceId,
        IReadOnlyList<VodEpisode> episodes,
        bool upsert,
        CancellationToken ct)
    {
        var suffix = upsert
            ? """
              ON CONFLICT(source_id, series_native_id, native_id) DO UPDATE SET
                  season_number = excluded.season_number, episode_number = excluded.episode_number,
                  name = excluded.name, name_search = excluded.name_search,
                  stream_url = excluded.stream_url, still_url = excluded.still_url,
                  plot = excluded.plot, duration_secs = excluded.duration_secs,
                  air_date = excluded.air_date, sort_key = excluded.sort_key;
              """
            : ";";

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT INTO vod_episodes (
                source_id, series_native_id, native_id, season_number, episode_number, name, name_search,
                stream_url, still_url, plot, duration_secs, air_date, sort_key)
            VALUES (
                $source, $series, $native, $season, $episode, $name, $search,
                $stream, $still, $plot, $duration, $air, $sort)
            {suffix}
            """;
        Add(command, "$source", sourceId);

        foreach (var item in episodes)
        {
            Add(command, "$series", item.SeriesKey.NativeId);
            Add(command, "$native", item.NativeId);
            Add(command, "$season", item.SeasonNumber);
            Add(command, "$episode", item.EpisodeNumber);
            Add(command, "$name", item.Name);
            Add(command, "$search", TextSearch.Fold(item.Name));
            Add(command, "$stream", item.StreamUrl);
            Add(command, "$still", (object?)item.StillUrl ?? DBNull.Value);
            Add(command, "$plot", (object?)item.Plot ?? DBNull.Value);
            Add(command, "$duration", (object?)item.DurationSecs ?? DBNull.Value);
            Add(command, "$air", (object?)item.AirDate ?? DBNull.Value);
            Add(command, "$sort", item.SeasonNumber.ToString("D4") + "." + item.EpisodeNumber.ToString("D4"));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task PruneAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long sourceId,
        IReadOnlyList<VodTitle> titles,
        IReadOnlyList<VodEpisode> episodes,
        CancellationToken ct)
    {
        await using (var prepare = connection.CreateCommand())
        {
            prepare.Transaction = transaction;
            prepare.CommandText = """
                DROP TABLE IF EXISTS temp.vod_incoming_titles;
                DROP TABLE IF EXISTS temp.vod_incoming_episodes;
                CREATE TEMP TABLE vod_incoming_titles (native_id TEXT NOT NULL PRIMARY KEY, kind INTEGER NOT NULL);
                CREATE TEMP TABLE vod_incoming_episodes (
                    series_native_id TEXT NOT NULL,
                    native_id TEXT NOT NULL,
                    PRIMARY KEY (series_native_id, native_id));
                """;
            await prepare.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var mark = connection.CreateCommand())
        {
            mark.Transaction = transaction;
            mark.CommandText = "INSERT INTO vod_incoming_titles (native_id, kind) VALUES ($native, $kind);";
            foreach (var title in titles)
            {
                mark.Parameters.Clear();
                mark.Parameters.AddWithValue("$native", title.Key.NativeId);
                mark.Parameters.AddWithValue("$kind", (int)title.Kind);
                await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await using (var mark = connection.CreateCommand())
        {
            mark.Transaction = transaction;
            mark.CommandText = """
                INSERT INTO vod_incoming_episodes (series_native_id, native_id)
                VALUES ($series, $native);
                """;
            foreach (var episode in episodes)
            {
                mark.Parameters.Clear();
                mark.Parameters.AddWithValue("$series", episode.SeriesKey.NativeId);
                mark.Parameters.AddWithValue("$native", episode.NativeId);
                await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        // Only the media types present in this import are pruned, as in the mobile core.
        await ExecuteAsync(connection, transaction, """
            DELETE FROM vod_titles
            WHERE source_id = $source
              AND kind IN (SELECT DISTINCT kind FROM vod_incoming_titles)
              AND NOT EXISTS (SELECT 1 FROM vod_incoming_titles WHERE native_id = vod_titles.native_id);
            """, sourceId, ct).ConfigureAwait(false);

        await using (var pruneEpisodes = connection.CreateCommand())
        {
            pruneEpisodes.Transaction = transaction;
            pruneEpisodes.CommandText = """
                DELETE FROM vod_episodes
                WHERE source_id = $source
                  AND EXISTS (SELECT 1 FROM vod_incoming_titles WHERE kind = $seriesKind)
                  AND NOT EXISTS (
                      SELECT 1 FROM vod_incoming_episodes
                      WHERE series_native_id = vod_episodes.series_native_id
                        AND native_id = vod_episodes.native_id);
                """;
            pruneEpisodes.Parameters.AddWithValue("$source", sourceId);
            pruneEpisodes.Parameters.AddWithValue("$seriesKind", (int)VodKind.Series);
            await pruneEpisodes.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task DeleteSourceAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "DELETE FROM vod_episodes WHERE source_id = $source;", sourceId, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "DELETE FROM vod_titles WHERE source_id = $source;", sourceId, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        long sourceId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$source", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void Add(SqliteCommand command, string name, object value)
    {
        if (command.Parameters.Contains(name))
        {
            command.Parameters[name].Value = value;
        }
        else
        {
            command.Parameters.AddWithValue(name, value);
        }
    }
}
