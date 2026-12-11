# Migration plan, waves and completion criteria

> Status: Wave 0 complete; **Wave 1 (Profiles) complete**; **Wave 2 (Catalog) complete** (approved
> 2026-12-11, integrated into `main` at `39db018`); **Wave 3 (User data) complete** (approved
> 2026-12-11, integrated into `main` at `08f5002`); **Wave 4 (EPG) complete** (approved
> 2026-12-11, integrated into `main` at `8d7b774`); **Wave 5 (Recordings) complete** (approved
> 2026-12-11, integrated into `main` at `e595be2`); **Wave 6 (Settings/Sync) complete** (approved
> 2026-12-11, integrated into `main` at `f8803cf`); **Wave 7 (Cleanup) complete** (approved
> 2026-12-11, integrated into `main` at `7ef0fb3`; single persistence `owntv-core.db`). The port
> is finished (Waves 0–7). Wave boundaries revised
> 2026-12-11 at user request; see "Plan change policy". Last updated: 2026-12-11.

The port is split into waves so that each consumer migration is small enough to validate and revert.
A wave is only complete when its completion criteria are met and `progress.md` is updated.

## Wave 0 — Foundation (complete, hard gate)

**Scope**

1. Exact Room v57 DDL generated from the reference schema, including indexes, FTS4 tables
   (`unicode61` for channels/movies/series, default tokenizer for episodes) and Room's content-sync
   triggers.
2. `MobileDatabase`: connection pragmas, fresh creation, Windows schema version, reference
   version/identity in `windows_meta`, idempotent `MigrateAsync`, refusal of newer files.
3. Converters, text folding, transaction and SQL helpers, 38 entities, row mappers.
4. All 24 DAO surfaces with Room-equivalent SQL and projections.
5. Automated tests: fresh creation, DDL/`sqlite_master`/`PRAGMA` parity, FTS behaviour, constraints,
   persistence and CRUD for every entity, DAO queries, transactions, converters.
6. Documentation set and traceability/consumer matrices.

**Not allowed in Wave 0:** refactoring the legacy stores/repositories, changing any existing feature
behaviour, removing `Migrations.cs`, switching `AppPaths.DatabasePath`.

**Completion criteria**

- `dotnet build OwnTV.Windows.sln` succeeds.
- The complete test suite succeeds, including the schema-parity tests and the CRUD/DAO tests.
- Every Room table, index, trigger, DAO and projection is present or has a recorded justified
  exclusion.
- `traceability-matrix.md`, `consumer-inventory.md` and `progress.md` reflect the real code.

## Wave 1 — Profiles (revised; independently migratable) — **complete**

**Consumers:** `SqliteProfileRepository`, `ProfileManager`, active-profile resolution
(`ProfileManager.resolveExistingProfileId` equivalent = `ProfileDao.ResolveExistingProfileIdAsync`,
with `windows_meta.active_profile_id` for the persisted choice).

**Scope:** profile CRUD; `name`, `isKids`, `pinHash`, avatar fields, created ordering; kids/PIN;
current profile selection; profile creation/switching/deletion; preserving at least one profile;
profile id resolution for later profile-scoped writes. Windows-only profile data not in Room v57
(avatar ownership/rendering, product UI validation) stays consumer-side; `avatarId`,
`avatarPath`, `avatarColor` remain Room fields.

**Dependencies:** Wave 0 only. **No catalog, source, EPG, user-data or settings consumer needs to
move.** Sources are not implicitly migrated. Both read and write sides of profile persistence move
together; no flow reads profiles from `owntv-core.db` while writing `owntv.db`. The existing legacy
`profiles` table is no longer used by this flow once complete; `profile_source`, which needs source
ids, is **not** part of Wave 1 unless sources have already moved; it is a Wave 2 link table.

**Done when:** `SqliteProfileRepository` uses `MobileDatabase` + `ProfileDao`; `ProfileManager`
keeps its current contract and emits `Changed`; `MobileFlow` re-emits on `profiles` changes;
`windows_meta.active_profile_id` (Windows-only key in `windows_meta`, no new table) preserves the
active profile with `ProfileDao.ResolveExistingProfileIdAsync` fallback; deleting the active profile
selects a remaining profile; **regression tests** retain every existing `ProfileManagerTests` case
plus full profile persistence (all profile columns), PIN/kids/avatar, create/rename/switch/delete,
at-least-one-profile, stale id resolution, active-profile persistence, reactive `observeAll` /
`observeById`, and **functional validation**: app profile menu + profile switch + kids/PIN + restart.

