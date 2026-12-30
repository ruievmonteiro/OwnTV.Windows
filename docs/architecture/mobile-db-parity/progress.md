# Progress

> Live status of the Mobile database parity initiative. Updated at the end of every wave.
> Last updated: 2026-12-11.

## Current wave: 0-7 - **complete** (Waves 2–6 integrated into `main` at `39db018`/`08f5002`/`8d7b774`/`e595be2`/`f8803cf`; Wave 7 approved 2026-12-11 and integrated into `main` at `7ef0fb3`). The Mobile-parity port is finished: `owntv-core.db` is the only persistence file and `MobileDatabase` the only database handle; `owntv.db` is never created/opened in production.

### Wave 0 recap

- Room v57 schema (34 tables + 4 FTS4 + 98 indexes + 16 triggers); `MobileDatabase`; 38 entities;
  24 DAOs / 566 methods + projections; 9 converters; `MobileTransactions`; `MobileBulkInsert`;
  `MobileFlow` (ADR-004 revised: **75 Flow methods / 20 DAOs / 47 query names**, invalidation-driven,
  no polling; `flow-inventory.md`); schema + CRUD + DAO + transaction + bulk + converter + Flow
  tests; `wave-0-report.md`. Validation at Wave-0 close: **526/526**.
- Known intermittent unrelated `VodDownloadServiceTests.SessionLimitBacksOffThenRetries` file-lock
  flake; passes on re-run; root cause not changed. Final recorded run: **538/538**.

### Wave 1 implementation

- `SqliteProfileRepository` migrated **entirely** from legacy `StorageDatabase` to `MobileDatabase`
  + `ProfileDao`; no legacy profile reads/writes; both read + write sides together.
- `ProfileManager` contract preserved; `Changed` still fires; `ResolveExistingProfileIdAsync` reused;
  at-least-one profile; name/kids/PIN; avatar fields in Room (`avatarId`, `avatarPath`, `avatarColor`,
  `createdAt`); created ordering; active-profile id in `windows_meta.active_profile_id`; seed
  `Default`; current-profile selection; stale-id recovery; delete-active handling.
- App wiring: `AppServices.CreateAsync` opens/migrates sibling `owntv-core.db`, exposes
  `MobileDatabase`, injects `SqliteProfileRepository(mobileDatabase)`; `MainWindow` + `MoreView`
  profile reads use injected `Profiles` instead of constructing a legacy repository. Legacy
  `StorageDatabase` / `owntv.db` remains for non-migrated flows.
- Reactive profiles: `MobileDatabase.Observe(ProfileDao.ObserveAllAsync, "profiles")` /
  `ProfileDao.ObserveByIdAsync`; `MobileFlow` re-emits on committed profile changes.

### Tests (all validated)

- Existing `ProfileManagerTests` (3) retained cases on `MobileDatabase`, including legacy plain-PIN
  verification, **not** legacy DB profile migration; `CatalogStorageTests` legacy profile check kept
  only for the unmigrated legacy DB.
- `ProfileWave1Tests` (4): every profile column round-trip + preserve-on-update; active profile
  across reopen + stale recovery; reactive create/rename/delete; `ProfileManager.Changed`.
- Full solution `dotnet test OwnTV.Windows.sln`: **530/530** at Wave-1 close; current recorded run
  **538/538** after the additional Flow verification; `dotnet build OwnTV.Windows.sln`:
  0 warnings / 0 errors.

## Migrated components

- **Wave 1 profiles:** `SqliteProfileRepository`, `ProfileManager`, active profile, `MainWindow`
  profile read, `MoreView` profile read, app composition (`MobileDatabase`, `owntv-core.db`).
- **Wave 0 infrastructure:** `MobileDatabase`, schema, entities, converters, DAOs, `MobileFlow`,
  transactions, bulk insert.

Everything else remains on legacy; see `consumer-inventory.md`. `AppPaths.DatabasePath` still points
at `owntv.db` for unmigrated flows. No profile consumer falls back to legacy.

## Components still on the legacy database

Everything except **Wave 1 profiles** and the **Wave 2 Catalog flows** (importers, repositories,
queries, stats, visibility — wired in `AppServices` on MobileDatabase); see `consumer-inventory.md`.
Legacy `profiles` rows/tables are still created by `Migrations.cs`, but **no profile consumer reads
or writes them**. Legacy `profile_id`-scoped user data on `owntv.db` is not migrated yet (Wave 3);
profile ids are shared integers during the transition and those consumers remain legacy.
`owntv.db` is still required by EPG (Wave 4), user data (Wave 3), recordings, settings (Wave 6) and
sync. The legacy `profiles` table is only a Wave-7 removal candidate, not a fallback.

## Open problems and decisions

- **Flow.** ADR-004 revised 2026-12-11. Room's **75 Flow methods / 20 DAOs / 47 query names** are
  inventoried; snapshot reads remain and `MobileFlow` re-emits on committed watched-table changes
  (no polling), backed by SQLite hooks. Consumers that need no reactivity can read once. Full
  migration wave boundaries revised; Catalog is one unit; Profiles independent; see
  `migration-plan.md` + `flow-inventory.md`.
