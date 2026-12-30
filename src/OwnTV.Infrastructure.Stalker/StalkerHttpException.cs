using System.Net;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// A non-success portal answer. Carries the HTTP status and the portal's Retry-After
/// (when sent) so playback resolution can apply the Core throttle retry; derives from
/// <see cref="HttpRequestException"/> so existing handling is unchanged.
/// </summary>
public sealed class StalkerHttpException(HttpStatusCode statusCode, TimeSpan? retryAfter)
    : HttpRequestException($"Stalker portal answered HTTP {(int)statusCode} ({statusCode}).", null, statusCode)
{
    /// <summary>The portal's Retry-After, when it sent a delta-seconds one.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