## Wave 2 — Catalog (revised: one complete functional unit; Live + VOD + sources + staging) — **complete (approved 2026-12-11, merged to `main`)**

**Consumers**

- *Sources + profile links:* `SqliteSourceRepository`, source-facing `CatalogWriter` entry points,
  `SourceRepository`, `ActiveSources`, `profile_source`, `SourceDao`, `CatalogSource*` consumers.
- *Reads:* `SqliteCategoryQuery`, `CategoryVisibility`, `SqliteChannelQuery`, `SqliteCatalogStats`,
  `VodCategoryVisibility`, `SqliteVodQuery`, `SqliteSourceRepository`, `SqliteCategoryQuery`,
  per-type catalog lists, search, paging, counts, category/source visibility, series + episode reads,
  `CatalogText` output where persisted, `VodLibrary*`, `CatalogStats`, hidden/locked consumers where
  they query catalog ids (user-data rows themselves migrate in Wave 3 but catalog ids must be
  correct first).
- *Writes:* `CatalogWriter`, `SqliteVodWriter`, `CatalogImportSession`, `XtreamCatalogRollback`,
  `CatalogSource*`, source add/remove/rename/scope/provider config, `CategoryDao`, `ChannelDao`,
  `MovieDao`, `SeriesDao`, `CatalogBackfillDao`, `ContentHash`, `nameKey`, `titleSignature`,
  `sortOrder`, `remoteId`, `syncLive`/`syncMovies`/`syncSeries` handling.
- *Importers:* `M3uPlaylistImporter`, `M3uVodImporter`, `XtreamCatalogImporter`, `XtreamCatalogRollback`,
  `StalkerCatalogImporter`, `StalkerVodImporter`, M3U/Xtream/Stalker live + VOD + series importers,
  provider backfill (`catalog_backfill`; Stalker paging), `CatalogImportSession`, rollback, and
  **staging**: replace legacy `vod_incoming_titles` / `vod_incoming_episodes` (and any
  `CatalogImportSession`/`XtreamCatalogRollback` staging) with staging feeding
  `movies`/`series`/`seasons`/`episodes`, or a recorded Windows-only staging table only if atomic
  replacement cannot be expressed otherwise; no importer may still write legacy `vod_titles` /
  `vod_episodes` / `categories` / `channels` / `sources` in a migrated flow.
- *Queries + statistics + ordering:* `SqliteCatalogStats`, `SqliteCategoryQuery`, `SqliteChannelQuery`,
  `SqliteVodQuery`, `CategoryVisibility`, `VodCategoryVisibility`, `content_order` preservation hooks
  that are read by catalog lists (row movement itself is Wave 3 unless catalog ordering requires it),
  `CategoryItemCount`, `ChannelNumberProjection`, `ContentHashProjection`, `CatalogBackfillDao`
  progress, `sortOrder`, `nameKey`, `addedAt`, `rating`, `titleSignature`, `parsedYear`, FTS
  (`channels_fts`, `movies_fts`, `series_fts`, `episodes_fts`), `CatalogStats`.

**Mapping:** legacy `vod_titles` / `vod_episodes` → `movies` / `series` / `seasons` / `episodes`;
legacy source/category/channel columns → Room names (`sourceId`, `categoryId`, `remoteId`,
`nameKey`, `streamUrl`, `httpHeaders`, `drmConfig`, `manifestType`, `contentHash`, `catchup*`,
`providerName`, `catchupPreferHls`, `livePrerollSecs`, `httpReferer`, `serverTimeZone`, etc.);
provider series/season structure, `contentHash`, `nameKey`, `titleSignature`, `canonicalTitle`,
`parsedYear`, `qualityRank`, `advertisedCapabilities`, `episodesSyncedAt`, `sortOrder`,
`providerLanguage`, `remoteId`. `CatalogWriter` + readers + all importers + rollback + staging +
tests move **together**.

**Dependencies:** Wave 1; **cannot** be split into readers-now/writers-later, nor per-importer
partial read/write. A flow may not have importers writing `owntv.db` while readers read
`owntv-core.db`, nor readers reading `owntv-core.db` while importers still write `owntv.db`.
Splitting by live vs VOD, or by one importer, is allowed only if read + write + importer + rollback
+ staging + query + statistics sides for that flow all move together; simpler default: one Catalog
wave. 

