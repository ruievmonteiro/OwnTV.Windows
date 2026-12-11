namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Versioned migrations for the Mobile-parity database, applied after the Room v57 baseline.
/// Version 1 is the complete Room v57 schema created by <see cref="MobileDatabase.MigrateAsync" />;
/// only Windows-owned additions or forward Room-reference updates belong here. Room tables, columns
/// and FTS triggers are never altered; Wave-2 Catalog adds explicitly scoped Windows extensions.
/// </summary>
public static class MobileMigrations
{
    public static IReadOnlyList<MobileMigration> All { get; } =
    [
        new MobileMigration(
            Version: 2,
            Description: "Catalog Windows-only extensions for fields with no Room v57 equivalent",
            Statements:
            [
                """
                CREATE TABLE IF NOT EXISTS `windows_source_extensions` (
                    `sourceId` INTEGER NOT NULL PRIMARY KEY,
                    `importOrigin` TEXT,
                    `updatedAtMs` INTEGER NOT NULL DEFAULT 0,
                    `originalKind` TEXT,
                    `urlWasNull` INTEGER NOT NULL DEFAULT 0,
                    `catchupDays` INTEGER NOT NULL DEFAULT 0,
                    `originalGiveUpMs` INTEGER,
                    FOREIGN KEY(`sourceId`) REFERENCES `sources`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_source_epg_extensions` (
                    `sourceId` INTEGER NOT NULL PRIMARY KEY,
                    `epgEnabled` INTEGER NOT NULL DEFAULT 1,
                    `epgRefreshHours` INTEGER NOT NULL DEFAULT 6,
                    `epgUseLogos` INTEGER NOT NULL DEFAULT 1,
                    `epgLastSyncMs` INTEGER,
                    `epgStatus` INTEGER NOT NULL DEFAULT 0,
                    `epgChannels` INTEGER NOT NULL DEFAULT 0,
                    `epgProgrammes` INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY(`sourceId`) REFERENCES `sources`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_channel_extensions` (
                    `channelId` INTEGER NOT NULL PRIMARY KEY,
                    `nameSearch` TEXT NOT NULL DEFAULT '',
                    `sortKey` TEXT NOT NULL DEFAULT '',
                    `isRadio` INTEGER NOT NULL DEFAULT 0,
                    `versionMs` INTEGER NOT NULL DEFAULT 0,
                    `versionDevice` TEXT NOT NULL DEFAULT '',
                    `deleted` INTEGER NOT NULL DEFAULT 0,
                    `drmScheme` TEXT,
                    FOREIGN KEY(`channelId`) REFERENCES `channels`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_movie_extensions` (
                    `movieId` INTEGER NOT NULL PRIMARY KEY,
                    `nameSearch` TEXT NOT NULL DEFAULT '',
                    `sortKey` TEXT NOT NULL DEFAULT '',
                    `providerName` TEXT,
                    `genresJson` TEXT,
                    FOREIGN KEY(`movieId`) REFERENCES `movies`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_series_extensions` (
                    `seriesId` INTEGER NOT NULL PRIMARY KEY,
                    `nameSearch` TEXT NOT NULL DEFAULT '',
                    `sortKey` TEXT NOT NULL DEFAULT '',
                    `providerName` TEXT,
                    `streamUrl` TEXT,
                    FOREIGN KEY(`seriesId`) REFERENCES `series`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_episode_extensions` (
                    `episodeId` INTEGER NOT NULL PRIMARY KEY,
                    `nameSearch` TEXT NOT NULL DEFAULT '',
                    `sortKey` TEXT NOT NULL DEFAULT '',
                    `airDateOriginal` TEXT,
                    FOREIGN KEY(`episodeId`) REFERENCES `episodes`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
            ]),
    ];
}
