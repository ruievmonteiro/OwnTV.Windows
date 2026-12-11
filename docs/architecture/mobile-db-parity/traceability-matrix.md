# Mobile → Windows traceability matrix

> Reference: OwnTV_Core `core-1.0.72` (commit `2f5ff5368fd9218511a7632f44a3a97847aca359`), Room
> version **57**, exported schema `reference/room-57.json`. Last updated: 2026-12-11.

The matrix is the contract of the port: every reference object must appear here with its Windows
implementation and the wave that migrates its consumers. "Ported (no consumer yet)" means the table
or DAO exists in the new layer but no Windows feature uses it yet; this is intentional and is not a
feature exclusion.

## 1. Tables

All tables are created by `MobileSchema57` from the generated DDL, with the exact Room column order,
`NOT NULL` flags, defaults, primary keys, foreign keys and indexes.

| # | Room table | Cols | PK | Windows implementation | Legacy Windows equivalent | Consumer wave |
|---|---|---|---|---|---|---|
| 1 | `profiles` | 8 | `id` auto | `ProfileEntity` / `ProfileDao` | `profiles` | 1 |
| 2 | `sources` | 37 | `id` auto | `SourceEntity` / `SourceDao` | `sources` (different shape) | 1 |
| 3 | `profile_source` | 2 | `profileId`+`sourceId` | `ProfileSourceEntity` / `SourceDao` | — (single-profile model) | 1 |
| 4 | `categories` | 6 | `id` auto | `CategoryEntity` / `CategoryDao` | `categories` | 1 |
| 5 | `channels` | 22 | `id` auto | `ChannelEntity` / `ChannelDao` | `channels` | 1 |
| 6 | `movies` | 26 | `id` auto | `MovieEntity` / `MovieDao` | `vod_titles` (`kind = movie`) | 2 |
| 7 | `series` | 21 | `id` auto | `SeriesEntity` / `SeriesDao` | `vod_titles` (`kind = series`) | 2 |
| 8 | `seasons` | 5 | `id` auto | `SeasonEntity` / `SeriesDao` | derived from `vod_episodes.season_number` | 2 |
| 9 | `episodes` | 16 | `id` auto | `EpisodeEntity` / `SeriesDao` | `vod_episodes` | 2 |
| 10 | `favorites` | 5 | `id` auto | `FavoriteEntity` / `FavoriteDao` | `vod_favorites` + `sync_facts` | 3 |
| 11 | `watch_history` | 5 | `id` auto | `WatchHistoryEntity` / `HistoryDao` | `watch_history` + `vod_history` | 3 |
| 12 | `playback_progress` | 7 | `id` auto | `PlaybackProgressEntity` / `ProgressDao` | `vod_progress` | 3 |
| 13 | `content_order` | 6 | `id` auto | `ContentOrderEntity` / `ContentOrderDao` | — | 3 |
| 14 | `custom_category_members` | 6 | `id` auto | `CustomCategoryMemberEntity` / `CustomCategoryDao` | — | 3 |
| 15 | `playback_prefs` | 8 | `profileId`+`contentKey` | `PlaybackPrefsEntity` / `PlaybackPrefsDao` | `settings` keys | 3 |
| 16 | `playback_quirks` | 7 | `contentKey` | `PlaybackQuirkEntity` / `PlaybackQuirkDao` | — | 3 |
| 17 | `series_sort_order` | 5 | `id` auto | `SeriesSortOrderEntity` / `SeriesSortOrderDao` | — | 3 |
| 18 | `user_data_tombstones` | 5 | `id` auto | `UserDataTombstoneEntity` / `TombstoneDao` | — | 3 |
| 19 | `downloads` | 15 | `id` auto | `DownloadEntity` / `DownloadDao` | `vod_downloads` | 3 |
| 20 | `recordings` | 24 | `id` auto | `RecordingEntity` / `RecordingDao` | `local_recordings` | 5 |
| 21 | `catalog_backfill` | 10 | `sourceId`+`mediaType`+`categoryRemoteId` | `CatalogBackfillEntity` / `CatalogBackfillDao` | — (new Stalker paging) | 2 |
| 22 | `recording_rules` | 10 | `id` auto | `RecordingRuleEntity` / `RecordingDao` | `recording_schedules` | 5 |
| 23 | `programme_reminders` | 10 | `id` auto | `ReminderEntity` / `ReminderDao` | `recording_schedules` (reminders) | 5 |
| 24 | `tv_provider_programs` | 11 | `id` auto | `TvProviderProgramEntity` / `TvProviderProgramDao` | — (Android TV surface) | 5 |
| 25 | `epg_channels` | 7 | `id` auto | `EpgChannelEntity` / `EpgDao` | — | 4 |
| 26 | `epg_programmes` | 13 | `id` auto | `EpgProgrammeEntity` / `EpgDao` | `epg_programmes` (different shape) | 4 |
| 27 | `metadata_cache` | 17 | `key` | `MetadataCacheEntity` / `MetadataDao` | `vod_metadata` | 3 |
| 28 | `metadata_match` | 5 | `localKey` | `MetadataMatchEntity` / `MetadataDao` | — | 3 |
| 29 | `trending_snapshots` | 11 | `sourceId` | `TrendingSnapshotEntity` / `TrendingDao` | `trending_snapshots` | 3 |
| 30 | `trending_items` | 23 | `sourceId`+`position` | `TrendingItemEntity` / `TrendingDao` | `trending_items` | 3 |
| 31 | `subtitle_cache` | 11 | `id` auto | `SubtitleCacheEntity` / `SubtitleDao` | — | future feature |
| 32 | `subtitle_selection` | 5 | `profileId`+`contentKey` | `SubtitleSelectionEntity` / `SubtitleDao` | — | future feature |
| 33 | `subtitle_timing` | 5 | `profileId`+`contentKey`+`subtitleKey` | `SubtitleTimingEntity` / `SubtitleDao` | — | future feature |
| 34 | `subtitle_link` | 6 | `profileId`+`contentKey`+`cacheId` | `SubtitleLinkEntity` / `SubtitleDao` | — | future feature |

