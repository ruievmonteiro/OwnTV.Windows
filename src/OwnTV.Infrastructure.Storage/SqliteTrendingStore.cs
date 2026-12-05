using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Local Trending snapshots, one per IPTV source, written by the Home showcase service.</summary>
public sealed class SqliteTrendingStore(StorageDatabase database) : ITrendingStore
{
    private readonly StorageDatabase _database = database;

    public async Task<TrendingSnapshot?> GetAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        TrendingSnapshot? snapshot;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT status, language, refreshed_at_ms, candidate_fetched_at_ms, next_refresh_at_ms
                FROM trending_snapshots
                WHERE source_id = $source;
                """;
            command.Parameters.AddWithValue("$source", sourceId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            snapshot = new TrendingSnapshot(
                sourceId,
                (TrendingSnapshotStatus)reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                []);
        }

        var items = new List<TrendingItem>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT position, kind, item_key, tmdb_id, title, year,
                       poster_url, backdrop_url, overview, rating, trailer_key, logo_url,
                       trending_rank
                FROM trending_items
                WHERE source_id = $source
                ORDER BY position;
                """;
            command.Parameters.AddWithValue("$source", sourceId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                items.Add(new TrendingItem(
                    reader.GetInt32(0),
                    (VodKind)reader.GetInt32(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetDouble(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.GetInt32(12)));
            }
        }

        return snapshot with { Items = items };
    }

    public async Task SaveAsync(TrendingSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO trending_snapshots
                    (source_id, status, language, refreshed_at_ms, candidate_fetched_at_ms, next_refresh_at_ms)
                VALUES
                    ($source, $status, $language, $refreshed, $candidate, $next)
                ON CONFLICT (source_id) DO UPDATE SET
                    status = excluded.status,
                    language = excluded.language,
                    refreshed_at_ms = excluded.refreshed_at_ms,
                    candidate_fetched_at_ms = excluded.candidate_fetched_at_ms,
                    next_refresh_at_ms = excluded.next_refresh_at_ms;
                """;
            command.Parameters.AddWithValue("$source", snapshot.SourceId);
            command.Parameters.AddWithValue("$status", (int)snapshot.Status);
            command.Parameters.AddWithValue("$language", snapshot.Language);
            command.Parameters.AddWithValue("$refreshed", snapshot.RefreshedAtMs);
            command.Parameters.AddWithValue("$candidate", snapshot.CandidateFetchedAtMs);
            command.Parameters.AddWithValue("$next", snapshot.NextRefreshAtMs);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM trending_items WHERE source_id = $source;";
            delete.Parameters.AddWithValue("$source", snapshot.SourceId);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var item in snapshot.Items)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO trending_items
                    (source_id, position, kind, item_key, tmdb_id, title, year,
                     poster_url, backdrop_url, overview, rating, trailer_key, logo_url,
                     trending_rank)
                VALUES
                    ($source, $position, $kind, $key, $tmdb, $title, $year,
                     $poster, $backdrop, $overview, $rating, $trailer, $logo,
                     $rank);
                """;
            command.Parameters.AddWithValue("$source", snapshot.SourceId);
            command.Parameters.AddWithValue("$position", item.Position);
            command.Parameters.AddWithValue("$kind", (int)item.Kind);
            command.Parameters.AddWithValue("$key", item.ItemKey);
            command.Parameters.AddWithValue("$tmdb", item.TmdbId);
            command.Parameters.AddWithValue("$title", item.Title);
            command.Parameters.AddWithValue("$year", (object?)item.Year ?? DBNull.Value);
            command.Parameters.AddWithValue("$poster", (object?)item.PosterUrl ?? DBNull.Value);
            command.Parameters.AddWithValue("$backdrop", (object?)item.BackdropUrl ?? DBNull.Value);
            command.Parameters.AddWithValue("$overview", (object?)item.Overview ?? DBNull.Value);
            command.Parameters.AddWithValue("$rating", (object?)item.Rating ?? DBNull.Value);
            command.Parameters.AddWithValue("$trailer", (object?)item.TrailerKey ?? DBNull.Value);
            command.Parameters.AddWithValue("$logo", (object?)item.LogoUrl ?? DBNull.Value);
            command.Parameters.AddWithValue("$rank", item.TrendingRank);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
