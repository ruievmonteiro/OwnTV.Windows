using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Stalker connection settings stored in the shared key/value settings table.</summary>
public sealed class SqliteEpgSettings(StorageDatabase database) : IEpgSettingsStore
{
    private const string PortalUrlKey = "epg.portalUrl";
    private const string TokenKey = "epg.token";
    private const string ChannelMapKey = "epg.channelMap";
    private const string StreamTemplateKey = "epg.streamTemplate";
    private const string MacKey = "epg.mac";

    private readonly StorageDatabase _database = database;

    public async Task<EpgSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key LIKE 'epg.%';";

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            values[reader.GetString(0)] = reader.GetString(1);
        }

        return new EpgSettings(
            values.GetValueOrDefault(PortalUrlKey),
            values.GetValueOrDefault(TokenKey),
            values.GetValueOrDefault(ChannelMapKey, string.Empty),
            values.GetValueOrDefault(StreamTemplateKey, string.Empty),
            values.GetValueOrDefault(MacKey, string.Empty));
    }

    public async Task SaveAsync(EpgSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var portal = settings.PortalUrl?.Trim();
        Uri? uri = null;
        if (!string.IsNullOrWhiteSpace(portal) && !Uri.TryCreate(portal, UriKind.Absolute, out uri))
        {
            throw new ArgumentException("Portal URL must be absolute.", nameof(settings));
        }

        if (!string.IsNullOrWhiteSpace(portal) &&
            uri!.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Portal URL must use http or https.", nameof(settings));
        }

        var streamTemplate = settings.StreamTemplate?.Trim() ?? string.Empty;
        if (streamTemplate.Length > 0 &&
            !streamTemplate.Contains("{id}", StringComparison.Ordinal))
        {
            throw new ArgumentException("Stream template must contain the {id} placeholder.", nameof(settings));
        }

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;

        var key = command.Parameters.Add("$key", SqliteType.Text);
        var value = command.Parameters.Add("$value", SqliteType.Text);
        foreach (var (name, text) in new[]
                 {
                     (PortalUrlKey, portal ?? string.Empty),
                     (TokenKey, settings.Token?.Trim() ?? string.Empty),
                     (ChannelMapKey, settings.ChannelMap?.Trim() ?? string.Empty),
                     (StreamTemplateKey, streamTemplate),
                     (MacKey, settings.Mac?.Trim() ?? string.Empty)
                 })
        {
            key.Value = name;
            value.Value = text;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