- **Catalog pre-migration scan (Wave 2 not started; no consumer/schema change made).** Real legacy
  schemas confirm required explicit mappings beyond the original shorthand. Not yet claimed migrated:
  - **Channels:** `is_radio`, `drm_scheme`, `version_ms`, `version_device`, `deleted`, legacy
    `name_search`/`sort_key`, non-null legacy `category_id`, legacy `drmScheme`/`DirectSource`,
    `catchup*`, `epgChannelId`, `directSource`; Room uses `nameKey`, `sortOrder`, `contentHash`,
    `providerName`, `httpHeaders`, `drmConfig`, `manifestType`, `categoryId` + FTS. `isRadio`,
    `drmScheme`, legacy version/deleted and some Windows-only fields need an explicit preserve/drop/
    Windows-only-extension decision; must not silently lose currently rendered/playback behaviour.
  - **Sources:** `kind→type`, `referer→httpReferer`, `give_up_ms→liveTuneTimeoutSecs`, user agent,
    provider, sync, prefer-HLS, catch-up-HLS; source-level `catchup_days`, `import_origin`, legacy
    EPG fields require Wave-4/Windows-only mapping. Legacy `sources` + `profiles` etc. no FK in
    legacy, but Room has `profile_source` + stronger FKs. `CatalogSourceDescriptor` `CatchupDays`,
    `GiveUpMs`, `DirectSource`, etc. must be preserved or recorded as dropped, not assumed.
  - **VOD:** `VodTitle` legacy `vod_titles` has `genres_json`, `provider_name`, `category_name`,
    `streamUrl`, `added_at_ms`, `episodes_synced_at`, `VodKind`; Room movies/series fields are
    narrower (series has no `streamUrl`, movie no `genresJson`, etc.). `VodEpisode` legacy has
    `nativeId`, `seriesNativeId`, `stillUrl`, `airDate`, `sortKey`, `nameSearch`; Room has local
    `seriesId`, `seasonId`, `remoteId`, `imageUrl`, `airDateMs`, derived keys; `airDate` conversion
    (string vs epoch ms), series/season creation, remote→local ids, category remote/name mapping,
    `sortOrder`, `nameKey`, `titleSignature`, `canonicalTitle`, `parsedYear`, `contentHash` need
    verified transforms. `vod_incoming_*` are `temp` staging, not persistent; any replacement must
    remain transactional and documented.
  - **Scope ordering:** `SqliteSourceRepository` spans Catalog + EPG + Windows-only fields; do not
    constructor-switch it piecemeal. `CatalogWriter`, `SqliteVodWriter`, `SqliteVodQuery`,
    `SqliteChannelQuery`, `SqliteCategoryQuery`, `SqliteCatalogStats`, importers, rollback and
    `CatalogImportSession` must move **together per flow**. No legacy fallback; `CatalogWriter`
    currently writes legacy `epg_programmes`, `vod_*`, `channels`, etc.; legacy `vod_incoming_*`
    staging must be replaced for migrated flows.
  - **Concrete porting order within Catalog (proposed, not done):** implement schema-mapping tests
    first; add documented Windows-only extension columns/tables only where currently rendered or
    written behaviour has no Room field; port source + category + channels + `CatalogWriter` +
    `CatalogImportSession` + rollback + readers/stats; then VOD + all importers + staging/prune +
    query + FTS + `MobileFlow`; prove per importer and run full suite. This does not permit
    releasing read-only/write-only partial states.
- **Two database files during the transition.** Accepted in ADR-001. No consumer may mix files inside
  one functional flow.
- **No new table for Wave 1.** `windows_meta.active_profile_id` stores the active profile; other
  Windows-only tables are defined by their wave (ADR-007).

### Wave 2 checkpoint (branch `wave2-catalog`; not a completed wave)

**Schema.** `MobileDatabase.SchemaVersion=2`; `MobileMigrations` version 2 adds **Windows-only**,
FK-linked `ON DELETE CASCADE` tables/extensions, Room v57 untouched; version1→version2 test. Added
`windows_source_extensions`, `windows_source_epg_extensions`, `windows_channel_extensions`,
`windows_movie_extensions`, `windows_series_extensions`, `windows_episode_extensions`. Fields include
source `originalKind`, `urlWasNull`, `importOrigin`, `updatedAtMs`, `catchupDays`, `originalGiveUpMs`,
EPG caches/config, channel `nameSearch`, `sortKey`, `isRadio`, `versionMs`, `versionDevice`, `deleted`,
`drmScheme`, movie `nameSearch`,`sortKey`,`providerName`,`genresJson`, series `nameSearch`,`sortKey`,
`providerName`,`streamUrl`, episode `nameSearch`,`sortKey`,`airDateOriginal`. Details and explicitly
proposed rather than proven mappings: `catalog-field-matrix.md`.

**Conversions.** `CatalogConversions`, `MobileContentHash`, `KotlinJavaHash`; tested `nameKey`,
`nameSearch`, `sortKey`, source kinds, `url`, `airDate→airDateMs`, invalid + original date handling,
`give_up_ms→liveTuneTimeoutSecs` (+ original ms), content-hash construction; Java/Kotlin reference
vectors. Conversion `AirDate` ISO→UTC midnight + original; integer; `GiveUpMs` `ceil` + no shortening;
`sort_key→sortOrder` explicitly **not** silently converted; `drm_scheme→drmConfig` explicitly not
assumed; `native_id→remoteId` + series scoping; `seriesNativeId→seriesId`; `name_search→nameKey` +
FTS; source `kind→type`. 

**Tests.** Full solution `dotnet test OwnTV.Windows.sln` **563/563**; recorded run was `563/563`
after re-running one known unrelated intermittent test; `dotnet build` `0/0`. Branch commit `a191ac7`;
pushed `wave2-catalog`. No `main` merge.

### Checkpoint update — Etapa A + partial Etapa B (branch `wave2-catalog`)

