using System.Text;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Shared parser/collector behavior ported verbatim from the deleted legacy
/// `M3uVodTests` suite (Wave 7): `M3uPlaylistParser` and `M3uVodCollector` are production
/// code consumed by `MobileM3uPlaylistImporter`, so this coverage stays.
/// </summary>
public sealed class M3uParserCollectorTests
{
    [Fact]
    public async Task Parser_ReadsTypeTagsAndClassifiesLikeCore()
    {
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="m1" type="movie",Film One
            https://host/films/one.m3u8
            #EXTINF:-1 tvg-id="s1" tvg-type="series" tvg-logo="http://img/p.jpg",Show S01E02
            https://host/series/s01e02.ts
            #EXTINF:-1 tvg-id="l1",Live HD
            https://host/live/stream.m3u8
            #EXTINF:-1 tvg-id="m2",Film Two
            https://host/films/two.mp4?token=abc
            #EXTINF:-1 tvg-id="l2" type="live",Live Mp4
            https://host/live/name.mp4
            """;

        var entries = new List<M3uEntry>();
        await foreach (var entry in M3uPlaylistParser.ParseAsync(
                           new MemoryStream(Encoding.UTF8.GetBytes(playlist)),
                           TestContext.Current.CancellationToken))
        {
            entries.Add(entry);
        }

        Assert.Equal(5, entries.Count);
        Assert.Equal("movie", entries[0].Type);
        Assert.True(entries[0].IsVod);
        Assert.False(entries[0].IsSeries);

        Assert.Equal("series", entries[1].TvgType);
        Assert.Equal("http://img/p.jpg", entries[1].LogoUrl);
        Assert.True(entries[1].IsSeries);
        Assert.True(entries[1].IsVod);

        Assert.False(entries[2].IsVod);
        Assert.True(entries[3].IsVod);
        Assert.False(entries[4].IsVod);
    }

    [Fact]
    public async Task Parser_UsesGroupTitleForVodWithoutExplicitType()
    {
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="m3" group-title="Filmes",Film Three
            https://host/films/three.m3u8
            #EXTINF:-1 tvg-id="s2" group-title="Séries",Show S02E04
            https://host/series/e04.m3u8
            #EXTINF:-1 tvg-id="l3" group-title="Notícias",News
            https://host/live/stream.m3u8
            """;

        var entries = new List<M3uEntry>();
        await foreach (var entry in M3uPlaylistParser.ParseAsync(
                           new MemoryStream(Encoding.UTF8.GetBytes(playlist)),
                           TestContext.Current.CancellationToken))
        {
            entries.Add(entry);
        }

        Assert.Equal(3, entries.Count);
        Assert.True(entries[0].IsVod);
        Assert.False(entries[0].IsSeries);
        Assert.True(entries[1].IsSeries);
        Assert.False(entries[2].IsVod);
    }

    [Theory]
    [InlineData("https://host/films/movie.mp4", true)]
    [InlineData("https://host/films/movie.mp4?token=abc", true)]
    [InlineData("file:///media/films/movie.mkv", true)]
    [InlineData("https://host/live/list.m3u8", false)]
    [InlineData("srt://host/films/movie.mp4", false)]
    [InlineData("https://host/films/movie.mp4/segment.ts", false)]
    public void ProgressiveVideo_MatchesOnlySingleFiles(string url, bool expected) =>
        Assert.Equal(expected, M3uPlaylistParser.IsProgressiveVideo(url));

    [Fact]
    public void Collector_GroupsTaggedEpisodesAndKeepsUntaggedEpisodeAsMovie()
    {
        M3uEntry[] entries =
        [
            new(1, "Show S01E01", "https://host/e1.mp4", "s", "Series", null, false, null, "series"),
            new(2, "Show S01E02", "https://host/e2.mp4", "s", "Series", null, false, null, "series"),
            new(3, "Untagged Show S02E03", "https://host/movie.mkv", "u", null, null, false, null, null)
        ];

        var collection = M3uVodCollector.Collect(
            entries.Where(M3uVodCollector.IsVodEntry), 7, "Provider");

        var series = Assert.Single(collection.Titles, title => title.Kind == VodKind.Series);
        Assert.Equal("Show", series.Name);
        Assert.Equal(2, collection.Episodes.Count);
        Assert.Contains(collection.Episodes, episode =>
            episode.SeasonNumber == 1 && episode.EpisodeNumber == 2);

        var movie = Assert.Single(collection.Titles, title => title.Kind == VodKind.Movie);
        Assert.Equal("Untagged Show S02E03", movie.Name);
    }
}
