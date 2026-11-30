namespace OwnTV.Core.Download;

/// <summary>
/// Opens another connection only while every connection already added has made the transfer
/// clearly faster. Mirrors Core 1.0.72's <c>ConnectionRamp</c>.
/// </summary>
public sealed class ConnectionRamp
{
    public const int MaxConnections = 8;

    /// <summary>A new connection must add at least a tenth of the current speed to earn the next.</summary>
    private const int GainDivisor = 10;

    private long? _lastSpeed;
    private bool _stopped;

    public bool ShouldAdd(int connections, int cap, long? bytesPerSecond)
    {
        if (_stopped || connections <= 0 || connections >= Math.Min(cap, MaxConnections) || bytesPerSecond is null)
        {
            return false;
        }

        var previous = _lastSpeed;
        _lastSpeed = bytesPerSecond;
        if (previous is { } value && bytesPerSecond < value + value / GainDivisor)
        {
            _stopped = true;
            return false;
        }

        return true;
    }

    /// <summary>The provider refused a connection: never ask for more on this attempt.</summary>
    public void Stop() => _stopped = true;
}

/// <summary>
/// Transfer speed over the last few seconds. A sliding window, so a resume or a stall shows the
/// speed now instead of bytes-since-start. Mirrors Core 1.0.72's <c>TransferRate</c>.
/// </summary>
public sealed class TransferRate
{
    private const long MinimumSpanMs = 900;

    private readonly Queue<(long AtMs, long Bytes)> _samples = new();
    private readonly long _windowMs;

    public TransferRate(long windowMs = 5_000)
    {
        _windowMs = Math.Max(MinimumSpanMs, windowMs);
    }

    /// <summary>Records cumulative <paramref name="bytes"/> at <paramref name="atMs"/>.</summary>
    public long? Sample(long atMs, long bytes)
    {
        if (_samples.Count > 0 && bytes < _samples.Last().Bytes)
        {
            _samples.Clear();
        }

        _samples.Enqueue((atMs, bytes));
        while (_samples.Count > 2 && atMs - _samples.Peek().AtMs > _windowMs)
        {
            _samples.Dequeue();
        }

        var (startMs, startBytes) = _samples.Peek();
        var elapsed = atMs - startMs;
        return elapsed < MinimumSpanMs ? null : (bytes - startBytes) * 1000 / elapsed;
    }

    /// <summary>Seconds until completion; null while speed cannot be measured yet.</summary>
    public static long? EtaSeconds(long remainingBytes, long? bytesPerSecond)
    {
        if (bytesPerSecond is not > 0 || remainingBytes <= 0)
        {
            return null;
        }

        return (remainingBytes + bytesPerSecond.Value - 1) / bytesPerSecond.Value;
    }
}

/// <summary>Arithmetic and provider limits shared by the download engine and its tests.</summary>
public static class DownloadPolicy
{
    public const int SessionLimitCode = 458;
    public const int TooManyRequestsCode = 429;

    /// <summary>Effective connection count: never above the configured ceiling or the provider cap.</summary>
    public static int EffectiveCap(int configured, int providerCap)
    {
        var ceiling = Math.Clamp(configured, 1, ConnectionRamp.MaxConnections);
        var provider = Math.Clamp(providerCap, 1, ConnectionRamp.MaxConnections);
        return Math.Min(ceiling, provider);
    }

    public static bool IsProviderRefusal(int statusCode) =>
        statusCode is TooManyRequestsCode or SessionLimitCode;

    /// <summary>Short backoff for a throttled provider; zero for an unrelated failure.</summary>
    public static int BackoffSeconds(int statusCode, int? retryAfterSeconds) =>
        IsProviderRefusal(statusCode) ? Math.Clamp(retryAfterSeconds ?? 30, 1, 300) : 0;
}
