using OwnTV.Application.Ports;
using OwnTV.Core.F2;
using OwnTV.Core.Playback;

namespace OwnTV.Player.Mpv.Tests;

/// <summary>
/// Deterministic playback matrix for F8: the single mpv engine refuses DRM, its rescue ladder only
/// reacts to local start failures, and catch-up jumps stay inside the Core 1.0.72 window.
/// </summary>
public sealed class F8PlaybackMatrixTests
{
    [Fact]
    public void DrmLadderAndCatchupStayInsideTheSingleEngineContract()
    {
        var declaration = DrmPolicy.FromKodiProperty(DrmPolicy.LicenseTypeProperty, "Widevine");
        Assert.NotNull(declaration);
        Assert.Equal(DrmScheme.Widevine, declaration.Scheme);
        Assert.True(DrmPolicy.IsUnsupported(declaration.Scheme));
        Assert.Equal(DrmPolicy.UnsupportedErrorCode, "drm.unsupported");
        Assert.False(new PlaybackCapabilities().SupportsDrm);

        Assert.Equal(4, MpvStartLadder.Plan.Count);
        Assert.Equal(MpvStartRung.Default, MpvStartLadder.Plan[0]);
        Assert.Null(MpvStartLadder.Next(MpvStartRung.Default, MpvPlaybackError.Network));
        Assert.Equal(MpvStartRung.TolerantDemux, MpvStartLadder.Next(MpvStartRung.Default, "decoder"));
        Assert.Null(MpvStartLadder.Next(MpvStartRung.ReducedBuffers, "decoder"));
        Assert.Contains(("hwdec", "no"), MpvStartLadder.OptionsFor(MpvStartRung.SoftwareDecoder));

        var options = CatchupJumps.OptionsFor(3 * 24 * 3600);
        Assert.Equal(9, options.Count);
        Assert.Equal(15 * 60, options[0]);
        Assert.DoesNotContain(3 * 24 * 3600, options);
    }
}
