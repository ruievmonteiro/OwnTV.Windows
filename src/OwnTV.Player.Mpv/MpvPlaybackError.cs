using System.Globalization;

namespace OwnTV.Player.Mpv;

/// <summary>
/// Maps the libmpv <c>end_file</c> event into stable, language-neutral error codes.
/// Reason 4 is <c>MPV_END_FILE_REASON_ERROR</c>; a negative error is an mpv error code.
/// The UI translates the returned codes so the player follows the selected culture.
/// </summary>
public static class MpvPlaybackError
{
    public const int ReasonEof = 0;
    public const int ReasonStop = 2;
    private const int ReasonError = 4;

    public const string NoVideo = "stream.no_video";
    public const string Open = "stream.open";
    public const string Read = "stream.read";
    public const string Format = "stream.format";
    public const string Load = "stream.load";
    public const string NoData = "stream.no_data";
    public const string Unsupported = "stream.unsupported";
    public const string Network = "stream.network";
    public const string MpvPrefix = "mpv.";

    public static string? FromEndFile(int reason, int error)
    {
        if (error < 0)
        {
            return Describe(error);
        }

        return reason == ReasonError ? NoVideo : null;
    }

    private static string Describe(int error) => error switch
    {
        -2 => Open,
        -3 => Read,
        -5 => Format,
        -15 => Load,
        -17 => NoData,
        -19 => Unsupported,
        -21 => Network,
        _ => MpvPrefix + error.ToString(CultureInfo.InvariantCulture)
    };
}
