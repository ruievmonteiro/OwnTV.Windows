using OwnTV.Core.Domain;

namespace OwnTV.Core.Tests;

public sealed class LogoIdentityTests
{
    [Fact]
    public void CacheKey_IsStableAndHex()
    {
        var key = LogoIdentity.CacheKey("https://example/logo.png");

        Assert.Equal(24, key.Length);
        Assert.All(key, ch => Assert.Contains(ch, "0123456789abcdef"));
        Assert.Equal(key, LogoIdentity.CacheKey("https://example/logo.png"));
        Assert.NotEqual(key, LogoIdentity.CacheKey("https://example/other.png"));
    }

    [Theory]
    [InlineData("RTP 1 HD", "R1")]
    [InlineData("Nick Jr", "NJ")]
    [InlineData("CNN", "CN")]
    [InlineData("  ", "?")]
    public void Initials_UsesFirstTwoWords(string name, string expected) =>
        Assert.Equal(expected, LogoIdentity.Initials(name));

    [Fact]
    public void Hash_IsStable() =>
        Assert.Equal(LogoIdentity.Hash("Canal 1"), LogoIdentity.Hash("Canal 1"));
}
