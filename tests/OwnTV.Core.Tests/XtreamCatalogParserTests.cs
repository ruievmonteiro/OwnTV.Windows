using System.Text.Json;
using OwnTV.Core.F2;

namespace OwnTV.Core.Tests;

public sealed class XtreamCatalogParserTests
{
    [Fact]
    public void Episodes_ReadsObjectAndArraySeasons_InfoImages_Dates_AndBlankEpisodeNumbers()
    {
        using var document = JsonDocument.Parse("""
        {
          "episodes": {
            "1": [
              {
                "id": "101",
                "episode_num": "",
                "title": "Pilot",
                "season": 1,
                "container_extension": "mp4",
                "releasedate": "2024-01-02",
                "movie_image": "http://image.example/pilot.jpg"
              }
            ]
          }
        }
        """);

        var episode = Assert.Single(XtreamCatalogParser.Episodes(document.RootElement));
        Assert.Equal("101", episode.Id);
        Assert.Equal(1, episode.SeasonNumber);
        Assert.Equal(1, episode.EpisodeNumber);
        Assert.Equal("Pilot", episode.Title);
        Assert.Equal("mp4", episode.ContainerExtension);
        Assert.Equal("http://image.example/pilot.jpg", episode.ImageUrl);
        Assert.NotNull(episode.AirDateMs);
    }

    [Fact]
    public void Episodes_ReadsFlatArrays_AndArrayOfSeasons()
    {
        using var flat = JsonDocument.Parse("""
        { "episodes": [ { "id": "1", "season": 2, "episode_num": 3, "title": "Three" } ] }
        """);
        var flatEpisode = Assert.Single(XtreamCatalogParser.Episodes(flat.RootElement));
        Assert.Equal(2, flatEpisode.SeasonNumber);
        Assert.Equal(3, flatEpisode.EpisodeNumber);

        using var seasons = JsonDocument.Parse("""
        { "episodes": [ [ { "id": "1", "title": "Special" } ], [ { "id": "2", "title": "Two" } ] ] }
        """);
        var parsed = XtreamCatalogParser.Episodes(seasons.RootElement);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(0, parsed[0].SeasonNumber); // parser keeps provider value; playback clamps it
        Assert.Equal("Special", parsed[0].Title);
    }

    [Fact]
    public void Episodes_ReadsKeyedSeasons_AndInfoFields()
    {
        using var document = JsonDocument.Parse("""
        {
          "episodes": {
            "1": {
              "0": { "id": "a", "episode_num": 1, "title": "One" },
              "2": { "id": "b", "episode_num": 3, "title": "Three" }
            }
          }
        }
        """);

        var episodes = XtreamCatalogParser.Episodes(document.RootElement);
        Assert.Equal(2, episodes.Count);
        Assert.Contains(episodes, episode => episode.Id == "a" && episode.EpisodeNumber == 1);
        Assert.Contains(episodes, episode => episode.Id == "b" && episode.EpisodeNumber == 3);
    }

    [Theory]
    [InlineData("\"auth\":1,", true)]
    [InlineData("\"auth\":0,", false)]
    [InlineData("", true)]
    [InlineData("\"status\":\"Active\",", true)]
    public void Account_ReadsAuth_DefaultsAndIncompleteResponses(string authFragment, bool expectedAuthOk)
    {
        using var document = JsonDocument.Parse($$"""
        {
          "user_info": { {{authFragment}} "username": "u" },
          "server_info": { "timezone": "Europe/London" }
        }
        """);

        var details = XtreamCatalogParser.Account(document.RootElement);
        Assert.Equal(expectedAuthOk, details.AuthOk);
        Assert.Equal("Europe/London", details.ServerTimeZone);
    }

    [Fact]
    public void Account_MissingOrUnexpectedShapes_DoNotThrow()
    {
        using var empty = JsonDocument.Parse("{}");
        var emptyDetails = XtreamCatalogParser.Account(empty.RootElement);
        Assert.True(emptyDetails.AuthOk);
        Assert.Null(emptyDetails.Status);

        using var unexpected = JsonDocument.Parse("[]");
        var unexpectedDetails = XtreamCatalogParser.Account(unexpected.RootElement);
        Assert.True(unexpectedDetails.AuthOk);

        using var incomplete = JsonDocument.Parse("{ \"user_info\": { \"auth\": \"1\" } }");
        var incompleteDetails = XtreamCatalogParser.Account(incomplete.RootElement);
        Assert.True(incompleteDetails.AuthOk);
        Assert.Equal(0, incompleteDetails.MaxConnections);
        Assert.Equal(-1, incompleteDetails.ActiveConnections);
    }
}
