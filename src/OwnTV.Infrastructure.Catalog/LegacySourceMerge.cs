using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Moves VOD rows and per-title local state from an old provider-specific source into one
/// canonical source. Used by both Stalker and M3U repairs; no catalog data is discarded.
/// </summary>
internal static class LegacySourceMerge
{
    private static readonly string[] StateTables =
    [
        "vod_favorites", "vod_history", "vod_hidden", "vod_progress", "vod_metadata", "vod_downloads"
    ];

    internal static async Task MergeAsync(
        StorageDatabase database,
        long canonicalId,
        IReadOnlyList<long> legacyIds,
        CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
        {
            return;
        }

        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        foreach (var legacyId in legacyIds)
        {
            await RemapStateKeysAsync(connection, transaction, canonicalId, legacyId, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction,
                "UPDATE OR IGNORE vod_titles SET source_id = $target WHERE source_id = $source;",
                canonicalId, legacyId, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction,
                "DELETE FROM vod_titles WHERE source_id = $source;",
                canonicalId, legacyId, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction,
                "UPDATE OR IGNORE vod_episodes SET source_id = $target WHERE source_id = $source;",
                canonicalId, legacyId, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction,
                "DELETE FROM vod_episodes WHERE source_id = $source;",
                canonicalId, legacyId, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction,
                "DELETE FROM epg_programmes WHERE epg_source_id = $source;",
                canonicalId, legacyId, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction,
                "DELETE FROM channels WHERE source_id = $source;",
                canonicalId, legacyId, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction,
                "DELETE FROM categories WHERE source_id = $source;",
                canonicalId, legacyId, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction,
                "DELETE FROM sources WHERE id = $source;",
                canonicalId, legacyId, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task RemapStateKeysAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long canonicalId,
        long legacyId,
        CancellationToken ct)
    {
        var prefix = legacyId.ToString(CultureInfo.InvariantCulture) + ":";
        var target = canonicalId.ToString(CultureInfo.InvariantCulture);

        foreach (var table in StateTables)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                UPDATE OR IGNORE {table}
                   SET item_key = $target || substr(item_key, $length)
                 WHERE item_key LIKE $prefix;
                """;
            command.Parameters.AddWithValue("$target", target);
            command.Parameters.AddWithValue("$length", (long)prefix.Length);
            command.Parameters.AddWithValue("$prefix", prefix + "%");
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        long targetId,
        long sourceId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$target", targetId);
        command.Parameters.AddWithValue("$source", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
