using OwnTV.Core.Domain;

namespace OwnTV.Core.Tests;

public sealed class ProviderIdentityTests
{
    [Fact]
    public void Resolve_EmptyProvider_UsesFallbackName()
    {
        var (name, url) = ProviderIdentity.Resolve("  ", "lista.m3u");

        Assert.Equal("lista.m3u", name);
        Assert.Null(url);
    }

    [Fact]
    public void Resolve_CustomName_DoesNotSetUrl()
    {
        var (name, url) = ProviderIdentity.Resolve("  Casa  ", "lista.m3u");

        Assert.Equal("Casa", name);
        Assert.Null(url);
    }

    [Fact]
    public void Resolve_Url_UsesItAsNameAndUrl()
    {
        const string url = "https://provider.example/playlist.m3u8";
        var (name, sourceUrl) = ProviderIdentity.Resolve(url, "lista.m3u");

        Assert.Equal(url, name);
        Assert.Equal(url, sourceUrl);
    }

    [Theory]
    [InlineData("canal.pt")]
    [InlineData("ftp://provider.example/lista")]
    [InlineData("")]
    public void IsUrl_RejectsNonHttpValues(string value) =>
        Assert.False(ProviderIdentity.IsUrl(value));
}
