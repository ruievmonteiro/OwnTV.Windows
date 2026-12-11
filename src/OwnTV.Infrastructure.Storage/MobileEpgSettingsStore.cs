using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IEpgSettingsStore" />: Stalker/EPG provider settings in
/// <c>windows_meta</c> under the same <c>epg.*</c> / <c>stalker.mac.*</c> keys the legacy settings
/// table used, with identical validation and clamping. Per-source EPG configuration remains on
/// <c>windows_source_epg_extensions</c> via <see cref="MobileSourceRepository" />.
/// </summary>
public sealed class MobileEpgSettingsStore(MobileDatabase database) : IEpgSettingsStore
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

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<EpgSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `key`, `value` FROM windows_meta WHERE `key` LIKE 'epg.%';
            """);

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
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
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
                         (PasswordKey, settings.Password ?? string.Empty),
                     })
            {
                await using var command = conn.Command("""
                    INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
                    ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
                    """).Bind("$key", name).Bind("$value", text);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, string>> LoadStalkerMacsAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `key`, `value` FROM windows_meta WHERE `key` LIKE 'stalker.mac.%';
            """);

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
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
                ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
                """).Bind("$key", StalkerMacKey(portalUrl)).Bind("$value", mac.Trim());
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Portal keys ignore trailing slashes and case, matching source URLs from imports.</summary>
    private static string StalkerMacKey(string portalUrl) =>
        StalkerMacPrefix + portalUrl.Trim().TrimEnd('/').ToLowerInvariant();
}