**Done when:** full M3U/Xtream/Stalker Live + VOD + series imports write only `owntv-core.db`; reads
and stats return results equivalent to legacy for seeded catalogs; inserts/updates are idempotent on
unique indexes; `clear` + insert (or transactional replacement) is atomic; rollback leaves no
partial source; no partial source; `CatalogImportSession` staging is committed or rolled back;
`XtreamCatalogRollback` restores prior state; `catalog_backfill` progress is consistent; FTS indexes
are maintained; source removal cascades; profile-source links work for Wave 1 profiles; user-data
relink hooks for Wave 3 are documented; reactive `MobileFlow` tables are invalidated; regression +
functional tests for Live, Movies, Series, Episodes, search, categories, paging, counts, hidden
visibility, sort, EPG id linkage, restart, re-import, rollback.

**Completion record (2026-12-11):** all criteria met and approved; integrated into `main`.
`XtreamCatalogRollback` snapshot/restore is superseded on MobileDatabase by the single promotion
transaction (proven by injected-failure/cancellation tests). Coordinated Wave-3 anticipation
completed inside Wave 2 (do **not** re-count as Wave 3 pending): VOD/channel favorites, VOD
history, hidden titles, locked categories, live watch-history snapshots, string-keyed progress/
metadata/settings on `windows_vod_*` (migration v3) — writes and reads share `owntv-core.db`.
Search distinction stands: Room **FTS4** tables/triggers serve Mobile DAO search; Windows ports keep
their folded-LIKE semantics — no equivalence is claimed. Legacy Catalog classes remain in-tree,
unreachable from the app, for Wave 7 removal; `owntv.db` remains for Waves 3–6 flows.

## Wave 3 — User data — **complete (approved 2026-12-11, integrated into `main` at `08f5002`)**

**Already completed in Wave 2 (coordinated anticipation — not pending here):** VOD + channel
favorites, VOD history, hidden titles, locked categories, live watch-history snapshots and
string-keyed progress/metadata/settings, all read/written on `owntv-core.db`
(`MobileVodLibraryStore`, `MobileWatchHistoryStore`, `MobileChannelFavoriteStore`, migration v3).

**Consumers:** `SqliteVodDownloadStore`, `SqliteTrendingStore`, content ordering / custom
categories / playback prefs / series order consumers where they are distinct Windows flows;
Room-native migration of progress (`playback_progress`), metadata (`metadata_cache`/`metadata_match`),
downloads and profile-scoped `watch_history`; legacy-data relink by stable keys; `purgeOrphans*`.

**Dependencies:** Waves 1–2 (favorites/history reference catalog item ids). The Mobile `favorites`,
`watch_history`, `playback_progress`, `content_order`, `custom_category_members`, `playback_prefs`,
`playback_quirks`, `series_sort_order`, `user_data_tombstones`, `downloads`, `trending_snapshots`,
`trending_items`, `metadata_cache`, `metadata_match`, `subtitle_*` (subtitle only if its consumer is
migrated) tables hold the data.

**Done when:** one functional flow at a time is migrated (e.g. favorites first, then progress), each
with regression tests; no flow writes the legacy store while reading the new tables; readers and
writers of a functional flow move together; re-sync relink uses stable keys; `purgeOrphans*` runs;
local-sync merge + tombstones are preserved for favorites.

**Progress record (2026-12-11, branch `wave3-userdata`):** persistence layer ported — progress and
metadata now Room-native (`playback_progress`, `metadata_cache`/`metadata_match` via
`MobileVodLibraryStore`; interim `windows_vod_progress`/`windows_vod_metadata` superseded),
downloads on Room `downloads` + `windows_download_extensions` (transfer engine stays Windows-side),
trending on Room `trending_snapshots`/`trending_items` + `windows_trending_extensions`, orphan
purge wired after catalog clear/source-delete, DAO completeness tests for playback prefs/quirks,
content order, custom categories, series sort order, tombstones and subtitles. No legacy-data
migration is performed (pre-1.0 policy). Remaining for closure: local-sync merge/tombstone
integration (Wave 6 by plan) and Windows consumer adoption of prefs/ordering/custom-category/
subtitle persistence as features land. Favorites/history/hidden/locked/channel-favorites/watch-history
were completed early in Wave 2 — not pending here. Final verification (2026-12-11): metadata
`title` is display-only (catalog title now resolved on save); downloads lifecycle across
replace/source-delete/profile-delete/restart proven with local files preserved; episode progress
composite-key resolution proven across series/sources/reimports/removals; dependency audit clean.
Persistence layer complete pending approval.

