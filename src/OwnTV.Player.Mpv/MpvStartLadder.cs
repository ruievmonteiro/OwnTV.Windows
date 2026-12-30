using System.Globalization;

namespace OwnTV.Player.Mpv;

/// <summary>One internal mpv-only rescue attempt after an open/decoder failure.</summary>
public enum MpvStartRung
{
    /// <summary>The normal vo/hwdec/buffer settings.</summary>
    Default,
    /// <summary>Tell libavformat to ignore corrupt data while probing.</summary>
    TolerantDemux,
    /// <summary>Force software decoding; catches a busy or broken hardware decoder.</summary>
    SoftwareDecoder,
    /// <summary>Shrink the live cache so a stuck readahead cannot hold the first frame.</summary>
    ReducedBuffers,
}

/// <summary>
/// The mpv-only fallback ladder for a stream that failed before its first frame. Pure decisions:
/// no second engine, no URL rewrites and no network retries. A provider/network refusal must never
/// climb this ladder — it would only hammer the same endpoint with a different demuxer.
/// </summary>
public static class MpvStartLadder
{
    private static readonly MpvStartRung[] PlanArray =
    [
        MpvStartRung.Default,
        MpvStartRung.TolerantDemux,
        MpvStartRung.SoftwareDecoder,
        MpvStartRung.ReducedBuffers,
    ];

    public static IReadOnlyList<MpvStartRung> Plan { get; } = Array.AsReadOnly(PlanArray);

    /// <summary>
    /// Whether a failure can be helped by changing mpv's own options. Network/read/no-data errors
    /// are deliberately excluded: the ladder is not a network retry mechanism.
    /// </summary>
    public static bool IsLocalStartFailure(string? error) => error switch
    {
        null => false,
        MpvPlaybackError.Network => false,
        MpvPlaybackError.Read => false,
        MpvPlaybackError.NoData => false,
        _ => true,
    };

    /// <summary>Next rung after <paramref name="current"/>, or null when the ladder is spent.</summary>
    public static MpvStartRung? Next(MpvStartRung current, string? error)
    {
        if (!IsLocalStartFailure(error))
        {
            return null;
        }

        var index = Array.IndexOf(PlanArray, current);
        return index >= 0 && index + 1 < Plan.Count ? Plan[index + 1] : null;
    }

    /// <summary>Options this rung adds on top of the normal startup settings.</summary>
    public static IReadOnlyList<(string Name, string Value)> OptionsFor(MpvStartRung rung) => rung switch
    {
        // Core's tolerant demux (OwnTVPlayer.demuxerLavfOptionsFor): drop corrupt packets, synthesise
        // missing timestamps, and ignore decode errors while probing.
        MpvStartRung.TolerantDemux => [("demuxer-lavf-o", "fflags=+discardcorrupt+genpts,err_detect=ignore_err")],
        MpvStartRung.SoftwareDecoder => [("hwdec", "no")],
        MpvStartRung.ReducedBuffers =>
        [
            ("cache", "yes"),
            ("cache-secs", "1"),
            ("demuxer-readahead-secs", "1"),
        ],
        _ => [],
    };

    public static string Label(MpvStartRung rung) => rung.ToString();

    public static string FormatSeconds(long seconds) => seconds.ToString(CultureInfo.InvariantCulture);
}
