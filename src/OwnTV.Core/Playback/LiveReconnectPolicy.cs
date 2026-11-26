namespace OwnTV.Core.Playback;

/// <summary>Why a live reconnect stopped.</summary>
public enum LiveReconnectStop
{
    None,
    Attempts,
    Budget,
}

/// <summary>Decision taken when a live feed ends.</summary>
public sealed record LiveReconnectDecision(
    bool ShouldReconnect,
    TimeSpan Delay,
    LiveReconnectStop Stop = LiveReconnectStop.None);

/// <summary>
/// Bounded reconnect budget for one live tune. Attempts are only credited back after a full minute
/// of uninterrupted picture; a channel that dies every few seconds gives up instead of looping.
/// </summary>
public sealed class LiveReconnectPolicy
{
    public const int MaxAttempts = 8;
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan HealthyAfter = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan NoticeAfter = TimeSpan.FromSeconds(10);

    private static readonly long[] DelaysMs = [1_500, 3_000, 6_000, 10_000, 15_000];

    private readonly Func<long> _now;
    private long? _firstFailureTicks;
    private long? _lastFailureTicks;
    private long? _healthySinceTicks;
    private int _attempts;
    private bool _stalled;

    public LiveReconnectPolicy(Func<long>? now = null) =>
        _now = now ?? (() => Environment.TickCount64);

    public int Attempts => _attempts;

    public void Reset()
    {
        _firstFailureTicks = null;
        _lastFailureTicks = null;
        _healthySinceTicks = null;
        _attempts = 0;
        _stalled = false;
    }

    /// <summary>Credits recovery only after the picture has held for [HealthyAfter].</summary>
    public void NotePlaying()
    {
        var now = _now();
        if (_stalled)
        {
            _stalled = false;
            _healthySinceTicks = now;
            return;
        }

        if (_healthySinceTicks is null)
        {
            _healthySinceTicks = now;
            return;
        }

        if (now - _healthySinceTicks.Value >= HealthyAfter.TotalMilliseconds)
        {
            _attempts = 0;
            _firstFailureTicks = null;
            _healthySinceTicks = now;
        }
    }

    public LiveReconnectDecision NoteFailure()
    {
        var now = _now();
        _healthySinceTicks = null;
        _lastFailureTicks = now;
        _stalled = true;

        if (_firstFailureTicks is null)
        {
            _firstFailureTicks = now;
        }

        if (_attempts >= MaxAttempts)
        {
            _stalled = false;
            return new LiveReconnectDecision(false, TimeSpan.Zero, LiveReconnectStop.Attempts);
        }

        if (now - _firstFailureTicks!.Value >= Budget.TotalMilliseconds)
        {
            _stalled = false;
            return new LiveReconnectDecision(false, TimeSpan.Zero, LiveReconnectStop.Budget);
        }

        var delay = DelaysMs[Math.Min(_attempts, DelaysMs.Length - 1)];
        _attempts++;
        return new LiveReconnectDecision(true, TimeSpan.FromMilliseconds(delay));
    }

    public bool NoticeDue() =>
        _stalled && _lastFailureTicks is { } since &&
        _now() - since >= NoticeAfter.TotalMilliseconds;
}
