using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileEpisodeMergeTests
{
    [Fact]
    public void MatchesRemoteIdWhenPresent_ElseSeasonEpisode_PreservesIdsAndInserts()
    {
        var existing = new List<EpisodeEntity>
        {
            Episode(10, remoteId: "remote-1", season: 1, episode: 1, name: "Old", airDateMs: 123),
            Episode(11, remoteId: null, season: 1, episode: 2, name: "No remote"),
            Episode(12, remoteId: " ", season: 1, episode: 3, name: "Blank remote"),
        };
        var incoming = new List<EpisodeEntity>
        {
            Episode(0, remoteId: "remote-1", season: 9, episode: 9, name: "New"), // remote id match outranks S/E
            Episode(0, remoteId: null, season: 1, episode: 2, name: "No remote updated"),
            Episode(0, remoteId: " ", season: 1, episode: 3, name: "Blank remote updated"), // blank remote uses S/E
            Episode(0, remoteId: "remote-new", season: 1, episode: 1, name: "Because remote present, new", airDateMs: 500),
            Episode(0, remoteId: null, season: 2, episode: 1, name: "Inserted"),
        };

        var plan = MobileEpisodeMerge.Plan(existing, incoming);

        var updateRemote = plan.Updates.Single(e => e.RemoteId == "remote-1");
        Assert.Equal(10, updateRemote.Id);
        Assert.Equal(123, updateRemote.AirDateMs); // incoming null keeps existing
        Assert.Equal(9, updateRemote.SeasonNumber); // incoming values applied when remote matches
        Assert.Equal(9, updateRemote.EpisodeNumber);
        Assert.Equal("New", updateRemote.Name);

        Assert.Contains(plan.Updates, e => e.Id == 11 && e.Name == "No remote updated");
        Assert.Contains(plan.Updates, e => e.Id == 12 && e.Name == "Blank remote updated");
        Assert.Contains(plan.Inserts, e => e.Name == "Because remote present, new"); // remote id prevents S/E match
        Assert.Contains(plan.Inserts, e => e.Name == "Inserted");
        Assert.All(plan.Inserts, e => Assert.Equal(0, e.Id));
        Assert.Empty(plan.DeleteIds); // remote-1 etc. matched; nothing unmatched
    }

    [Fact]
    public void RemovesStaleAndDuplicate_SkipsNoOp_AndMatchesAirDate()
    {
        var existing = new List<EpisodeEntity>
        {
            Episode(1, remoteId: null, season: 1, episode: 1, name: "A"),
            Episode(2, remoteId: null, season: 1, episode: 1, name: "A duplicate"), // same merge key; extra copy dropped
            Episode(3, remoteId: "gone", season: 2, episode: 1, name: "Gone"),
            Episode(4, remoteId: "same", season: 1, episode: 1, name: "Same", airDateMs: 123),
        };
        var firstMatch = MobileEpisodeMerge.Copy(existing[0]);
        firstMatch.Id = 0;
        var remoteMatch = MobileEpisodeMerge.Copy(existing[3]);
        remoteMatch.Id = 0;
        var incoming = new List<EpisodeEntity>
        {
            firstMatch, // no-op against first by key
            remoteMatch, // no-op
        };

        var plan = MobileEpisodeMerge.Plan(existing, incoming);

        Assert.Empty(plan.Inserts);
        Assert.Empty(plan.Updates);
        Assert.Contains(2, plan.DeleteIds); // duplicate id
        Assert.Contains(3, plan.DeleteIds); // stale
        Assert.DoesNotContain(1, plan.DeleteIds); // kept first match
        Assert.DoesNotContain(4, plan.DeleteIds);
    }

    [Theory]
    [InlineData(0, 0, 0, true)]
    [InlineData(1, 0, 0, true)]
    [InlineData(1, 1, 0, true)] // episodesSyncedAt <= 0
    [InlineData(1, 10, 10 + EpisodeCacheTtlMs - 1, false)]
    [InlineData(1, 10, 10 + EpisodeCacheTtlMs, true)]
    [InlineData(1, 10, 9, true)] // clock moved backwards
    public void ShouldRefresh_MatchesMobileTiming(int cached, long syncedAt, long now, bool expected)
    {
        Assert.Equal(expected, MobileEpisodeMerge.ShouldRefreshEpisodes(cached, syncedAt, now));
    }

    private const long EpisodeCacheTtlMs = MobileEpisodeMerge.EpisodeCacheTtlMs;

    private static EpisodeEntity Episode(
        long id,
        string? remoteId,
        int season,
        int episode,
        string name,
        long? airDateMs = null) => new()
        {
            Id = id,
            SeriesId = 1,
            SeasonNumber = season,
            EpisodeNumber = episode,
            Name = name,
            StreamUrl = $"http://example.test/{id}",
            RemoteId = remoteId,
            AirDateMs = airDateMs,
        };
}
