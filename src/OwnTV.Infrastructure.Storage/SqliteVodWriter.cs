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
        await using var insertTitle = connection.CreateCommand();
        insertTitle.Transaction = transaction;
        insertTitle.CommandText = """
            INSERT INTO vod_titles (
                source_id, native_id, kind, name, name_search, sort_key, category_name, stream_url,
                poster_url, backdrop_url, year, rating, duration_secs, plot, genres_json, added_at_ms, provider_name)
            VALUES (
                $source, $native, $kind, $name, $search, $sort, $category, $stream,
                $poster, $backdrop, $year, $rating, $duration, $plot, $genres, $added, $provider);
            """;
        Add(insertTitle, "$source", sourceId);

        foreach (var title in titles)
        {
            Add(insertTitle, "$native", title.Key.NativeId);
            Add(insertTitle, "$kind", (int)title.Kind);
            Add(insertTitle, "$name", title.Name);
            Add(insertTitle, "$search", TextSearch.Fold(title.Name));
            Add(insertTitle, "$sort", TextSearch.Fold(title.Name));
            Add(insertTitle, "$category", title.CategoryName ?? string.Empty);
            Add(insertTitle, "$stream", title.StreamUrl);
            Add(insertTitle, "$poster", (object?)title.PosterUrl ?? DBNull.Value);
            Add(insertTitle, "$backdrop", (object?)title.BackdropUrl ?? DBNull.Value);
            Add(insertTitle, "$year", (object?)title.Year ?? DBNull.Value);
            Add(insertTitle, "$rating", (object?)title.Rating ?? DBNull.Value);
            Add(insertTitle, "$duration", (object?)title.DurationSecs ?? DBNull.Value);
            Add(insertTitle, "$plot", (object?)title.Plot ?? DBNull.Value);
            Add(insertTitle, "$genres", (object?)title.GenresJson ?? DBNull.Value);
            Add(insertTitle, "$added", title.AddedAtMs == 0 ? nowMs : title.AddedAtMs);
            Add(insertTitle, "$provider", string.IsNullOrWhiteSpace(title.ProviderName) ? providerName : title.ProviderName);
            await insertTitle.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var insertEpisode = connection.CreateCommand();
        insertEpisode.Transaction = transaction;
        insertEpisode.CommandText = """
            INSERT INTO vod_episodes (
                source_id, series_native_id, native_id, season_number, episode_number, name, name_search,
                stream_url, still_url, plot, duration_secs, air_date, sort_key)
            VALUES (
                $source, $series, $native, $season, $episode, $name, $search,
                $stream, $still, $plot, $duration, $air, $sort);
            """;
        Add(insertEpisode, "$source", sourceId);

        foreach (var item in episodes)
        {
            Add(insertEpisode, "$series", item.SeriesKey.NativeId);
            Add(insertEpisode, "$native", item.NativeId);
            Add(insertEpisode, "$season", item.SeasonNumber);
            Add(insertEpisode, "$episode", item.EpisodeNumber);
            Add(insertEpisode, "$name", item.Name);
            Add(insertEpisode, "$search", TextSearch.Fold(item.Name));
            Add(insertEpisode, "$stream", item.StreamUrl);
            Add(insertEpisode, "$still", (object?)item.StillUrl ?? DBNull.Value);
            Add(insertEpisode, "$plot", (object?)item.Plot ?? DBNull.Value);
            Add(insertEpisode, "$duration", (object?)item.DurationSecs ?? DBNull.Value);
            Add(insertEpisode, "$air", (object?)item.AirDate ?? DBNull.Value);
            Add(insertEpisode, "$sort", item.SeasonNumber.ToString("D4") + "." + item.EpisodeNumber.ToString("D4"));
            await insertEpisode.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        var categories = titles.Select(t => t.CategoryName).Distinct(StringComparer.Ordinal).Count();
        return new VodImportResult(titles.Count, episodes.Count, categories);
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