- **Etapa A (commit `e98a8cb`):** `MobileCatalogSource`; `MobileCatalogImportSession`.
  Source matching + uniqueness + source type + original kind + URL null + provider + catchup +
  `give_up_ms`, `liveTuneTimeoutSecs`, `updatedAtMs`, `importOrigin`, `catchupDays`, EPG extension;
  `profile_source`; category + channel; `remoteId`; id preservation; conflict update + version; `name`,
  `providerName`, `nameKey`, `nameSearch`, `sortKey`, `sortOrder`, `contentHash`, `categoryId`, `catchup*`,
  `epg`, `direct`, `DRM`, `isRadio`, `version`, `deleted`, FTS; injected failure atomic rollback; no app.
- **Etapa B (commit `c322585`):** `MobileEpisodeMerge` + `ShouldRefreshEpisodes`;
  `MobileSeriesRepository.ApplyEpisodesAsync` + `WriteM3uEpisodesAsync`; `MobileEpisodeStills`;
  `MobileContentHash.M3uEpisodesHash`, `M3uSeries`; id + remote/season match + airDate + no-op + stale +
  duplicate + `episodesSyncedAt` + FTS + seasons + inserted extras + ordering tests.
- At checkpoint **585/585**; build `0/0`. Branch pushed `wave2-catalog`.
- **`MobileVodWriter` checkpoint (commits `6701742`, `2b917d9`):** atomic
  replace/upsert/section/episodes/delete; `movies`/`series`/`seasons`/`episodes`; source+remote ids;
  id + relationship + ordering + `nameKey` + `contentHash` + `titleSignature` + `canonicalTitle`
  fields where supplied/preserved; insert/update + no-op + stale + prune + replace; remote matching;
  season + episode; `airDateMs` + original + `airDate` conversion + incoming-null preserve; `imageUrl`;
  `EpisodeStills` per series + show art + shared; `providerName` + `genresJson` + `streamUrl` +
  episode extras; `episodesSyncedAt`; FTS; rollback + retry; other-source + per-kind scope;
  `CatalogShrink`; tests + Mobile checks. `m3u`, `xtream`, `stalker` still need importer feeding it.
  Failed prototype was removed; failed probes are not counted as completed milestones.
- Full solution `dotnet test OwnTV.Windows.sln` **590/590** (final recorded green run; intermittent
  unrelated `VodDownloadServiceTests.SessionLimitBacksOffThenRetries` can fail on some full-parallel
  runs, passes isolated + re-run); build `0/0`; pushed `2b917d9`.

### Checkpoint — atomic per-source `MobileCatalogUnitOfWork` (commit `39ac8ea`)

- `PromoteSourceAsync`; source + `profile_source` + Live + VOD + seasons + episodes + categories +
  Windows extensions + FTS + replacement/prune + `sourceMerge` + `merge` + `metadata`; `replaceVod`;
  `replaceLive`; `pruneVod`; `preserveProviderConfig`; `channelNameCleanup`.
- Source id rebinding for staged `VodTitle` + `VodEpisode`; remote ids + per-series scope; provider;
  shared source; live + VOD; id + relationship checks.
- Single `MobileTransactions.RunAsync`, one `SqliteConnection`; nested savepoint-safe; **no nested
  independently committed transaction**; no network/parsing; staged in-memory input; no `TEMP`
  visibility confusion; `MobileFlow` only after outer commit.
- Full atomic original restoration + injected metadata/promotion failure + no partial + no orphan FTS;
  retry; per-kind; source + Live + VOD + episode + merge; other data/source safe. Full solution
  **592/592**; pushed `wave2-catalog`.
- Scope clarified: `MobileVodWriter.ReplaceSourceAsync` is **VOD-only**; complete source replacement
  is `MobileCatalogUnitOfWork.PromoteSourceAsync`. `MobileCatalogUnitOfWork` is **not** called
  `CatalogWriter` because actual provider importer/`LegacySourceMerge`/staging wrappers remain.

### Checkpoint — real provider importers on MobileDatabase (branch `wave2-catalog`)

- `MobileXtreamCatalogImporter` compiles and is tested end-to-end (Live + Movies + Series, optional
  eager `fetchSeriesEpisodes`, on-demand `ImportSeriesEpisodesAsync`): provider reads happen before
  promotion; source identity is base URL + username; existing `catchupDays`/`GiveUpMs` are read back
  (`windows_source_extensions.originalGiveUpMs` preferred over `sources.liveTuneTimeoutSecs`).
  `ConvertXtreamEpisodes` mirrors the verified Mobile conversion: air dates become `yyyy-MM-dd`
  (Room `airDateMs` is therefore UTC midnight — see `catalog-field-matrix.md`), and pictures reused
  within one series or used as show art are dropped. Series sync invalidates `episodesSyncedAt`
  unless episodes were fetched, in which case it marks them synced — inside the promotion `merge`.
- `MobileStalkerCatalogImporter` (Live) reuses the legacy native-id hash (`epgKey#hash`), the
  `stalker:<id>\n<cmd>` stream reference and `ResolveLogoUrl`; `BuildNativeId` became `internal
  static` on the legacy importer for reuse. `MobileStalkerVodImporter` mirrors the legacy rules:
  portal walk outside the transaction, empty catalog leaves the library intact, `ReplaceExisting:
  false` ensures/merges the source without writing titles, per-kind prune only when both kinds were
  synced. Its on-demand episodes go through `applyEpisodes` with `EpisodeStills` filtering and
  season rows materialized/linked.
- **Decision (documented deviation from legacy `SqliteVodWriter.PruneAsync`):** a titles-only
  (lazy-episode) sync never prunes stored episodes (`pruneEpisodes: false`); Mobile/Xtream/Stalker
  episode removal happens only in `applyEpisodes`. Live replacement likewise requires a non-empty
  incoming list, so an empty portal/playlist response never wipes the previous list.
