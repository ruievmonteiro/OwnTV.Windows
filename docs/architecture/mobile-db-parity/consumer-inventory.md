# Legacy consumer inventory and dependencies

> Status: Waves 0–2 complete (Wave 2 Catalog approved 2026-12-11, integrated into `main`); original
> inventory plus migration status. The list began with legacy `owntv.db` consumers at the start of
> the port. Last updated: 2026-12-11. Wave 3 next (remaining: Room-native progress/metadata/downloads,
> content ordering/custom categories/playback prefs, legacy relink, orphan purge — favorites/history/
> hidden/locked were already completed early in Wave 2 and are not pending).

## 1. Legacy schema

`Migrations.cs` owns `owntv.db` at `PRAGMA user_version = 20`. Tables:

`sources`, `categories`, `channels`, `profiles`, `settings`, `paired_devices`,
`auto_sync_agreements`, `sync_nonces`, `sync_facts`, `epg_programmes`, `watch_history`,
`vod_titles`, `vod_episodes`, `vod_favorites`, `vod_history`, `vod_hidden`, `vod_progress`,
`vod_metadata`, `vod_downloads`, `vod_locked_categories`, `recording_schedules`, `epg_feeds`,
`local_recordings`, `reminder_fired`, `trending_snapshots`, `trending_items`.

`StorageDatabase` opens the file per operation with WAL, `synchronous=NORMAL`, `foreign_keys=ON`,
`busy_timeout=5000`, `temp_store=MEMORY`, pooling and a 15 s default timeout. `MobileDatabase`
reuses the same pragmas so behaviour is comparable during the transition.

## 2. Consumers

"Tables" are the legacy tables the class reads or writes directly (derived from its SQL). Classes
with no legacy SQL (paths, file assets, JSON parsing) are excluded from the waves.

