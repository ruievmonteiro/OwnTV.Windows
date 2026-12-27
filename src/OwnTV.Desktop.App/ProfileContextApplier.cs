using OwnTV.Core.Domain;

namespace OwnTV.Desktop.App;

/// <summary>
/// Orders overlapping profile-change applications. Each <see cref="ApplyAsync"/> call takes
/// the next sequence number before its asynchronous read; if a newer change began while the
/// read was in flight, the stale result is dropped instead of applying an obsolete profile
/// context over the newer one. Interlocked increment alone does not order the read+apply
/// segments — the sequence check at apply time does.
/// </summary>
internal sealed class ProfileContextApplier
{
    private long _sequence;

    /// <summary>
    /// Reads the current profile and, only if no newer change superseded this one, applies it
    /// synchronously. Returns the applied sequence, or -1 when superseded.
    /// </summary>
    public async Task<long> ApplyAsync(Func<Task<Profile?>> readCurrent, Action<Profile?> apply)
    {
        ArgumentNullException.ThrowIfNull(readCurrent);
        ArgumentNullException.ThrowIfNull(apply);
        var sequence = Interlocked.Increment(ref _sequence);
        var profile = await readCurrent().ConfigureAwait(true);
        if (Volatile.Read(ref _sequence) != sequence)
        {
            return -1;
        }

        apply(profile);
        return sequence;
    }

    /// <summary>True when <paramref name="sequence"/> is still the latest begun change.</summary>
    public bool IsLatest(long sequence) => Volatile.Read(ref _sequence) == sequence;
}
