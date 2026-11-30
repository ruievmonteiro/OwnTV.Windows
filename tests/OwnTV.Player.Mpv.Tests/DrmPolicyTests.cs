using OwnTV.Application.Ports;
using OwnTV.Core.Playback;

namespace OwnTV.Player.Mpv.Tests;

public class DrmPolicyTests
{
    [Theory]
    [InlineData("license_type", "clearkey", DrmScheme.ClearKey)]
    [InlineData("inputstream.adaptive.license_type", "Widevine", DrmScheme.Widevine)]
    [InlineData("license_type", "PlayReady", DrmScheme.PlayReady)]
    [InlineData("license_type", "com.apple.fps", DrmScheme.FairPlay)]
    [InlineData("license_type", "something new", DrmScheme.Unknown)]
    public void KodiLicenseTypeIsClassifiedWithoutKeepingTheValue(string key, string value, DrmScheme expected)
    {
        var declaration = DrmPolicy.FromKodiProperty(key, value);
        Assert.NotNull(declaration);
        Assert.Equal(expected, declaration.Scheme);
    }

    [Fact]
    public void KeyMaterialAndUnrelatedPropertiesAreIgnored()
    {
        Assert.Null(DrmPolicy.FromKodiProperty(DrmPolicy.LicenseKeyProperty, "AAAA"));
        Assert.Null(DrmPolicy.FromKodiProperty("license_type", " "));
        Assert.Null(DrmPolicy.FromKodiProperty("inputstream.adaptive.license_key", "https://licence"));
    }

    [Fact]
    public void EveryDeclaredSchemeIsRefusedByTheSingleMpvEngine()
    {
        foreach (var scheme in Enum.GetValues<DrmScheme>())
        {
            Assert.Equal(scheme != DrmScheme.None, DrmPolicy.IsUnsupported(scheme));
        }

        Assert.False(new PlaybackCapabilities().SupportsDrm);
        Assert.Equal("drm.unsupported", DrmPolicy.UnsupportedErrorCode);
    }

    [Fact]
    public void CatalogSchemeRoundTripsWithoutSecrets()
    {
        Assert.Equal("PlayReady", DrmPolicy.ParseScheme("playready"));
        Assert.Null(DrmPolicy.ParseScheme("none"));
        Assert.Equal(DrmScheme.Widevine, DrmPolicy.Parse("widevine"));
        Assert.Equal(DrmScheme.None, DrmPolicy.Parse(null));
        Assert.Equal("DRM", DrmPolicy.Name(DrmScheme.Unknown));
    }
}
