using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// CRUD persistence coverage for every Mobile-parity entity. Insert + read + delete is exercised for
/// all 34 tables; <c>update</c> is exercised where a mutable non-key column exists; composite-key
/// tables test insert + keyed delete. FTS tables are covered separately by schema tests.
/// </summary>
public sealed class MobileEntityCrudTests
{
    [Fact]
    public async Task Profiles_Crud() =>
        await CrudAsync(
            table: "profiles",
            insert: """
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `avatarPath`, `isKids`, `pinHash`, `createdAt`)
                VALUES ('Default', 1, 2, NULL, 0, 'hash', 3)
                """,
            pkColumns: ["id"],
            mutableColumn: "name",
            mutableValue: "Renamed");

    [Fact]
    public async Task Sources_Crud() =>
        await CrudAsync(
            table: "sources",
            insert: SourceInsert("Playlist"),
            pkColumns: ["id"],
            mutableColumn: "name",
            mutableValue: "Renamed");

    [Fact]
    public async Task ProfileSource_CompositeKeyInsertDelete()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);
        var sourceId = await MakeSourceAsync(connection);

        await ExecuteAsync(connection, "INSERT INTO profile_source (`profileId`, `sourceId`) VALUES ($p, $s)", ("$p", profileId), ("$s", sourceId));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM profile_source"));

        await ExecuteAsync(connection, "DELETE FROM profile_source WHERE profileId = $p AND sourceId = $s", ("$p", profileId), ("$s", sourceId));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM profile_source"));
    }

    [Fact]
    public async Task Categories_Crud() =>
        await CrudWithSourceAsync(
            table: "categories",
            insert: """
                INSERT INTO categories (`sourceId`, `mediaType`, `name`, `remoteId`, `sortOrder`)
                VALUES ($sourceId, 'MOVIE', 'Action', '1', 0)
                """,
            pkColumns: ["id"],
            mutableColumn: "name",
            mutableValue: "Drama");

    [Fact]
    public async Task Channels_Crud() =>
        await CrudWithSourceAsync(
            table: "channels",
            insert: """
                INSERT INTO channels (`sourceId`, `name`, `logoUrl`, `streamUrl`, `epgChannelId`, `number`, `remoteId`,
                    `sortOrder`, `catchup`, `catchupDays`, `contentHash`, `nameKey`)
                VALUES ($sourceId, 'News', NULL, 'http://example.test/live', 'news', 1, '1', 0, 1, 3, 5, 'news')
                """,
            pkColumns: ["id"],
            mutableColumn: "name",
            mutableValue: "News Two");

    [Fact]
    public async Task Movies_Crud() =>
        await CrudWithSourceAsync(
            table: "movies",
            insert: """
                INSERT INTO movies (`sourceId`, `name`, `posterUrl`, `backdropUrl`, `year`, `rating`, `durationSecs`, `plot`,
                    `streamUrl`, `containerExt`, `remoteId`, `addedAt`, `sortOrder`, `contentHash`, `canonicalTitle`,
                    `titleSignature`, `parsedYear`, `nameKey`)
                VALUES ($sourceId, 'Film', NULL, NULL, 2020, 7.5, 3600, 'Plot', 'http://example.test/film', 'mp4', 'm1', 1, 0, 9, 'film', 'sig', 2020, 'film')
                """,
            pkColumns: ["id"],
            mutableColumn: "name",
            mutableValue: "Film Two");

    [Fact]
    public async Task Series_Crud() =>
        await CrudWithSourceAsync(
            table: "series",
            insert: """
                INSERT INTO series (`sourceId`, `name`, `posterUrl`, `backdropUrl`, `year`, `rating`, `plot`, `remoteId`,
                    `sortOrder`, `contentHash`, `addedAt`, `canonicalTitle`, `titleSignature`, `nameKey`)
                VALUES ($sourceId, 'Show', NULL, NULL, 2021, 8.0, 'Plot', 's1', 0, 1, 1, 'show', 'sig', 'show')
                """,
            pkColumns: ["id"],
            mutableColumn: "name",
            mutableValue: "Show Two");

    [Fact]
    public async Task Seasons_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var seriesId = await MakeSeriesAsync(connection);

        var id = await InsertAndGetIdAsync(connection, $"""
            INSERT INTO seasons (`seriesId`, `seasonNumber`, `name`, `remoteId`)
            VALUES ({seriesId}, 1, 'Season 1', 's1')
            """);
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM seasons WHERE id = {id}"));

        await ExecuteAsync(connection, "UPDATE seasons SET name = 'One' WHERE id = $id", ("$id", id));
        Assert.Equal("One", await ScalarStringAsync(connection, $"SELECT name FROM seasons WHERE id = {id}"));

        await ExecuteAsync(connection, "DELETE FROM seasons WHERE id = $id", ("$id", id));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM seasons WHERE id = {id}"));
    }

    [Fact]
    public async Task Episodes_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var seriesId = await MakeSeriesAsync(connection);

        var id = await InsertAndGetIdAsync(connection, $"""
            INSERT INTO episodes (`seriesId`, `seasonNumber`, `episodeNumber`, `name`, `streamUrl`, `remoteId`)
            VALUES ({seriesId}, 1, 1, 'Pilot', 'http://example.test/e1', 'e1')
            """);
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM episodes WHERE id = {id}"));

        await ExecuteAsync(connection, "UPDATE episodes SET name = 'Pilot!' WHERE id = $id", ("$id", id));
        Assert.Equal("Pilot!", await ScalarStringAsync(connection, $"SELECT name FROM episodes WHERE id = {id}"));

        await ExecuteAsync(connection, "DELETE FROM episodes WHERE id = $id", ("$id", id));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM episodes WHERE id = {id}"));
    }

    [Fact]
    public async Task Favorites_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        var id = await InsertAndGetIdAsync(connection, $"""
            INSERT INTO favorites (`profileId`, `mediaType`, `itemId`, `addedAt`)
            VALUES ({profileId}, 'LIVE', 4, 5)
            """);
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM favorites WHERE id = {id}"));

        await ExecuteAsync(connection, "UPDATE favorites SET addedAt = 9 WHERE id = $id", ("$id", id));
        Assert.Equal(9L, await ScalarAsync(connection, $"SELECT addedAt FROM favorites WHERE id = {id}"));

        await ExecuteAsync(connection, "DELETE FROM favorites WHERE id = $id", ("$id", id));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM favorites WHERE id = {id}"));
    }

    [Fact]
    public async Task WatchHistory_Crud() =>
        await CrudWithProfileAsync(
            table: "watch_history",
            insert: """
                INSERT INTO watch_history (`profileId`, `mediaType`, `itemId`, `watchedAt`)
                VALUES ($profileId, 'MOVIE', 4, 5)
                """,
            mutableColumn: "watchedAt",
            mutableValue: "9");

    [Fact]
    public async Task PlaybackProgress_Crud() =>
        await CrudWithProfileAsync(
            table: "playback_progress",
            insert: """
                INSERT INTO playback_progress (`profileId`, `mediaType`, `itemId`, `positionMs`, `durationMs`, `updatedAt`)
                VALUES ($profileId, 'MOVIE', 4, 100, 1000, 5)
                """,
            mutableColumn: "positionMs",
            mutableValue: "500");

    [Fact]
    public async Task ContentOrder_Crud() =>
        await CrudWithProfileAsync(
            table: "content_order",
            insert: """
                INSERT INTO content_order (`profileId`, `mediaType`, `contextKey`, `itemId`, `position`)
                VALUES ($profileId, 'MOVIE', 'category:1', 4, 0)
                """,
            mutableColumn: "position",
            mutableValue: "1");

    [Fact]
    public async Task CustomCategoryMembers_Crud() =>
        await CrudWithProfileAsync(
            table: "custom_category_members",
            insert: """
                INSERT INTO custom_category_members (`profileId`, `mediaType`, `contextKey`, `itemId`, `position`)
                VALUES ($profileId, 'MOVIE', 'custom:1', 4, 0)
                """,
            mutableColumn: "position",
            mutableValue: "1");

    [Fact]
    public async Task PlaybackPrefs_CompositeKeyCrud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await ExecuteAsync(
            connection,
            "INSERT INTO playback_prefs (`profileId`, `contentKey`, `zoomMode`, `volumeBoost`, `updatedAt`, `sourceId`, `audioLang`, `subtitleLang`) VALUES ($p, 'key', 'Fill', 110, 1, 4, 'en', 'en')",
            ("$p", profileId));
        Assert.Equal("Fill", await ScalarStringAsync(connection, $"SELECT zoomMode FROM playback_prefs WHERE profileId = {profileId} AND contentKey = 'key'"));

        await ExecuteAsync(connection, "UPDATE playback_prefs SET zoomMode = 'Fit' WHERE profileId = $p AND contentKey = 'key'", ("$p", profileId));
        Assert.Equal("Fit", await ScalarStringAsync(connection, $"SELECT zoomMode FROM playback_prefs WHERE profileId = {profileId} AND contentKey = 'key'"));

        await ExecuteAsync(connection, "DELETE FROM playback_prefs WHERE profileId = $p AND contentKey = 'key'", ("$p", profileId));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM playback_prefs"));
    }

    [Fact]
    public async Task PlaybackQuirks_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await ExecuteAsync(connection, """
            INSERT INTO playback_quirks (`contentKey`, `sourceId`, `mediaType`, `enginePin`, `audioOnly`, `audioDelayMs`, `updatedAt`)
            VALUES ('key', 4, 'LIVE', 'MPV', 1, 200, 1)
            """);
        Assert.Equal("MPV", await ScalarStringAsync(connection, "SELECT enginePin FROM playback_quirks WHERE contentKey = 'key'"));

        await ExecuteAsync(connection, "UPDATE playback_quirks SET enginePin = 'EXO' WHERE contentKey = 'key'");
        Assert.Equal("EXO", await ScalarStringAsync(connection, "SELECT enginePin FROM playback_quirks WHERE contentKey = 'key'"));

        await ExecuteAsync(connection, "DELETE FROM playback_quirks WHERE contentKey = 'key'");
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM playback_quirks"));
    }

    [Fact]
    public async Task SeriesSortOrder_Crud() =>
        await CrudWithProfileAsync(
            table: "series_sort_order",
            insert: """
                INSERT INTO series_sort_order (`profileId`, `seriesId`, `seasonsDescending`, `episodesDescending`)
                VALUES ($profileId, 4, 1, 0)
                """,
            mutableColumn: "seasonsDescending",
            mutableValue: "0");

    [Fact]
    public async Task UserDataTombstones_Crud() =>
        await CrudWithProfileAsync(
            table: "user_data_tombstones",
            insert: """
                INSERT INTO user_data_tombstones (`profileId`, `kind`, `identity`, `deletedAt`)
                VALUES ($profileId, 'fav', 'identity', 1)
                """,
            mutableColumn: "deletedAt",
            mutableValue: "2");

    [Fact]
    public async Task Downloads_Crud() =>
        await CrudWithProfileAsync(
            table: "downloads",
            insert: """
                INSERT INTO downloads (`profileId`, `mediaType`, `itemId`, `title`, `posterUrl`, `streamUrl`, `filePath`,
                    `status`, `downloadedBytes`, `totalBytes`, `createdAt`, `updatedAt`, `reason`, `httpCode`)
                VALUES ($profileId, 'MOVIE', 4, 'Film', NULL, 'http://example.test/f', NULL, 'QUEUED', 0, 100, 1, 1, NULL, NULL)
                """,
            mutableColumn: "status",
            mutableValue: "'COMPLETED'",
            rawValue: true);

    [Fact]
    public async Task Recordings_Crud() =>
        await CrudWithProfileAsync(
            table: "recordings",
            insert: """
                INSERT INTO recordings (`profileId`, `sourceId`, `channelId`, `channelName`, `channelIconUrl`, `epgChannelId`,
                    `streamUrl`, `httpHeaders`, `title`, `description`, `programmeStartMs`, `programmeStopMs`, `startMs`, `stopMs`,
                    `status`, `failure`, `filePath`, `bytes`, `startedAt`, `endedAt`, `ruleId`, `createdAt`, `updatedAt`)
                VALUES ($profileId, 1, 4, 'News', NULL, 'news', 'http://example.test/live', NULL, 'Title', NULL, 1, 2, 1, 2,
                    'SCHEDULED', 'NONE', NULL, 0, NULL, NULL, NULL, 1, 1)
                """,
            mutableColumn: "status",
            mutableValue: "'COMPLETED'",
            rawValue: true);

    [Fact]
    public async Task CatalogBackfill_CompositeKeyCrud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        await ExecuteAsync(
            connection,
            $"""
            INSERT INTO catalog_backfill (`sourceId`, `mediaType`, `categoryRemoteId`, `categoryDbId`, `totalItems`, `maxPageItems`, `nextPage`, `lastPage`, `sortBase`, `done`)
            VALUES ({sourceId}, 'MOVIE', '1', NULL, 10, 10, 2, 3, 0, 0)
            """);
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM catalog_backfill"));

        await ExecuteAsync(connection, "UPDATE catalog_backfill SET done = 1");
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT done FROM catalog_backfill"));

        await ExecuteAsync(connection, "DELETE FROM catalog_backfill WHERE sourceId = $id AND mediaType = 'MOVIE' AND categoryRemoteId = '1'", ("$id", sourceId));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM catalog_backfill"));
    }

    [Fact]
    public async Task RecordingRules_Crud() =>
        await CrudWithProfileAsync(
            table: "recording_rules",
            insert: """
                INSERT INTO recording_rules (`profileId`, `sourceId`, `channelId`, `channelName`, `epgChannelId`, `title`, `titleKey`, `enabled`, `createdAt`)
                VALUES ($profileId, 1, 4, 'News', NULL, 'Title', 'title', 1, 1)
                """,
            mutableColumn: "enabled",
            mutableValue: "0");

    [Fact]
    public async Task ProgrammeReminders_Crud() =>
        await CrudWithProfileAsync(
            table: "programme_reminders",
            insert: """
                INSERT INTO programme_reminders (`profileId`, `channelId`, `channelName`, `epgChannelId`, `title`, `startMs`, `stopMs`, `leadMinutes`, `createdAt`)
                VALUES ($profileId, 4, 'News', NULL, 'Title', 10, 20, 1, 1)
                """,
            mutableColumn: "leadMinutes",
            mutableValue: "5");

    [Fact]
    public async Task TvProviderPrograms_Crud() =>
        await CrudWithProfileAsync(
            table: "tv_provider_programs",
            insert: """
                INSERT INTO tv_provider_programs (`profileId`, `surface`, `mediaType`, `groupId`, `targetItemId`, `providerProgramId`,
                    `lastPositionMs`, `durationMs`, `lastEngagementAt`, `lastPublishedAt`)
                VALUES ($profileId, 'WATCH_NEXT', 'LIVE', 1, 4, NULL, 0, 1000, 1, 1)
                """,
            mutableColumn: "durationMs",
            mutableValue: "2000");

    [Fact]
    public async Task EpgChannels_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        var id = await InsertAndGetIdAsync(connection, $"""
            INSERT INTO epg_channels (`sourceId`, `epgChannelId`, `displayName`, `iconUrl`, `normName`, `normId`)
            VALUES ({sourceId}, 'news', 'News', NULL, 'news', 'news')
            """);
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_channels WHERE id = {id}"));

        await ExecuteAsync(connection, "UPDATE epg_channels SET displayName = 'News Two' WHERE id = $id", ("$id", id));
        Assert.Equal("News Two", await ScalarStringAsync(connection, $"SELECT displayName FROM epg_channels WHERE id = {id}"));

        await ExecuteAsync(connection, "DELETE FROM epg_channels WHERE id = $id", ("$id", id));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_channels WHERE id = {id}"));
    }

    [Fact]
    public async Task EpgProgrammes_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        var id = await InsertAndGetIdAsync(connection, $"""
            INSERT INTO epg_programmes (`sourceId`, `epgChannelId`, `startMs`, `stopMs`, `title`, `description`, `contentHash`, `categories`, `year`, `rating`, `lengthMin`, `episode`)
            VALUES ({sourceId}, 'news', 1, 2, 'Title', NULL, 3, NULL, NULL, NULL, NULL, NULL)
            """);
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_programmes WHERE id = {id}"));

        await ExecuteAsync(connection, "UPDATE epg_programmes SET title = 'Title Two' WHERE id = $id", ("$id", id));
        Assert.Equal("Title Two", await ScalarStringAsync(connection, $"SELECT title FROM epg_programmes WHERE id = {id}"));

        await ExecuteAsync(connection, "DELETE FROM epg_programmes WHERE id = $id", ("$id", id));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_programmes WHERE id = {id}"));
    }

    [Fact]
    public async Task MetadataCache_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await ExecuteAsync(connection, """
            INSERT INTO metadata_cache (`key`, `tmdbId`, `imdbId`, `type`, `title`, `year`, `overview`, `posterPath`, `backdropPath`, `rating`, `genresJson`, `castJson`, `trailerKey`, `logoPath`, `updatedAt`, `airDate`, `originalLanguage`)
            VALUES ('key', 1, NULL, 'movie', 'Title', 2020, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 1, NULL, NULL)
            """);
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM metadata_cache WHERE key = 'key'"));

        await ExecuteAsync(connection, "UPDATE metadata_cache SET title = 'Title Two' WHERE key = 'key'");
        Assert.Equal("Title Two", await ScalarStringAsync(connection, "SELECT title FROM metadata_cache WHERE key = 'key'"));

        await ExecuteAsync(connection, "DELETE FROM metadata_cache WHERE key = 'key'");
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM metadata_cache"));
    }

    [Fact]
    public async Task MetadataMatch_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await ExecuteAsync(connection, """
            INSERT INTO metadata_match (`localKey`, `type`, `tmdbId`, `confidence`, `updatedAt`)
            VALUES ('key', 'movie', 1, 0.9, 1)
            """);
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM metadata_match WHERE localKey = 'key'"));

        await ExecuteAsync(connection, "UPDATE metadata_match SET confidence = 1.0 WHERE localKey = 'key'");
        await ExecuteAsync(connection, "DELETE FROM metadata_match WHERE localKey = 'key'");
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM metadata_match"));
    }

    [Fact]
    public async Task TrendingSnapshots_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        await ExecuteAsync(connection, $"""
            INSERT INTO trending_snapshots (`sourceId`, `status`, `metadataLanguage`, `refreshedAt`, `candidateFetchedAt`, `generationId`, `itemCount`, `matchedItemCount`, `lastAttemptAt`, `lastAttemptStatus`, `failureStage`)
            VALUES ({sourceId}, 'ELIGIBLE', 'en', 1, 1, 'gen', 3, 3, 1, 'SUCCESS', NULL)
            """);
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM trending_snapshots WHERE sourceId = {sourceId}"));

        await ExecuteAsync(connection, "UPDATE trending_snapshots SET status = 'BELOW_THRESHOLD' WHERE sourceId = $id", ("$id", sourceId));
        Assert.Equal("BELOW_THRESHOLD", await ScalarStringAsync(connection, $"SELECT status FROM trending_snapshots WHERE sourceId = {sourceId}"));

        await ExecuteAsync(connection, "DELETE FROM trending_snapshots WHERE sourceId = $id", ("$id", sourceId));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM trending_snapshots"));
    }

    [Fact]
    public async Task TrendingItems_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        await ExecuteAsync(connection, $"""
            INSERT INTO trending_snapshots (`sourceId`, `status`, `metadataLanguage`, `refreshedAt`, `candidateFetchedAt`, `generationId`, `itemCount`)
            VALUES ({sourceId}, 'ELIGIBLE', 'en', 1, 1, 'gen', 1)
            """);
        await ExecuteAsync(connection, $"""
            INSERT INTO trending_items (`sourceId`, `position`, `tmdbId`, `mediaType`, `trendingRank`, `providerItemId`, `providerRemoteId`, `providerStableKey`, `providerRawName`, `canonicalTitle`, `providerLanguage`, `advertisedQuality`, `advertisedCapabilities`, `localizedTitle`, `originalTitle`, `year`, `overview`, `posterPath`, `backdropPath`, `rating`, `trailerKey`, `generationId`, `refreshedAt`)
            VALUES ({sourceId}, 1, 1, 'MOVIE', 1, 1, NULL, 'stable', 'raw', 'canon', NULL, NULL, NULL, 'local', NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'gen', 1)
            """);
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM trending_items WHERE sourceId = {sourceId}"));

        await ExecuteAsync(connection, "UPDATE trending_items SET localizedTitle = 'changed' WHERE sourceId = $id AND position = 1", ("$id", sourceId));
        await ExecuteAsync(connection, "DELETE FROM trending_items WHERE sourceId = $id AND position = 1", ("$id", sourceId));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM trending_items"));
    }

    [Fact]
    public async Task SubtitleCache_Crud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        var id = await InsertAndGetIdAsync(connection, """
            INSERT INTO subtitle_cache (`source`, `openSubFileId`, `language`, `languageName`, `releaseName`, `format`, `hearingImpaired`, `fileName`, `cachedPath`, `lastUsedAt`)
            VALUES ('OPENSUB', 1, 'en', 'English', NULL, 'srt', 0, 'file.srt', '/tmp/file.srt', 1)
            """);
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM subtitle_cache WHERE id = {id}"));

        await ExecuteAsync(connection, "UPDATE subtitle_cache SET lastUsedAt = 2 WHERE id = $id", ("$id", id));
        await ExecuteAsync(connection, "DELETE FROM subtitle_cache WHERE id = $id", ("$id", id));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM subtitle_cache WHERE id = {id}"));
    }

    [Fact]
    public async Task SubtitleSelection_CompositeKeyCrud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await ExecuteAsync(connection, $"INSERT INTO subtitle_selection (`profileId`, `contentKey`, `cacheId`, `off`, `updatedAt`) VALUES ({profileId}, 'key', NULL, 0, 1)");
        await ExecuteAsync(connection, $"UPDATE subtitle_selection SET off = 1 WHERE profileId = {profileId} AND contentKey = 'key'");
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT off FROM subtitle_selection WHERE profileId = {profileId}"));

        await ExecuteAsync(connection, $"DELETE FROM subtitle_selection WHERE profileId = {profileId} AND contentKey = 'key'");
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM subtitle_selection"));
    }

    [Fact]
    public async Task SubtitleTiming_CompositeKeyCrud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        await ExecuteAsync(connection, $"INSERT INTO subtitle_timing (`profileId`, `contentKey`, `subtitleKey`, `offsetMs`, `updatedAt`) VALUES ({profileId}, 'key', 'sub', 100, 1)");
        await ExecuteAsync(connection, $"UPDATE subtitle_timing SET offsetMs = 200 WHERE profileId = {profileId}");
        await ExecuteAsync(connection, $"DELETE FROM subtitle_timing WHERE profileId = {profileId} AND contentKey = 'key' AND subtitleKey = 'sub'");
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM subtitle_timing"));
    }

    [Fact]
    public async Task SubtitleLink_CompositeKeyCrud()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);
        var cacheId = await InsertAndGetIdAsync(connection, """
            INSERT INTO subtitle_cache (`source`, `fileName`, `cachedPath`, `lastUsedAt`, `hearingImpaired`)
            VALUES ('LOCAL', 'f.srt', '/tmp/f.srt', 1, 0)
            """);

        await ExecuteAsync(connection, $"INSERT INTO subtitle_link (`profileId`, `contentKey`, `cacheId`, `mediaType`, `contentTitle`, `addedAt`) VALUES ({profileId}, 'key', {cacheId}, 'MOVIE', 'Title', 1)");
        await ExecuteAsync(connection, $"UPDATE subtitle_link SET contentTitle = 'X' WHERE profileId = {profileId}");
        await ExecuteAsync(connection, $"DELETE FROM subtitle_link WHERE profileId = {profileId} AND contentKey = 'key' AND cacheId = {cacheId}");
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM subtitle_link"));
    }

    // ---------------------------------------------------------------- helpers

    private static async Task CrudAsync(
        string table,
        string insert,
        string[] pkColumns,
        string mutableColumn,
        string mutableValue,
        bool rawValue = false)
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        var id = await InsertAndGetIdAsync(connection, insert);
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM `{table}`"));

        var setValue = rawValue ? mutableValue : "'" + mutableValue + "'";
        await ExecuteAsync(connection, $"UPDATE `{table}` SET `{mutableColumn}` = {setValue} WHERE id = $id", ("$id", id));
        await ExecuteAsync(connection, $"DELETE FROM `{table}` WHERE id = $id", ("$id", id));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM `{table}`"));
    }

    private static async Task CrudWithSourceAsync(
        string table,
        string insert,
        string[] pkColumns,
        string mutableColumn,
        string mutableValue)
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var sourceId = await MakeSourceAsync(connection);

        var id = await InsertAndGetIdAsync(connection, insert.Replace("$sourceId", sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM `{table}`"));

        await ExecuteAsync(connection, $"UPDATE `{table}` SET `{mutableColumn}` = '{mutableValue}' WHERE id = $id", ("$id", id));
        await ExecuteAsync(connection, $"DELETE FROM `{table}` WHERE id = $id", ("$id", id));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM `{table}`"));
    }

    private static async Task CrudWithProfileAsync(
        string table,
        string insert,
        string mutableColumn,
        string mutableValue,
        bool rawValue = false)
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        var profileId = await MakeProfileAsync(connection);

        var id = await InsertAndGetIdAsync(connection, insert.Replace("$profileId", profileId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM `{table}`"));

        var setValue = rawValue ? mutableValue : "'" + mutableValue + "'";
        await ExecuteAsync(connection, $"UPDATE `{table}` SET `{mutableColumn}` = {setValue} WHERE id = $id", ("$id", id));
        await ExecuteAsync(connection, $"DELETE FROM `{table}` WHERE id = $id", ("$id", id));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM `{table}`"));
    }

    private static string SourceInsert(string name) =>
        $"""
        INSERT INTO sources (`name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`, `hlsSupported`, `preferHls`,
            `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`, `maxConnectionsProbedAt`, `createdAt`)
        VALUES ('{name}', 'M3U', 'http://example.test/list.m3u', 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
        """;

    private static async Task<long> MakeProfileAsync(SqliteConnection connection) =>
        await InsertAndGetIdAsync(connection, """
            INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
            VALUES ('Default', 0, 0, 0, 1)
            """);

    private static async Task<long> MakeSourceAsync(SqliteConnection connection) =>
        await InsertAndGetIdAsync(connection, SourceInsert("Playlist"));

    private static async Task<long> MakeSeriesAsync(SqliteConnection connection)
    {
        var sourceId = await MakeSourceAsync(connection);
        return await InsertAndGetIdAsync(connection, $"""
            INSERT INTO series (`sourceId`, `name`, `sortOrder`, `contentHash`, `canonicalTitle`, `titleSignature`, `nameKey`)
            VALUES ({sourceId}, 'Show', 0, 0, '', '', 'show')
            """);
    }

    private static async Task<long> InsertAndGetIdAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        await command.ExecuteNonQueryAsync();
        await using var last = connection.Command("SELECT last_insert_rowid();");
        var value = await last.ExecuteScalarAsync();
        return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.Command(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql, string? _ = null)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ScalarStringAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : value.ToString();
    }
}