- Source unification: `MobileStalkerSources.RepairAsync` and `MobileM3uSources.RepairAsync` group
  split `vod-stalker*`/`vod-m3u` sources by portal/playlist key and merge them (promoting a
  legacy-only source in place) in one transaction via `MobileLegacySourceMerge`. The same legacy
  merge now runs inside `MobileStalkerVodImporter` and `MobileM3uPlaylistImporter` promotions.
- **Decision:** `XtreamCatalogRollback` snapshot/restore is superseded on MobileDatabase — the
  single promotion transaction restores the original state atomically on any failure (verified by
  injected-failure + cancellation tests, retry included). The legacy snapshot machinery remains only
  for the not-yet-migrated legacy flows.
- Tests: `MobileXtreamCatalogImporterTests` (3), `MobileStalkerCatalogImporterTests` (4),
  `MobileSourceRepairTests` (3). Full solution **616/616**; build 0 warnings/0 errors.

### Checkpoint — Mobile read layer + coordinated consumer wiring (branch `wave2-catalog`)

- **Read layer implemented on MobileDatabase only:** `MobileSourceRepository` (`ISourceRepository`,
  incl. provider/EPG config + scope + EPG logo mapping by key), `MobileCategoryQuery` +
  `MobileCategoryVisibility` + `MobileSourceFilterStore` (LIVE categories; regex/show-hidden
  preferences in `windows_meta` under the legacy keys), `MobileChannelQuery` (keyset paging over
  extension `sortKey`, folded LIKE search over `nameSearch`, EPG keys/guide/Stalker-id mapping,
  `syncLive` gating, deleted-channel hiding), `MobileCatalogStats`, and `MobileVodQuery` +
  `MobileVodVisibility` (per-kind sync gating, category/search/orderings/paging, regex+kids
  exclusion by category name, Favorites/History via Room `favorites`/`watch_history` joins by row
  id, episode reads with original air-date strings).
- **Semantics decision:** the Windows port contracts (ordering enums, keyset cursor, folded LIKE
  search, visibility) are preserved on Room + Windows-extension storage. The Room FTS4 tables
  (trigger-synchronized, see final-verification checkpoint below) remain the search path of the
  Mobile DAOs; the ports keep their stable semantics. Hidden/locked user-data state was resolved
  by the coordinated Wave-3 anticipation in that checkpoint.
- **Consumer wiring:** `AppServices` now constructs only Mobile Catalog components (queries,
  `MobileVodWriter` as `IVodWriter`, M3U/Xtream/Stalker Mobile importers, repairs, clear/delete,
  source-filter store) and links new sources to the current profile. Audit: zero legacy Catalog
  constructions remain in `OwnTV.Desktop.App`/`OwnTV.Application`; legacy Catalog classes survive
  only as unreachable implementations (deletion is Wave 7). EPG programme storage (Wave 4),
  user-data stores (Wave 3) and settings stores (Wave 6) are separate flows and remain legacy by plan.
- **M3U coverage (explicit):** Live, Movies, Series, Seasons, Episodes —
  `MobileM3uPlaylistImporterTests` + `MobileCatalogAcceptanceTests.M3u_FullLifecycle_*`;
  incremental add/remove + repeated-import id stability — acceptance lifecycle;
  staging/promotion/rollback — acceptance injected-failure snapshot/restore + retry, plus
  `MobileCatalogUnitOfWorkTests`; VOD-only entry (`IVodImporter`/`ImportVodAsync`, Live ignored) —
  acceptance `M3uVodOnly_*`. Xtream/Stalker equivalents: `MobileXtreamCatalogImporterTests`
  (incl. `SyncRemainderAsync` deferred-series flow in acceptance), `MobileStalkerCatalogImporterTests`.
- **Sync decisions coherence (verified against Mobile semantics):** titles-only syncs never prune
  episodes (`pruneEpisodes: false`) — episode removal belongs to `applyEpisodes`, matching the
  lazy Xtream/Stalker models; the legacy `SqliteVodWriter` episode prune is intentionally not
  carried over. Empty portal/playlist responses preserve the existing library (legacy Stalker
  guard, also applied to Live replacement). Episode identity is `remoteId` else
  `(seasonNumber, episodeNumber)` (`MobileEpisodeMerge`). Incremental sync = upsert + per-kind
  prune of kinds present in the promotion, guarded by `MobileCatalogShrink` — as in Mobile.
- Tests: `MobileCatalogQueryTests` (5), `MobileVodQueryTests` (4), `MobileCatalogAcceptanceTests`
  (5, incl. reflection audit for zero `StorageDatabase` dependency). Full solution **630/630**
  (629 in the parallel run + known-intermittent `SessionLimitBacksOffThenRetries` passing isolated);
  build 0 warnings/0 errors.

### Checkpoint — final verification: FTS4, user-data coordination, dependency audit (branch `wave2-catalog`)

- **FTS4/FTS5 clarification (correction):** Room v57 defines four external-content **FTS4** tables
  (`channels_fts`, `movies_fts`, `series_fts`, `episodes_fts`, `USING FTS4`, unicode61 where Room
  specifies it) kept consistent by Room's own `room_fts_content_sync_*` triggers — there is no
  FTS5 anywhere in the schema, and no FTS4→FTS5 substitution was made. Writers never touch the FTS
  tables directly; triggers maintain them inside the same transaction, so rollback cannot desync
  them. `MobileFtsSyncTests` proves schema shape (4 tables, 4 triggers each) + insert/update/
  delete/rollback consistency for all four indexes. Earlier "FTS5" wording in this file was wrong
  and is corrected above.
