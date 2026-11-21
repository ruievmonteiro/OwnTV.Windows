using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Reads EPG data from a Stalker portal. The whole guide is requested once with a
/// numeric <c>period</c> (hours) and keyed by channel id. Portals that do not support
/// that bulk shape fall back to parallel per-channel requests.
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

        var bulk = await TryFetchBulkAsync(request, progress, ct).ConfigureAwait(false);
        if (bulk is { Count: > 0 })
        {
            var mapped = Filter(bulk, wanted, reverseMap, request);
            if (mapped.Count > 0)
            {
                return new EpgBatch(mapped, DateTimeOffset.UtcNow);
            }
        }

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

        var parsed = new List<Programme>();
        foreach (var body in bodies)
        {
            if (body is not null)
            {
                parsed.AddRange(StalkerEpgParser.Parse(body));
            }
        }

        return new EpgBatch(Filter(parsed, wanted, reverseMap, request), DateTimeOffset.UtcNow);
    }

    private async Task<IReadOnlyList<Programme>?> TryFetchBulkAsync(
        EpgRequest request,
        IProgress<EpgFetchProgress>? progress,
        CancellationToken ct)
    {
        var hours = (int)Math.Clamp(
            Math.Ceiling((request.ToUtc - request.FromUtc).TotalHours), 1, 720);
        progress?.Report(new EpgFetchProgress(0, 1));
        try
        {
            var body = await _client.GetStringAsync(
                StalkerUris.BuildBulkEpgUri(_client.PortalUrl, hours), ct).ConfigureAwait(false);
            return StalkerEpgParser.Parse(body);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Older portals reject the bulk call; the per-channel path covers them.
            return null;
        }
        finally
        {
            progress?.Report(new EpgFetchProgress(1, 1));
        }
    }

    private static List<Programme> Filter(
        IEnumerable<Programme> programmes,
        HashSet<string> wanted,
        IReadOnlyDictionary<string, string> reverseMap,
        EpgRequest request)
    {
        var seen = new HashSet<(string, long)>();
        var result = new List<Programme>();
        foreach (var programme in programmes)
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
                result.Add(normalised);
            }
        }

        return result;
    }

    public void Dispose() => _client.Dispose();
}
