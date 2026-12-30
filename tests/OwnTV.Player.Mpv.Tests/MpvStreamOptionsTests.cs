namespace OwnTV.Player.Mpv.Tests;

/// <summary>
/// Core 1.0.73 stream-lavf reconnect rules (OwnTVPlayer.streamLavfOptionsFor) and the tolerant
/// demux rung, as pure decisions — no network, no native player.
/// </summary>
public sealed class MpvStreamOptionsTests
{
    [Theory]
    [InlineData("http://panel.example/live/user/pass/42.ts", true, false, true)]
    [InlineData("http://panel.example/live/user/pass/42.ts?token=abc", true, false, true)]
    [InlineData("http://panel.example/live/42.m3u8", true, true, false)]
    [InlineData("http://panel.example/movie/42.mp4", false, false, false)]
    [InlineData("http://panel.example/movie/42.ts", false, false, false)]
    public void LiveRawTsGetsTheCombinedReconnectSetEverythingElseThePlainOne(
        string url, bool live, bool hls, bool combined)
    {
        var expected = combined
            ? $"{MpvStreamOptions.StreamReconnectOptions},{MpvStreamOptions.LiveTsReconnectOptions}"
            : MpvStreamOptions.StreamReconnectOptions;
        Assert.Equal(expected, MpvStreamOptions.StreamLavfOptionsFor(url, live, hls));
    }

    [Theory]
    [InlineData("http://line.tsnet.example/live/42", false)] // .ts in the host name is not a path
    [InlineData("http://panel.example/live/42?file=name.ts", false)] // nor in the query
    [InlineData("http://panel.example/live/42.TS", true)]
    [InlineData("http://panel.example/live/42.ts#frag", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void HasTsPathReadsThePathOnly(string? url, bool expected)
    {
        Assert.Equal(expected, MpvStreamOptions.HasTsPath(url));
    }

    [Theory]
    [InlineData("http://panel.example/live/42.m3u8?token=x", true)]
    [InlineData("http://panel.example/live/42.ts", false)]
    [InlineData(null, false)]
    public void IsHlsUrlReadsThePathOnly(string? url, bool expected)
    {
        Assert.Equal(expected, MpvStreamOptions.IsHlsUrl(url));
    }

    [Fact]
    public void NetworkTimeoutIsLiveTenSecondsVodSixty()
    {
        Assert.Equal(10, MpvStreamOptions.NetworkTimeoutSecs(live: true));
        Assert.Equal(60, MpvStreamOptions.NetworkTimeoutSecs(live: false));
    }

    [Fact]
    public void TolerantDemuxRungUsesTheCoreErrorToleranceOptions()
    {
        Assert.Contains(
            ("demuxer-lavf-o", "fflags=+discardcorrupt+genpts,err_detect=ignore_err"),
            MpvStartLadder.OptionsFor(MpvStartRung.TolerantDemux));
    }
}