- **User-data dependency found and resolved by coordinated anticipation (no legacy fallback):**
  `MobileVodQuery` reads favorites/history from Room tables, so the write side had to move too.
  `MobileVodLibraryStore` is wired in `AppServices`: favorites/history use Room
  `favorites`/`watch_history` by catalog row id (the exact rows the query joins); hidden, locked
  categories, string-keyed progress, metadata and settings use new Windows-only tables
  (`windows_vod_*`, migration **v3**, `SchemaVersion` 3) preserving legacy string-key semantics.
  `MobileWatchHistoryStore` (denormalized live recents, `windows_watch_history`) and
  `MobileChannelFavoriteStore` (Room `favorites` LIVE) migrated likewise. `MobileVodQuery` now
  applies hidden + locked filtering itself. `MobileVodLibraryStoreTests` proves write→read
  consistency for favorites, history, hidden, locked (incl. session unlock), progress, metadata
  and settings. Remaining Wave 3: Room-native progress/metadata/downloads tables and legacy-data
  relink; downloads store stays legacy but is self-consistent (rows keyed by item-key string,
  written and read through the same store).
- **Dependency audit (final):** no DI container or service locator exists (manual composition in
  `AppServices`); zero legacy Catalog instantiations anywhere in `src` outside the legacy
  implementation projects themselves (`Infrastructure.Storage`/`Infrastructure.Catalog` legacy
  classes, now unreachable from the app); `StorageDatabase` is referenced outside those projects
  only by `App.xaml.cs` (construction) and `AppServices` (property/ctor), where every surviving
  legacy store belongs to a future wave (settings Wave 6, EPG Wave 4, recordings Wave 5, sync
  Wave 6, downloads/trending self-consistent stores). No execution path in the app can reach a
  legacy Catalog component; physical deletion remains Wave 7.
- **Series import vs Mobile (confirmed):** Xtream/Stalker catalog syncs are titles-only with lazy
  on-demand episodes (`episodesSyncedAt` invalidation instead of pruning), exactly like the Mobile
  core; M3U writes episodes inline from the playlist (`writeEpisodes` equivalent with seasons
  materialized). Legacy Windows eager/prune behaviors that diverge from Mobile were not carried over.
- Tests: `MobileFtsSyncTests` (2), `MobileVodLibraryStoreTests` (3). Full solution green (see
  run below); build 0 warnings/0 errors.

### Wave 3 checkpoint — user-data persistence layer (branch `wave3-userdata`, from `39db018`)

- **Room-native progress/metadata:** `MobileVodLibraryStore` progress now uses `playback_progress`
  (episode composite keys resolved to episode rows; orphans skipped/purged) and metadata uses
  `metadata_cache` + `metadata_match`; migration-v3 `windows_vod_progress`/`windows_vod_metadata`
  are superseded (tables kept, no longer read/written). Favorites/history/hidden/locked/settings
  unchanged and still consistent with `MobileVodQuery`.
- **Downloads:** `MobileVodDownloadStore` on Room `downloads` (per-profile, unique per item;
  re-add replaces) + `windows_download_extensions` (migration v4: item key, provider, speed/ETA/
  connections, free-text error, nullable total). File-transfer logic stays in the Windows service;
  only persistence moved. Wired in `AppServices` (replaces `SqliteVodDownloadStore`).
- **Trending:** `MobileTrendingStore` on Room `trending_snapshots`/`trending_items` via
  `TrendingDao` (generation/attempt semantics + Room validation) + `windows_trending_extensions`
  (next-refresh, item logos). Wired in `AppServices`.
- **DAO completeness:** focused CRUD/purge tests for `PlaybackPrefsDao`, `PlaybackQuirkDao`,
  `ContentOrderDao`, `SeriesSortOrderDao`, `TombstoneDao`, `SubtitleDao`, `CustomCategoryDao`
  (`MobileUserDataDaoTests`); purge wired after catalog clear/source-delete in `AppServices`
  (per-source prefs/quirks deletion + Room orphan purges; downloads kept as local files).
- Tests: `MobileUserDataWave3Tests` (7: downloads states/replacement, trending round-trip +
  Room validation, episode progress keys, purge, custom categories, restart persistence, profile
  FK cascades). Full solution **648/648**; build 0/0. Not merged to `main` pending review.
  Remaining for Wave 3 closure: local-sync tombstone/merge integration (Wave 6 by plan) and
  Windows consumer adoption of prefs/ordering/custom-category/subtitle persistence.

### Wave 3 final-verification checkpoint (branch `wave3-userdata`; pending approval)

- **Metadata title:** Room `metadata_cache.title` is a display field only — no DAO query filters,
  orders or matches by it (matching uses `key` + `metadata_match.tmdbId`; Windows `VodMetadata`
  has no title field and the UI shows catalog titles). Saves now resolve the **catalog title** by
  (kind, sourceId, remoteId) and fall back to the item key only when the title row is gone, so the
  cache row is semantically faithful without affecting search, presentation or matching
  (`MobileUserDataWave3Tests.Metadata_SaveResolvesCatalogTitle_WhenTitleAvailable`).
- **Downloads lifecycle (Room model):** re-adding a completed download replaces the
  (profile,type,item) row + extension; deleting a catalog source keeps download rows and local
  files; deleting a download row or the profile cascades rows/extensions in DB but **never deletes
  local files**; a `Running` row persists across restart and `VodDownloadService.InitializeAsync`
  re-queues it (service logic unchanged, Windows-specific by design).
- **Episode progress resolution:** identical episode `remoteId`s in different series/sources
  resolve to distinct rows (composite key + catalog join, never by remoteId alone); incremental
  reimport preserves surviving episode rows and their progress; a removed+recreated episode gets a
  new row id and its old progress is orphaned/invisible — global `purgeOrphans` deliberately
  excludes EPISODE rows (faithful to the ported Room SQL), and `PurgeSnapshotOrphanAsync` is the
  episode cleanup path. No accidental cross-episode association is possible.