## Wave 4 — EPG — **complete (approved 2026-12-11, integrated into `main` at `8d7b774`)**

**Consumers:** `SqliteEpgStore`, `SqliteEpgSettings`, `SqliteEpgFeedStore`, `SqliteProgrammeQuery`.

**Completion record:** all 38 `EpgDao` methods mapped/tested (`epg-traceability-matrix.md`);
`windows_epg_feeds` + `windows_programme_extensions` (migration v5); per-source fetched-at stamp +
gate protects against stale concurrent batches; Europe/Lisbon DST, feed integrity and restart
tests green (**664/664** on `main`).

**Dependencies:** Wave 2 (sources/channels); profiles not required. `epg_channels`/`epg_programmes`
replace the legacy `epg_programmes` shape; `epg_feeds` remains Windows-only (feed URLs and refresh
state have no Mobile counterpart) and is documented as such.

**Done when:** EPG import is transactional, the rolling window and indexes match Mobile, channel
matching reads `epg_channels`, `GuidePriority`/`EpgDedupe` still work, and reminders/recordings see
the same programme identities.

## Wave 5 — Recordings and reminders — **complete (approved 2026-12-11, integrated into `main` at `e595be2`)**

**Consumers:** `SqliteRecordingScheduleStore`, `SqliteRecordingStore`.

**Dependencies:** Wave 4 (programme identities); Wave 2 (channels); Wave 1 (profiles). Mobile
tables: `recordings`, `recording_rules`, `programme_reminders`, `tv_provider_programs`.

**Windows-only:** `reminder_fired` may stay as a local deduplication table if it cannot be expressed
with Mobile rows.

**Done when:** scheduled/running/finished recordings and reminder rules persist in the Mobile tables,
restart recovery is covered by tests, and no legacy recording table is read.

**Progress record (2026-12-11, branch `wave5-recordings`):** `MobileRecordingStore` +
`MobileRecordingScheduleStore` wired in `AppServices`; capture schedules unified with recording
rows (negated-id encoding documented); `reminder_fired` kept Windows-only (migration v6) because
dedupe cannot be expressed by `programme_reminders`; `tv_provider_programs` excluded functionally
(Android TV surface, schema preserved); DB cascades never delete local files; restart/overlap/
EPG-change tests green (**670/670**). Pending approval; not merged.

## Wave 6 — Windows-only settings and sync — **complete (approved 2026-12-11, integrated into `main` at `f8803cf`)**

**Consumers:** `SqliteGeneralSettings`, `SqliteUiSettings`, `SqliteLanguageSettingsStore`,
`SqliteOverlaySettings`, `SqliteNetworkSettingsStore`, `SqlitePlaylistPreferences`,
`SqliteUpdateSettings`, `SqliteSourceConnectionTestStore`, `SqliteSourceFilterStore`,
`SqliteDeviceIdentity`, `SqliteSyncPayloadStore`, `SqliteSyncSettings`, `SqliteSyncStateStore`, plus
`windows_meta.active_profile_id` if not already added in Wave 1.

**Nature:** Mobile has no equivalent (Android uses DataStore/SharedPreferences for these). They keep
an explicitly Windows-owned schema in `owntv-core.db`: the `settings` key/value table and the local
sync tables (`paired_devices`, `auto_sync_agreements`, `sync_nonces`, `sync_facts`). Justification
and final table list are recorded in `traceability-matrix.md` and ADR-007.

**Done when:** settings/sync no longer open `owntv.db`, a single `settings` table stores the
key/value data, and sync tests pass against the new file.

**Progress record (2026-12-11, branch `wave6-settings-sync`):** all settings stores on
`windows_meta` with legacy-exact formats (corrupt general JSON still throws); general/network
concurrency fixed via gated atomic RMW; sync tables `windows_sync_*` (migration v7) with FK
cascade; clean-slate device identity documented (re-pairing required); `TombstoneDao` untouched,
no tombstone/favorite bridges. Tests: `MobileSettingsSyncTests` (9). Suite **683/683**. Pending approval.

## Wave 7 - Cleanup — **complete (approved 2026-12-11, integrated into `main` at `7ef0fb3`)**

**Actions:** delete `Migrations.cs`, `StorageDatabase` and `owntv.db`; delete legacy stores; remove
`AppPaths.DatabasePath`; rename `MobileDatabase` if the name is no longer meaningful; update
`AGENTS.md` and this directory.

