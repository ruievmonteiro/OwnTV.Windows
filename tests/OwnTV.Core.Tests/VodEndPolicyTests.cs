using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

/// <summary>Core 1.0.73 reachedEnd/FilmNetwork rules: natural end vs mid-stream drop.</summary>
public sealed class VodEndPolicyTests
{
    [Theory]
    [InlineData(7_200_000, 7_200_000, true)]   // exactly at the end
    [InlineData(7_200_000, 7_200_000 - 8_000, true)] // inside the 8 s tolerance
    [InlineData(7_200_000, 7_200_000 - 8_001, false)]
    [InlineData(7_200_000, 300_000, false)]     // dropped five minutes in: not finished
    [InlineData(0, 0, false)]                   // unknown duration never guesses "finished"
    [InlineData(-1, 5_000, false)]
    [InlineData(4_000, 0, false)]               // short clip: tolerance capped at a quarter of the item
    [InlineData(4_000, 3_000, true)]
    public void ReachedEndMatchesTheCoreTolerance(long durationMs, long positionMs, bool expected)
    {
        Assert.Equal(expected, VodEndPolicy.ReachedEnd(durationMs, positionMs));
    }

    [Fact]
    public void NextReconnectSpendsTheBudgetThenEarnsItBackAfterAMinuteOfPlayback()
    {
        Assert.Equal(1, VodEndPolicy.NextReconnect(0, 0, 300_000, budget: 1));
        Assert.Null(VodEndPolicy.NextReconnect(1, 300_000, 301_000, budget: 1));
        // A minute of playback since the last reopen (position advanced >= HealthyMs) resets the count.
        Assert.Equal(1, VodEndPolicy.NextReconnect(1, 300_000, 300_000 + VodEndPolicy.HealthyMs, budget: 1));
        Assert.Null(VodEndPolicy.NextReconnect(1, 300_000, 300_000 + VodEndPolicy.HealthyMs - 1, budget: 1));
    }
}
