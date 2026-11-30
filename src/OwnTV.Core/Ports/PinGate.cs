namespace OwnTV.Core.Ports;

/// <summary>Independent PIN doors: guessing one never throttles another.</summary>
public enum PinDoor
{
    Profile = 0,
    Category = 1,
    Settings = 2,
}

/// <summary>Result of one PIN entry. A non-zero wait means the door refused the entry unchecked.</summary>
public readonly record struct PinResult(bool Accepted, int WaitSeconds = 0)
{
    public static PinResult Ok { get; } = new(true);

    public static PinResult Wrong { get; } = new(false);

    public static PinResult Wait(int seconds) => new(false, Math.Max(1, seconds));
}

/// <summary>
/// Shared PIN gate for settings, profile switches and VOD categories. After five wrong entries a
/// door refuses every entry for 30 seconds. State is memory-only, like Core 1.0.72.
/// </summary>
public sealed class PinGate(Func<long>? clock = null)
{
    private const int MaxFailures = 5;
    private const long LockoutMs = 30_000L;

    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private readonly Dictionary<PinDoor, DoorState> _doors = new();
    private readonly object _sync = new();

    /// <summary>First stored hash that matches wins; an empty hash is never accepted.</summary>
    public PinResult Verify(PinDoor door, string? pin, params string?[] hashes)
    {
        ArgumentNullException.ThrowIfNull(pin);
        lock (_sync)
        {
            var state = Get(door);
            var wait = WaitSecondsLocked(state);
            if (wait > 0)
            {
                return PinResult.Wait(wait);
            }

            if (hashes.Any(hash => ProfilePin.Verify(pin, hash)))
            {
                state.Failures = 0;
                return PinResult.Ok;
            }

            state.Failures++;
            if (state.Failures < MaxFailures)
            {
                return PinResult.Wrong;
            }

            state.Failures = 0;
            state.BlockedUntil = _clock() + LockoutMs;
            return PinResult.Wait(WaitSecondsLocked(state));
        }
    }

    public int WaitSeconds(PinDoor door)
    {
        lock (_sync)
        {
            return WaitSecondsLocked(Get(door));
        }
    }

    public void Reset(PinDoor door)
    {
        lock (_sync)
        {
            _doors[door] = new DoorState();
        }
    }

    private DoorState Get(PinDoor door)
    {
        if (!_doors.TryGetValue(door, out var state))
        {
            state = new DoorState();
            _doors[door] = state;
        }

        return state;
    }

    private int WaitSecondsLocked(DoorState state)
    {
        var remaining = state.BlockedUntil - _clock();
        return remaining <= 0 ? 0 : (int)((remaining + 999) / 1000);
    }

    private sealed class DoorState
    {
        public int Failures { get; set; }

        public long BlockedUntil { get; set; }
    }
}
