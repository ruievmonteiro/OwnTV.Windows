using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Row mappers for <c>SELECT *</c> queries. Ordinals follow the column order exported by Room v57;
/// a query that projects a subset must map explicitly instead of calling these.
/// </summary>
internal static class MobileMappers
{
    public static ProfileEntity MapProfile(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        Name = r.GetString(1),
        AvatarColor = r.GetInt32(2),
        AvatarId = r.GetInt32(3),
        AvatarPath = r.GetNullableString(4),
        IsKids = r.GetBoolean(5),
        PinHash = r.GetNullableString(6),
        CreatedAt = r.GetInt64(7),
    };

    public static SourceEntity MapSource(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        Name = r.GetString(1),
        Type = MobileConverters.SourceTypeFromDb(r.GetString(2)),
        Url = r.GetString(3),
        Username = r.GetNullableString(4),
        Password = r.GetNullableString(5),
        Mac = r.GetNullableString(6),
        StalkerSerialNumber = r.GetNullableString(7),
        StalkerDeviceId = r.GetNullableString(8),
        StalkerDeviceId2 = r.GetNullableString(9),
        StalkerSignature = r.GetNullableString(10),
        UserAgent = r.GetNullableString(11),
        EpgUrl = r.GetNullableString(12),
        SyncLive = r.GetBoolean(13),
        SyncMovies = r.GetBoolean(14),
        SyncSeries = r.GetBoolean(15),
        ImportPortalEpg = r.GetBoolean(16),
        HlsSupported = MobileConverters.HlsSupportFromDb(r.GetInt32(17)),
        PreferHls = r.GetBoolean(18),
        LivePrerollSecs = r.GetInt32(19),
        LiveEnginePreference = r.GetNullableString(20),
        LiveLatencyMode = r.GetNullableString(21),
        LiveLatencyCustomSecs = r.GetInt32(22),
        MaxConnections = r.GetInt32(23),
        MaxConnectionsProbedAt = r.GetInt64(24),
        CreatedAt = r.GetInt64(25),
        LastSyncAt = r.GetNullableInt64(26),
        CatchupTimezone = r.GetNullableString(27),
        CatchupOffsetMin = r.GetNullableInt32(28),
        VodEnginePreference = r.GetNullableString(29),
        LiveTuneTimeoutSecs = r.GetNullableInt32(30),
        HttpReferer = r.GetNullableString(31),
        ServerTimeZone = r.GetNullableString(32),
        CleanChannelNames = r.GetBoolean(33),
        ChannelNameStrip = r.GetNullableString(34),
        IgnoreConnectionLimit = r.GetBoolean(35),
        CatchupPreferHls = r.GetBoolean(36),
    };

    public static ProfileSourceEntity MapProfileSource(SqliteDataReader r) => new()
    {
        ProfileId = r.GetInt64(0),
        SourceId = r.GetInt64(1),
    };

