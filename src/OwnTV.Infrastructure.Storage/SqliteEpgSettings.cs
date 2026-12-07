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
    private const string SerialNumberKey = "epg.serialNumber";
    private const string DeviceIdKey = "epg.deviceId";
    private const string DeviceId2Key = "epg.deviceId2";
    private const string SignatureKey = "epg.signature";
    private const string UserAgentKey = "epg.userAgent";
    private const string RefererKey = "epg.referer";
    private const string LoginKey = "epg.login";
    private const string PasswordKey = "epg.password";
    private const string StalkerMacPrefix = "stalker.mac.";
    private const string RefreshHoursKey = "epg.refreshHours";
    private const int DefaultRefreshHours = 6;
    private const int MinRefreshHours = 1;
    private const int MaxRefreshHours = 720;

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

        var refreshHours = int.TryParse(
            values.GetValueOrDefault(RefreshHoursKey),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var parsed)
            ? Math.Clamp(parsed, MinRefreshHours, MaxRefreshHours)
            : DefaultRefreshHours;

        return new EpgSettings(
            values.GetValueOrDefault(PortalUrlKey),
            values.GetValueOrDefault(TokenKey),
            values.GetValueOrDefault(ChannelMapKey, string.Empty),
            values.GetValueOrDefault(StreamTemplateKey, string.Empty),
            values.GetValueOrDefault(MacKey, string.Empty),
            refreshHours,
            NullIfBlank(values.GetValueOrDefault(SerialNumberKey)),
            NullIfBlank(values.GetValueOrDefault(DeviceIdKey)),
            NullIfBlank(values.GetValueOrDefault(DeviceId2Key)),
            NullIfBlank(values.GetValueOrDefault(SignatureKey)),
            NullIfBlank(values.GetValueOrDefault(UserAgentKey)),
            NullIfBlank(values.GetValueOrDefault(RefererKey)),
            NullIfBlank(values.GetValueOrDefault(LoginKey)),
            values.GetValueOrDefault(PasswordKey) is { Length: > 0 } password ? password : null);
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

        if (settings.RefreshHours < MinRefreshHours || settings.RefreshHours > MaxRefreshHours)
        {
            throw new ArgumentOutOfRangeException(
                nameof(settings),
                settings.RefreshHours,
                $"EPG refresh interval must be between {MinRefreshHours} and {MaxRefreshHours} hours.");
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
                     (MacKey, settings.Mac?.Trim() ?? string.Empty),
                     (RefreshHoursKey, settings.RefreshHours.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                     (SerialNumberKey, settings.SerialNumber?.Trim() ?? string.Empty),
                     (DeviceIdKey, settings.DeviceId?.Trim() ?? string.Empty),
                     (DeviceId2Key, settings.DeviceId2?.Trim() ?? string.Empty),
                     (SignatureKey, settings.Signature?.Trim() ?? string.Empty),
                     (UserAgentKey, settings.UserAgent?.Trim() ?? string.Empty),
                     (RefererKey, settings.Referer?.Trim() ?? string.Empty),
                     (LoginKey, settings.Login?.Trim() ?? string.Empty),
                     (PasswordKey, settings.Password ?? string.Empty)
                 })
        {
            key.Value = name;
            value.Value = text;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<IReadOnlyDictionary<string, string>> LoadStalkerMacsAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key LIKE 'stalker.mac.%';";

        var macs = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            macs[reader.GetString(0)[StalkerMacPrefix.Length..]] = reader.GetString(1);
        }

        return macs;
    }

    public async Task SaveStalkerMacAsync(
        string portalUrl,
        string mac,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portalUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(mac);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", StalkerMacKey(portalUrl));
        command.Parameters.AddWithValue("$value", mac.Trim());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Portal keys ignore trailing slashes and case, matching source URLs from imports.</summary>
    private static string StalkerMacKey(string portalUrl) =>
        StalkerMacPrefix + portalUrl.Trim().TrimEnd('/').ToLowerInvariant();
}
