using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

public class ProviderLessonCodecTests
{
    private const long Now = 1_700_000_000_000;

    [Fact]
    public void RoundTripPreservesHostsAndStamps()
    {
        var lessons = new Dictionary<string, long>
        {
            ["panel.example:8080"] = Now - 1000,
            ["other.example"] = Now - 2000,
        };
        var decoded = ProviderLessonCodec.Decode(ProviderLessonCodec.Encode(lessons), Now);
        Assert.Equal(lessons, decoded);
    }

    [Fact]
    public void EncodeIsOneLinePerLessonSortedByHost()
    {
        var text = ProviderLessonCodec.Encode(new Dictionary<string, long>
        {
            ["b.example"] = 2,
            ["a.example"] = 1,
        });
        Assert.Equal(
            "BLOCKS_DEFAULT_UA\ta.example\t1\nBLOCKS_DEFAULT_UA\tb.example\t2",
            text);
    }

    [Fact]
    public void ExpiredLessonsAreDroppedAtExpiryBoundary()
    {
        var justValid = Now - ProviderLessonCodec.ExpiryMs + 1;
        var expired = Now - ProviderLessonCodec.ExpiryMs;
        var text = ProviderLessonCodec.Encode(new Dictionary<string, long>
        {
            ["fresh.example"] = justValid,
            ["stale.example"] = expired,
        });
        var decoded = ProviderLessonCodec.Decode(text, Now);
        Assert.True(decoded.ContainsKey("fresh.example"));
        Assert.False(decoded.ContainsKey("stale.example"));
        Assert.True(ProviderLessonCodec.IsValid(justValid, Now));
        Assert.False(ProviderLessonCodec.IsValid(expired, Now));
    }

    [Fact]
    public void UnknownKindsAndDamagedLinesAreSkippedNeverFatal()
    {
        var text = string.Join("\n",
            "BLOCKS_DEFAULT_UA\tgood.example\t" + (Now - 5),
            "HLS_REDIRECT\tother.example\t" + (Now - 5),          // unknown on Windows
            "BLOCKS_DEFAULT_UA\tbad-stamp.example\tnotanumber",   // damaged stamp
            "BLOCKS_DEFAULT_UA\t\ttwo-fields-only",               // empty host
            "garbage line",
            "",
            "BLOCKS_DEFAULT_UA\textra.example\t" + (Now - 5) + "\tunexpected");
        var decoded = ProviderLessonCodec.Decode(text, Now);
        Assert.Single(decoded);
        Assert.Equal(Now - 5, decoded["good.example"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EmptyStoredTextDecodesToNoLessons(string? text) =>
        Assert.Empty(ProviderLessonCodec.Decode(text, Now));

    [Fact]
    public void FutureStampIsKeptExactlyAsCoreKeepsIt()
    {
        // Core drops only age >= expiry; a future stamp has negative age and survives.
        var decoded = ProviderLessonCodec.Decode(
            $"BLOCKS_DEFAULT_UA\tfuture.example\t{Now + 60_000}", Now);
        Assert.True(decoded.ContainsKey("future.example"));
    }

    [Fact]
    public void LessonsAreIsolatedPerHostKey()
    {
        var decoded = ProviderLessonCodec.Decode(
            $"BLOCKS_DEFAULT_UA\tpanel-a.example\t{Now - 1}", Now);
        Assert.False(decoded.ContainsKey("panel-b.example"));
        Assert.False(decoded.ContainsKey("panel-a.example:8080"));
    }
}
