namespace OwnTV.Core.Playback;

/// <summary>
/// Stored form of the one panel-wide lesson the Windows ladder persists: this host refuses
/// the default User-Agent and answers the fallback identity instead (Core
/// <c>ProviderLessons.Kind.BLOCKS_DEFAULT_UA</c>, kept across app starts for a week).
/// One lesson per line: <c>BLOCKS_DEFAULT_UA\t{host}\t{learnedAtMs}</c> — the same shape
/// Core stores, so a line this build cannot read is skipped, never fatal: an expired,
/// unknown-kind or damaged entry simply falls through the ladder as if never learned.
/// </summary>
public static class ProviderLessonCodec
{
    /// <summary>General-settings key of the single stored lessons blob (one text value,
    /// mirroring Core's single DataStore blob; device-local, never backed up or synced).</summary>
    public const string SettingsKey = "provider_lessons";

    public const string BlocksDefaultUaKind = "BLOCKS_DEFAULT_UA";

    /// <summary>Core <c>ProviderLessons.EXPIRY_MS</c>: a week.</summary>
    public const long ExpiryMs = 7L * 24 * 60 * 60 * 1000;

    /// <summary>Encode host → learned-at (wall-clock ms), one line each, hosts sorted for a
    /// stable stored form. Callers prune expired entries first (or accept them stored;
    /// <see cref="Decode"/> drops them on read either way).</summary>
    public static string Encode(IReadOnlyDictionary<string, long> blocksDefaultUaLearnedAtMs)
    {
        ArgumentNullException.ThrowIfNull(blocksDefaultUaLearnedAtMs);
        var lines = blocksDefaultUaLearnedAtMs
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{BlocksDefaultUaKind}\t{kv.Key}\t{kv.Value}");
        return string.Join("\n", lines);
    }

    /// <summary>The BLOCKS_DEFAULT_UA lessons in <paramref name="text"/> still younger than
    /// <see cref="ExpiryMs"/> at <paramref name="nowMs"/>. Any line this build cannot read —
    /// wrong shape, unknown kind, unparseable stamp, expired — is skipped, never fatal.</summary>
    public static Dictionary<string, long> Decode(string? text, long nowMs)
    {
        var lessons = new Dictionary<string, long>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text))
        {
            return lessons;
        }

        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split('\t');
            if (parts.Length != 3 || parts[1].Length == 0)
            {
                continue;
            }

            if (!string.Equals(parts[0], BlocksDefaultUaKind, StringComparison.Ordinal))
            {
                continue;
            }

            if (!long.TryParse(parts[2], out var at))
            {
                continue;
            }

            if (nowMs - at >= ExpiryMs)
            {
                continue;
            }

            lessons[parts[1]] = at;
        }

        return lessons;
    }

    /// <summary>Whether a lesson learned at <paramref name="learnedAtMs"/> is still valid at
    /// <paramref name="nowMs"/> (Core: expired once its age reaches <see cref="ExpiryMs"/>).</summary>
    public static bool IsValid(long learnedAtMs, long nowMs) => nowMs - learnedAtMs < ExpiryMs;
}
