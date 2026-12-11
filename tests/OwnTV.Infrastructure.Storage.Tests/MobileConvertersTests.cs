using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// OwnTV_Core stores enums as stable Kotlin names (HlsSupport as a pinned integer code). These tests
/// pin the translation so a rename or an added member cannot silently change persisted values.
/// </summary>
public sealed class MobileConvertersTests
{
    [Fact]
    public void MediaType_RoundTripsEveryMember()
    {
        foreach (var value in Enum.GetValues<MediaType>())
        {
            Assert.Equal(value, MobileConverters.MediaTypeFromDb(MobileConverters.ToDb(value)));
        }

        Assert.Equal("LOCAL_BACKUP", MobileConverters.ToDb(SourceType.LocalBackup));
        Assert.Equal("XTREAM", MobileConverters.ToDb(SourceType.Xtream));
    }

    [Fact]
    public void SourceType_RoundTripsEveryMember()
    {
        foreach (var value in Enum.GetValues<SourceType>())
        {
            Assert.Equal(value, MobileConverters.SourceTypeFromDb(MobileConverters.ToDb(value)));
        }
    }

    [Fact]
    public void DownloadEnums_RoundTripEveryMember()
    {
        foreach (var value in Enum.GetValues<DownloadStatus>())
        {
            Assert.Equal(value, MobileConverters.DownloadStatusFromDb(MobileConverters.ToDb(value)));
        }

        foreach (var value in Enum.GetValues<DownloadReason>())
        {
            Assert.Equal(value, MobileConverters.DownloadReasonFromDb(MobileConverters.ToDb(value)));
        }

        Assert.Null(MobileConverters.ToDb((DownloadReason?)null));
        Assert.Null(MobileConverters.DownloadReasonFromDb(null));
    }

    [Fact]
    public void DownloadReason_UnknownNameReadsAsNull()
    {
        Assert.Null(MobileConverters.DownloadReasonFromDb("SOMETHING_NEW"));
    }

    [Fact]
    public void RecordingEnums_RoundTripEveryMember()
    {
        foreach (var value in Enum.GetValues<RecordingStatus>())
        {
            Assert.Equal(value, MobileConverters.RecordingStatusFromDb(MobileConverters.ToDb(value)));
        }

        foreach (var value in Enum.GetValues<RecordingFailure>())
        {
            Assert.Equal(value, MobileConverters.RecordingFailureFromDb(MobileConverters.ToDb(value)));
        }
    }

    [Fact]
    public void TrendingAndTvProviderEnums_RoundTripEveryMember()
    {
        foreach (var value in Enum.GetValues<TrendingSnapshotStatus>())
        {
            Assert.Equal(value, MobileConverters.TrendingSnapshotStatusFromDb(MobileConverters.ToDb(value)));
        }

        foreach (var value in Enum.GetValues<TrendingAttemptStatus>())
        {
            Assert.Equal(value, MobileConverters.TrendingAttemptStatusFromDb(MobileConverters.ToDb(value)));
        }

        foreach (var value in Enum.GetValues<TvProviderSurface>())
        {
            Assert.Equal(value, MobileConverters.TvProviderSurfaceFromDb(MobileConverters.ToDb(value)));
        }
    }

    [Fact]
    public void HlsSupport_UsesPinnedIntegerCodes()
    {
        Assert.Equal(0, MobileConverters.ToDb(HlsSupport.Unknown));
        Assert.Equal(1, MobileConverters.ToDb(HlsSupport.Supported));
        Assert.Equal(2, MobileConverters.ToDb(HlsSupport.Unsupported));

        Assert.Equal(HlsSupport.Supported, MobileConverters.HlsSupportFromDb(1));
        Assert.Equal(HlsSupport.Unsupported, MobileConverters.HlsSupportFromDb(2));
        Assert.Equal(HlsSupport.Unknown, MobileConverters.HlsSupportFromDb(0));
        Assert.Equal(HlsSupport.Unknown, MobileConverters.HlsSupportFromDb(99));
    }

    [Fact]
    public void UnknownNames_FailLoudlyExceptForExplanations()
    {
        Assert.Throws<InvalidOperationException>(() => MobileConverters.MediaTypeFromDb("SONG"));
        Assert.Throws<InvalidOperationException>(() => MobileConverters.SourceTypeFromDb("M3U8"));
        Assert.Throws<InvalidOperationException>(() => MobileConverters.RecordingStatusFromDb("PENDING"));
    }

    [Fact]
    public void NameKey_UsesFullUnicodeLowercase()
    {
        Assert.Equal("ação notícias", MobileText.NameKey("AÇÃO NOTÍCIAS"));
        Assert.Equal("snake case", MobileText.TitleKey("  Snake_Case "));
    }

    [Theory]
    [InlineData("The News (HD) [S2 E4]", "the news")]
    [InlineData("The  News", "the news")]
    [InlineData("The News - Episode 4", "the news")]
    [InlineData("The News (Repeat)", "the news")]
    [InlineData("Marvel's", "marvels")]
    [InlineData("Law & Order", "law order")]
    [InlineData("THE NEWS", "the news")]
    public void TitleKey_MatchesRecordingRuleMatcherFold(string input, string expected)
    {
        Assert.Equal(expected, MobileText.TitleKey(input));
    }
}
