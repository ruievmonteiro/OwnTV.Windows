using System.Net;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Play-time throttle retry (Core 1.0.73 <c>StreamUrlResolver.retryThrottled</c>): a portal that
/// rate-limits counts catalogue sync requests against the same budget, so the request that starts
/// playback can be refused with HTTP 429 while a sync runs. The viewer pressing Play outranks the
/// sync: wait and ask again, up to <see cref="MaxAttempts"/> attempts in all, with waits of 1s, 2s
/// and 3s — or the portal's longer Retry-After, capped at <see cref="MaxDelay"/>. Any other
/// failure, and the last 429, propagate as thrown. Applied only to playback resolution, never to
/// catalogue sync or to the authentication retry in <see cref="StalkerPortalClient"/>.
/// </summary>
public static class StalkerPlaybackRetry
{
    /// <summary>Attempts at a throttled play-time call: the first one and three more.</summary>
    public const int MaxAttempts = 4;

    private static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxDelayLimit = TimeSpan.FromSeconds(5);

    public static async Task<T> RunAsync<T>(
        Func<Task<T>> call,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        delay ??= Task.Delay;

        var attempt = 1;
        while (true)
        {
            try
            {
                return await call().ConfigureAwait(false);
            }
            catch (StalkerHttpException ex)
                when (ex.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxAttempts)
            {
                // Retry-After: 0 (some portals send it with every 429) must not re-ask at once:
                // the wait is at least our own 1s/2s/3s, at most 5s.
                var wait = Max(ex.RetryAfter ?? TimeSpan.Zero, BaseDelay * attempt);
                if (wait > MaxDelayLimit)
                {
                    wait = MaxDelayLimit;
                }

                await delay(wait, ct).ConfigureAwait(false);
                attempt++;
            }
        }
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left >= right ? left : right;
}
