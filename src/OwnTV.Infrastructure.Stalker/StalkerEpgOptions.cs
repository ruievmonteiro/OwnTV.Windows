using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Stalker portal connection settings. <see cref="ChannelMap"/> is a semicolon-separated
/// list of <c>tvg-id=stalkerChannelId</c> pairs; channels absent from the map use the
/// tvg-id directly as the Stalker channel id.
/// </summary>
public sealed record StalkerEpgOptions(
    string? PortalUrl,
    string? Token = null,
    string ChannelMap = "",
    string StreamTemplate = "",
    string Mac = "",
    string? SerialNumber = null,
    string? DeviceId = null,
    string? DeviceId2 = null,
    string? Signature = null,
    string? UserAgent = null,
    string? Referer = null,
    string? Login = null,
    string? Password = null)
{
    public static StalkerEpgOptions From(EpgSettings settings) =>
        new(settings.PortalUrl, settings.Token, settings.ChannelMap, settings.StreamTemplate, settings.Mac,
            settings.SerialNumber, settings.DeviceId, settings.DeviceId2, settings.Signature,
            settings.UserAgent, settings.Referer, settings.Login, settings.Password);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(PortalUrl);

    public IReadOnlyDictionary<string, string> ChannelIds
    {
        get
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in ChannelMap.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator > 0)
                {
                    var key = pair[..separator].Trim();
                    var value = pair[(separator + 1)..].Trim();
                    if (key.Length > 0 && value.Length > 0)
                    {
                        map[key] = value;
                    }
                }
            }

            return map;
        }
    }
}
