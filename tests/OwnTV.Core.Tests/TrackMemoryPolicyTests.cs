using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

public class TrackMemoryPolicyTests
{
    private static TrackDescriptor Audio(string id, string? lang, bool selected = false) =>
        new(id, Lang: lang, Codec: "aac", Selected: selected);

    private static TrackDescriptor Sub(string id, string? lang, bool selected = false, bool image = false) =>
        new(id, Lang: lang, Codec: image ? "hdmv_pgs_dvd" : "subrip", Selected: selected, IsImage: image);

    [Theory]
    [InlineData("deu", "de", true)]
    [InlineData("ger", "de", true)]
    [InlineData("deu", "ger", true)]
    [InlineData("de-DE", "deu", true)]
    [InlineData("en-US", "eng", true)]
    [InlineData("en", "eng", true)]
    [InlineData("fre", "fra", true)]
    [InlineData("fr", "fre", true)]
    [InlineData("alb", "sqi", true)]
    [InlineData("por", "pt-BR", true)]
    [InlineData("eng", "deu", false)]
    [InlineData("deu", "fra", false)]
    [InlineData("ko", "kor", true)]
    [InlineData("zho", "chi", true)]
    [InlineData("zh", "zho", true)]
    [InlineData("und", "eng", false)]
    [InlineData("xyz", "xyz", true)]
    [InlineData("xyz", "xy", false)]
    public void LanguageMatchingNormalizesSpellings(string preferred, string actual, bool expected) =>
        Assert.Equal(expected, TrackMemoryPolicy.LanguageMatches(preferred, actual));

    [Theory]
    [InlineData(null, "eng")]
    [InlineData("", "eng")]
    [InlineData("eng", null)]
    [InlineData("eng", "")]
    [InlineData("  ", "eng")]
    public void BlankLanguagesNeverMatch(string? preferred, string? actual) =>
        Assert.False(TrackMemoryPolicy.LanguageMatches(preferred, actual));

    [Fact]
    public void AudioSelectsFirstMatchingLanguage_DuplicatesKeepListOrder()
    {
        var tracks = new[]
        {
            Audio("1", "eng"),
            Audio("2", "deu"),
            Audio("3", "ger"), // same language, later duplicate
            Audio("4", "fra"),
        };
        Assert.Equal("2", TrackMemoryPolicy.AudioToSelect(tracks, "de")!.Id);
        Assert.Equal("1", TrackMemoryPolicy.AudioToSelect(tracks, "en-US")!.Id);
    }

    [Fact]
    public void AudioAlreadyOnPreferredLanguage_DoesNothing()
    {
        var tracks = new[] { Audio("1", "eng"), Audio("2", "deu", selected: true) };
        Assert.Null(TrackMemoryPolicy.AudioToSelect(tracks, "ger"));
    }

    [Fact]
    public void AudioMissingLanguage_FallsBackDeterministicallyToNoChange()
    {
        // Core rule: no track in the remembered language -> nothing changes (global/engine
        // default stands) and the stored preference is not the policy's to clear.
        var tracks = new[] { Audio("1", "eng"), Audio("2", "fra", selected: true) };
        Assert.Null(TrackMemoryPolicy.AudioToSelect(tracks, "jpn"));
        Assert.Null(TrackMemoryPolicy.AudioToSelect(tracks, null));
        Assert.Null(TrackMemoryPolicy.AudioToSelect(tracks, "  "));
        Assert.Null(TrackMemoryPolicy.AudioToSelect(Array.Empty<TrackDescriptor>(), "eng"));
    }

    [Fact]
    public void AudioTracksWithoutLanguageNeverMatch()
    {
        var tracks = new[] { Audio("1", null), Audio("2", "eng") };
        Assert.Equal("2", TrackMemoryPolicy.AudioToSelect(tracks, "en")!.Id);
        Assert.Null(TrackMemoryPolicy.AudioToSelect(new[] { Audio("1", null) }, "en"));
    }

    [Fact]
    public void AudioIdentityIsStableAcrossTrackReordering()
    {
        var ordered = new[] { Audio("1", "eng"), Audio("2", "deu"), Audio("3", "fra") };
        var reordered = new[] { Audio("9", "fra"), Audio("7", "deu"), Audio("8", "eng") };
        Assert.Equal("deu", TrackMemoryPolicy.AudioToSelect(ordered, "deu")!.Lang);
        Assert.Equal("deu", TrackMemoryPolicy.AudioToSelect(reordered, "deu")!.Lang);
    }

    [Fact]
    public void SubtitleOffChoice_TurnsOffOnlyWhenSomethingIsShowing()
    {
        var showing = new[] { Sub("1", "eng", selected: true), Sub("2", "fra") };
        Assert.Equal(SubtitleTrackActionKind.Off,
            TrackMemoryPolicy.SubtitleActionFor(showing, TrackMemoryPolicy.SubtitlesOff, allowImage: false).Kind);

        var hidden = new[] { Sub("1", "eng"), Sub("2", "fra") };
        Assert.Equal(SubtitleTrackActionKind.None,
            TrackMemoryPolicy.SubtitleActionFor(hidden, TrackMemoryPolicy.SubtitlesOff, allowImage: false).Kind);
    }

    [Fact]
    public void SubtitleSelectsFirstMatching_NotWhenAlreadyShowing()
    {
        var tracks = new[] { Sub("1", "eng"), Sub("2", "deu"), Sub("3", "ger") };
        var action = TrackMemoryPolicy.SubtitleActionFor(tracks, "de", allowImage: true);
        Assert.Equal(SubtitleTrackActionKind.Select, action.Kind);
        Assert.Equal("2", action.Track!.Id);

        var already = new[] { Sub("1", "eng"), Sub("2", "deu", selected: true) };
        Assert.Equal(SubtitleTrackActionKind.None,
            TrackMemoryPolicy.SubtitleActionFor(already, "deu", allowImage: true).Kind);
    }

    [Fact]
    public void SubtitleMissingLanguageOrBlankChoice_NoChange()
    {
        var tracks = new[] { Sub("1", "eng", selected: true) };
        Assert.Equal(SubtitleTrackActionKind.None,
            TrackMemoryPolicy.SubtitleActionFor(tracks, "jpn", allowImage: true).Kind);
        Assert.Equal(SubtitleTrackActionKind.None,
            TrackMemoryPolicy.SubtitleActionFor(tracks, null, allowImage: true).Kind);
        Assert.Equal(SubtitleTrackActionKind.None,
            TrackMemoryPolicy.SubtitleActionFor(tracks, "", allowImage: true).Kind);
    }

    [Fact]
    public void SubtitleImageTracks_GatedByAllowImage()
    {
        var tracks = new[] { Sub("1", "deu", image: true), Sub("2", "fra") };
        // Not allowed: the image track is skipped entirely.
        Assert.Equal(SubtitleTrackActionKind.None,
            TrackMemoryPolicy.SubtitleActionFor(tracks, "de", allowImage: false).Kind);
        // Allowed: selected.
        var action = TrackMemoryPolicy.SubtitleActionFor(tracks, "de", allowImage: true);
        Assert.Equal(SubtitleTrackActionKind.Select, action.Kind);
        Assert.Equal("1", action.Track!.Id);
    }

    [Fact]
    public void SubtitleOffSentinelIsCoreValue() =>
        Assert.Equal("off", TrackMemoryPolicy.SubtitlesOff);
}
