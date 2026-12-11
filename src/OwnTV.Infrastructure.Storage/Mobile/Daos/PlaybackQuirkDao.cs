using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>PlaybackQuirkDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF
/// has no Room <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class PlaybackQuirkDao
{
    private const string Columns = "`contentKey`, `sourceId`, `mediaType`, `enginePin`, `audioOnly`, `audioDelayMs`, `updatedAt`";

    public static async Task<PlaybackQuirkEntity?> GetAsync(SqliteConnection connection, string contentKey, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM playback_quirks WHERE contentKey = $contentKey LIMIT 1")
            .Bind("$contentKey", contentKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapPlaybackQuirk(reader) : null;
    }

    /// <summary>Creates the row if it is missing, leaving an existing one exactly as it is.</summary>
    public static async Task InsertIfMissingAsync(SqliteConnection connection, PlaybackQuirkEntity row, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        await using var command = connection
            .Command($"INSERT OR IGNORE INTO playback_quirks ({Columns}) VALUES ($contentKey, $sourceId, $mediaType, $enginePin, $audioOnly, $audioDelayMs, $updatedAt)")
            .Bind("$contentKey", row.ContentKey)
            .Bind("$sourceId", row.SourceId)
            .Bind("$mediaType", row.MediaType)
            .Bind("$enginePin", row.EnginePin)
            .Bind("$audioOnly", row.AudioOnly)
            .Bind("$audioDelayMs", row.AudioDelayMs)
            .Bind("$updatedAt", row.UpdatedAt);
        await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task UpdateEnginePinAsync(SqliteConnection connection, string contentKey, string? pin, long now, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE playback_quirks SET enginePin = $pin, updatedAt = $now WHERE contentKey = $contentKey")
            .Bind("$pin", pin)
            .Bind("$now", now)
            .Bind("$contentKey", contentKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task UpdateAudioOnlyAsync(SqliteConnection connection, string contentKey, bool? audioOnly, long now, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE playback_quirks SET audioOnly = $audioOnly, updatedAt = $now WHERE contentKey = $contentKey")
            .Bind("$audioOnly", audioOnly)
            .Bind("$now", now)
            .Bind("$contentKey", contentKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task UpdateAudioDelayAsync(SqliteConnection connection, string contentKey, int? audioDelayMs, long now, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE playback_quirks SET audioDelayMs = $audioDelayMs, updatedAt = $now WHERE contentKey = $contentKey")
            .Bind("$audioDelayMs", audioDelayMs)
            .Bind("$now", now)
            .Bind("$contentKey", contentKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task DropEmptyRowsAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("DELETE FROM playback_quirks WHERE enginePin IS NULL AND audioOnly IS NULL AND audioDelayMs IS NULL");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>"MPV" / "EXO", or null to forget it.</summary>
    public static Task SetEnginePinAsync(SqliteConnection connection, string contentKey, long sourceId, string mediaType, string? pin, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                if (pin is not null)
                {
                    await InsertIfMissingAsync(conn, NewRow(contentKey, sourceId, mediaType), token).ConfigureAwait(false);
                }

                await UpdateEnginePinAsync(conn, contentKey, pin, Now(), token).ConfigureAwait(false);
                if (pin is null)
                {
                    await DropEmptyRowsAsync(conn, token).ConfigureAwait(false);
                }
            },
            ct);

    /// <summary>Only a sound-only item is recorded; false forgets it.</summary>
    public static Task SetAudioOnlyAsync(SqliteConnection connection, string contentKey, long sourceId, string mediaType, bool audioOnly, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                if (audioOnly)
                {
                    await InsertIfMissingAsync(conn, NewRow(contentKey, sourceId, mediaType), token).ConfigureAwait(false);
                }

                await UpdateAudioOnlyAsync(conn, contentKey, audioOnly ? (bool?)true : null, Now(), token).ConfigureAwait(false);
                if (!audioOnly)
                {
                    await DropEmptyRowsAsync(conn, token).ConfigureAwait(false);
                }
            },
            ct);

    /// <summary><c>audioDelayMs</c> null forgets it and returns the item to the global setting.</summary>
    public static Task SetAudioDelayAsync(SqliteConnection connection, string contentKey, long sourceId, string mediaType, int? audioDelayMs, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                if (audioDelayMs is not null)
                {
                    await InsertIfMissingAsync(conn, NewRow(contentKey, sourceId, mediaType), token).ConfigureAwait(false);
                }

                await UpdateAudioDelayAsync(conn, contentKey, audioDelayMs, Now(), token).ConfigureAwait(false);
                if (audioDelayMs is null)
                {
                    await DropEmptyRowsAsync(conn, token).ConfigureAwait(false);
                }
            },
            ct);

    /// <summary>Keys pinned to <c>pin</c>, of the live kind or of every other kind.</summary>
    public static async Task<List<string>> ObservePinnedAsync(SqliteConnection connection, string pin, bool live, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT contentKey FROM playback_quirks WHERE enginePin = $pin AND (mediaType = 'LIVE') = $live")
            .Bind("$pin", pin)
            .Bind("$live", live);
        return await ReadKeysAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<string>> ObserveAudioOnlyAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT contentKey FROM playback_quirks WHERE audioOnly = 1");
        return await ReadKeysAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>"Reset saved player choices" for films and episodes; the channels' pins are kept.</summary>
    public static Task ClearVodPinsAsync(SqliteConnection connection, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                await ClearVodPinColumnAsync(conn, token).ConfigureAwait(false);
                await DropEmptyRowsAsync(conn, token).ConfigureAwait(false);
            },
            ct);

    public static async Task ClearVodPinColumnAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("UPDATE playback_quirks SET enginePin = NULL WHERE mediaType != 'LIVE'");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>"Reset saved live TV player choices"; the films' and episodes' pins are kept.</summary>
    public static Task ClearLivePinsAsync(SqliteConnection connection, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                await ClearLivePinColumnAsync(conn, token).ConfigureAwait(false);
                await DropEmptyRowsAsync(conn, token).ConfigureAwait(false);
            },
            ct);

    public static async Task ClearLivePinColumnAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("UPDATE playback_quirks SET enginePin = NULL WHERE mediaType = 'LIVE'");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static Task ClearAudioDelaysAsync(SqliteConnection connection, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                await ClearAudioDelayColumnAsync(conn, token).ConfigureAwait(false);
                await DropEmptyRowsAsync(conn, token).ConfigureAwait(false);
            },
            ct);

    public static async Task ClearAudioDelayColumnAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("UPDATE playback_quirks SET audioDelayMs = NULL");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<int> ObserveAudioDelayCountAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT COUNT(*) FROM playback_quirks WHERE audioDelayMs IS NOT NULL");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>A legacy stream-URL row moves to the stable key, keeping its values.</summary>
    public static async Task MigrateKeyAsync(SqliteConnection connection, string legacyKey, string stableKey, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE OR IGNORE playback_quirks SET contentKey = $stableKey, sourceId = $sourceId WHERE contentKey = $legacyKey")
            .Bind("$stableKey", stableKey)
            .Bind("$sourceId", sourceId)
            .Bind("$legacyKey", legacyKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A deleted playlist takes what was remembered for its items with it.</summary>
    public static async Task DeleteBySourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM playback_quirks WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Everything, for Backup &amp; Restore.</summary>
    public static async Task<List<PlaybackQuirkEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM playback_quirks");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<PlaybackQuirkEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapPlaybackQuirk(reader));
        }

        return rows;
    }

    public static async Task<int> CountAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT COUNT(*) FROM playback_quirks");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    public static async Task<List<long>> InsertAllAsync(SqliteConnection connection, IReadOnlyList<PlaybackQuirkEntity> rows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = new List<long>(rows.Count);
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO playback_quirks ({Columns}) VALUES ($contentKey, $sourceId, $mediaType, $enginePin, $audioOnly, $audioDelayMs, $updatedAt)")
                .Bind("$contentKey", row.ContentKey)
                .Bind("$sourceId", row.SourceId)
                .Bind("$mediaType", row.MediaType)
                .Bind("$enginePin", row.EnginePin)
                .Bind("$audioOnly", row.AudioOnly)
                .Bind("$audioDelayMs", row.AudioDelayMs)
                .Bind("$updatedAt", row.UpdatedAt);
            ids.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return ids;
    }

    private static PlaybackQuirkEntity NewRow(string contentKey, long sourceId, string mediaType) => new()
    {
        ContentKey = contentKey,
        SourceId = sourceId,
        MediaType = mediaType,
    };

    private static async Task<List<string>> ReadKeysAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