### FTS4 tables and triggers

| Entity | Kind | Windows implementation | Notes |
|---|---|---|---|
| `channels_fts` | FTS4, `tokenize=unicode61`, `content=channels` | `MobileSchema57.FtsTables` | `unicode61` folds accents: `acao` matches `Ação`. |
| `movies_fts` | FTS4, `tokenize=unicode61`, `content=movies` | `MobileSchema57.FtsTables` | |
| `series_fts` | FTS4, `tokenize=unicode61`, `content=series` | `MobileSchema57.FtsTables` | |
| `episodes_fts` | FTS4, default tokenizer, `content=episodes` | `MobileSchema57.FtsTables` | No accent folding; pinned by a test. |
| 16 `room_fts_content_sync_*` triggers | `BEFORE UPDATE/DELETE`, `AFTER UPDATE/INSERT` | `MobileSchema57.ContentSyncTriggers` | Kept with Room's original names so an imported database behaves identically. |

**Non-Room invalidation triggers.** `MobileDatabase.MigrateAsync` adds Windows-only `AFTER INSERT`,
`AFTER UPDATE`, `AFTER DELETE` triggers named `mobile_invalidation_<table>_*` for every
`WITHOUT ROWID` table. They call `mobile_invalidation_notify`, supplementing SQLite's update hook
(which omits WITHOUT ROWID); output invalidation merges with native invalidation. Currently this
includes `windows_meta`. No Room table needs this fallback.

## 2. DAOs

Method counts are from the Kotlin sources; every method must have a C# counterpart. Flow-returning
methods keep snapshot reads plus invalidation-driven `MobileFlow` reactivity (ADR-004; full Flow
inventory in `flow-inventory.md`).

