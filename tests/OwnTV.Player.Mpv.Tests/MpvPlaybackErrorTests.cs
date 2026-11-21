using OwnTV.Player.Mpv;

namespace OwnTV.Player.Mpv.Tests;

public class MpvPlaybackErrorTests
{
    [Fact]
    public void FromEndFile_IgnoresNormalEndAndStop()
    {
        Assert.Null(MpvPlaybackError.FromEndFile(0, 0));
        Assert.Null(MpvPlaybackError.FromEndFile(2, 0));
    }

    [Fact]
    public void FromEndFile_ReportsErrorReason()
    {
        var message = MpvPlaybackError.FromEndFile(4, 0);

        Assert.NotNull(message);
        Assert.Contains("Falha no stream", message);
    }

    [Fact]
    public void FromEndFile_ReportsMpvErrorCode()
    {
        var message = MpvPlaybackError.FromEndFile(4, -5);

        Assert.NotNull(message);
        Assert.StartsWith("Falha no stream:", message);
        Assert.DoesNotContain("erro mpv -5", message);
    }
}
