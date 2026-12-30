using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

public class StartFailurePlannerTests
{
    private static StartFailureState State(
        bool live = false, bool archive = false, int auto = 0, int? status = null,
        bool local = false, bool explicitUa = false, bool hostKnown = false,
        bool triedAlt = false, bool triedCatchup = false, bool triedTolerant = false,
        bool triedSoftware = false, bool triedUa = false, bool triedReduced = false, bool hasUrl = true) =>
        new(live, archive, hasUrl, auto, StartFailurePlanner.MaxRetriesFor(live),
            triedAlt, triedCatchup, triedTolerant, triedSoftware, triedUa, triedReduced,
            local, status, explicitUa, hostKnown);

    [Fact]
    public void BudgetsAndBackoffMatchCore()
    {
        Assert.Equal(3, StartFailurePlanner.LiveMaxRetries);
        Assert.Equal(2, StartFailurePlanner.VodMaxRetries);
        Assert.Equal(1, StartFailurePlanner.HardRefusalMaxRetries);
        Assert.Equal(300, StartFailurePlanner.FallbackDelayMs);
        Assert.Equal(1000, StartFailurePlanner.BackoffMs(1));
        Assert.Equal(2000, StartFailurePlanner.BackoffMs(2));
        Assert.Equal(4000, StartFailurePlanner.BackoffMs(3));
        Assert.Equal(1000, StartFailurePlanner.BackoffMs(0));
    }

    [Theory]
    [InlineData(408, HttpRefusalKind.Busy)]
    [InlineData(429, HttpRefusalKind.Busy)]
    [InlineData(458, HttpRefusalKind.Busy)]
    [InlineData(460, HttpRefusalKind.Busy)]
    [InlineData(407, HttpRefusalKind.Busy)]
    [InlineData(401, HttpRefusalKind.Hard)]
    [InlineData(403, HttpRefusalKind.Hard)]
    [InlineData(404, HttpRefusalKind.Hard)]
    [InlineData(410, HttpRefusalKind.Hard)]
    [InlineData(500, HttpRefusalKind.None)]
    [InlineData(503, HttpRefusalKind.None)]
    [InlineData(null, HttpRefusalKind.None)]
    public void RefusalClassificationMatchesCore(int? code, HttpRefusalKind expected) =>
        Assert.Equal(expected, StartFailurePlanner.ClassifyRefusal(code));

    [Fact]
    public void AltFormatWinsOverCatchupAndAutoRetry_AndResetsRetryCounter()
    {
        var d = StartFailurePlanner.Next(State(auto: 1), "http://h/x.m3u8", "http://h/timeshift.php");
        Assert.Equal(StartFailureRung.AltFormat, d!.Rung);
        Assert.Equal(0, d.AutoRetriesAfter);
        Assert.Equal(300, d.DelayMs);
    }

    [Fact]
    public void CatchupPhpWinsOverAutoRetry_AndResetsRetryCounter()
    {
        var d = StartFailurePlanner.Next(State(auto: 2), null, "http://h/timeshift.php");
        Assert.Equal(StartFailureRung.CatchupPhp, d!.Rung);
        Assert.Equal(0, d.AutoRetriesAfter);
    }

    [Fact]
    public void AutoRetrySequence_VodGetsTwoWithBackoff_LiveGetsThree()
    {
        var v1 = StartFailurePlanner.Next(State(auto: 0), null, null);
        Assert.Equal(StartFailureRung.AutoRetry, v1!.Rung);
        Assert.Equal(1, v1.AutoRetriesAfter);
        Assert.Equal(1000, v1.DelayMs);

        var v2 = StartFailurePlanner.Next(State(auto: 1), null, null);
        Assert.Equal(StartFailureRung.AutoRetry, v2!.Rung);
        Assert.Equal(2000, v2.DelayMs);

        // VOD budget spent -> tolerant demux is next (no HTTP status: useful).
        var v3 = StartFailurePlanner.Next(State(auto: 2), null, null);
        Assert.Equal(StartFailureRung.TolerantDemux, v3!.Rung);

        var l3 = StartFailurePlanner.Next(State(live: true, auto: 2), null, null);
        Assert.Equal(StartFailureRung.AutoRetry, l3!.Rung);
        Assert.Equal(4000, l3.DelayMs);
    }