| Consumer | Legacy tables | New layer | Wave |
|---|---|---|---|
| `SqliteProfileRepository` | `profiles` | `profiles` + `windows_meta.active_profile_id` | **1 — Profiles — migrated 2026-12-11; no legacy fallback** |
| `ProfileManager` | `profiles` | profiles + `Changed` + `MobileFlow` | **1 — Profiles — migrated; contract preserved** |
| `SqliteSourceRepository`, `SourceRepository`, `ActiveSources` | `sources` | `sources`, `profile_source` | 2 — **migrated**: `MobileSourceRepository` wired in `AppServices` (Room sources + Windows extensions) |
| `SqliteCategoryQuery`, `CategoryVisibility` | `categories`, `settings` | `categories`, `content_order`, `custom_category_members` + Windows setting | 2 — **migrated**: `MobileCategoryQuery`/`MobileCategoryVisibility`/`MobileSourceFilterStore` (LIVE only, prefs in `windows_meta`); Wave 3 per user-data flow |
| `SqliteChannelQuery` | `channels`, `categories`, `sources`, `sync_facts`, `watch_history`, `content_order` | `channels`, `categories`, `sources`, `favorites`, `watch_history`, `content_order`, `custom_category_members`, `playback_quirks` | 2 — **migrated**: `MobileChannelQuery` (keyset/FTS-extension search, EPG/guide/Stalker maps); Wave 3 per user-data flow |
| `SqliteCatalogStats` | `sources`, `categories`, `channels`, `vod_titles` | `sources`, `categories`, `channels`, `movies`, `series`, `episodes` | 2 — **migrated**: `MobileCatalogStats` |
| `VodCategoryVisibility`, `VodCategoryFilter`, `VodKidsFilter` | `vod_titles`, `vod_locked_categories`, `vod_hidden`, `settings` | `movies`, `series`, `custom_category_members` + Windows setting | 2 regex/kids — **migrated** (`MobileVodVisibility`); hidden/locked Windows-only state Wave 3 |
| `CatalogWriter` | `sources`, `categories`, `channels`, `epg_programmes`, `vod_titles`, `vod_episodes` | `sources`, `profile_source`, `categories`, `channels`, `movies`, `series`, `seasons`, `episodes`, `catalog_backfill`, `epg_channels`/`epg_programmes` if links move; no legacy fallback | 2 — **migrated**: `MobileCatalogWriter`/`MobileCatalogUnitOfWork` wired in `AppServices` (+Wave 4 after Catalog complete) |
| `CatalogImportSession`, `CatalogText`, `CatalogImportSession` importers | `categories`, `channels`, `sources`, `vod_titles`, `vod_episodes`, `vod_incoming_titles`, `vod_incoming_episodes`, staging | Mobile tables + recorded staging | 2 — **migrated**: `MobileCatalogImportSession` via single-transaction promotion (in-memory staging) |
| `XtreamCatalogRollback`, `XtreamCatalogImporter` | `sources`, `categories`, `channels`, `vod_titles`, `vod_episodes`, `vod_incoming_*`, `epg_programmes` | snapshot + restore on Mobile tables in one transaction | 2; **migrated**: `MobileXtreamCatalogImporter` wired in `AppServices`; single-transaction promotion supersedes snapshot rollback; legacy importer/rollback unreachable from app (deletion Wave 7) |
| `SqliteVodWriter`, `SqliteVodQuery`, `SqliteVodQuery` reads, `SqliteVodWriter` writes | `vod_titles`, `vod_episodes`, `vod_incoming_titles`, `vod_incoming_episodes`, `vod_favorites`, `vod_hidden`, `vod_history`, `vod_locked_categories`, `vod_progress`, `vod_metadata`, `sources`, `categories` | `movies`, `series`, `seasons`, `episodes`, `catalog_backfill`, `sources`, `categories`, `favorites`, `watch_history`, `playback_progress`, `metadata_*`, `custom_category_members`, `content_order`, `series_sort_order`; `MobileVodWriter` + `MobileVodQuery` **implemented and wired** | 2 catalog — **migrated**; Wave 3 user-data per flow (favorites/history relink, hidden/locked) |
| `M3uPlaylistImporter`, `M3uVodImporter`, `XtreamCatalogImporter`, `StalkerCatalogImporter`, `StalkerVodImporter`, other M3U/Xtream/Stalker importers | `sources`, `categories`, `channels`, `vod_titles`, `vod_episodes`, staging, rollback | `sources`, `categories`, `channels`, `movies`, `series`, `seasons`, `episodes`, `catalog_backfill`, `nameKey`, `titleSignature`, `contentHash`, `remoteId`, `sortOrder`, FTS | 2; no importer writes legacy for a read flow on `owntv-core.db`; **migrated and wired**: `MobileM3uPlaylistImporter` (Live+VOD, `IPlaylistImporter`+`IVodImporter`), `MobileXtreamCatalogImporter` (incl. `SyncRemainderAsync`), `MobileStalkerCatalogImporter`, `MobileStalkerVodImporter` + `MobileStalkerSources`/`MobileM3uSources` repairs; legacy importers unreachable from app (deletion Wave 7) |
| `SqliteChannelFavoriteStore` | `sync_facts` | `favorites` | 3 — **anticipated for Wave 2 coordination**: `MobileChannelFavoriteStore` on Room `favorites` (LIVE) wired in `AppServices`; sync-fact replication remains Wave 6 |
| `SqliteWatchHistory` | `watch_history` | `watch_history` | 3 — **anticipated**: `MobileWatchHistoryStore` (`windows_watch_history`, snapshot semantics) wired; Room profile-scoped history remains Wave 3 |
| `SqliteVodLibraryStore`, `SqliteVodDownloadStore` | `vod_favorites`, `vod_history`, `vod_progress`, `vod_hidden`, `vod_locked_categories`, `vod_metadata`, `vod_titles`, `vod_episodes`, `vod_downloads`, `vod_incoming_*`, `settings` | `favorites`, `watch_history`, `playback_progress`, `custom_category_members`, `content_order`, `metadata_cache`, `metadata_match`, `downloads`, `user_data_tombstones`, `series_sort_order`, `movies`, `series`, `episodes`, Windows-only hidden/locked only if no Mobile column exists | 3 — **migrated**: `MobileVodLibraryStore` (Room favorites/watch_history/playback_progress/metadata_cache+match; Windows-only hidden/locked/settings) and `MobileVodDownloadStore` (Room `downloads` + `windows_download_extensions`) wired in `AppServices`; transfer engine stays Windows-side |
| `SqliteTrendingStore` | `trending_snapshots`, `trending_items` | `trending_snapshots`, `trending_items` | 3 — **migrated**: `MobileTrendingStore` (Room trending tables via `TrendingDao` + `windows_trending_extensions`) wired in `AppServices` |
| `SqliteEpgStore` | `epg_programmes` | `epg_channels`, `epg_programmes` | 4 — **migrated**: `MobileEpgStore` (atomic batch promotion, catch-up extensions, 7-day prune) wired in `AppServices`; see `epg-traceability-matrix.md` |
| `SqliteEpgSettings` | `settings` | Windows setting | 4 — **migrated**: `MobileEpgSettingsStore` on `windows_meta` (`epg.*`, `stalker.mac.*`) |
| `SqliteEpgFeedStore` | `epg_feeds`, `epg_programmes` | `epg_feeds` (Windows-only) + `epg_programmes` | 4 — **migrated**: `MobileEpgFeedStore` on `windows_epg_feeds` (migration v5), negative ids + merge remap preserved |
| `SqliteProgrammeQuery` | `epg_programmes` | `epg_programmes` | 4 — **migrated**: `MobileProgrammeQuery` (window overlap + `EpgPriority` feed priority) |
| `SqliteRecordingScheduleStore` | `recording_schedules` | `recording_rules`, `programme_reminders` | 5 — **migrated**: `MobileRecordingScheduleStore` (reminders → `programme_reminders`; captures → unified `recordings` rows with negated-id encoding) wired in `AppServices` |
| `SqliteRecordingStore` | `local_recordings`, `reminder_fired` | `recordings`, `reminder_fired` (Windows-only) | 5 — **migrated**: `MobileRecordingStore`/`IReminderFireStore` on Room `recordings` + `windows_reminder_fired` (migration v6); engine/files remain Windows-side; DB deletions never delete local files |
| `SqliteGeneralSettings` | `settings` | Windows setting | 6 — **migrated**: `MobileGeneralSettingsStore` (`general.values` JSON in `windows_meta`, gated atomic RMW) |
| `SqliteUiSettings` | `settings` | Windows setting | 6 — **migrated**: `MobileUiSettings` (`ui.*` in `windows_meta`) |
| `SqliteLanguageSettingsStore` | `settings` | Windows setting | 6 — **migrated**: `MobileLanguageSettingsStore` (`app.language` in `windows_meta`) |
| `SqliteOverlaySettings` | `settings` | Windows setting | 6 — **migrated**: `MobileOverlaySettings` (`overlay.*` in `windows_meta`) |
| `SqliteNetworkSettingsStore` | `settings` | Windows setting | 6 — **migrated**: `MobileNetworkSettingsStore` (atomic RMW over the general document; no duplicate storage) |
| `SqlitePlaylistPreferences` | `settings` | Windows setting | 6 — **migrated**: `MobilePlaylistPreferences` (`playlist.*` in `windows_meta`, grouped writes transactional) |
| `SqliteUpdateSettings` | `settings`, `preferences` | Windows setting | 6 — **migrated**: `MobileUpdateSettings` (`update.*` in `windows_meta`, "1"/"0" format preserved) |
| `SqliteSourceConnectionTestStore` | `settings` | Windows setting | 6 — **migrated**: `MobileSourceConnectionTestStore` (`source.connection.*` in `windows_meta`, single-transaction saves) |
| `SqliteSourceFilterStore` | `settings` | Windows setting | 6 — **migrated in Wave 2**: `MobileSourceFilterStore` on `windows_meta` |
| `SqliteDeviceIdentity` | `settings` | Windows setting | 6 — **migrated**: `MobileDeviceIdentity` (clean-slate GUID in `windows_meta` `device.id`; re-pairing required, documented) |
| `SqliteSyncPayloadStore` | `sync_facts` | Windows sync table | 6 — **migrated**: `MobileSyncPayloadStore` on `windows_sync_facts` (migration v7), legacy conflict rule verbatim |
| `SqliteSyncSettings` | `settings` | Windows setting | 6 — **migrated**: `MobileSyncSettings` (`sync.*` in `windows_meta`) |
| `SqliteSyncStateStore` | `paired_devices`, `auto_sync_agreements`, `sync_nonces`, `settings` | Windows sync tables | 6 — **migrated**: `MobileSyncStateStore` on `windows_sync_devices`/`windows_sync_agreements`/`windows_sync_nonces` (migration v7, FK CASCADE preserved) |
| `Migrations.cs` | all | removed | 7 — **removed**: legacy schema deleted with `StorageDatabase.cs` (Wave 7) |
| `StorageDatabase` | connection/pragmas | replaced by `MobileDatabase` | 7 — **removed**: type deleted; `owntv.db` never created/opened in production (Wave 7) |

