using OwnTV.Core.Ports;

namespace OwnTV.Core.Tests;

public sealed class ProfilePinTests
{
    [Fact]
    public void HashIsSaltedAndVerifiesOnlyTheRightPin()
    {
        var stored = ProfilePin.Hash("1234");

        Assert.Matches("^100000\\$[0-9a-f]{32}\\$[0-9a-f]{64}$", stored);
        Assert.NotEqual(stored, ProfilePin.Hash("1234"));
        Assert.True(ProfilePin.Verify("1234", stored));
        Assert.False(ProfilePin.Verify("0000", stored));
    }

    [Fact]
    public void MissingOrLegacyPinsVerifyExplicitly()
    {
        Assert.False(ProfilePin.Verify("1234", null));
        Assert.True(ProfilePin.Verify("1234", "1234"));
        Assert.False(ProfilePin.Verify("0000", "1234"));
    }
}