    [Fact]
    public void ExhaustedNonLocalLadderIsTerminal()
    {
        // Retries spent, tolerant+UA tried, software/reduced need a local failure.
        var d = StartFailurePlanner.Next(State(auto: 2, triedTolerant: true, triedUa: true), null, null);
        Assert.Null(d);
    }

    [Fact]
    public void UaRetryIsCoreLastDitchAfterRescuesOnNonRefusalFailures()
    {
        // Core ladderRungUseful: a non-hard failure (incl. no HTTP status, or 503 which its
        // 4xx-only parser reads as no refusal) keeps every rung — so after the retries and
        // the decode rescues, one UA retry fires before the Windows ReducedBuffers rung.
        var d = StartFailurePlanner.Next(State(auto: 2, triedTolerant: true, status: 503), null, null);
        Assert.Equal(StartFailureRung.UaRetry, d!.Rung);
    }

    [Fact]
    public void HardRefusal403_OneIdenticalRepeatThenUaRetry_TolerantAndSoftwareRuledOut()
    {
        // First failure: one identical repeat is still allowed.
        var first = StartFailurePlanner.Next(State(auto: 0, status: 403, local: true), null, null);
        Assert.Equal(StartFailureRung.AutoRetry, first!.Rung);

        // After that repeat: AUTO_RETRY capped, tolerant/software useless (file never delivered),
        // UA retry is the rung that can still turn it round.
        var second = StartFailurePlanner.Next(State(auto: 1, status: 403, local: true), null, null);
        Assert.Equal(StartFailureRung.UaRetry, second!.Rung);
        Assert.Equal(300, second.DelayMs);

        // UA tried: nothing left (reduced needs local — give it one to prove UA came first;
        // with local=false the ladder is spent).
        Assert.Null(StartFailurePlanner.Next(State(auto: 1, status: 403, triedUa: true), null, null));
    }

    [Fact]
    public void HardRefusal404_NoUaRetry()
    {
        var d = StartFailurePlanner.Next(State(auto: 1, status: 404, local: true), null, null);
        // Not UA (404 never turns round on identity), not tolerant/software (hard).
        // ReducedBuffers is the Windows local rung and still applies.
        Assert.Equal(StartFailureRung.ReducedBuffers, d!.Rung);
        Assert.Null(StartFailurePlanner.Next(
            State(auto: 1, status: 404, local: false, triedUa: false), null, null));
    }

    [Fact]
    public void UaRetry401Eligible_ExplicitOrKnownHostNotEligible()
    {
        Assert.Equal(StartFailureRung.UaRetry,
            StartFailurePlanner.Next(State(auto: 1, status: 401), null, null)!.Rung);
        Assert.Null(StartFailurePlanner.Next(State(auto: 1, status: 401, explicitUa: true), null, null));
        Assert.Null(StartFailurePlanner.Next(State(auto: 1, status: 401, hostKnown: true), null, null));
        // 503 is no refusal to Core's 4xx-only parser: identical retries keep their budget.
        Assert.Equal(StartFailureRung.AutoRetry,
            StartFailurePlanner.Next(State(auto: 1, status: 503), null, null)!.Rung);
    }

    [Fact]
    public void Busy429KeepsFullIdenticalRetryBudget_ThenTolerant()
    {
        Assert.Equal(StartFailureRung.AutoRetry,
            StartFailurePlanner.Next(State(live: true, auto: 0, status: 429), null, null)!.Rung);
        Assert.Equal(StartFailureRung.AutoRetry,
            StartFailurePlanner.Next(State(live: true, auto: 2, status: 429), null, null)!.Rung);
        Assert.Equal(StartFailureRung.TolerantDemux,
            StartFailurePlanner.Next(State(live: true, auto: 3, status: 429), null, null)!.Rung);
    }

