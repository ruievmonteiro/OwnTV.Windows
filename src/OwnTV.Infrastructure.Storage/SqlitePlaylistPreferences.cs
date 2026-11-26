using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Playlist choices stored in the shared key/value settings table.</summary>
public sealed class SqlitePlaylistPreferences(StorageDatabase database) : IPlaylistPreferencesStore
{
    private const string DefaultKey = "playlist.defaultSource";
    private const string RefreshPrefix = "playlist.refresh.";
    private const string CleanNamesPrefix = "playlist.cleanNames.";
    private const string NameStripPrefix = "playlist.nameStrip.";

    private readonly StorageDatabase _database = database;

    public async Task<PlaylistPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT key, value FROM settings
             WHERE key = $default OR key LIKE '{RefreshPrefix}%';
            """;
        command.Parameters.AddWithValue("$default", DefaultKey);

        long defaultId = -1;
        var refresh = new Dictionary<long, PlaylistRefresh>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = reader.GetString(0);
            if (key == DefaultKey)
            {
                if (long.TryParse(reader.GetString(1), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var parsed) && parsed >= -1)
                {
                    defaultId = parsed;
                }
            }
            else if (long.TryParse(key.AsSpan(RefreshPrefix.Length), NumberStyles.Integer,
                         CultureInfo.InvariantCulture, out var sourceId))
            {
                refresh[sourceId] = PlaylistRefresh.Parse(reader.GetString(1));
            }
        }

        return new PlaylistPreferences(defaultId, refresh);
    }

    public async Task SetDefaultSourceAsync(long sourceId, CancellationToken ct = default)
    {
        if (sourceId < -1)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceId), sourceId, "Source id must be -1 or positive.");
        }

        await UpsertAsync(DefaultKey, sourceId.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
    }

    public async Task SetRefreshAsync(long sourceId, PlaylistRefresh refresh, CancellationToken ct = default)
    {
        if (sourceId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceId), sourceId, "Source id must be positive.");
        }

        ArgumentNullException.ThrowIfNull(refresh);
        await UpsertAsync(RefreshPrefix + sourceId.ToString(CultureInfo.InvariantCulture),
            refresh.Serialize(), ct).ConfigureAwait(false);
    }

    public async Task<ChannelNameCleanupSettings> GetNameCleanupAsync(
        long sourceId,
        CancellationToken ct = default)
    {
        var id = sourceId.ToString(CultureInfo.InvariantCulture);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key IN ($clean, $strip);";
        command.Parameters.AddWithValue("$clean", CleanNamesPrefix + id);
        command.Parameters.AddWithValue("$strip", NameStripPrefix + id);

        var enabled = false;
        string? strip = null;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (reader.GetString(0) == CleanNamesPrefix + id)
            {
                enabled = bool.TryParse(reader.GetString(1), out var parsed) && parsed;
            }
            else
            {
                strip = reader.GetString(1);
            }
        }

        return new ChannelNameCleanupSettings(enabled, strip);
    }

    public async Task SetNameCleanupAsync(
        long sourceId,
        ChannelNameCleanupSettings settings,
        CancellationToken ct = default)
    {
        if (sourceId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceId), sourceId, "Source id must be positive.");
        }

        ArgumentNullException.ThrowIfNull(settings);
        var id = sourceId.ToString(CultureInfo.InvariantCulture);
        await UpsertAsync(CleanNamesPrefix + id, settings.Enabled.ToString(), ct).ConfigureAwait(false);
        await UpsertAsync(NameStripPrefix + id, settings.Strip?.Trim() ?? string.Empty, ct)
            .ConfigureAwait(false);
    }

    public async Task RemoveSourceAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM settings
             WHERE key IN ($refresh, $clean, $strip)
                OR (key = $default AND value = $id);
            """;
        var id = sourceId.ToString(CultureInfo.InvariantCulture);
        command.Parameters.AddWithValue("$refresh", RefreshPrefix + id);
        command.Parameters.AddWithValue("$clean", CleanNamesPrefix + id);
        command.Parameters.AddWithValue("$strip", NameStripPrefix + id);
        command.Parameters.AddWithValue("$default", DefaultKey);
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task UpsertAsync(string key, string value, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