- **Dependency audit:** zero constructions of legacy user-data stores
  (`SqliteVodLibraryStore`/`SqliteVodDownloadStore`/`SqliteTrendingStore`/`SqliteWatchHistory`/
  `SqliteChannelFavoriteStore`) anywhere in `src` outside their own legacy implementation files;
  remaining `Sqlite*` constructions in `AppServices` belong exclusively to Waves 4–6
  (EPG/settings/recordings/sync). Wave 3 persistence layer is complete pending approval;
  sync tombstone/merge integration (Wave 6), screen adoption of prefs/ordering/subtitles, and
  legacy deletion (Wave 7) remain out of scope as planned.

### Wave 4 checkpoint — EPG persistence port (branch `wave4-epg`, from `39e4aef`)

- **Room-native EPG:** `MobileEpgStore` promotes each batch in one transaction (epg_channels
  created for seen channels, programmes upserted by natural key preserving ids, catch-up URLs in
  `windows_programme_extensions`, 7-day prune, `epg.lastUpdatedMs` in `windows_meta`); network/
  parsing stay outside the transaction. `MobileProgrammeQuery` preserves the guide contract
  (overlap window, key filter, `EpgPriority` feed priority in `ListAsync`).
- **Feeds:** `MobileEpgFeedStore` on `windows_epg_feeds` (migration v5) mirrors legacy semantics
  exactly — negative ids, sort-order priority, merge remap across programmes+channels, linked
  removal cascades. Feed programmes live in Room tables under the negative feed id.
- **Settings:** `MobileEpgSettingsStore` on `windows_meta` (`epg.*`, `stalker.mac.*`, legacy
  validation/clamps). Per-source EPG config already lived in `windows_source_epg_extensions` (Wave 2).
- Dedicated `epg-traceability-matrix.md` created. Tests: `MobileEpgTests` (6). Full suite
  **659/659**; build 0/0. Not merged pending approval. Remaining: none for the persistence
  layer; Wave 5 (recordings/reminders) next after approval.

### Wave 5 checkpoint — recordings persistence (branch `wave5-recordings`, from `cf913b3`)

- **Room-native recordings:** `MobileRecordingStore` (`IRecordingStore` + `IReminderFireStore`) and
  `MobileRecordingScheduleStore` on `recordings`/`recording_rules`/`programme_reminders` via the
  Wave-0 DAOs. One-off capture schedules and their recordings are the same Room row (Scheduled →
  Recording → Completed/Failed/Refused); the port exposes capture schedule ids negated (documented
  store encoding, decoded internally) because Room id spaces are per-table. Scheduled rows are
  invisible to recording reads until the engine starts them (legacy two-table semantics).
- **Decisions:** `reminder_fired` one-shot dedupe cannot be expressed by `programme_reminders`
  (rows persist after firing), so it stays Windows-only (`windows_reminder_fired`, migration v6);
  `tv_provider_programs` has no Windows consumer (Android TV surface) — schema/DAO preserved,
  functional port excluded with justification in `traceability-matrix.md`. DB deletions (source,
  profile, download/recording rows) cascade in Room tables only — local files are never deleted
  by persistence operations. EPG time shifts/deletions do not mutate reminder/recording snapshots.
- Wired in `AppServices` (both stores + manager/engine unchanged); audit: zero legacy recording
  store constructions outside `Infrastructure.Storage`. Tests: `MobileRecordingTests` (6) incl.
  engine lifecycle, refusal error text, overlapping captures, restart recovery, reminder dedupe
  across restart, EPG-change resilience, source/profile cascades with file preservation, rules +
  reminder DAO completeness. Full suite **670/670** (669 parallel + known intermittent passing
  isolated); build 0/0. Not merged pending approval.

### Wave 7 checkpoint — cleanup (branch `wave7-cleanup`, from `5f569ce`; integrated into `main` at `7ef0fb3`)

- **Shared code relocated first (W7-1):** catalog contracts to `CatalogContracts.cs`; Stalker
  `ResolveLogoUrl`/`BuildNativeId` into `MobileStalkerCatalogImporter`; `Kind`/`Normalize` into
  `MobileStalkerSources`.
- **Coverage ported before removal (W7-2):** 50k scale gate + >999-key programme query on Mobile
  paths; service suites (downloads/trending matcher/pin/paging) re-pointed to Mobile stores;
  M3U header EPG URLs, duplicate naming, failing-stream semantics, name-cleanup identity; Xtream
  password whitespace; `MobileCatalogWriter.ClearAsync` fact; feed backup JSON without local link;
  parser/collector facts preserved DB-free. Bridge-only and legacy-migration suites deleted with
  their classes (channel-favorites→facts bridge intentionally absent since Wave 3, recorded).
- **Removed (W7-3/W7-4/W7-6):** legacy catalog graph (writers, session, importers, rollback,
  merges/repairs), all 30 dead `Sqlite*` stores (28 + `SqliteVodWriter`/`SqliteSourceRepository`),
  legacy `CategoryVisibility`/`VodCategoryVisibility`, then `StorageDatabase` + legacy
  `Migrations.cs` + test `TempDatabase`. `CatalogText`/`CatalogConversions`/`SqliteProfileRepository`
  kept by decision (shared/Mobile-backed; names unchanged per approved D4/D5).
- **Startup cutover (W7-5):** `App.OnStartup` no longer constructs/migrates any legacy database —
  `MobileDatabase` migration inside `AppServices.CreateAsync` is the only initialization, with the
  same log + dialog + shutdown on failure. `owntv.db` is never created or opened in production;
  pre-existing files on user disks are left untouched. `MobileDatabase` name kept (Room-parity
  abstraction; renaming judged churn without benefit).
