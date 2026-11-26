using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Stalker.Tests;

public sealed class StalkerVodTests
{
    [Fact]
    public void BuildVodListUri_UsesPagedOrderedListLikeCore()
    {
        var movies = StalkerUris.BuildVodListUri("http://portal/c", false, "12", 3);
        Assert.Contains("type=vod", movies);
        Assert.Contains("action=get_ordered_list", movies);
        Assert.Contains("category=12", movies);
        Assert.Contains("sortby=added", movies);
        Assert.Contains("p=3", movies);
        Assert.DoesNotContain("get_vod", movies);

        var series = StalkerUris.BuildVodListUri("http://portal/c", true, "*");
        Assert.Contains("type=series", series);
        Assert.Contains("action=get_ordered_list", series);
        Assert.Contains("&category=", series);

        var categories = StalkerUris.BuildVodCategoriesUri("http://portal/c", true);
        Assert.Contains("type=series", categories);
        Assert.Contains("action=get_categories", categories);
        Assert.DoesNotContain("get_series_categories", categories);
    }

    [Fact]
    public void ParsePage_ReadsPagingTotalsAndSplitsShowsFoundAmongFilms()
    {
        const string json = """
            {"js":{"total_items":2,"max_page_items":2,"data":[
              {"id":"11","name":"Film","poster":"/p.jpg"},
              {"id":"12","name":"Show","is_series":1}
            ]}}
            """;

        var (total, perPage, titles) = StalkerVodParser.ParsePage(
            json, VodKind.Movie, "Movies", 5, "Portal", "http://portal");

        Assert.Equal(2, total);
        Assert.Equal(2, perPage);
        Assert.Equal(2, titles.Count);
        Assert.Equal(VodKind.Movie, Assert.Single(titles, title => title.Name == "Film").Kind);
        var show = Assert.Single(titles, title => title.Name == "Show");
        Assert.Equal(VodKind.Series, show.Kind);
        Assert.StartsWith("s:", show.Key.NativeId);
    }

    [Fact]
    public void ParsePage_KeepsCmdFromListingLikeCore()
    {
        const string json = """
            {"js":{"total_items":1,"max_page_items":1,"data":[
              {"id":"5","name":"Film","cmd":"vod_id 5 filename:film.mp4","screenshot_uri":"/p.jpg"}
            ]}}
            """;

        var (_, _, titles) = StalkerVodParser.ParsePage(
            json, VodKind.Movie, "Movies", 0, "Portal", "http://portal");
        var title = Assert.Single(titles);

        Assert.Equal("stalkervod:vod_id 5 filename:film.mp4", title.StreamUrl);
        Assert.Equal("http://portal/p.jpg", title.PosterUrl);
    }
}
