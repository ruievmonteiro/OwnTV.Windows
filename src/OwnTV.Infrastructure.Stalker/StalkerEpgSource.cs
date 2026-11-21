using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Reads EPG data from a Stalker portal. One <c>get_epg_info</c> request is issued
/// per channel and period (yesterday/today/tomorrow); entries outside the requested
/// window and unknown channels are discarded before they reach the store.
/// </summary>
public sealed class StalkerEpgSource : IEpgSource, IDisposable
{
    // A channel list can contain hundreds of entries; sequential requests take minutes.
    private const int MaxConcurrency = 8;

    private readonly StalkerPortalClient _client;

    public StalkerEpgSource(StalkerEpgOptions options, HttpClient? httpClient = null)
    {
        _client = new StalkerPortalClient(options, httpClient);
    }

    public static string BuildUri(
        string portalUrl,
        string channelId,
        string period,
        string? token = null) =>
        StalkerUris.BuildEpgUri(portalUrl, channelId, period, token);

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

    public async Task<EpgBatch> FetchAsync(EpgRequest request, CancellationToken ct = default) =>
        await FetchCoreAsync(request, null, ct).ConfigureAwait(false);

    /// <summary>Fetches with progress reporting for interactive callers.</summary>
    public Task<EpgBatch> FetchAsync(
        EpgRequest request,
        IProgress<EpgFetchProgress>? progress,
        CancellationToken ct = default) =>
        FetchCoreAsync(request, progress, ct);

    private async Task<EpgBatch> FetchCoreAsync(
        EpgRequest request,
        IProgress<EpgFetchProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var wanted = request.ChannelKeys.ToHashSet(StringComparer.Ordinal);
        var reverseMap = _client.ChannelIds
            .GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal);
        var periods = PeriodsFor(request.FromUtc, request.ToUtc);
        var jobs = (
            from key in request.ChannelKeys
            from period in periods
            select (Key: key, Period: period)
        ).ToArray();

        var bodies = new string?[jobs.Length];
        var completed = 0;
        Exception? firstFailure = null;
        progress?.Report(new EpgFetchProgress(0, jobs.Length));

        await Parallel.ForEachAsync(
            Enumerable.Range(0, jobs.Length),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxConcurrency,
                CancellationToken = ct
            },
            async (index, token) =>
            {
                try
                {
                    var (key, period) = jobs[index];
                    var channelId = _client.ChannelIds.TryGetValue(key, out var mapped) ? mapped : key;
                    var uri = BuildUri(_client.PortalUrl, channelId, period);
                    bodies[index] = await _client.GetStringAsync(uri, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One dead channel must not discard the whole guide.
                    Interlocked.CompareExchange(ref firstFailure, ex, null);
                }
                finally
                {
                    progress?.Report(new EpgFetchProgress(
                        Interlocked.Increment(ref completed), jobs.Length));
                }
            }).ConfigureAwait(false);

        if (jobs.Length > 0 && bodies.All(body => body is null))
        {
            throw new InvalidOperationException(
                "O portal Stalker não devolveu dados de programação.",
                firstFailure);
        }

        var seen = new HashSet<(string, long)>();
        var programmes = new List<Programme>();
        for (var index = 0; index < jobs.Length; index++)
        {
            var body = bodies[index];
            if (body is null)
            {
                continue;
            }

            foreach (var programme in StalkerEpgParser.Parse(body))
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

        return new EpgBatch(programmes, DateTimeOffset.UtcNow);
    }

    public void Dispose() => _client.Dispose();
}