- **Final audit:** zero code references to `StorageDatabase`/`owntv.db` in `src/` (doc comments
  only); the only `Sqlite*` construction left is Mobile-backed `SqliteProfileRepository`.
  Suite **602/602** (≈93 legacy-only tests removed with their classes; intermittent download
  test passes isolated); build 0/0. Approved and integrated into `main` at `7ef0fb3`;
  revalidated there (602/602, build 0/0).

### Wave 6 checkpoint — settings/sync persistence (branch `wave6-settings-sync`, from `cf913b3`)

- **Settings:** all eight legacy stores ported to `Mobile*` implementations on `windows_meta` with
  byte-identical keys/formats/defaults/validation (incl. corrupt `general.values` JSON still
  throwing). `MobileGeneralSettingsStore` serializes writes through one gate with atomic
  `UpdateAsync` read-modify-write; `MobileNetworkSettingsStore` composes over it (no lost updates
  under concurrent general/network edits, covered by tests). Grouped writes
  (PlaylistPreferences cleanup pair, SourceConnectionTest four keys) are single transactions now.
- **Sync:** `windows_sync_devices/agreements/nonces/facts` (migration **v7**) mirror the legacy
  tables/constraints exactly; `MobileSyncStateStore`/`MobileSyncPayloadStore`/`MobileSyncSettings`/
  `MobileDeviceIdentity` preserve protocol semantics (both wire contracts unchanged — `Sync.Local`
  untouched). Device identity is clean-slate: new GUID in `windows_meta`, stable across restarts;
  peers must re-pair (documented; no legacy data imported). `TombstoneDao`, `sync_facts.deleted`
  and `core:tomb:` facts remain separate mechanisms — no bridges added.
- Wired in `AppServices` (constructions + `SaveGeneralSettingAsync` via gated `UpdateAsync`;
  proxy/dns saves refresh the general cache). Audit: zero legacy settings/sync store constructions
  outside `Infrastructure.Storage`. Tests: `MobileSettingsSyncTests` (9). Full suite **683/683**;
  build 0/0. Not merged pending approval.
- **Final verification (pre-merge):** trigger-injected mid-transaction failures prove real rollback
  for grouped PlaylistPreferences/SourceConnectionTest writes; handler-level tests against the
  Mobile stores prove both wire contracts (legacy pairing + signed export/import; bad signature
  does not burn the nonce, replay rejected; Core query-string canonicalization ignored, ±5 min
  window enforced); `PairingStateTests` cover PIN burning/expiry/stop; nonce concurrency has
  exactly one winner; partial-failure reconvergence proven between two Mobile payload stores.
  Existing `Sync.Local.Tests` LWW/policy/prune coverage reused unchanged. Suite **694/694**.

### Wave 4 final-verification checkpoint (branch `wave4-epg`; pending approval)

- **Timezone (Europe/Lisbon):** storage is epoch-ms (UTC instants), so DST transitions are exact:
  spring-forward chained programmes across the 01:00→02:00 gap, fall-back programme spanning both
  occurrences of the repeated hour, midnight-crossing programme, and strict interval boundaries
  (`start < to`, `stop > from`) all proven against `EpgDao` previous/upcoming + window queries.
- **Concurrency:** promotions serialize per source/feed (process-local gate) and a per-source
  fetched-at stamp in `windows_meta` makes a late-finishing stale batch a no-op (no overwrite, no
  prune) — demonstrated with sequential stale-after-newer and parallel distinct-channel batches;
  atomicity unchanged (single transaction).
- **Feed integrity:** negative-id isolation across feeds/sources, delete isolation (programmes +
  channels of the deleted feed only), restart persistence, and `contentHash=0` compatibility
  (dedupe is by natural key; re-apply idempotent) all proven. Legacy audit re-run: zero legacy
  EPG store constructions in `src` outside the legacy implementation files; every `EpgDao`
  method is mapped in `epg-traceability-matrix.md`.

### Wave 2 completion (approved 2026-12-11; integrated into `main`)

All Wave 2 acceptance criteria met: Room v57 schema preserved (FTS4 included), Windows extensions
versioned (migrations v2–v3), M3U/Xtream/Stalker importers + atomic per-source promotion, full
read layer, `MobileFlow`, app consumers on `MobileDatabase`, zero Catalog dependencies on
`StorageDatabase` in app execution paths, 635/635 tests. The anticipated Wave-3 slice
(favorites/history/hidden/locked/watch-history/channel-favorites + string-keyed progress/metadata)
is **complete and must not be re-counted as Wave 3 pending**; Wave 3 retains Room-native
progress/metadata/downloads, content ordering/custom categories/playback prefs, legacy relink and
orphan purge. Search distinction documented above stands (FTS4 DAO search vs folded-LIKE ports;
no equivalence claimed). Legacy classes stay until Wave 7.

### Remaining for Wave 2 completion (superseded by completion above; kept for history)

**Implemented standalone + wired in `AppServices` (Wave 2 Catalog flows):** `MobileCatalogUnitOfWork`, `MobileCatalogSource`, `MobileCatalogImportSession`
(source/category/channel), `MobileVodWriter` (movies/series/seasons/episodes, insert/update + prune +
replace + staging-internal transaction), `MobileSeriesRepository`, `MobileEpisodeMerge`,
`MobileEpisodeStills`, FTS + id + atomicity + `MobileVodWriter` tests,
`MobileM3uPlaylistImporter`, `MobileXtreamCatalogImporter`, `MobileStalkerCatalogImporter`,
`MobileStalkerVodImporter`, `MobileLegacySourceMerge`, `MobileStalkerSources`/`MobileM3uSources`
repair flows; all three provider importers feed `MobileCatalogUnitOfWork` (network/parsing outside
the transaction; injected-failure/cancellation rollback + retry tested per provider).
**Read layer:** `MobileSourceRepository`, `MobileCategoryQuery`/`MobileCategoryVisibility`/
`MobileSourceFilterStore`, `MobileChannelQuery`, `MobileCatalogStats`, `MobileVodQuery`/
`MobileVodVisibility` — all MobileDatabase-only, wired in `AppServices` for every Catalog flow
(importers, repositories, queries, stats, visibility). Zero legacy Catalog constructions remain in
the desktop composition root.

