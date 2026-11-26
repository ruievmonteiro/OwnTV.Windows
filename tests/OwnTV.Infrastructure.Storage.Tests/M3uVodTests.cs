using System.Text;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class M3uVodTests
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

    [Fact]
    public async Task ImportAll_WritesLiveChannelsAndMoviesFromOnePlaylist()
    {
        using var temp = await TempDatabase.CreateAsync();
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="news",News HD
            https://host/live/news.m3u8
            #EXTINF:-1 tvg-id="film" type="movie",A Film
            https://host/films/film.mp4
            """;

        var result = await new M3uPlaylistImporter(temp.Database).ImportAllAsync(
            new PlaylistImportRequest("Mixed", Content: new MemoryStream(Encoding.UTF8.GetBytes(playlist))),
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Channels.Channels);
        Assert.Equal(1, result.Vod.Titles);
        var movies = await new SqliteVodQuery(temp.Database)
            .ListAsync(new VodFilter(VodKind.Movie, Limit: 240), TestContext.Current.CancellationToken);
        Assert.Equal("A Film", Assert.Single(movies).Name);
    }
}