**Gate:** the consumer matrix is empty, no code references the legacy file, and the full suite passes
with only `owntv-core.db` present.

**Completion record (2026-12-11):** gate met — zero `StorageDatabase`/`owntv.db` code references in
`src/` (doc comments only), `owntv.db` is never created/opened/migrated in production (startup creates
only `owntv-core.db`; pre-existing legacy files are left untouched on disk), suite **602/602** with
only `owntv-core.db` present. `MobileDatabase` name kept by decision (Room-parity abstraction name;
file name unchanged). Shared code retained by decision: `CatalogText`, `CatalogConversions`,
`SqliteProfileRepository` (MobileDatabase-backed), catalog contracts in `CatalogContracts.cs`.

## Plan change policy

Any change to wave order, scope or a documented exclusion must be recorded here with its reason and
reflected in `progress.md`. A task is only marked complete after it is validated.

### Plan change — 2026-12-11 (Wave 2 pre-migration scan; no implementation yet)

Full effective legacy + Room schema scan found that several shorthand mappings in this plan need
explicit decisions before consumer migration. Do not assume fields map one-to-one. Required checks
include legacy `is_radio`, `drm_scheme`, `directSource`, `version_*`, `deleted`, `name_search`,
`sort_key`, `category_name`, `genres_json`, `airDate`, `stillUrl`, `streamUrl`, `provider_name`,
`catchup*`, source `catchup_days`, `give_up_ms`, `import_origin`, `referer`, legacy EPG fields,
Room `categoryId`, `remoteId`, `seasonId`, `nameKey`, `sortOrder`, `contentHash`, `titleSignature`,
`canonicalTitle`, `drmConfig`, `manifestType`, `airDateMs`, `imageUrl`, and VOD `kind`. Any
Windows-only preservation requires a `MobileMigrations` table/column addition + `traceability`
entry + migration test; otherwise record an explicit compatibility-preserving mapping or justified
drop. `CatalogWriter` etc. must not be constructor-switched piecemeal. Findings recorded in
`progress.md`. **Reason:** actual schemas are wider than the original shorthand; starting edits
before resolving mapping would risk silent feature regressions.

### Plan change — 2026-12-11 (user-approved revision before Wave 1)

1. **Catalog as one functional unit.** The original Wave 1 (reads + profiles) + Wave 2 (writes +
   VOD writes + query) split readers from writers for the same catalog flows, which could leave
   importers writing `owntv.db` while readers read `owntv-core.db`, or vice versa. Revised:
   - **Wave 1 — Profiles**, independently migratable, no catalog prerequisite.
   - **Wave 2 — Catalog**, combining reads, writes, importers (M3U/Xtream/Stalker, Live + VOD +
     series), rollback, staging (`vod_incoming_*`, `CatalogImportSession`, `XtreamCatalogRollback`),
     query, visibility, ordering and statistics for each flow. `VodCategoryVisibility`,
     `SqliteVodQuery`, `SqliteCatalogStats`, `CategoryVisibility`, `CatalogWriter`, `SqliteVodWriter`
     move with their writers, not ahead of them.
   - Later waves renumbered: EPG → Wave 4, Recordings → Wave 5, Windows-only → Wave 6, Cleanup →
     Wave 7. User data stays Wave 3, now depending on Wave 2 for catalog ids.
   - **Rule reaffirmed:** read + write sides of each functional flow migrate together; no new
     dependency on `owntv.db` in a migrated flow; no importer writes one DB while its readers read
     the other.
   - **Reason:** avoid an inconsistent intermediate state in which reads or writes are only half
     migrated. Releases happen only at consistent per-flow boundaries.
2. **ADR-004 revised (Flow).** Original Wave-0 snapshot-only reading was insufficient: verified
   **75 Flow-returning methods across 20 DAOs (47 query names)**; many consumers are streaming
   (`combine`, `flatMapLatest`, `collect`, `collectLatest`, `stateIn`, `emitAll`), others are
   one-shot (`.first()`, `.firstOrNull`, backup/restore, sync snapshots). Added `MobileFlow` +
   `MobileDatabase.Observe`: invalidation-driven re-emitting observable backed by SQLite
   update/commit/rollback hooks; per-table invalidation; committed changes; no polling; snapshot DAO
   reads retained. Full inventory: `flow-inventory.md`. **Reason:** preserve Room Flow reactive
   updates, both after committed DB changes and for consumers that also read once.
3. **Consumer matrix** updated; no consumer migration is claimed in this revision; Wave 0 remains
   complete.
