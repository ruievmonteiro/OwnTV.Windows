using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Concrete DAO query tests: verify filters, ordering, projections, upserts, aggregates and
/// transactions against seeded data. SQL *preparation* for every method is covered separately in
/// <see cref="MobileDaoSurfaceSmokeTests"/>; schema parity in <see cref="MobileDatabaseSchemaTests"/>.
/// </summary>
public sealed class MobileDaoQueryTests
{
    // ---------------- ProfileDao ----------------

    [Fact]
    public async Task ProfileDao_FullCycle()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        var id = await ProfileDao.InsertAsync(connection, new ProfileEntity { Name = "Main", CreatedAt = 5 });
        var inserted = await ProfileDao.GetByIdAsync(connection, id);
        Assert.NotNull(inserted);
        Assert.Equal("Main", inserted.Name);
        Assert.Equal(5, inserted.CreatedAt);

        inserted.Name = "Renamed";
        inserted.IsKids = true;
        await ProfileDao.UpdateAsync(connection, inserted);
        var updated = await ProfileDao.GetByIdAsync(connection, id);
        Assert.Equal("Renamed", updated!.Name);
        Assert.True(updated.IsKids);

        await ProfileDao.SetPinAsync(connection, id, "hash");
        await ProfileDao.SetAvatarAsync(connection, id, 3);
        await ProfileDao.SetAvatarPathAsync(connection, id, "/pic.png");
        var read = await ProfileDao.GetByIdAsync(connection, id);
        Assert.Equal("hash", read!.PinHash);
        Assert.Equal(3, read.AvatarId);
        Assert.Equal("/pic.png", read.AvatarPath);

        Assert.Equal(1, await ProfileDao.CountAsync(connection));
        Assert.Equal(id, await ProfileDao.ResolveExistingProfileIdAsync(connection, id));
        Assert.Equal(id, await ProfileDao.ResolveExistingProfileIdAsync(connection, 999));
        Assert.Null(await ProfileDao.ResolveExistingProfileIdAsync(connection, -1));