**Not implemented/validated yet:** deletion of the now-unreachable legacy Catalog classes
(`CatalogWriter`, `CatalogImportSession`, `SqliteVodWriter`, `SqliteVodQuery`, `SqliteChannelQuery`,
`SqliteCategoryQuery`, `SqliteCatalogStats`, `SqliteSourceRepository`, legacy importers,
`XtreamCatalogRollback`) — Wave 7 removal; remaining Wave 3 user-data work (Room-native
progress/metadata/downloads tables, legacy-data relink by stable keys — the coordinated slice
above already keeps Catalog reads/writes on one DB); Wave 4 EPG store/programmes; Wave 6
settings stores. **Catalog consumers in the app no longer depend on legacy `StorageDatabase`**;
the old DB remains only for those later waves. No legacy fallback added.

## Next steps - Wave 2 (Catalog, one complete unit) — **done (approved 2026-12-11)**

All four steps above were completed and verified before approval (see checkpoints). Next: **Wave 3**
(Room-native progress/metadata/downloads, content ordering/custom categories/playback prefs/quirks,
legacy-data relink, orphan purge) per `migration-plan.md`; favorites/history/hidden/locked/watch-history
were already completed early in Wave 2 and are not Wave 3 pending.

## History

| Date | Event |
|---|---|
| 2026-12-11 | Initiative started; Mobile source pinned to `core-1.0.72`; architecture and waves approved. |
| 2026-12-11 | Wave 0 complete: schema, entities, converters, DAOs, bulk insert, tests, docs, report; full suite green. |
| 2026-12-11 | Plan revised (Flow + catalog boundaries); Wave 1 Profiles migrated and validated; **530/530**. |
| 2026-12-11 | Flow verified for WITHOUT ROWID, REPLACE, truncate, SAVEPOINT, rollback, commit, multi-connection, callbacks; after-commit WAL + invalidation triggers; **538/538**. |
| 2026-12-11 | **Wave 2 (Catalog) complete and approved**: importers, read layer, wiring, FTS4 verification, coordinated user-data slice (migration v3), dependency audit; **635/635**; integrated into `main`. Wave 3 next. |
| 2026-12-11 | Wave 3 on `wave3-userdata`: Room-native progress/metadata, downloads + trending persistence (migration v4), orphan purge wiring, DAO completeness tests; **648/648**; not yet merged pending review. |
| 2026-12-11 | **Wave 3 (User Data) complete and approved**: final verification (metadata catalog title, downloads lifecycle incl. file preservation on delete, episode composite-key progress + Mobile purge semantics); **653/653**; integrated into `main` at `08f5002`. Wave 4 (EPG) next. |
| 2026-12-11 | **Wave 4 (EPG) complete and approved**: atomic Room EPG promotion, feeds/settings, fetched-at concurrency guard, Lisbon DST + feed-integrity verification, 38-method `EpgDao` matrix; **664/664**; integrated into `main` at `8d7b774`. Wave 5 (Recordings) next. |
| 2026-12-11 | **Wave 5 (Recordings) complete and approved**: Room-native recordings/rules/reminders, migration v6, encoded capture ids, reminder dedupe, orphan purge, download/recording file preservation; pre-merge verification (v5→v6 on populated DB, restart-before-start, cancellation); **674/674** on `main`; integrated at `e595be2`. Wave 6 (Settings/Sync) next. |
| 2026-12-11 | **Wave 6 (Settings/Sync) complete and approved**: windows_meta settings (legacy-exact formats, gated atomic RMW), windows_sync_* (migration v7), clean-slate identity, both wire contracts preserved; pre-merge verification (real rollback, HMAC/nonce ordering on both handlers, pairing lifecycle, reconvergence); **695/695** on `main`; integrated at `f8803cf`. Wave 7 (Cleanup) next. |
| 2026-12-11 | Wave 7 implemented on `wave7-cleanup`: shared contracts/helpers relocated, coverage gaps ported (50k scale, service suites, importer nuances), legacy catalog graph + 30 dead stores + `StorageDatabase`/`Migrations`/`TempDatabase` removed, startup cutover to `owntv-core.db` only; **602/602**; pending approval. |
| 2026-12-11 | **Wave 7 (Cleanup) complete and approved**: single persistence (`owntv-core.db`), zero legacy references in `src/`, suite mapped 695→602 (legacy suites removed with Mobile equivalents in place, +11 new Mobile facts); **602/602** on `main`; integrated at `7ef0fb3`. **Port finished (Waves 0–7).** |
| 2026-12-30 | **Room v58 alignment (Core 1.0.73)**: Windows migration v8 adds `local_file_progress` (exact 57→58 SQL), `SchemaVersion` 8 with reference meta 58/hash stamped only after migrating; `MobileSchemaHealer` (drift probe + missing FTS/non-unique-index recovery, unique indexes untouched); `LocalFileProgressStore` port (90-day retention, 5 s/2 s thresholds, resume size+recency; `ObserveAsync` is a snapshot read, not a reactive Flow, and `Enqueue` has no lifetime cancellation). Validated on temp DBs only (Storage 483/483); Room v59 (Core main, untagged) out of scope. |
