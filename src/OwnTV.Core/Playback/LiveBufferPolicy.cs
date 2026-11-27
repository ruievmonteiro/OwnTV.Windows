namespace OwnTV.Core.Playback;

/// <summary>mpv live buffer durations, in seconds.</summary>
public sealed record LiveBufferSecs(int Readahead, int Cache);

/// <summary>
/// Live-only buffer policy, ported from OwnTV_Core's LiveBuffer/MpvLiveBuffer. VOD keeps its own
/// latency profile; a chosen live depth sets readahead and cache alike so the cache cannot be
/// swallowed by a shallower manual readahead.
/// </summary>
public static class LiveBufferPolicy
{
    public const string Balanced = "balanced";
    public const string Low = "low";
    public const string Stable = "stable";
    public const string Custom = "custom";

    public const int LowSecs = 2;
    public const int StableSecs = 15;
    public const int CustomMinSecs = 1;
    public const int CustomMaxSecs = 60;
    public const int DefaultCustomSecs = 8;
    public const int MaxPrerollSecs = 30;

    public static int ClampCustom(int secs) => Math.Clamp(secs, CustomMinSecs, CustomMaxSecs);

    public static int ClampPreroll(int secs) => Math.Clamp(secs, 0, MaxPrerollSecs);

    public static LiveBufferSecs Resolve(string? mode, int customSecs, int prerollSecs)
    {
        var preroll = ClampPreroll(prerollSecs);
        var latency = mode?.Trim().ToLowerInvariant() switch
        {
            Low => LowSecs,
            Stable => StableSecs,
            Custom => ClampCustom(customSecs),
            _ => (int?)null,
        };

        // Balanced keeps the safe desktop pair. A choice sets both alike, and the pre-buffer
        // raises the floor so a deep pre-roll can actually be filled.
        if (latency is null)
        {
            return new LiveBufferSecs(10, 30);
        }

        var secs = Math.Max(latency.Value, preroll);
        return new LiveBufferSecs(secs, secs);
    }
}