    [Fact]
    public void SessionLimit458_NonLiveCappedAndAllRungsRuledOut_LiveKeepsLadder()
    {
        // VOD/archive answered 458: one wait-and-retry, then nothing (no rung changes it).
        Assert.Equal(StartFailureRung.AutoRetry,
            StartFailurePlanner.Next(State(archive: true, auto: 0, status: 458), null, null)!.Rung);
        Assert.Null(StartFailurePlanner.Next(State(archive: true, auto: 1, status: 458), null, null));

        // Live keeps its ladder: full retries, tolerant still useful.
        Assert.Equal(StartFailureRung.AutoRetry,
            StartFailurePlanner.Next(State(live: true, auto: 1, status: 458), null, null)!.Rung);
        Assert.Equal(StartFailureRung.TolerantDemux,
            StartFailurePlanner.Next(State(live: true, auto: 3, status: 458), null, null)!.Rung);
    }

    [Fact]
    public void SoftwareDecoderNeedsLocalFailure_AndComesBeforeUaAndReduced()
    {
        var s = State(auto: 2, triedTolerant: true, status: 403, local: true);
        // 403 hard rules software out even when local; prove order with a decoder-ish failure:
        var ok = State(auto: 2, triedTolerant: true, local: true);
        Assert.Equal(StartFailureRung.SoftwareDecoder, StartFailurePlanner.Next(ok, null, null)!.Rung);
        Assert.Equal(StartFailureRung.TolerantDemux, StartFailurePlanner.Next(
            State(auto: 2, local: true), null, null)!.Rung);
        // UA (Core last-ditch on a non-refusal) comes before the Windows ReducedBuffers rung.
        Assert.Equal(StartFailureRung.UaRetry, StartFailurePlanner.Next(
            State(auto: 2, triedTolerant: true, triedSoftware: true, local: true), null, null)!.Rung);
        Assert.Equal(StartFailureRung.ReducedBuffers, StartFailurePlanner.Next(
            State(auto: 2, triedTolerant: true, triedSoftware: true, triedUa: true, local: true), null, null)!.Rung);
        _ = s;
    }

    [Fact]
    public void NoUrlNoRungs()
    {
        Assert.Null(StartFailurePlanner.Next(State(hasUrl: false), "http://h/a", "http://h/b"));
    }

    // --- URL transforms -----------------------------------------------------------------------

    [Theory]
    [InlineData("http://h/live/ts/1.ts", "http://h/live/ts/1.m3u8")]
    [InlineData("http://h/live/ts/1.m3u8", "http://h/live/ts/1.ts")]
    [InlineData("http://h/1.TS?token=ab", "http://h/1.m3u8?token=ab")]
    [InlineData("http://h/stream-output.m3u8?mode=hls", "http://h/stream-output.ts?mode=hls")]
    [InlineData("http://h/1.m3u8#frag", "http://h/1.ts#frag")]
    public void AlternateFormatSwapsExtensionOnPathOnly(string url, string expected) =>
        Assert.Equal(expected, StartFailurePlanner.AlternateFormatUrl(url));

    [Theory]
    [InlineData("http://h/live?id.m3u8")]
    [InlineData("http://h/movie.mp4")]
    [InlineData("http://h/x.tsnet.tv/stream")]
    [InlineData("")]
    [InlineData(null)]
    public void AlternateFormatNullWithoutPathExtension(string? url) =>
        Assert.Null(StartFailurePlanner.AlternateFormatUrl(url));

    [Fact]
    public void LiveAltCandidateNeedsOneAutoRetryAndNotRequestRefusal()
    {
        const string ts = "http://panel/live/u/p/7.ts";
        Assert.Null(StartFailurePlanner.AltFormatCandidate(true, false, ts, ts, 0, false, null));
        Assert.Equal("http://panel/live/u/p/7.m3u8",
            StartFailurePlanner.AltFormatCandidate(true, false, ts, ts, 1, false, null));
        Assert.Null(StartFailurePlanner.AltFormatCandidate(true, false, ts, ts, 1, true, null));
        Assert.Null(StartFailurePlanner.AltFormatCandidate(true, false, ts, ts, 1, false, 403));
        Assert.Null(StartFailurePlanner.AltFormatCandidate(true, false, ts, ts, 1, false, 429));
        Assert.Null(StartFailurePlanner.AltFormatCandidate(true, false, ts, ts, 1, false, 458));
        // Already on the alternate: no candidate.
        Assert.Null(StartFailurePlanner.AltFormatCandidate(
            true, false, ts, "http://panel/live/u/p/7.m3u8", 1, false, null));
    }