    public static CategoryEntity MapCategory(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        SourceId = r.GetInt64(1),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(2)),
        Name = r.GetString(3),
        RemoteId = r.GetNullableString(4),
        SortOrder = r.GetInt32(5),
    };

    public static ChannelEntity MapChannel(SqliteDataReader r)
    {
        var entity = new ChannelEntity
        {
            Id = r.GetInt64(0),
            SourceId = r.GetInt64(1),
            CategoryId = r.GetNullableInt64(2),
            Name = r.GetString(3),
            LogoUrl = r.GetNullableString(4),
            StreamUrl = r.GetString(5),
            EpgChannelId = r.GetNullableString(6),
            Number = r.GetNullableInt32(7),
            RemoteId = r.GetNullableString(8),
            SortOrder = r.GetInt32(9),
            Catchup = r.GetBoolean(10),
            CatchupDays = r.GetInt32(11),
            CatchupSource = r.GetNullableString(12),
            CatchupType = r.GetNullableString(13),
            HttpHeaders = r.GetNullableString(14),
            DrmConfig = r.GetNullableString(15),
            ManifestType = r.GetNullableString(16),
            DirectSource = r.GetNullableString(17),
            ContentHash = r.GetInt32(18),
            CatchupCorrectionMin = r.GetInt32(19),
            ProviderName = r.GetNullableString(20),
            NameKey = r.GetString(21),
        };
        return entity;
    }

    public static MovieEntity MapMovie(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        SourceId = r.GetInt64(1),
        CategoryId = r.GetNullableInt64(2),
        Name = r.GetString(3),
        PosterUrl = r.GetNullableString(4),
        BackdropUrl = r.GetNullableString(5),
        Year = r.GetNullableInt32(6),
        Rating = r.GetNullableDouble(7),
        DurationSecs = r.GetNullableInt32(8),
        Plot = r.GetNullableString(9),
        StreamUrl = r.GetString(10),
        ContainerExt = r.GetNullableString(11),
        RemoteId = r.GetNullableString(12),
        AddedAt = r.GetNullableInt64(13),
        SortOrder = r.GetInt32(14),
        HttpHeaders = r.GetNullableString(15),
        DrmConfig = r.GetNullableString(16),
        ManifestType = r.GetNullableString(17),
        ContentHash = r.GetInt32(18),
        CanonicalTitle = r.GetString(19),
        TitleSignature = r.GetString(20),
        ParsedYear = r.GetNullableInt32(21),
        ProviderLanguage = r.GetNullableString(22),
        QualityRank = r.GetInt32(23),
        AdvertisedCapabilities = r.GetNullableString(24),
        NameKey = r.GetString(25),
    };

    public static SeriesEntity MapSeries(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        SourceId = r.GetInt64(1),
        CategoryId = r.GetNullableInt64(2),
        Name = r.GetString(3),
        PosterUrl = r.GetNullableString(4),
        BackdropUrl = r.GetNullableString(5),
        Year = r.GetNullableInt32(6),
        Rating = r.GetNullableDouble(7),
        Plot = r.GetNullableString(8),
        RemoteId = r.GetNullableString(9),
        SortOrder = r.GetInt32(10),
        ContentHash = r.GetInt32(11),
        AddedAt = r.GetNullableInt64(12),
        EpisodesSyncedAt = r.GetInt64(13),
        CanonicalTitle = r.GetString(14),
        TitleSignature = r.GetString(15),
        ParsedYear = r.GetNullableInt32(16),
        ProviderLanguage = r.GetNullableString(17),
        QualityRank = r.GetInt32(18),
        AdvertisedCapabilities = r.GetNullableString(19),
        NameKey = r.GetString(20),
    };

    public static SeasonEntity MapSeason(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        SeriesId = r.GetInt64(1),
        SeasonNumber = r.GetInt32(2),
        Name = r.GetNullableString(3),
        RemoteId = r.GetNullableString(4),
    };

    public static EpisodeEntity MapEpisode(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        SeriesId = r.GetInt64(1),
        SeasonId = r.GetNullableInt64(2),
        SeasonNumber = r.GetInt32(3),
        EpisodeNumber = r.GetInt32(4),
        Name = r.GetString(5),
        Plot = r.GetNullableString(6),
        StreamUrl = r.GetString(7),
        DurationSecs = r.GetNullableInt32(8),
        ContainerExt = r.GetNullableString(9),
        RemoteId = r.GetNullableString(10),
        HttpHeaders = r.GetNullableString(11),
        DrmConfig = r.GetNullableString(12),
        ManifestType = r.GetNullableString(13),
        AirDateMs = r.GetNullableInt64(14),
        ImageUrl = r.GetNullableString(15),
    };

    public static FavoriteEntity MapFavorite(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(2)),
        ItemId = r.GetInt64(3),
        AddedAt = r.GetInt64(4),
    };

    public static WatchHistoryEntity MapWatchHistory(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(2)),
        ItemId = r.GetInt64(3),
        WatchedAt = r.GetInt64(4),
    };

    public static PlaybackProgressEntity MapPlaybackProgress(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(2)),
        ItemId = r.GetInt64(3),
        PositionMs = r.GetInt64(4),
        DurationMs = r.GetInt64(5),
        UpdatedAt = r.GetInt64(6),
    };

    public static ContentOrderEntity MapContentOrder(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(2)),
        ContextKey = r.GetString(3),
        ItemId = r.GetInt64(4),
        Position = r.GetInt32(5),
    };

    public static CustomCategoryMemberEntity MapCustomCategoryMember(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(2)),
        ContextKey = r.GetString(3),
        ItemId = r.GetInt64(4),
        Position = r.GetInt32(5),
    };

    public static PlaybackPrefsEntity MapPlaybackPrefs(SqliteDataReader r) => new()
    {
        ProfileId = r.GetInt64(0),
        ContentKey = r.GetString(1),
        ZoomMode = r.GetNullableString(2),
        VolumeBoost = r.GetNullableInt32(3),
        UpdatedAt = r.GetInt64(4),
        SourceId = r.GetInt64(5),
        AudioLang = r.GetNullableString(6),
        SubtitleLang = r.GetNullableString(7),
    };

    public static PlaybackQuirkEntity MapPlaybackQuirk(SqliteDataReader r) => new()
    {
        ContentKey = r.GetString(0),
        SourceId = r.GetInt64(1),
        MediaType = r.GetString(2),
        EnginePin = r.GetNullableString(3),
        AudioOnly = r.GetNullableBoolean(4),
        AudioDelayMs = r.GetNullableInt32(5),
        UpdatedAt = r.GetInt64(6),
    };

    public static SeriesSortOrderEntity MapSeriesSortOrder(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        SeriesId = r.GetInt64(2),
        SeasonsDescending = r.GetBoolean(3),
        EpisodesDescending = r.GetBoolean(4),
    };

    public static UserDataTombstoneEntity MapTombstone(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        Kind = r.GetString(2),
        Identity = r.GetString(3),
        DeletedAt = r.GetInt64(4),
    };

    public static DownloadEntity MapDownload(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(2)),
        ItemId = r.GetInt64(3),
        Title = r.GetString(4),
        PosterUrl = r.GetNullableString(5),
        StreamUrl = r.GetString(6),
        FilePath = r.GetNullableString(7),
        Status = MobileConverters.DownloadStatusFromDb(r.GetString(8)),
        DownloadedBytes = r.GetInt64(9),
        TotalBytes = r.GetInt64(10),
        CreatedAt = r.GetInt64(11),
        UpdatedAt = r.GetInt64(12),
        Reason = MobileConverters.DownloadReasonFromDb(r.GetNullableString(13)),
        HttpCode = r.GetNullableInt32(14),
    };

    public static RecordingEntity MapRecording(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        SourceId = r.GetInt64(2),
        ChannelId = r.GetInt64(3),
        ChannelName = r.GetString(4),
        ChannelIconUrl = r.GetNullableString(5),
        EpgChannelId = r.GetNullableString(6),
        StreamUrl = r.GetString(7),
        HttpHeaders = r.GetNullableString(8),
        Title = r.GetString(9),
        Description = r.GetNullableString(10),
        ProgrammeStartMs = r.GetInt64(11),
        ProgrammeStopMs = r.GetInt64(12),
        StartMs = r.GetInt64(13),
        StopMs = r.GetInt64(14),
        Status = MobileConverters.RecordingStatusFromDb(r.GetString(15)),
        Failure = MobileConverters.RecordingFailureFromDb(r.GetString(16)),
        FilePath = r.GetNullableString(17),
        Bytes = r.GetInt64(18),
        StartedAt = r.GetNullableInt64(19),
        EndedAt = r.GetNullableInt64(20),
        RuleId = r.GetNullableInt64(21),
        CreatedAt = r.GetInt64(22),
        UpdatedAt = r.GetInt64(23),
    };

    public static CatalogBackfillEntity MapCatalogBackfill(SqliteDataReader r) => new()
    {
        SourceId = r.GetInt64(0),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(1)),
        CategoryRemoteId = r.GetString(2),
        CategoryDbId = r.GetNullableInt64(3),
        TotalItems = r.GetInt32(4),
        MaxPageItems = r.GetInt32(5),
        NextPage = r.GetInt32(6),
        LastPage = r.GetInt32(7),
        SortBase = r.GetInt32(8),
        Done = r.GetBoolean(9),
    };

    public static RecordingRuleEntity MapRecordingRule(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        SourceId = r.GetInt64(2),
        ChannelId = r.GetInt64(3),
        ChannelName = r.GetString(4),
        EpgChannelId = r.GetNullableString(5),
        Title = r.GetString(6),
        TitleKey = r.GetString(7),
        Enabled = r.GetBoolean(8),
        CreatedAt = r.GetInt64(9),
    };

    public static ReminderEntity MapReminder(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        ChannelId = r.GetInt64(2),
        ChannelName = r.GetString(3),
        EpgChannelId = r.GetNullableString(4),
        Title = r.GetString(5),
        StartMs = r.GetInt64(6),
        StopMs = r.GetInt64(7),
        LeadMinutes = r.GetInt32(8),
        CreatedAt = r.GetInt64(9),
    };

    public static TvProviderProgramEntity MapTvProviderProgram(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ProfileId = r.GetInt64(1),
        Surface = MobileConverters.TvProviderSurfaceFromDb(r.GetString(2)),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(3)),
        GroupId = r.GetInt64(4),
        TargetItemId = r.GetInt64(5),
        ProviderProgramId = r.GetNullableInt64(6),
        LastPositionMs = r.GetInt64(7),
        DurationMs = r.GetInt64(8),
        LastEngagementAt = r.GetInt64(9),
        LastPublishedAt = r.GetInt64(10),
    };

    public static EpgChannelEntity MapEpgChannel(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        SourceId = r.GetInt64(1),
        EpgChannelId = r.GetString(2),
        DisplayName = r.GetNullableString(3),
        IconUrl = r.GetNullableString(4),
        NormName = r.GetNullableString(5),
        NormId = r.GetNullableString(6),
    };

    public static EpgProgrammeEntity MapEpgProgramme(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        SourceId = r.GetInt64(1),
        EpgChannelId = r.GetString(2),
        StartMs = r.GetInt64(3),
        StopMs = r.GetInt64(4),
        Title = r.GetString(5),
        Description = r.GetNullableString(6),
        ContentHash = r.GetInt32(7),
        Categories = r.GetNullableString(8),
        Year = r.GetNullableInt32(9),
        Rating = r.GetNullableString(10),
        LengthMin = r.GetNullableInt32(11),
        Episode = r.GetNullableString(12),
    };

    public static MetadataCacheEntity MapMetadataCache(SqliteDataReader r) => new()
    {
        Key = r.GetString(0),
        TmdbId = r.GetInt32(1),
        ImdbId = r.GetNullableString(2),
        Type = r.GetString(3),
        Title = r.GetString(4),
        Year = r.GetNullableInt32(5),
        Overview = r.GetNullableString(6),
        PosterPath = r.GetNullableString(7),
        BackdropPath = r.GetNullableString(8),
        Rating = r.GetNullableDouble(9),
        GenresJson = r.GetNullableString(10),
        CastJson = r.GetNullableString(11),
        TrailerKey = r.GetNullableString(12),
        LogoPath = r.GetNullableString(13),
        UpdatedAt = r.GetInt64(14),
        AirDate = r.GetNullableString(15),
        OriginalLanguage = r.GetNullableString(16),
    };

    public static MetadataMatchEntity MapMetadataMatch(SqliteDataReader r) => new()
    {
        LocalKey = r.GetString(0),
        Type = r.GetString(1),
        TmdbId = r.GetNullableInt32(2),
        Confidence = r.GetDouble(3),
        UpdatedAt = r.GetInt64(4),
    };

    public static TrendingSnapshotEntity MapTrendingSnapshot(SqliteDataReader r) => new()
    {
        SourceId = r.GetInt64(0),
        Status = MobileConverters.TrendingSnapshotStatusFromDb(r.GetString(1)),
        MetadataLanguage = r.GetString(2),
        RefreshedAt = r.GetInt64(3),
        CandidateFetchedAt = r.GetInt64(4),
        GenerationId = r.GetString(5),
        ItemCount = r.GetInt32(6),
        MatchedItemCount = r.GetInt32(7),
        LastAttemptAt = r.GetInt64(8),
        LastAttemptStatus = MobileConverters.TrendingAttemptStatusFromDb(r.GetString(9)),
        FailureStage = r.GetNullableString(10),
    };

    public static TrendingItemEntity MapTrendingItem(SqliteDataReader r) => new()
    {
        SourceId = r.GetInt64(0),
        Position = r.GetInt32(1),
        TmdbId = r.GetInt32(2),
        MediaType = MobileConverters.MediaTypeFromDb(r.GetString(3)),
        TrendingRank = r.GetInt32(4),
        ProviderItemId = r.GetInt64(5),
        ProviderRemoteId = r.GetNullableString(6),
        ProviderStableKey = r.GetString(7),
        ProviderRawName = r.GetString(8),
        CanonicalTitle = r.GetString(9),
        ProviderLanguage = r.GetNullableString(10),
        AdvertisedQuality = r.GetNullableString(11),
        AdvertisedCapabilities = r.GetNullableString(12),
        LocalizedTitle = r.GetString(13),
        OriginalTitle = r.GetNullableString(14),
        Year = r.GetNullableInt32(15),
        Overview = r.GetNullableString(16),
        PosterPath = r.GetNullableString(17),
        BackdropPath = r.GetNullableString(18),
        Rating = r.GetNullableDouble(19),
        TrailerKey = r.GetNullableString(20),
        GenerationId = r.GetString(21),
        RefreshedAt = r.GetInt64(22),
    };

    public static SubtitleCacheEntity MapSubtitleCache(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        Source = r.GetString(1),
        OpenSubFileId = r.GetNullableInt64(2),
        Language = r.GetNullableString(3),
        LanguageName = r.GetNullableString(4),
        ReleaseName = r.GetNullableString(5),
        Format = r.GetNullableString(6),
        HearingImpaired = r.GetBoolean(7),
        FileName = r.GetString(8),
        CachedPath = r.GetString(9),
        LastUsedAt = r.GetInt64(10),
    };

    public static SubtitleSelectionEntity MapSubtitleSelection(SqliteDataReader r) => new()
    {
        ProfileId = r.GetInt64(0),
        ContentKey = r.GetString(1),
        CacheId = r.GetNullableInt64(2),
        Off = r.GetBoolean(3),
        UpdatedAt = r.GetInt64(4),
    };

    public static SubtitleTimingEntity MapSubtitleTiming(SqliteDataReader r) => new()
    {
        ProfileId = r.GetInt64(0),
        ContentKey = r.GetString(1),
        SubtitleKey = r.GetString(2),
        OffsetMs = r.GetInt32(3),
        UpdatedAt = r.GetInt64(4),
    };

    public static SubtitleLinkEntity MapSubtitleLink(SqliteDataReader r) => new()
    {
        ProfileId = r.GetInt64(0),
        ContentKey = r.GetString(1),
        CacheId = r.GetInt64(2),
        MediaType = r.GetString(3),
        ContentTitle = r.GetString(4),
        AddedAt = r.GetInt64(5),
    };
}
