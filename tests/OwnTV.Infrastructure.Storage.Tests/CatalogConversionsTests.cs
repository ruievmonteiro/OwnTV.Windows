using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class CatalogConversionsTests
{
    [Fact]
    public void KotlinJavaHash_MatchesJavaReferenceVectors()
    {
        Assert.Equal(1, KotlinJavaHash.Hash());
        Assert.Equal(31, KotlinJavaHash.Hash((object?)null));
        Assert.Equal(444888111, KotlinJavaHash.Hash("a", 1, null, true, 1L, 1.5));
        Assert.Equal(2165554, KotlinJavaHash.StringHashCode("Ação"));
        Assert.Equal(1912276436, KotlinJavaHash.LongHashCode(1_234_567_890_123L));
        Assert.Equal(1_073_217_536, KotlinJavaHash.DoubleHashCode(1.5));
        Assert.Equal(int.MinValue, KotlinJavaHash.DoubleHashCode(-0.0));
        Assert.Equal(0, KotlinJavaHash.DoubleHashCode(0.0));
        Assert.Equal(2_146_959_360, KotlinJavaHash.DoubleHashCode(double.NaN));
    }

    [Fact]
    public void Names_KeepRoomAndLegacySearchSemanticsDistinct()
    {
        Assert.Equal("ação notícias", CatalogConversions.NameKey("AÇÃO Notícias"));
        Assert.Equal("acao noticias", CatalogConversions.NameSearch("Ação   Notícias"));
        Assert.Equal("acao noticias", CatalogConversions.LegacySortKey("Ação   Notícias"));
        Assert.Equal("provider:key", CatalogConversions.LegacySortKey("Ação", "provider:key"));
    }

    [Theory]
    [InlineData("m3u", "M3U", false)]
    [InlineData("xtream", "XTREAM", false)]
    [InlineData("stalker", "STALKER", false)]
    [InlineData("vod-stalker", "STALKER", true)]
    [InlineData("vod-stalker-live", "STALKER", true)]
    [InlineData("local_backup", "LOCAL_BACKUP", false)]
    [InlineData("something-new", "M3U", true)]
    public void SourceType_ConversionIsExplicit(string legacy, string room, bool originalKindExtension)
    {
        var converted = CatalogConversions.SourceType(legacy, out var originalKindRequired);
        Assert.Equal(room, converted);
        Assert.Equal(originalKindExtension, originalKindRequired);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("2024-02-29", 1709164800000L)]
    [InlineData("not-a-date", null)]
    public void AirDate_ConvertsIsoDatesToUtcMidnight(string? input, long? expected)
    {
        Assert.Equal(expected, CatalogConversions.AirDateToUnixMs(input));
    }

    [Fact]
    public void AirDate_ConvertsIsoTimestampsAndEpochWithExplicitRules()
    {
        Assert.Equal(1709164800000L, CatalogConversions.AirDateToUnixMs("1709164800000"));
        Assert.Equal(1709204400000L, CatalogConversions.AirDateToUnixMs("2024-02-29T12:00:00+01:00"));
        Assert.Equal("2024-02-29", CatalogConversions.UnixMsToAirDate(1709164800000));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(500, 1)]
    [InlineData(1000, 1)]
    [InlineData(1001, 2)]
    [InlineData(60_000, 60)]
    [InlineData(-1, null)]
    public void GiveUpMilliseconds_ConvertToSecondsWithoutShortening(int giveUpMs, int? expectedSeconds)
    {
        Assert.Equal(expectedSeconds, CatalogConversions.GiveUpMsToLiveTuneTimeoutSecs(giveUpMs));
    }

    [Fact]
    public void LiveTuneSeconds_ConvertBackToLegacyMilliseconds()
    {
        Assert.Equal(0, CatalogConversions.LiveTuneTimeoutSecsToGiveUpMs(null));
        Assert.Equal(0, CatalogConversions.LiveTuneTimeoutSecsToGiveUpMs(0));
        Assert.Equal(61_000, CatalogConversions.LiveTuneTimeoutSecsToGiveUpMs(61));
    }

    [Fact]
    public void MobileContentHash_MatchesChannelConstructionConditions()
    {
        var entity = new ChannelEntity
        {
            SourceId = 1,
            CategoryId = 2,
            Name = "Ação",
            LogoUrl = "logo",
            StreamUrl = "stream",
            EpgChannelId = "epg",
            Number = 3,
            RemoteId = "remote",
            Catchup = true,
            CatchupDays = 7,
            CatchupSource = "xtream",
            SortOrder = 999, // outside Mobile computeContentHash
            ContentHash = 123, // output field; does not feed itself
        };

        var baseHash = KotlinJavaHash.Hash(1L, 2L, "Ação", "logo", "stream", "epg", 3, "remote", true, 7, "xtream");
        Assert.Equal(baseHash, MobileContentHash.Channel(entity));
        Assert.Equal(799455337, baseHash); // generated with java.util.Objects.hash + JShell reference.

        entity.CatchupCorrectionMin = 5;
        Assert.Equal(KotlinJavaHash.Hash(baseHash, 5), MobileContentHash.Channel(entity));
        Assert.Equal(-986687363, MobileContentHash.Channel(entity));

        entity.ProviderName = "Provider";
        Assert.Equal(KotlinJavaHash.Hash(KotlinJavaHash.Hash(baseHash, 5), "Provider"), MobileContentHash.Channel(entity));
        Assert.Equal(-1445387019, MobileContentHash.Channel(entity));
    }
}
