using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Source-scoped snapshot used to make a failed Xtream re-add/import leave no partial changes.</summary>
public sealed record XtreamCatalogRollbackSnapshot(
    long SourceId,
    string Suffix,
    string SourceTable,
    string CategoriesTable,
    string ChannelsTable,
    string VodTitlesTable,
    string VodEpisodesTable);

public static class XtreamCatalogRollback
{
    public static async Task<XtreamCatalogRollbackSnapshot?> CaptureAsync(
        StorageDatabase database,
        long? sourceId,
        CancellationToken ct = default)
    {
        if (sourceId is null or <= 0)
        {
            return null;
        }

        var id = sourceId.Value;
        var suffix = Guid.NewGuid().ToString("N");
        var snapshot = new XtreamCatalogRollbackSnapshot(
            id,
            suffix,
            $"xtream_rb_source_{suffix}",
            $"xtream_rb_categories_{suffix}",
            $"xtream_rb_channels_{suffix}",
            $"xtream_rb_vod_titles_{suffix}",
            $"xtream_rb_vod_episodes_{suffix}");

        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        try
        {
            await ExecuteAsync(connection, $"CREATE TABLE {snapshot.SourceTable} AS SELECT * FROM sources WHERE id = $id;", id, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, $"CREATE TABLE {snapshot.CategoriesTable} AS SELECT * FROM categories WHERE source_id = $id;", id, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, $"CREATE TABLE {snapshot.ChannelsTable} AS SELECT * FROM channels WHERE source_id = $id;", id, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, $"CREATE TABLE {snapshot.VodTitlesTable} AS SELECT * FROM vod_titles WHERE source_id = $id;", id, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, $"CREATE TABLE {snapshot.VodEpisodesTable} AS SELECT * FROM vod_episodes WHERE source_id = $id;", id, ct).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await DropBackupsAsync(connection, snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // The original snapshot error is the useful one.
            }

            throw;
        }

        return snapshot;
    }

    public static async Task RollbackCreatedAsync(
        StorageDatabase database,
        long? sourceId,
        CancellationToken ct = default)
    {
        if (sourceId is null or <= 0)
        {
            return;
        }

        await new CatalogWriter(database).DeleteSourceAsync(sourceId.Value, CancellationToken.None).ConfigureAwait(false);
    }

    public static async Task RestoreAsync(
        StorageDatabase database,
        XtreamCatalogRollbackSnapshot snapshot,
        CancellationToken ct = default)
    {
        await using var connection = await database.OpenAsync(CancellationToken.None).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        var id = snapshot.SourceId;

        await ExecuteInTransactionAsync(connection, transaction, "DELETE FROM vod_episodes WHERE source_id = $id;", id).ConfigureAwait(false);
        await ExecuteInTransactionAsync(connection, transaction, "DELETE FROM vod_titles WHERE source_id = $id;", id).ConfigureAwait(false);
        await ExecuteInTransactionAsync(connection, transaction, "DELETE FROM channels WHERE source_id = $id;", id).ConfigureAwait(false);
        await ExecuteInTransactionAsync(connection, transaction, "DELETE FROM categories WHERE source_id = $id;", id).ConfigureAwait(false);

        await RestoreSourceAsync(connection, snapshot, transaction, CancellationToken.None).ConfigureAwait(false);
        await ExecuteInTransactionAsync(connection, transaction, $"INSERT INTO categories SELECT * FROM {snapshot.CategoriesTable};", id).ConfigureAwait(false);
        await ExecuteInTransactionAsync(connection, transaction, $"INSERT INTO channels SELECT * FROM {snapshot.ChannelsTable};", id).ConfigureAwait(false);
        await ExecuteInTransactionAsync(connection, transaction, $"INSERT INTO vod_titles SELECT * FROM {snapshot.VodTitlesTable};", id).ConfigureAwait(false);
        await ExecuteInTransactionAsync(connection, transaction, $"INSERT INTO vod_episodes SELECT * FROM {snapshot.VodEpisodesTable};", id).ConfigureAwait(false);

        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public static async Task DiscardAsync(
        StorageDatabase database,
        XtreamCatalogRollbackSnapshot snapshot,
        CancellationToken ct = default)
    {
        await using var connection = await database.OpenAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await DropBackupsAsync(connection, snapshot, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Backup cleanup cannot change whether the source operation succeeded; orphaned backup tables are harmless.
        }
    }



    private static async Task RestoreSourceAsync(
        SqliteConnection connection,
        XtreamCatalogRollbackSnapshot snapshot,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        var columns = new List<string>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(sources);";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(1));
        }

        await reader.DisposeAsync().ConfigureAwait(false);

        var sourceColumns = columns.Where(column => !string.Equals(column, "id", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sourceColumns.Length == 0)
        {
            return;
        }

        var assignments = string.Join(", ", sourceColumns.Select(column => $"\"{column}\" = backup.\"{column}\""));
        await using var restore = connection.CreateCommand();
        restore.Transaction = transaction;
        restore.CommandText = $"""
            UPDATE sources
               SET {assignments}
              FROM {snapshot.SourceTable} AS backup
             WHERE sources.id = $id
               AND backup.id = sources.id;
            """;
        restore.Parameters.AddWithValue("$id", snapshot.SourceId);
        await restore.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task ExecuteInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        long id)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task DropBackupsAsync(
        SqliteConnection connection,
        XtreamCatalogRollbackSnapshot snapshot,
        CancellationToken ct)
    {
        foreach (var table in new[]
                 {
                     snapshot.VodEpisodesTable,
                     snapshot.VodTitlesTable,
                     snapshot.ChannelsTable,
                     snapshot.CategoriesTable,
                     snapshot.SourceTable,
                 })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP TABLE IF EXISTS {table};";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        long id,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
