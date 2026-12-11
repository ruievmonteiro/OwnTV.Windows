using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>PlaybackPrefsDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF
/// has no Room <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class PlaybackPrefsDao
{
    private const string Columns = "`profileId`, `contentKey`, `zoomMode`, `volumeBoost`, `updatedAt`, `sourceId`, `audioLang`, `subtitleLang`";

    public static async Task<PlaybackPrefsEntity?> GetAsync(SqliteConnection connection, long profileId, string contentKey, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM playback_prefs WHERE profileId = $profileId AND contentKey = $contentKey LIMIT 1")
            .Bind("$profileId", profileId)
            .Bind("$contentKey", contentKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapPlaybackPrefs(reader) : null;
    }

    /// <summary>REPLACE on the (profileId, contentKey) primary key is an upsert.</summary>
    public static async Task UpsertAsync(SqliteConnection connection, PlaybackPrefsEntity row, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO playback_prefs ({Columns}) VALUES ($profileId, $contentKey, $zoomMode, $volumeBoost, $updatedAt, $sourceId, $audioLang, $subtitleLang)")
            .Bind("$profileId", row.ProfileId)
            .Bind("$contentKey", row.ContentKey)
            .Bind("$zoomMode", row.ZoomMode)
            .Bind("$volumeBoost", row.VolumeBoost)
            .Bind("$updatedAt", row.UpdatedAt)
            .Bind("$sourceId", row.SourceId)
            .Bind("$audioLang", row.AudioLang)
            .Bind("$subtitleLang", row.SubtitleLang);
        await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Remember <c>zoomMode</c> (null = "follow the global default") without touching the volume.</summary>
    public static Task SetZoomAsync(SqliteConnection connection, long profileId, string contentKey, string? zoomMode, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                var existing = await GetAsync(conn, profileId, contentKey, token).ConfigureAwait(false);
                if (existing is null && zoomMode is null)
                {
                    return;
                }

                var row = existing ?? Fresh(profileId, contentKey);
                row.ZoomMode = zoomMode;
                row.UpdatedAt = Now();
                await UpsertAsync(conn, row, token).ConfigureAwait(false);
            },
            ct);

    /// <summary>Remember <c>volumeBoost</c> (null = "follow the global default") without touching the zoom.</summary>
    public static Task SetVolumeAsync(SqliteConnection connection, long profileId, string contentKey, int? volumeBoost, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                var existing = await GetAsync(conn, profileId, contentKey, token).ConfigureAwait(false);
                if (existing is null && volumeBoost is null)
                {
                    return;
                }

                var row = existing ?? Fresh(profileId, contentKey);
                row.VolumeBoost = volumeBoost;
                row.UpdatedAt = Now();
                await UpsertAsync(conn, row, token).ConfigureAwait(false);
            },
            ct);

    /// <summary>Remember the audio track's language without touching anything else.</summary>
    public static Task SetAudioLangAsync(SqliteConnection connection, long profileId, string contentKey, string? audioLang, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                var existing = await GetAsync(conn, profileId, contentKey, token).ConfigureAwait(false);
                if (existing is null && audioLang is null)
                {
                    return;
                }

                var row = existing ?? Fresh(profileId, contentKey);
                row.AudioLang = audioLang;
                row.UpdatedAt = Now();
                await UpsertAsync(conn, row, token).ConfigureAwait(false);
            },
            ct);

    /// <summary>Remember the subtitle choice — a language, or the "subtitles off" sentinel.</summary>
    public static Task SetSubtitleLangAsync(SqliteConnection connection, long profileId, string contentKey, string? subtitleLang, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                var existing = await GetAsync(conn, profileId, contentKey, token).ConfigureAwait(false);
                if (existing is null && subtitleLang is null)
                {
                    return;
                }

                var row = existing ?? Fresh(profileId, contentKey);
                row.SubtitleLang = subtitleLang;
                row.UpdatedAt = Now();
                await UpsertAsync(conn, row, token).ConfigureAwait(false);
            },
            ct);

    /// <summary>A deleted playlist takes every profile's zoom, volume and track memory for its items with it.</summary>
    public static async Task DeleteBySourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM playback_prefs WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Everything, for Backup &amp; Restore.</summary>
    public static async Task<List<PlaybackPrefsEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM playback_prefs");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<PlaybackPrefsEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapPlaybackPrefs(reader));
        }

        return rows;
    }

    public static async Task<List<long>> InsertAllAsync(SqliteConnection connection, IReadOnlyList<PlaybackPrefsEntity> rows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = new List<long>(rows.Count);
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO playback_prefs ({Columns}) VALUES ($profileId, $contentKey, $zoomMode, $volumeBoost, $updatedAt, $sourceId, $audioLang, $subtitleLang)")
                .Bind("$profileId", row.ProfileId)
                .Bind("$contentKey", row.ContentKey)
                .Bind("$zoomMode", row.ZoomMode)
                .Bind("$volumeBoost", row.VolumeBoost)
                .Bind("$updatedAt", row.UpdatedAt)
                .Bind("$sourceId", row.SourceId)
                .Bind("$audioLang", row.AudioLang)
                .Bind("$subtitleLang", row.SubtitleLang);
            ids.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return ids;
    }

    public static async Task ClearZoomColumnAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("UPDATE playback_prefs SET zoomMode = NULL");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task ClearVolumeColumnAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("UPDATE playback_prefs SET volumeBoost = NULL");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task DropEmptyRowsAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command(
            """
            DELETE FROM playback_prefs WHERE zoomMode IS NULL AND volumeBoost IS NULL
            AND audioLang IS NULL AND subtitleLang IS NULL
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Forget every per-item zoom, keeping the per-item volumes.</summary>
    public static Task ClearZoomAsync(SqliteConnection connection, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                await ClearZoomColumnAsync(conn, token).ConfigureAwait(false);
                await DropEmptyRowsAsync(conn, token).ConfigureAwait(false);
            },
            ct);

    /// <summary>Forget every per-item volume, keeping the per-item zoom modes.</summary>
    public static Task ClearVolumeAsync(SqliteConnection connection, CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                await ClearVolumeColumnAsync(conn, token).ConfigureAwait(false);
                await DropEmptyRowsAsync(conn, token).ConfigureAwait(false);
            },
            ct);

    /// <summary>Live counts for the Settings rows' chips ("3 saved" / "None saved").</summary>
    public static async Task<int> ObserveZoomCountAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT COUNT(*) FROM playback_prefs WHERE zoomMode IS NOT NULL");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    public static async Task<int> ObserveVolumeCountAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT COUNT(*) FROM playback_prefs WHERE volumeBoost IS NOT NULL");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>
    /// A new row for <c>contentKey</c>, knowing its playlist. Every setter copies an existing row rather
    /// than rebuilding it, so a zoom change can never clear the volume, the playlist or the track choices.
    /// </summary>
    private static PlaybackPrefsEntity Fresh(long profileId, string contentKey) => new()
    {
        ProfileId = profileId,
        ContentKey = contentKey,
        SourceId = SourceIdOfPinKey(contentKey),
    };

    /// <summary>
    /// Mobile <c>sourceIdOfPinKey</c>: the playlist an <c>enginePinKey</c> belongs to, or -1 for a legacy
    /// stream-URL key — the leading segment before the first colon when it parses as an id.
    /// </summary>
    private static long SourceIdOfPinKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var prefix = key.Contains(':') ? key[..key.IndexOf(':')] : key;
        return long.TryParse(prefix, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) ? id : -1L;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