| Room DAO | Kotlin functions | `@Query` | insert/update/delete | `@Transaction` | C# file | Wave |
|---|---:|---:|---:|---:|---|---|
| `ProfileDao` (+ extensions) | 13 | 9 | 3 | 0 | `Daos/ProfileDao.cs` | 1 |
| `SourceDao` | 27 | 23 | 4 | 0 | `Daos/SourceDao.cs` | 1 |
| `CategoryDao` | 11 | 8 | 3 | 0 | `Daos/CategoryDao.cs` | 1 |
| `ChannelDao` | 80 | 73 | 4 | 3 | `Daos/ChannelDao.cs` | 1 |
| `MovieDao` | 64 | 55 | 4 | 2 | `Daos/MovieDao.cs` | 2 |
| `SeriesDao` | 82 | 67 | 9 | 2 | `Daos/SeriesDao.cs` | 2 |
| `CatalogBackfillDao` | 13 | 12 | 1 | 0 | `Daos/CatalogBackfillDao.cs` | 2 |
| `FavoriteDao` | 13 | 12 | 1 | 0 | `Daos/FavoriteDao.cs` | 3 |
| `HistoryDao` | 20 | 18 | 2 | 0 | `Daos/HistoryDao.cs` | 3 |
| `ProgressDao` | 21 | 19 | 2 | 0 | `Daos/ProgressDao.cs` | 3 |
| `ContentOrderDao` | 13 | 10 | 1 | 2 | `Daos/ContentOrderDao.cs` | 3 |
| `CustomCategoryDao` | 29 | 26 | 1 | 2 | `Daos/CustomCategoryDao.cs` | 3 |
| `PlaybackPrefsDao` | 16 | 8 | 2 | 6 | `Daos/PlaybackPrefsDao.cs` | 3 |
| `PlaybackQuirkDao` | 23 | 15 | 2 | 6 | `Daos/PlaybackQuirkDao.cs` | 3 |
| `SeriesSortOrderDao` | 8 | 7 | 1 | 0 | `Daos/SeriesSortOrderDao.cs` | 3 |
| `TombstoneDao` | 6 | 6 | 0 | 0 | `Daos/TombstoneDao.cs` | 3 |
| `DownloadDao` | 9 | 7 | 2 | 0 | `Daos/DownloadDao.cs` | 3 |
| `RecordingDao` | 17 | 12 | 5 | 0 | `Daos/RecordingDao.cs` | 5 |
| `ReminderDao` | 7 | 6 | 1 | 0 | `Daos/ReminderDao.cs` | 5 |
| `TvProviderProgramDao` | 7 | 5 | 2 | 0 | `Daos/TvProviderProgramDao.cs` | 5 |
| `EpgDao` | 39 | 36 | 2 | 0 | `Daos/EpgDao.cs` | 4 |
| `MetadataDao` | 13 | 10 | 3 | 0 | `Daos/MetadataDao.cs` | 3 |
| `TrendingDao` | 14 | 7 | 3 | 4 | `Daos/TrendingDao.cs` | 3 |
| `SubtitleDao` | 24 | 20 | 4 | 0 | `Daos/SubtitleDao.cs` | future feature |

Projection records in the reference (`ChannelSearchResult`, `ChannelGuideKey`,
`ChannelWithWatchedAt`, `CategoryItemCount`, `CustomCategoryCount`,
`CustomCategoryMemberExportRow`, `SeriesProgressRow`, `SeriesSortOrderExportRow`,
`LinkedSubtitle`, `TrendingCatalogRow`, `SeriesSeasonCountRow`, `ContentOrderExportRow`,
`UserDataExportRow`, plus per-DAO inline data classes) are reproduced as C# records in the DAO file
that consumes them.

## 3. Converters

| Kotlin converter | Persisted form | C# |
|---|---|---|
| `MediaType` | `LIVE`, `MOVIE`, `SERIES`, `EPISODE` | `MobileConverters.ToDb/MediaTypeFromDb` |
| `SourceType` | `M3U`, `XTREAM`, `LOCAL_BACKUP`, `STALKER` | `SourceType` pair |
| `DownloadStatus` | name | `DownloadStatus` pair |
| `DownloadReason?` | name, null allowed; unknown names read as null | `DownloadReason` pair |
| `RecordingStatus` | name | `RecordingStatus` pair |
| `RecordingFailure` | name | `RecordingFailure` pair |
| `TvProviderSurface` | `WATCH_NEXT`, `RECENT_LIVE` | `TvProviderSurface` pair |
| `TrendingSnapshotStatus` | `NEVER_BUILT`, `BELOW_THRESHOLD`, `ELIGIBLE` | `TrendingSnapshotStatus` pair |
| `TrendingAttemptStatus` | `NEVER`, `SUCCESS`, `BELOW_THRESHOLD`, `FAILED` | `TrendingAttemptStatus` pair |
| `HlsSupport` | pinned integers 0/1/2; unknown → 0 | `HlsSupport` pair |

## 4. Justified exclusions

| Reference object | Why it is not recreated |
|---|---|
| `room_master_table` and the Room identity row | Room/Android bookkeeping, not application data. The identity hash is stored in `windows_meta` for traceability. |
| Room-generated DAO implementation code | Windows DAOs execute the same SQL directly. |
| Android `Flow` observer plumbing | Not recreated as Android Flow; replaced by snapshot reads + `MobileFlow` invalidation-driven observable on Windows (ADR-004); persistence semantics are unchanged. |
| Android-specific seeding/`SystemClock`/`Log` behaviour in `BulkInsertHelper` | Windows implements the same bulk strategy (drop non-unique indexes/FTS trigger, insert, restore canonical indexes, rebuild FTS) without Android logging/clock APIs. |
| `tv_provider_programs` functional consumer | Android TV WatchNext/RecentLive surface (`TvProviderProgramDao` schema preserved verbatim in Wave 0). No Windows/Android-TV consumer exists or is planned; the table and DAO remain for parity, with no Windows functional port. |