## 3. Non-database storage (not part of the port)

`AppDataPaths`, `AssetFileStore`, `SportsJson`, `FileSportsStores` manage paths, images and JSON
files. They are not SQLite consumers and keep their current behaviour.

## 4. Dependency notes

- **Profiles are a prerequisite.** Every profile-scoped table (`favorites`, `watch_history`,
  `playback_progress`, `downloads`, `recording_rules`, …) has a foreign key to `profiles`. Wave 1
  must decide which profile is active before user data can move.
- **Catalog ids are not portable.** Favorites/history/progress reference `channels`/`movies`/
  `series` ids. A Wave 2 import recreates content rows, so Wave 3 must either migrate on the new
  catalog or relink by stable keys (`sourceId` + `remoteId`). Read and write sides of each flow move
  together to avoid mixed state.
- **VOD shape changes.** The legacy flat `vod_titles`/`vod_episodes` becomes
  `movies`/`series`/`seasons`/`episodes`; the mapping is Wave 2's main risk and needs its own
  regression tests.
- **Two files coexist until Wave 7.** A consumer must not read from one file and write to the other
  within the same functional flow.
- **`sync_facts` currently holds favorites.** Moving favorites to the Mobile table is Wave 3 and must
  keep the local-sync merge semantics (timestamps, tombstones).
