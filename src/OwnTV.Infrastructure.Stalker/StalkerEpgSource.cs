using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Reads EPG data from a Stalker portal over HTTP. One <c>get_epg_info</c> request is
/// issued per channel and period (yesterday/today/tomorrow); entries outside the
/// requested window and unknown channels are discarded before they reach the store.
/// </summary>
public sealed class StalkerEpgSource : IEpgSource, IDisposable
{
    private readonly StalkerEpgOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public StalkerEpgSource(StalkerEpgOptions options, HttpClient? httpClient = null)
    {
        _options = options;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _ownsClient = httpClient is null;
    }

    public static string BuildUri(string portalUrl, string channelId, string period, string? token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portalUrl);

        var baseUrl = portalUrl.TrimEnd('/');
        if (!baseUrl.EndsWith("/server/api", StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = string.Concat(baseUrl, "/server/api");
        }

        var uri = string.Concat(
            baseUrl,
            "/?action=get_epg_info&period=",
            Uri.EscapeDataString(period),
            "&channel_id=",
            Uri.EscapeDataString(channelId));

        if (!string.IsNullOrWhiteSpace(token))
        {
            uri = string.Concat(uri, "&token=", Uri.EscapeDataString(token));
        }

        return uri;
    }

    public static string[] PeriodsFor(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        var today = DateTimeOffset.UtcNow.Date;
        var periods = new List<string>(3);
        if (fromUtc.UtcDateTime.Date < today)
        {
            periods.Add("yesterday");
        }

        periods.Add("today");
        // An exclusive end at tomorrow's midnight does not need tomorrow's data.
        if (toUtc.UtcDateTime > today.AddDays(1))
        {
            periods.Add("tomorrow");
        }

        return periods.ToArray();
    }

    public async Task<EpgBatch> FetchAsync(EpgRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_options.IsConfigured)
        {
            throw new InvalidOperationException("Stalker portal URL is not configured.");
        }

        var wanted = request.ChannelKeys.ToHashSet(StringComparer.Ordinal);
        var reverseMap = _options.ChannelIds
            .GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal);
        var periods = PeriodsFor(request.FromUtc, request.ToUtc);
        var seen = new HashSet<(string, long)>();
        var programmes = new List<Programme>();

        foreach (var key in request.ChannelKeys)
        {
            var channelId = _options.ChannelIds.TryGetValue(key, out var mapped) ? mapped : key;
            foreach (var period in periods)
            {
                ct.ThrowIfCancellationRequested();
                var uri = BuildUri(_options.PortalUrl!, channelId, period, _options.Token);
                var xml = await _http.GetStringAsync(uri, ct).ConfigureAwait(false);

                foreach (var programme in StalkerEpgParser.Parse(xml))
                {
                    var canonical = reverseMap.GetValueOrDefault(programme.ChannelKey, programme.ChannelKey);
                    if (!wanted.Contains(canonical) ||
                        programme.EndUtc <= request.FromUtc ||
                        programme.StartUtc >= request.ToUtc)
                    {
                        continue;
                    }

                    var normalised = programme with { ChannelKey = canonical };
                    if (seen.Add((canonical, normalised.StartUtc.UtcTicks)))
                    {
                        programmes.Add(normalised);
                    }
                }
            }
        }

        return new EpgBatch(programmes, DateTimeOffset.UtcNow);
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
