namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Versioned migrations for the Mobile-parity database, applied after the Room v57 baseline.
/// Version 1 is the complete Room v57 schema created by <see cref="MobileDatabase.MigrateAsync" />;
/// only Windows-owned additions or forward Room-reference updates belong here. Room tables, columns
/// and FTS triggers are never altered; Wave-2 Catalog adds explicitly scoped Windows extensions.
/// Version 8 is the Room v58 reference update from Core 1.0.73 (additive table only).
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
        new MobileMigration(
            Version: 3,
            Description: "Wave-2/3 coordination: Windows-only VOD library state with no Room v57 equivalent (hidden, locked categories, string-keyed progress/metadata) + denormalized live watch history. Favorites/history use Room tables.",
            Statements:
            [
                """
                CREATE TABLE IF NOT EXISTS `windows_vod_hidden` (
                    `profileId` INTEGER NOT NULL,
                    `itemKey` TEXT NOT NULL,
                    PRIMARY KEY(`profileId`, `itemKey`),
                    FOREIGN KEY(`profileId`) REFERENCES `profiles`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_vod_locked_categories` (
                    `categoryName` TEXT NOT NULL PRIMARY KEY,
                    `locked` INTEGER NOT NULL DEFAULT 1
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_vod_progress` (
                    `profileId` INTEGER NOT NULL,
                    `itemKey` TEXT NOT NULL,
                    `positionMs` INTEGER NOT NULL,
                    `durationMs` INTEGER NOT NULL,
                    `updatedAtMs` INTEGER NOT NULL,
                    PRIMARY KEY(`profileId`, `itemKey`),
                    FOREIGN KEY(`profileId`) REFERENCES `profiles`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_vod_metadata` (
                    `itemKey` TEXT NOT NULL PRIMARY KEY,
                    `tmdbId` TEXT,
                    `titleArtUrl` TEXT,
                    `backdropUrl` TEXT,
                    `overview` TEXT,
                    `genresJson` TEXT,
                    `castJson` TEXT,
                    `trailerKey` TEXT,
                    `rating` REAL,
                    `year` INTEGER,
                    `fetchedAtMs` INTEGER NOT NULL DEFAULT 0
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_watch_history` (
                    `channelKey` TEXT NOT NULL PRIMARY KEY,
                    `name` TEXT NOT NULL,
                    `category` TEXT,
                    `logoUrl` TEXT,
                    `watchedAtMs` INTEGER NOT NULL
                )
                """,
            ]),
        new MobileMigration(
            Version: 4,
            Description: "Wave 3: Windows-only fields with no Room column for downloads (item key, provider, speed/ETA/connections, free-text error, nullable total) and trending (next refresh, item logos).",
            Statements:
            [
                """
                CREATE TABLE IF NOT EXISTS `windows_download_extensions` (
                    `downloadId` INTEGER NOT NULL PRIMARY KEY,
                    `itemKey` TEXT NOT NULL,
                    `provider` TEXT,
                    `speedBps` INTEGER NOT NULL DEFAULT 0,
                    `etaSeconds` INTEGER,
                    `connections` INTEGER NOT NULL DEFAULT 0,
                    `errorText` TEXT,
                    `bytesTotal` INTEGER,
                    FOREIGN KEY(`downloadId`) REFERENCES `downloads`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_trending_extensions` (
                    `sourceId` INTEGER NOT NULL PRIMARY KEY,
                    `nextRefreshAtMs` INTEGER NOT NULL DEFAULT 0,
                    `logoJson` TEXT,
                    FOREIGN KEY(`sourceId`) REFERENCES `sources`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
            ]),
        new MobileMigration(
            Version: 5,
            Description: "Wave 4: Windows-only EPG feed registry (negative ids, linked source, sync state) and per-programme catch-up URLs with no Room v57 column.",
            Statements:
            [
                """
                CREATE TABLE IF NOT EXISTS `windows_epg_feeds` (
                    `id` INTEGER NOT NULL PRIMARY KEY,
                    `name` TEXT NOT NULL,
                    `url` TEXT NOT NULL,
                    `userAgent` TEXT,
                    `sourceId` INTEGER,
                    `sortOrder` INTEGER NOT NULL DEFAULT 0,
                    `lastSyncMs` INTEGER,
                    `lastError` TEXT
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_programme_extensions` (
                    `programmeId` INTEGER NOT NULL PRIMARY KEY,
                    `catchupUrl` TEXT,
                    FOREIGN KEY(`programmeId`) REFERENCES `epg_programmes`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
            ]),
        new MobileMigration(
            Version: 6,
            Description: "Wave 5: Windows-only recording state with no Room column (exact channel key, free-text error/state/lead for recordings, reminder logos, one-shot reminder fire log).",
            Statements:
            [
                """
                CREATE TABLE IF NOT EXISTS `windows_recording_extensions` (
                    `recordingId` INTEGER NOT NULL PRIMARY KEY,
                    `channelKey` TEXT NOT NULL DEFAULT '',
                    `errorText` TEXT,
                    `state` INTEGER,
                    `leadMinutes` INTEGER,
                    FOREIGN KEY(`recordingId`) REFERENCES `recordings`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_reminder_extensions` (
                    `reminderId` INTEGER NOT NULL PRIMARY KEY,
                    `logoUrl` TEXT,
                    FOREIGN KEY(`reminderId`) REFERENCES `programme_reminders`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_reminder_fired` (
                    `scheduleId` INTEGER NOT NULL PRIMARY KEY,
                    `firedAtMs` INTEGER NOT NULL
                )
                """,
            ]),
        new MobileMigration(
            Version: 7,
            Description: "Wave 6: Windows-only local-sync protocol state (paired devices, auto-sync agreements, replay nonces, replicated facts) mirroring the legacy sync tables exactly.",
            Statements:
            [
                """
                CREATE TABLE IF NOT EXISTS `windows_sync_devices` (
                    `deviceId` TEXT NOT NULL PRIMARY KEY,
                    `name` TEXT NOT NULL,
                    `secret` TEXT NOT NULL,
                    `address` TEXT NOT NULL,
                    `port` INTEGER NOT NULL,
                    `pairedAtMs` INTEGER NOT NULL
                ) WITHOUT ROWID
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_sync_agreements` (
                    `deviceId` TEXT NOT NULL PRIMARY KEY REFERENCES `windows_sync_devices`(`deviceId`) ON DELETE CASCADE,
                    `sections` TEXT NOT NULL,
                    `localProfileId` INTEGER NOT NULL,
                    `theirProfileName` TEXT NOT NULL,
                    `gapMs` INTEGER NOT NULL,
                    `lastAttemptMs` INTEGER NOT NULL,
                    `lastSuccessMs` INTEGER NOT NULL,
                    `failures` INTEGER NOT NULL
                ) WITHOUT ROWID
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_sync_nonces` (
                    `nonce` TEXT NOT NULL PRIMARY KEY,
                    `receivedAtMs` INTEGER NOT NULL
                ) WITHOUT ROWID
                """,
                """
                CREATE INDEX IF NOT EXISTS `ix_windows_sync_nonces_received` ON `windows_sync_nonces`(`receivedAtMs`)
                """,
                """
                CREATE TABLE IF NOT EXISTS `windows_sync_facts` (
                    `section` TEXT NOT NULL,
                    `entityKey` TEXT NOT NULL,
                    `json` TEXT NOT NULL,
                    `updatedAtMs` INTEGER NOT NULL,
                    `deviceId` TEXT NOT NULL,
                    `deleted` INTEGER NOT NULL,
                    PRIMARY KEY (`section`, `entityKey`)
                ) WITHOUT ROWID
                """,
                """
                CREATE INDEX IF NOT EXISTS `ix_windows_sync_facts_stamp` ON `windows_sync_facts`(`section`, `updatedAtMs`)
                """,
            ]),
        new MobileMigration(
            Version: 8,
            Description: "Room v58 reference alignment (Core 1.0.73): local_file_progress for local Files resume positions",
            Statements:
            [
                """
                CREATE TABLE IF NOT EXISTS `local_file_progress` (
                    `profileId` INTEGER NOT NULL,
                    `path` TEXT NOT NULL,
                    `sizeBytes` INTEGER NOT NULL,
                    `positionMs` INTEGER NOT NULL,
                    `durationMs` INTEGER NOT NULL,
                    `updatedAt` INTEGER NOT NULL,
                    PRIMARY KEY(`profileId`, `path`),
                    FOREIGN KEY(`profileId`) REFERENCES `profiles`(`id`) ON UPDATE NO ACTION ON DELETE CASCADE
                )
                """,
            ]),
    ];
}