    [Fact]
    public void ArchiveAltCandidateM3u8BackToTsImmediately_FlussonicAndSliding()
    {
        const string hls = "http://panel/movie/u/p/9.m3u8";
        Assert.Equal("http://panel/movie/u/p/9.ts",
            StartFailurePlanner.AltFormatCandidate(false, true, hls, hls, 0, false, null));
        // A TS archive is never swapped TO m3u8.
        Assert.Null(StartFailurePlanner.AltFormatCandidate(
            false, true, "http://panel/movie/u/p/9.ts", "http://panel/movie/u/p/9.ts", 3, false, null));
        // Non-archive VOD gets no format swap.
        Assert.Null(StartFailurePlanner.AltFormatCandidate(false, false, hls, hls, 3, false, null));
        // Flussonic VOD playlist -> archive TS.
        const string flus = "http://panel/ch/index-1700000000-3600.m3u8?tok=1";
        Assert.Equal("http://panel/ch/archive-1700000000-3600.ts?tok=1",
            StartFailurePlanner.AltFormatCandidate(false, true, flus, flus, 0, false, null));
        // Flussonic sliding window has no TS sibling.
        const string sliding = "http://panel/ch/timeshift_abs-1700000000.m3u8";
        Assert.Null(StartFailurePlanner.AltFormatCandidate(false, true, sliding, sliding, 0, false, null));
        // Request refusal rules it out.
        Assert.Null(StartFailurePlanner.AltFormatCandidate(false, true, hls, hls, 0, false, 503));
    }

    [Fact]
    public void CatchupPhpTransformMatchesCoreShape()
    {
        const string path = "http://panel/timeshift/user/pass/60/1700000000/42.ts";
        Assert.Equal(
            "http://panel/streaming/timeshift.php?username=user&password=pass&stream=42&start=1700000000&duration=60",
            StartFailurePlanner.TimeshiftPhpAlternate(path));
        // m3u8 path form converts too; non-timeshift URLs do not.
        Assert.NotNull(StartFailurePlanner.TimeshiftPhpAlternate(
            "http://panel/timeshift/user/pass/60/1700000000/42.m3u8"));
        Assert.Null(StartFailurePlanner.TimeshiftPhpAlternate("http://panel/movie/42.ts"));
        Assert.Null(StartFailurePlanner.TimeshiftPhpAlternate(null));
        // Candidate gates: live content and spent rung get nothing.
        Assert.Null(StartFailurePlanner.CatchupPhpCandidate(true, path, false));
        Assert.Null(StartFailurePlanner.CatchupPhpCandidate(false, path, true));
        Assert.NotNull(StartFailurePlanner.CatchupPhpCandidate(false, path, false));
    }

    [Fact]
    public void CatchupPhpQueryValuesAreReEncoded()
    {
        // A literal '+' or '@' in a path segment must survive as query data, not separators.
        var alt = StartFailurePlanner.TimeshiftPhpAlternate(
            "http://panel/timeshift/us+er/p%40ss/60/1700000000/42.ts");
        Assert.NotNull(alt);
        var query = alt!.Split('?', 2)[1];
        var pairs = query.Split('&').ToDictionary(
            p => p.Split('=', 2)[0], p => Uri.UnescapeDataString(p.Split('=', 2)[1]));
        Assert.Equal("us+er", pairs["username"]);
        Assert.Equal("p@ss", pairs["password"]);
    }

    [Theory]
    [InlineData("http://Panel.Example:8080/stream/1.ts", "panel.example:8080")]
    [InlineData("https://user:pass@HOST.example/live", "host.example")]
    [InlineData("HTTP://EXAMPLE.COM/x", "example.com")]
    public void HostKeyMatchesCore(string url, string expected) =>
        Assert.Equal(expected, StartFailurePlanner.HostKey(url));
}
