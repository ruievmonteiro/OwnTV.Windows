using System.Security.Cryptography;
using System.Text;

namespace OwnTV.Sync.Local;

/// <summary>
/// Short-lived PIN window used when another OwnTV device pairs into this PC.
/// The PIN is only valid while the window is open and is burned after repeated failures.
/// </summary>
public sealed class PairingState
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly TimeProvider _time;

    private string _pin = string.Empty;
    private string _session = string.Empty;
    private DateTimeOffset _expiresAt;
    private int _attempts;
    private bool _active;

    /// <summary>
    /// Stable secret for Core's manual sync container. Unlike the PIN window it survives pairing,
    /// so a `/sync/hello` answer and the `/backup.own` it opens always use the same key.
    /// </summary>
    public string HostingSecret { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public PairingState(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                ExpireIfNeeded();
                return _active;
            }
        }
    }

    public string? ActivePin
    {
        get
        {
            lock (_gate)
            {
                ExpireIfNeeded();
                return _active ? _pin : null;
            }
        }
    }

    public DateTimeOffset? ExpiresAt
    {
        get
        {
            lock (_gate)
            {
                ExpireIfNeeded();
                return _active ? _expiresAt : null;
            }
        }
    }

    public string Begin(TimeSpan? lifetime = null)
    {
        lock (_gate)
        {
            _pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("000000", System.Globalization.CultureInfo.InvariantCulture);
            _session = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _expiresAt = _time.GetUtcNow().Add(lifetime ?? DefaultLifetime);
            _attempts = 0;
            _active = true;
            return _pin;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _active = false;
            _pin = string.Empty;
            _session = string.Empty;
        }
    }

    /// <summary>Constant-time PIN check; five failures close the window.</summary>
    public bool Validate(string pin)
    {
        lock (_gate)
        {
            ExpireIfNeeded();
            if (!_active)
            {
                return false;
            }

            _attempts++;
            var matches = FixedTimeEquals(_pin, pin);
            if (!matches && _attempts >= MaxAttempts)
            {
                _active = false;
                _pin = string.Empty;
                _session = string.Empty;
            }

            return matches;
        }
    }

    public string SessionSecret
    {
        get
        {
            lock (_gate)
            {
                ExpireIfNeeded();
                return _active ? _session : string.Empty;
            }
        }
    }

    private void ExpireIfNeeded()
    {
        if (_active && _time.GetUtcNow() >= _expiresAt)
        {
            _active = false;
            _pin = string.Empty;
            _session = string.Empty;
        }
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        if (expected.Length != actual.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(actual));
    }
}
