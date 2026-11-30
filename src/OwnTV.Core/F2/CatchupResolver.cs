using OwnTV.Core.Domain;

namespace OwnTV.Core.F2;

/// <summary>Builds a catch-up URL from the channel's playlist tags or an Xtream panel account.</summary>
public sealed class CatchupResolver : ICatchupResolver
{
    public string? Resolve(Source source, Channel channel, Programme programme, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(programme);
        if (!channel.Catchup || string.IsNullOrWhiteSpace(programme.Title))
        {
            return null;
        }

        var zone = XtreamServerTimeZone.ToTimeZone(source.ServerTimeZone) ?? TimeZoneInfo.Local;
        if (string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(source.Url) &&
            !string.IsNullOrWhiteSpace(source.Username) &&
            !string.IsNullOrWhiteSpace(source.Password))
        {
            var account = new XtreamAccount(source.Url, source.Username, source.Password, source.CatchupPreferHls);
            var url = CatchupUrl.ForXtream(
                account,
                LiveId(channel),
                programme.StartUtc,
                programme.EndUtc,
                zone,
                source.CatchupPreferHls);
            return url is not null ? CatchupUrl.TimeshiftPhpAlternate(url) ?? url : null;
        }

        return CatchupUrl.ForM3u(
            channel.StreamUrl,
            channel.CatchupType,
            channel.CatchupSource,
            programme.StartUtc,
            programme.EndUtc,
            nowUtc,
            zone,
            channel.CatchupCorrectionMin,
            seekable: false);
    }

    private static string LiveId(Channel channel)
    {
        var marker = channel.Id.NativeId.IndexOf('#');
        var native = marker > 0 ? channel.Id.NativeId[(marker + 1)..] : channel.Id.NativeId;
        var prefix = "xtream:";
        return native.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? native[prefix.Length..] : native;
    }
}
