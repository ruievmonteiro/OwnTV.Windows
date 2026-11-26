using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Storage;

public sealed record CatalogSourceDescriptor(
    string Name,
    string Kind,
    string? Url,
    string? ImportOrigin = null);

public sealed record CatalogChannelDraft(
    string NativeId,
    string Name,
    string CategoryName,
    string StreamUrl,
    string? LogoUrl,
    bool IsRadio,
    string? SortKey = null);

/// <summary>
/// Write side of the catalog. The importer owns parsing; this type owns SQL,
/// batching and the transaction around a full playlist import.
/// </summary>
public sealed class CatalogWriter(StorageDatabase database)
{
    private readonly StorageDatabase _database = database;

    public async Task<OwnTV.Core.Domain.Source> EnsureSourceAsync(
        CatalogSourceDescriptor descriptor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Kind);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await EnsureSourceAsync(connection, descriptor, ct).ConfigureAwait(false);
    }

    public async Task<CatalogImportSession> BeginImportAsync(
        long sourceId,
        bool replaceExistingChannels,
        CancellationToken ct = default,
        ChannelNameCleanupSettings? cleanup = null)
    {
        var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        try
        {
            // Ownership of the transaction moves to the session.
            var transaction = connection.BeginTransaction();

            if (replaceExistingChannels)
            {
                await using var deleteChannels = connection.CreateCommand();
                deleteChannels.Transaction = transaction;
                deleteChannels.CommandText = "DELETE FROM channels WHERE source_id = $source;";
                deleteChannels.Parameters.AddWithValue("$source", sourceId);
                await deleteChannels.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                await using var deleteCategories = connection.CreateCommand();
                deleteCategories.Transaction = transaction;
                deleteCategories.CommandText = "DELETE FROM categories WHERE source_id = $source;";
                deleteCategories.Parameters.AddWithValue("$source", sourceId);
                await deleteCategories.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return new CatalogImportSession(
                connection,
                transaction,
                sourceId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                cleanup);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Removes the whole local catalog in one transaction. Settings and EPG data are kept.</summary>
    public async Task<int> ClearAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var deleteChannels = connection.CreateCommand();
        deleteChannels.Transaction = transaction;
        deleteChannels.CommandText = "DELETE FROM channels;";
        var removed = await deleteChannels.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        foreach (var table in new[] { "categories", "sources" })
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {table};";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return removed;
    }

    /// <summary>
    /// Deletes one source and everything imported from it. Profile state (favourites, history,
    /// progress, downloads) is kept, like the category regex filter.
    /// </summary>
    public async Task DeleteSourceAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        // vod_episodes and epg_programmes have no FK to sources, so remove them explicitly.
        // Channels go first to keep the categories foreign key happy.
        string[] deletes =
        [
            "DELETE FROM epg_programmes WHERE epg_source_id = $id;",
            "DELETE FROM vod_episodes WHERE source_id = $id;",
            "DELETE FROM channels WHERE source_id = $id;",
            "DELETE FROM categories WHERE source_id = $id;",
            "DELETE FROM vod_titles WHERE source_id = $id;",
            "DELETE FROM sources WHERE id = $id;",
        ];
        foreach (var sql in deletes)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", sourceId);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<OwnTV.Core.Domain.Source> EnsureSourceAsync(
        SqliteConnection connection,
        CatalogSourceDescriptor descriptor,
        CancellationToken ct)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using (var find = connection.CreateCommand())
        {
            find.CommandText = """
                SELECT id, import_origin FROM sources
                WHERE kind = $kind
                  AND (($url IS NOT NULL AND url = $url) OR ($url IS NULL AND url IS NULL AND name = $name))
                ORDER BY id
                LIMIT 1;
                """;
            find.Parameters.AddWithValue("$kind", descriptor.Kind);
            find.Parameters.AddWithValue("$url", (object?)descriptor.Url ?? DBNull.Value);
            find.Parameters.AddWithValue("$name", descriptor.Name);

            await using var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                var origin = reader.IsDBNull(1) ? null : reader.GetString(1);
                await reader.DisposeAsync().ConfigureAwait(false);

                var resolvedOrigin = string.IsNullOrWhiteSpace(descriptor.ImportOrigin)
                    ? origin
                    : descriptor.ImportOrigin;
                await using var update = connection.CreateCommand();
                update.CommandText = """
                    UPDATE sources SET name = $name, url = $url, updated_at_ms = $now,
                                       import_origin = $origin
                    WHERE id = $id;
                    """;
                update.Parameters.AddWithValue("$name", descriptor.Name);
                update.Parameters.AddWithValue("$url", (object?)descriptor.Url ?? DBNull.Value);
                update.Parameters.AddWithValue("$now", nowMs);
                update.Parameters.AddWithValue("$origin", (object?)resolvedOrigin ?? DBNull.Value);
                update.Parameters.AddWithValue("$id", id);
                await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                return new OwnTV.Core.Domain.Source(
                    id,
                    descriptor.Name,
                    descriptor.Kind,
                    descriptor.Url,
                    DateTimeOffset.FromUnixTimeMilliseconds(nowMs),
                    resolvedOrigin);
            }
        }

        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO sources (name, kind, url, updated_at_ms, import_origin)
            VALUES ($name, $kind, $url, $now, $origin)
            RETURNING id;
            """;
        insert.Parameters.AddWithValue("$name", descriptor.Name);
        insert.Parameters.AddWithValue("$kind", descriptor.Kind);
        insert.Parameters.AddWithValue("$url", (object?)descriptor.Url ?? DBNull.Value);
        insert.Parameters.AddWithValue("$now", nowMs);
        insert.Parameters.AddWithValue("$origin", (object?)descriptor.ImportOrigin ?? DBNull.Value);

        var created = await insert.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var newId = Convert.ToInt64(created, System.Globalization.CultureInfo.InvariantCulture);
        return new OwnTV.Core.Domain.Source(
            newId,
            descriptor.Name,
            descriptor.Kind,
            descriptor.Url,
            DateTimeOffset.FromUnixTimeMilliseconds(nowMs),
            descriptor.ImportOrigin);
    }
}
