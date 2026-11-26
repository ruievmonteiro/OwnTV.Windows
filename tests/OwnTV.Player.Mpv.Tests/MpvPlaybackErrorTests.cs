using OwnTV.Player.Mpv;

namespace OwnTV.Player.Mpv.Tests;

public class MpvPlaybackErrorTests
{
    [Fact]
    public void FromEndFile_IgnoresNormalEndAndStop()
    {
        Assert.Null(MpvPlaybackError.FromEndFile(0, 0));
        Assert.Null(MpvPlaybackError.FromEndFile(MpvPlaybackError.ReasonStop, 0));
    }

    [Fact]
    public void EndReasonsMatchTheMpvContract()
    {
        Assert.Equal(0, MpvPlaybackError.ReasonEof);
        Assert.Equal(2, MpvPlaybackError.ReasonStop);
    }

    [Fact]
    public void FromEndFile_ReportsErrorReason()
    {
        Assert.Equal(MpvPlaybackError.NoVideo, MpvPlaybackError.FromEndFile(4, 0));
    }

    [Fact]
    public void FromEndFile_ReportsKnownMpvErrorCode()
    {
        Assert.Equal(MpvPlaybackError.Format, MpvPlaybackError.FromEndFile(4, -5));
    }

    [Fact]
    public void FromEndFile_ReportsUnknownMpvErrorCode()
    {
        Assert.Equal("mpv.-999", MpvPlaybackError.FromEndFile(4, -999));
    }
}