## 5. Windows-only tables

| Table | Owner | Justification | Wave |
|---|---|---|---|
| `windows_meta` | `MobileDatabase`, `SqliteProfileRepository` | Database role, Room reference version/identity hash, Windows schema version; Wave 1 adds `active_profile_id`. No Mobile counterpart and needed for traceability / active profile selection. | 0 + Wave 1 key |
| `windows_source_extensions` | `MobileCatalogSource`, `MobileSourceRepository` | Legacy source fields with no Room column (import origin, original kind, catchup days, original give-up ms, updated-at). | 2 (migration v2) |
| `windows_source_epg_extensions` | `MobileSourceRepository` | Per-source EPG sync configuration/status (Room sources carry none). | 2 (migration v2) |
| `windows_channel_extensions` | `MobileCatalogImportSession`, `MobileChannelQuery` | `nameSearch`, `sortKey`, radio/deleted flags, version stamp, DRM scheme. | 2 (migration v2) |
| `windows_movie_extensions` / `windows_series_extensions` / `windows_episode_extensions` | `MobileVodWriter`, `MobileVodQuery` | `nameSearch`, `sortKey`, provider name, genres/original air-date with no Room equivalent. | 2 (migration v2) |
| `windows_vod_hidden` / `windows_vod_locked_categories` | `MobileVodLibraryStore`, `MobileVodQuery` | Per-profile hidden titles and PIN-locked VOD categories (no Room column). | 2/3 coordination (migration v3) — **complete, not Wave 3 pending** |
| `windows_vod_progress` / `windows_vod_metadata` | `MobileVodLibraryStore` (superseded) | Interim Wave-2 string-keyed progress/metadata. Superseded in Wave 3 by Room `playback_progress` and `metadata_cache`/`metadata_match`; tables retained harmlessly (pre-1.0 policy). | 2/3 coordination (migration v3), superseded by Wave 3 |
| `windows_download_extensions` | `MobileVodDownloadStore` | Windows download fields with no Room column: item key, provider, speed/ETA/connections, free-text error, nullable total. | 3 (migration v4) |
| `windows_trending_extensions` | `MobileTrendingStore` | Next-refresh instant and per-item logo URLs (no Room trending column). | 3 (migration v4) |
| `windows_recording_extensions` | `MobileRecordingStore` | Exact Windows channel key, free-text error, exact local state and capture lead minutes (Room `failure` enum is mapped from the error-code prefix). | 5 (migration v6) |
| `windows_sync_devices` / `windows_sync_agreements` / `windows_sync_nonces` / `windows_sync_facts` | `MobileSyncStateStore`, `MobileSyncPayloadStore` | Local-sync protocol state mirroring the legacy sync tables exactly (agreements FK→devices CASCADE, nonce retention index, facts natural key + stamp index). | 6 (migration v7) |
| `windows_reminder_extensions` | `MobileRecordingScheduleStore` | Reminder logo URL (no Room column on `programme_reminders`). | 5 (migration v6) |
| `windows_reminder_fired` | `MobileRecordingStore` (`IReminderFireStore`) | One-shot reminder dedupe log; cannot be expressed by `programme_reminders` rows (reminders persist after firing), so the legacy `reminder_fired` responsibility stays Windows-only. | 5 (migration v6) |
| `windows_watch_history` | `MobileWatchHistoryStore` | Denormalized live-TV recents (global, snapshot name/category/logo) vs Room profile-scoped joined history. | 2/3 coordination (migration v3) — **complete, not Wave 3 pending** |
| `settings` | settings stores | Mobile uses DataStore/SharedPreferences for device settings; Windows keeps a key/value table. Final shape defined in Wave 6. | 6 |
| `paired_devices`, `auto_sync_agreements`, `sync_nonces`, `sync_facts` | local sync | Windows local-network sync has no Mobile counterpart. | 6 |
| `epg_feeds` → `windows_epg_feeds` | EPG | Feed URL/refresh state; Mobile keeps EPG feeds in its own configuration, not Room. | 4 (migration v5) |
| `windows_programme_extensions` | EPG | Per-programme catch-up URL (no Room column); FK cascades from `epg_programmes`. | 4 (migration v5) |
| `reminder_fired` | recordings | Local deduplication of fired reminders; may be replaced by Mobile rows if equivalent information exists. | 5 |

Any new Windows-only table must be added through `MobileMigrations` and recorded here with the same
level of justification.