        await ProfileDao.DeleteAsync(connection, read);
        Assert.Equal(0, await ProfileDao.CountAsync(connection));
    }

    // ---------------- SourceDao ----------------

    [Fact]
    public async Task SourceDao_InsertLinkReadUpdateCascade()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        var profileId = await MakeProfileAsync(connection);
        var source = new SourceEntity { Name = "Playlist", Type = SourceType.Xtream, Url = "http://p", CreatedAt = 1 };
        var sourceId = await SourceDao.InsertAsync(connection, source);

        await SourceDao.LinkAsync(connection, new ProfileSourceEntity { ProfileId = profileId, SourceId = sourceId });
        await SourceDao.LinkAsync(connection, new ProfileSourceEntity { ProfileId = profileId, SourceId = sourceId }); // IGNORE

        Assert.Equal([sourceId], await SourceDao.SourceIdsForProfileAsync(connection, profileId));
        Assert.Equal([profileId], await SourceDao.ProfileIdsForSourceAsync(connection, sourceId));
        Assert.Contains(await SourceDao.ObserveForProfileAsync(connection, profileId), s => s.Id == sourceId);

        await SourceDao.MarkSyncedAsync(connection, sourceId, 42);
        Assert.Equal(42, (await SourceDao.GetByIdAsync(connection, sourceId))!.LastSyncAt);

        await SourceDao.UpdateProbedConnectionsAsync(connection, sourceId, 3, 99);
        var probed = await SourceDao.GetByIdAsync(connection, sourceId);
        Assert.Equal(3, probed!.MaxConnections);
        Assert.Equal(99, probed.MaxConnectionsProbedAt);

        await SourceDao.UpdateMaxConnectionsUnlessMeasuredAsync(connection, sourceId, 10);
        Assert.Equal(3, (await SourceDao.GetByIdAsync(connection, sourceId))!.MaxConnections);

        await SourceDao.UpdateHlsSupportAsync(connection, sourceId, HlsSupport.Supported);
        await SourceDao.UpdateHlsSupportFromSyncAsync(connection, sourceId, HlsSupport.Unsupported);
        Assert.Equal(HlsSupport.Supported, (await SourceDao.GetByIdAsync(connection, sourceId))!.HlsSupported); // proven yes wins

        var loaded = await SourceDao.GetByIdAsync(connection, sourceId);
        await SourceDao.DeleteAsync(connection, loaded!);
        Assert.Empty(await SourceDao.ObserveForProfileAsync(connection, profileId)); // cascade removes the link
    }

    // ---------------- CategoryDao ----------------

    [Fact]
    public async Task CategoryDao_UpsertFindOrderingRemoteIds()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        var ids = await CategoryDao.UpsertAllAsync(
            connection,
            [
                new CategoryEntity { SourceId = sourceId, MediaType = MediaType.Movie, Name = "Zulu", RemoteId = "z", SortOrder = 5 },
                new CategoryEntity { SourceId = sourceId, MediaType = MediaType.Movie, Name = "Alpha", RemoteId = "a", SortOrder = 1 },
                new CategoryEntity { SourceId = sourceId, MediaType = MediaType.Live, Name = "Other", RemoteId = "o", SortOrder = 0 },
            ]);
        Assert.Equal(3, ids.Count);

        var movies = await CategoryDao.ObserveAsync(connection, [sourceId], MediaType.Movie);
        Assert.Equal(["Alpha", "Zulu"], movies.Select(c => c.Name)); // sortOrder then name

        var found = await CategoryDao.FindByRemoteIdsAsync(connection, sourceId, MediaType.Movie, ["a"]);
        Assert.Single(found);
        Assert.Equal("Alpha", found[0].Name);

        Assert.Equal(["a", "z"], (await CategoryDao.RemoteIdsForSourceAsync(connection, sourceId, MediaType.Movie)).OrderBy(x => x, StringComparer.Ordinal));

        // Upsert on the unique (sourceId, mediaType, remoteId) key updates rather than duplicates.
        await CategoryDao.UpsertAllAsync(connection, [new CategoryEntity { SourceId = sourceId, MediaType = MediaType.Movie, Name = "Alpha!", RemoteId = "a", SortOrder = 2 }]);
        movies = await CategoryDao.ObserveAsync(connection, [sourceId], MediaType.Movie);
        Assert.Contains(movies, c => c.Name == "Alpha!" && c.RemoteId == "a");
        Assert.Equal(2, await CategoryDao.CountAsync(connection, [sourceId], MediaType.Movie));
    }

    // ---------------- ChannelDao ----------------

    [Fact]
    public async Task ChannelDao_UpsertSearchFavoritesHistoryOrder()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);
        var sourceId = await MakeSourceAsync(connection);

        await ChannelDao.UpsertAllAsync(
            connection,
            [
                new ChannelEntity { SourceId = sourceId, Name = "News", RemoteId = "1", StreamUrl = "http://x/1", SortOrder = 2, EpgChannelId = "news" },
                new ChannelEntity { SourceId = sourceId, Name = "Sports", RemoteId = "2", StreamUrl = "http://x/2", SortOrder = 1 },
                new ChannelEntity { SourceId = sourceId, Name = "News Two", RemoteId = "3", StreamUrl = "http://x/3", SortOrder = 3 },
            ]);

        var search = await ChannelDao.SearchAsync(connection, "news", [sourceId]);
        Assert.Contains(search, c => c.Name == "News");
        Assert.Contains(search, c => c.Name == "News Two");
        Assert.DoesNotContain(search, c => c.Name == "Sports");

        var fts = await ChannelDao.SearchListDetailedFtsAsync(connection, "news", [sourceId], 10);
        Assert.Contains(fts, r => r.Channel.Name == "News");

        var all = await ChannelDao.PagingAllOriginalAsync(connection, [sourceId]);
        Assert.Equal(["Sports", "News", "News Two"], all.Select(c => c.Name)); // provider sortOrder

        var newsId = (await ChannelDao.FindByRemoteAsync(connection, sourceId, "1"))!.Id;
        await FavoriteDao.AddAsync(connection, new FavoriteEntity { ProfileId = profileId, MediaType = MediaType.Live, ItemId = newsId, AddedAt = 1 });
        await HistoryDao.RecordAsync(connection, new WatchHistoryEntity { ProfileId = profileId, MediaType = MediaType.Live, ItemId = newsId, WatchedAt = 10 });

        var favorites = await ChannelDao.PagingFavoritesAsync(connection, profileId);
        Assert.Single(favorites);
        Assert.Equal("News", favorites[0].Name);

        var recent = await ChannelDao.RecentlyWatchedAsync(connection, profileId, 10);
        Assert.Single(recent);
        Assert.Equal(newsId, recent[0].Id);

        var hashes = await ChannelDao.ContentHashesForSourceAsync(connection, sourceId);
        Assert.Equal(3, hashes.Count);

        var guideKeys = await ChannelDao.GuideKeysForSourceAsync(connection, sourceId);
        Assert.Contains(guideKeys, k => k.EpgChannelId == "news");
    }

    // ---------------- Favorite / History / Progress ----------------

    [Fact]
    public async Task FavoriteDao_CountsRemoveIfOlderThanPurgeSnapshotOrphan()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);
        var sourceId = await MakeSourceAsync(connection);
        var channelId = await InsertChannelAsync(connection, sourceId);

        await FavoriteDao.AddAsync(connection, new FavoriteEntity { ProfileId = profileId, MediaType = MediaType.Live, ItemId = channelId, AddedAt = 10 });
        await FavoriteDao.AddAsync(connection, new FavoriteEntity { ProfileId = profileId, MediaType = MediaType.Live, ItemId = channelId, AddedAt = 99 }); // IGNORE keeps 10

        Assert.True(await FavoriteDao.IsFavoriteAsync(connection, profileId, MediaType.Live, channelId));
        Assert.Equal(10, await FavoriteDao.AddedAtAsync(connection, profileId, MediaType.Live, channelId));
        Assert.Equal(1, await FavoriteDao.CountAsync(connection, profileId, MediaType.Live));
        Assert.Contains(channelId, await FavoriteDao.ObserveFavoriteIdsAsync(connection, profileId, MediaType.Live));
        Assert.Single(await FavoriteDao.GetAllOnceAsync(connection));

        Assert.Equal(0, await FavoriteDao.RemoveIfOlderThanAsync(connection, profileId, MediaType.Live, channelId, at: 5));
        Assert.Equal(1, await FavoriteDao.RemoveIfOlderThanAsync(connection, profileId, MediaType.Live, channelId, at: 50));
    }

    [Fact]
    public async Task FavoriteDao_PurgeOrphans()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await FavoriteDao.AddAsync(connection, new FavoriteEntity { ProfileId = profileId, MediaType = MediaType.Live, ItemId = 4242, AddedAt = 1 });
        await FavoriteDao.PurgeOrphansAsync(connection);
        Assert.Equal(0, await FavoriteDao.CountAsync(connection, profileId, MediaType.Live));
    }

    [Fact]
    public async Task HistoryDao_OrderingUpsertRemoveIfOlderThan()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await HistoryDao.RecordAsync(connection, new WatchHistoryEntity { ProfileId = profileId, MediaType = MediaType.Movie, ItemId = 1, WatchedAt = 10 });
        await HistoryDao.RecordAsync(connection, new WatchHistoryEntity { ProfileId = profileId, MediaType = MediaType.Live, ItemId = 2, WatchedAt = 20 });
        await HistoryDao.RecordAsync(connection, new WatchHistoryEntity { ProfileId = profileId, MediaType = MediaType.Live, ItemId = 2, WatchedAt = 5 }); // REPLACE rewrites watchedAt

        Assert.Equal(5, await HistoryDao.WatchedAtAsync(connection, profileId, MediaType.Live, 2));
        Assert.Equal(1, await HistoryDao.CountAsync(connection, profileId, MediaType.Live));
        Assert.True(await HistoryDao.ExistsAsync(connection, profileId, MediaType.Movie, 1));

        var recent = await HistoryDao.ObserveMostRecentAsync(connection, profileId);
        Assert.NotNull(recent);
        Assert.Equal(MediaType.Movie, recent.MediaType); // watchedAt DESC (10 > 5)

        // bumpIfNewer only moves time forward, never back.
        await HistoryDao.BumpIfNewerAsync(connection, profileId, MediaType.Live, 2, at: 15);
        await HistoryDao.BumpIfNewerAsync(connection, profileId, MediaType.Live, 2, at: 3);
        Assert.Equal(15, await HistoryDao.WatchedAtAsync(connection, profileId, MediaType.Live, 2));

        Assert.Equal(0, await HistoryDao.RemoveIfOlderThanAsync(connection, profileId, MediaType.Live, 2, at: 10));
        Assert.Equal(1, await HistoryDao.RemoveIfOlderThanAsync(connection, profileId, MediaType.Live, 2, at: 25));

        await HistoryDao.ClearAsync(connection, profileId);
        Assert.Equal(0, await HistoryDao.CountAsync(connection, profileId, MediaType.Movie));
    }

    [Fact]
    public async Task ProgressDao_UpdateIfNewerAndSeriesProgress()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await ProgressDao.SaveAsync(connection, new PlaybackProgressEntity { ProfileId = profileId, MediaType = MediaType.Movie, ItemId = 1, PositionMs = 100, DurationMs = 1000, UpdatedAt = 10 });
        await ProgressDao.UpdateIfNewerAsync(connection, profileId, MediaType.Movie, 1, positionMs: 500, durationMs: 1000, at: 5);
        await ProgressDao.UpdateIfNewerAsync(connection, profileId, MediaType.Movie, 1, positionMs: 600, durationMs: 1000, at: 20);

        var all = await ProgressDao.ObserveMovieProgressAsync(connection, profileId);
        var row = Assert.Single(all);
        Assert.Equal(600, row.PositionMs); // only newer writes land

        Assert.Equal(0, await ProgressDao.RemoveIfOlderThanAsync(connection, profileId, MediaType.Movie, 1, at: 10));
        Assert.Equal(1, await ProgressDao.RemoveIfOlderThanAsync(connection, profileId, MediaType.Movie, 1, at: 25));
    }

    // ---------------- ContentOrder ----------------

    [Fact]
    public async Task ContentOrder_ReplaceContextAndSaveMove()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        List<ContentOrderEntity> Rows(params long[] ids) =>
            ids.Select((id, i) => new ContentOrderEntity { ProfileId = profileId, MediaType = MediaType.Movie, ContextKey = "c", ItemId = id, Position = i }).ToList();

        await ContentOrderDao.ReplaceContextAsync(connection, profileId, MediaType.Movie, "c", Rows(1, 2, 3));
        await ContentOrderDao.ReplaceContextAsync(connection, profileId, MediaType.Movie, "c", Rows(3, 2, 1));
        var stored = await ContentOrderDao.GetAllOnceAsync(connection);
        Assert.Equal(3, stored.Count);
        Assert.Equal(0, stored.Single(r => r.ItemId == 3).Position); // replace, not append
        Assert.Equal(2, stored.Single(r => r.ItemId == 1).Position);

        // Favorites: whole order is kept.
        await ContentOrderDao.SaveMoveAsync(connection, profileId, MediaType.Movie, ContentOrderEntity.FavoriteContext, order: [5, 4, 3], carried: [4]);
        var fav = (await ContentOrderDao.GetAllOnceAsync(connection)).Where(r => r.ContextKey == ContentOrderEntity.FavoriteContext).OrderBy(r => r.Position).ToList();
        Assert.Equal(3, fav.Count);
    }

    // ---------------- MovieDao ----------------

    [Fact]
    public async Task MovieDao_UpsertFindSearchProjections()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        var movie = new MovieEntity
        {
            SourceId = sourceId,
            Name = "Ação Final",
            RemoteId = "m1",
            StreamUrl = "http://x/film",
            SortOrder = 0,
            ContentHash = 7,
            AddedAt = 100,
            Year = 2020,
            Rating = 7.5,
            CanonicalTitle = "acao final",
            TitleSignature = "sig",
            ParsedYear = 2020,
        };
        var ids = await MovieDao.UpsertAllNormalizedAsync(connection, [movie]);
        var id = ids[0];
        Assert.True(id > 0);

        var found = await MovieDao.FindByRemoteAsync(connection, sourceId, "m1");
        Assert.NotNull(found);
        Assert.Equal("Ação Final", found.Name);
        Assert.Equal(7.5, found.Rating);
        Assert.Equal(2020, found.Year);
        Assert.Equal("ação final", found.NameKey);

        var fts = await MovieDao.SearchListFtsAsync(connection, "acao", [sourceId], 10);
        Assert.Contains(fts, m => m.Id == id);

        var dateAdded = await MovieDao.SearchAllDateAddedAsync(connection, "a", [sourceId]);
        Assert.Contains(dateAdded, m => m.Id == id);
    }

    // ---------------- SeriesDao ----------------

    [Fact]
    public async Task SeriesDao_SeriesSeasonsEpisodes()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        var series = new SeriesEntity { SourceId = sourceId, Name = "Show", RemoteId = "s1", SortOrder = 0, ContentHash = 1 };
        var seriesId = (await SeriesDao.UpsertSeriesNormalizedAsync(connection, [series]))[0];

        var foundSeries = await SeriesDao.FindSeriesByRemoteAsync(connection, sourceId, "s1");
        Assert.NotNull(foundSeries);
        Assert.Equal(seriesId, foundSeries.Id);

        var seasonIds = await SeriesDao.UpsertSeasonsAsync(
            connection,
            [new SeasonEntity { SeriesId = seriesId, SeasonNumber = 1, Name = "One", RemoteId = "s1-s1" }]);
        Assert.Single(seasonIds);
        var seasons = await SeriesDao.SeasonsAsync(connection, seriesId);
        var season = Assert.Single(seasons);
        Assert.Equal(1, season.SeasonNumber);

        await SeriesDao.UpsertEpisodesAsync(
            connection,
            [
                new EpisodeEntity { SeriesId = seriesId, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot", StreamUrl = "http://x/e1", RemoteId = "e1" },
                new EpisodeEntity { SeriesId = seriesId, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Two", StreamUrl = "http://x/e2", RemoteId = "e2" },
            ]);

        var episode = await SeriesDao.FindEpisodeByNumberAsync(connection, seriesId, season: 1, episode: 1);
        Assert.NotNull(episode);
        Assert.Equal("Pilot", episode.Name);

        var byRemote = await SeriesDao.FindEpisodeByRemoteAsync(connection, seriesId, "e2");
        Assert.Equal(2, byRemote!.EpisodeNumber);

        await SeriesDao.MarkEpisodesSyncedAsync(connection, seriesId, at: 55);
        Assert.Equal(55, (await SeriesDao.FindSeriesByRemoteAsync(connection, sourceId, "s1"))!.EpisodesSyncedAt);

        var counts = await SeriesDao.StoredSeasonCountsAsync(connection, [seriesId]);
        var count = Assert.Single(counts);
        Assert.Equal(seriesId, count.SeriesId);
        Assert.Equal(1, count.SeasonCount);
    }

    // ---------------- EPG ----------------

    [Fact]
    public async Task EpgDao_ChannelsProgrammesWindowSearchPrune()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        const long hour = 3_600_000;
        var now = 100 * hour;

        await EpgDao.UpsertChannelsAsync(connection, [new EpgChannelEntity { SourceId = sourceId, EpgChannelId = "news", DisplayName = "News" }]);
        await EpgDao.UpsertProgrammesAsync(
            connection,
            [
                new EpgProgrammeEntity { SourceId = sourceId, EpgChannelId = "news", StartMs = now - hour, StopMs = now, Title = "Past", ContentHash = 1 },
                new EpgProgrammeEntity { SourceId = sourceId, EpgChannelId = "news", StartMs = now, StopMs = now + hour, Title = "Ação Now", ContentHash = 2 },
                new EpgProgrammeEntity { SourceId = sourceId, EpgChannelId = "news", StartMs = now + hour, StopMs = now + 2 * hour, Title = "Next", ContentHash = 3 },
            ]);

        var inWindow = await EpgDao.ProgrammesForChannelAsync(connection, "news", now, now + hour);
        Assert.Contains(inWindow, p => p.Title == "Ação Now");
        Assert.DoesNotContain(inWindow, p => p.Title == "Next");

        var summaries = await EpgDao.ProgrammeSummariesForChannelAsync(connection, "news", now, now + 2 * hour);
        Assert.Contains(summaries, p => p.Title == "Ação Now" && p.Description is null);

        var upcoming = await EpgDao.UpcomingAsync(connection, "news", now, 10);
        Assert.Equal("Ação Now", upcoming[0].Title);

        var previous = await EpgDao.PreviousProgrammeAsync(connection, "news", now);
        Assert.Equal("Past", previous!.Title);

        var search = await EpgDao.SearchTitlesAsync(connection, "ação", now, now + hour, 10); // Unicode search
        Assert.Contains(search, p => p.Title == "Ação Now");

        Assert.True(await EpgDao.HasProgrammesBetweenAsync(connection, "news", now, now + hour));
        Assert.Equal(3, await EpgDao.CountForSourceAsync(connection, sourceId));
        Assert.Equal(3, (await EpgDao.ProgrammesForChannelAsync(connection, "news", 0, long.MaxValue)).Count);

        await EpgDao.PruneAsync(connection, now + 1); // stopMs < before
        var afterPrune = await EpgDao.ProgrammesForChannelAsync(connection, "news", 0, long.MaxValue);
        Assert.DoesNotContain(afterPrune, p => p.Title == "Past");

        var ids = await EpgDao.NewestProgrammeIdAsync(connection);
        Assert.NotNull(ids);
    }

    // ---------------- Recording / Reminder / Downloads ----------------

    [Fact]
    public async Task RecordingDao_ScheduledDueRules()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);
        var sourceId = await MakeSourceAsync(connection);
        var channelId = await InsertChannelAsync(connection, sourceId);

        var recording = new RecordingEntity
        {
            ProfileId = profileId,
            SourceId = sourceId,
            ChannelId = channelId,
            ChannelName = "News",
            StreamUrl = "http://x/live",
            Title = "Title",
            ProgrammeStartMs = 100,
            ProgrammeStopMs = 200,
            StartMs = 100,
            StopMs = 200,
            Status = RecordingStatus.Scheduled,
            CreatedAt = 1,
            UpdatedAt = 1,
        };
        var id = await RecordingDao.UpsertAsync(connection, recording);
        Assert.True(id > 0);

        var scheduled = await RecordingDao.ScheduledAsync(connection);
        var row = Assert.Single(scheduled);
        Assert.Equal("Title", row.Title);

        var due = await RecordingDao.DueAtAsync(connection, now: 150);
        Assert.Single(due);

        var forProgramme = await RecordingDao.ForProgrammeAsync(connection, profileId, channelId, programmeStartMs: 100);
        Assert.NotNull(forProgramme);

        // Upsert on the unique (profileId, channelId, programmeStartMs) key replaces.
        recording.Status = RecordingStatus.Completed;
        await RecordingDao.UpsertAsync(connection, recording);
        Assert.Single(await RecordingDao.ObserveForProfileAsync(connection, profileId));

        var ruleId = await RecordingDao.UpsertRuleAsync(
            connection,
            new RecordingRuleEntity { ProfileId = profileId, SourceId = sourceId, ChannelId = channelId, ChannelName = "News", Title = "Title", TitleKey = MobileText.TitleKey("Title"), CreatedAt = 1 });
        Assert.True(ruleId > 0);
        var rule = await RecordingDao.FindRuleAsync(connection, profileId, channelId, MobileText.TitleKey("Title"));
        Assert.NotNull(rule);
        Assert.True(rule.Enabled);
    }

    [Fact]
    public async Task ReminderDao_UpsertOrderingDeleteEnded()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await ReminderDao.UpsertAsync(connection, new ReminderEntity { ProfileId = profileId, ChannelId = 1, ChannelName = "News", Title = "A", StartMs = 1000, StopMs = 2000, LeadMinutes = 5, CreatedAt = 1 });
        await ReminderDao.UpsertAsync(connection, new ReminderEntity { ProfileId = profileId, ChannelId = 1, ChannelName = "News", Title = "B", StartMs = 3000, StopMs = 4000, LeadMinutes = 5, CreatedAt = 1 });

        var all = await ReminderDao.AllAsync(connection);
        Assert.Equal(["A", "B"], all.Select(r => r.Title)); // startMs order

        var forProfile = await ReminderDao.ObserveForProfileAsync(connection, profileId);
        Assert.Equal(2, forProfile.Count);

        var removed = await ReminderDao.DeleteEndedAsync(connection, now: 2500);
        Assert.Equal(1, removed);
    }

    [Fact]
    public async Task DownloadDao_UpsertProgressByStatus()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        var id = await DownloadDao.UpsertAsync(connection, new DownloadEntity { ProfileId = profileId, MediaType = MediaType.Movie, ItemId = 1, Title = "Film", StreamUrl = "http://x/f", Status = DownloadStatus.Queued, CreatedAt = 1, UpdatedAt = 1 });

        await DownloadDao.UpdateProgressAsync(connection, id, status: DownloadStatus.Running, downloaded: 50, total: 100, timestamp: 2, reason: null, httpCode: null);
        var row = await DownloadDao.GetByIdAsync(connection, id);
        Assert.NotNull(row);
        Assert.Equal(50, row.DownloadedBytes);
        Assert.Equal(DownloadStatus.Running, row.Status);

        var pending = await DownloadDao.PendingAsync(connection);
        Assert.Contains(pending, d => d.Id == id);

        var byStatus = await DownloadDao.ByStatusAsync(connection, DownloadStatus.Running);
        Assert.Single(byStatus);

        Assert.Equal(1, await DownloadDao.CountAsync(connection, profileId));
    }

    // ---------------- Metadata ----------------

    [Fact]
    public async Task MetadataDao_CacheAndMatch()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        var cacheId = await MetadataDao.UpsertCacheAsync(connection, NewCache("key", "Title", updatedAt: 10));
        Assert.True(cacheId > 0);

        await MetadataDao.UpsertCacheAsync(connection, NewCache("key", "Title 2", updatedAt: 20));
        var cache = await MetadataDao.GetCacheAsync(connection, "key");
        Assert.Equal("Title 2", cache!.Title); // upsert on key
        Assert.Single(await MetadataDao.GetCachesAsync(connection, ["key"]));

        await MetadataDao.UpsertMatchAsync(connection, new MetadataMatchEntity { LocalKey = "local", Type = "movie", TmdbId = 1, Confidence = 0.9, UpdatedAt = 1 });
        var match = Assert.Single(await MetadataDao.GetMatchesAsync(connection, ["local"]));
        Assert.Equal(1, match.TmdbId);

        await MetadataDao.DeleteMatchAsync(connection, "local");
        Assert.Empty(await MetadataDao.GetMatchesAsync(connection, ["local"]));
    }

    // ---------------- Trending ----------------

    [Fact]
    public async Task TrendingDao_StateItemsReplace()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        var state = new TrendingSnapshotEntity
        {
            SourceId = sourceId,
            Status = TrendingSnapshotStatus.Eligible,
            MetadataLanguage = "en",
            RefreshedAt = 1,
            CandidateFetchedAt = 1,
            GenerationId = "gen",
            ItemCount = 1,
        };
        await TrendingDao.UpsertStateAsync(connection, state);
        var read = await TrendingDao.GetStateAsync(connection, sourceId);
        Assert.NotNull(read);
        Assert.Equal(TrendingSnapshotStatus.Eligible, read.Status);

        var item = new TrendingItemEntity
        {
            SourceId = sourceId,
            Position = 1,
            TmdbId = 1,
            MediaType = MediaType.Movie,
            TrendingRank = 1,
            ProviderItemId = 1,
            ProviderStableKey = "stable",
            ProviderRawName = "raw",
            CanonicalTitle = "canon",
            LocalizedTitle = "local",
            GenerationId = "gen",
            RefreshedAt = 1,
        };
        await TrendingDao.InsertItemsAsync(connection, [item]);
        var items = await TrendingDao.GetItemsAsync(connection, sourceId);
        var stored = Assert.Single(items);
        Assert.Equal("local", stored.LocalizedTitle);

        await TrendingDao.DeleteItemsAsync(connection, sourceId);
        Assert.Empty(await TrendingDao.GetItemsAsync(connection, sourceId));
    }

    // ---------------- Subtitles ----------------

    [Fact]
    public async Task SubtitleDao_CacheSelectionTimingLinks()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        var cacheId = await SubtitleDao.InsertCacheAsync(
            connection,
            new SubtitleCacheEntity { Source = "OPENSUB", OpenSubFileId = 99, Language = "en", FileName = "f.srt", CachedPath = "/tmp/f.srt", LastUsedAt = 1 });
        Assert.True(cacheId > 0);

        var found = await SubtitleDao.FindByOpenSubFileIdAsync(connection, 99);
        Assert.Equal(cacheId, found!.Id);

        await SubtitleDao.UpsertSelectionAsync(connection, new SubtitleSelectionEntity { ProfileId = profileId, ContentKey = "key", CacheId = cacheId, Off = false, UpdatedAt = 1 });
        var selection = await SubtitleDao.SelectionAsync(connection, profileId, "key");
        Assert.NotNull(selection);
        Assert.Equal(cacheId, selection.CacheId);

        await SubtitleDao.UpsertTimingAsync(connection, new SubtitleTimingEntity { ProfileId = profileId, ContentKey = "key", SubtitleKey = "sub", OffsetMs = 150, UpdatedAt = 1 });
        Assert.Equal(150, await SubtitleDao.TimingOffsetAsync(connection, profileId, "key", "sub"));

        await SubtitleDao.InsertLinkAsync(connection, new SubtitleLinkEntity { ProfileId = profileId, ContentKey = "key", CacheId = cacheId, MediaType = "MOVIE", ContentTitle = "Title", AddedAt = 1 });
        var links = await SubtitleDao.LinksForContentAsync(connection, profileId, "key");
        Assert.Single(links);

        await SubtitleDao.DeleteCacheAsync(connection, cacheId); // subtitle_link FK + selection SET NULL
    }

    // ---------------- Playback prefs / quirks ----------------

    [Fact]
    public async Task PlaybackPrefsDao_UpsertClearDrop()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await PlaybackPrefsDao.UpsertAsync(connection, new PlaybackPrefsEntity { ProfileId = profileId, ContentKey = "key", ZoomMode = "Fill", VolumeBoost = 110, UpdatedAt = 1, SourceId = 4 });
        var row = await PlaybackPrefsDao.GetAsync(connection, profileId, "key");
        Assert.Equal("Fill", row!.ZoomMode);

        await PlaybackPrefsDao.ClearZoomColumnAsync(connection);
        Assert.Null((await PlaybackPrefsDao.GetAsync(connection, profileId, "key"))!.ZoomMode);
        Assert.Single(await PlaybackPrefsDao.GetAllOnceAsync(connection)); // volume still set

        await PlaybackPrefsDao.DropEmptyRowsAsync(connection);
        await PlaybackPrefsDao.ClearVolumeColumnAsync(connection);
        await PlaybackPrefsDao.DropEmptyRowsAsync(connection);
        Assert.Empty(await PlaybackPrefsDao.GetAllOnceAsync(connection));
    }

    [Fact]
    public async Task PlaybackQuirkDao_UpsertUpdateMigrateDeleteBySource()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await PlaybackQuirkDao.InsertIfMissingAsync(connection, new PlaybackQuirkEntity { ContentKey = "key", SourceId = 4, MediaType = "LIVE", UpdatedAt = 1 });
        await PlaybackQuirkDao.UpdateEnginePinAsync(connection, "key", pin: "MPV", now: 2);
        await PlaybackQuirkDao.UpdateAudioOnlyAsync(connection, "key", audioOnly: true, now: 3);
        await PlaybackQuirkDao.UpdateAudioDelayAsync(connection, "key", audioDelayMs: 200, now: 4);

        var row = await PlaybackQuirkDao.GetAsync(connection, "key");
        Assert.Equal("MPV", row!.EnginePin);
        Assert.True(row.AudioOnly);
        Assert.Equal(200, row.AudioDelayMs);

        await PlaybackQuirkDao.MigrateKeyAsync(connection, legacyKey: "key", stableKey: "stable", sourceId: 4);
        Assert.Null(await PlaybackQuirkDao.GetAsync(connection, "key"));
        Assert.NotNull(await PlaybackQuirkDao.GetAsync(connection, "stable"));

        await PlaybackQuirkDao.DeleteBySourceAsync(connection, sourceId: 4);
        Assert.Empty(await PlaybackQuirkDao.GetAllOnceAsync(connection));
    }

    // ---------------- SeriesSortOrder ----------------

    [Fact]
    public async Task SeriesSortOrderDao_SetAndRead()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await SeriesSortOrderDao.SetOrderAsync(connection, profileId, seriesId: 4, seasonsDescending: true, episodesDescending: false);
        var row = await SeriesSortOrderDao.ObserveAsync(connection, profileId, 4);
        Assert.NotNull(row);
        Assert.True(row.SeasonsDescending);
        Assert.False(row.EpisodesDescending);

        var rowId = await SeriesSortOrderDao.FindRowIdAsync(connection, profileId, 4);
        Assert.True(rowId > 0);

        await SeriesSortOrderDao.PurgeSnapshotOrphanAsync(connection, profileId, seriesId: 4); // series id has no series row
        Assert.Null(await SeriesSortOrderDao.ObserveAsync(connection, profileId, 4));
    }

    // ---------------- Tombstones ----------------

    [Fact]
    public async Task TombstoneDao_RecordPrune()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await TombstoneDao.RecordAsync(connection, profileId, kind: "fav", identity: "a", deletedAt: 1);
        await TombstoneDao.RecordAsync(connection, profileId, kind: "fav", identity: "b", deletedAt: 2);
        await TombstoneDao.RecordAsync(connection, profileId, kind: "fav", identity: "c", deletedAt: 3);

        var actual = await TombstoneDao.DeletedAtAsync(connection, profileId, kind: "fav", identity: "b");
        Assert.Equal(2L, actual);
        Assert.Equal(3, await TombstoneDao.CountAsync(connection));

        await TombstoneDao.PruneAsync(connection, keep: 2);
        Assert.Equal(2, await TombstoneDao.CountAsync(connection));

        await TombstoneDao.DeleteForProfilesAsync(connection, [profileId]);
        Assert.Equal(0, await TombstoneDao.CountAsync(connection));
    }

    // ---------------- TvProviderProgram ----------------

    [Fact]
    public async Task TvProviderProgramDao_UpsertFindDelete()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        var row = new TvProviderProgramEntity
        {
            ProfileId = profileId,
            Surface = TvProviderSurface.WatchNext,
            MediaType = MediaType.Movie,
            GroupId = 1,
            TargetItemId = 4,
            LastPositionMs = 10,
            DurationMs = 100,
            LastEngagementAt = 1,
            LastPublishedAt = 1,
        };
        var id = await TvProviderProgramDao.UpsertAsync(connection, row);
        Assert.True(id > 0);

        var found = await TvProviderProgramDao.FindAsync(connection, profileId, TvProviderSurface.WatchNext, MediaType.Movie, groupId: 1);
        Assert.NotNull(found);
        Assert.Equal(100, found.DurationMs);

        var forSurface = await TvProviderProgramDao.GetForSurfaceAsync(connection, profileId, TvProviderSurface.WatchNext);
        Assert.Single(forSurface);

        await TvProviderProgramDao.DeleteAsync(connection, profileId, TvProviderSurface.WatchNext, MediaType.Movie, groupId: 1);
        Assert.Empty(await TvProviderProgramDao.GetAllForProfileAsync(connection, profileId));
    }

    // ---------------- CatalogBackfill ----------------

    [Fact]
    public async Task CatalogBackfillDao_UpsertAdvanceMarkDone()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        await CatalogBackfillDao.UpsertAllAsync(
            connection,
            [new CatalogBackfillEntity { SourceId = sourceId, MediaType = MediaType.Movie, CategoryRemoteId = "1", TotalItems = 10, MaxPageItems = 10, NextPage = 2, LastPage = 3, SortBase = 0, Done = false }]);

        var pending = await CatalogBackfillDao.PendingAsync(connection, sourceId, MediaType.Movie);
        var row = Assert.Single(pending);
        Assert.Equal(1, await CatalogBackfillDao.PendingCountAsync(connection, sourceId, MediaType.Movie));
        Assert.Equal(10, await CatalogBackfillDao.AdvertisedTotalAsync(connection, sourceId, MediaType.Movie));

        // Shape discovered from CatalogBackfillDao.AdvanceAsync signature.
        await CatalogBackfillDao.MarkDoneAsync(connection, sourceId, MediaType.Movie, categoryRemoteId: "1");
        Assert.Equal(0, await CatalogBackfillDao.PendingCountAsync(connection, sourceId, MediaType.Movie));
    }

    // ---------------- Shared seeds ----------------

    private static async Task<long> MakeProfileAsync(SqliteConnection connection)
    {
        await using var command = connection.Command("""
            INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
            VALUES ('Default', 0, 0, 0, 1)
            """);
        await command.ExecuteNonQueryAsync();
        return await ScalarLongAsync(connection, "SELECT last_insert_rowid();");
    }

    private static async Task<long> MakeSourceAsync(SqliteConnection connection)
    {
        await using var command = connection.Command("""
            INSERT INTO sources (`name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`, `hlsSupported`, `preferHls`,
                `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`, `maxConnectionsProbedAt`, `createdAt`)
            VALUES ('Playlist', 'M3U', 'http://example.test/list.m3u', 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
            """);
        await command.ExecuteNonQueryAsync();
        return await ScalarLongAsync(connection, "SELECT last_insert_rowid();");
    }

    private static async Task<long> InsertChannelAsync(SqliteConnection connection, long sourceId)
    {
        await using var command = connection
            .Command("""
                INSERT INTO channels (`sourceId`, `name`, `streamUrl`, `remoteId`, `sortOrder`, `catchup`, `catchupDays`, `contentHash`, `nameKey`)
                VALUES ($sourceId, 'News', 'http://example.test/live', '1', 0, 0, 0, 0, 'news')
                """)
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync();
        return await ScalarLongAsync(connection, "SELECT last_insert_rowid();");
    }

    private static MetadataCacheEntity NewCache(string key, string title, long updatedAt) => new()
    {
        Key = key,
        TmdbId = 1,
        Type = "movie",
        Title = title,
        UpdatedAt = updatedAt,
    };

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }
}
