# Wave 0 report — Mobile database parity (Room v57) foundation

> Date: 2026-12-11. Scope: **Wave 0 only**. No consumer was migrated and no existing feature changes.

## 1. Reference

- Source repository: OwnTV_Core tag `core-1.0.72`, commit `2f5ff5368fd9218511a7632f44a3a97847aca359`.
- OwnTV Mobile depends on `owntvCore="1.0.72"`; the Room database class is `OwnTVDatabase`, package
  `tv.own.owntv.core.database`, **version 57**.
- Authoritative schema snapshot: `reference/room-57.json` (copied byte-for-byte; not reinterpreted).
- Reference identity hash recorded in `windows_meta`: `da12474fdb9815f56bde8a16207cb262`.
- Windows schema file: `owntv-core.db` (`MobileDatabase`); existing `owntv.db` untouched.
- Windows schema version: `1`. Room reference version: `57`. They are independent (ADR-003).

## 2. Full Room v57 comparison result

Validated by `MobileDatabaseSchemaTests`, comparing the effective database against `room-57.json`
(DDL + `sqlite_master` + `PRAGMA`s + FTS behaviour + constraints):

| Aspect | Result |
|---|---|
| **Entities** | **38 of 38.** 34 application tables + 4 FTS4 tables; **no views**. |
| `CREATE TABLE` | Identical to reference `createSql`, per table, after whitespace normalization. |
| Columns | Per-column `PRAGMA table_info` match: name, affinity type, `NOT NULL`. PKs, FKs, `ON DELETE`/`ON UPDATE`, defaults and `AUTOINCREMENT` are covered by the exact `CREATE TABLE` equality. |
| **Indexes** | Every `indices[].createSql` reproduced verbatim: **98 indexes** in total (78 non-unique + 20 unique), counting all indexes Room declares per entity. Compare against the reference list at any time. |
| FTS4 tables | `channels_fts`, `movies_fts`, `series_fts` with `tokenize=unicode61`, `content=<table>`; `episodes_fts` with **default tokenizer**, `content=episodes`. All `CREATE VIRTUAL TABLE` statements reproduced. |
| Content-sync triggers | All **16** `room_fts_content_sync_<fts>_{BEFORE_UPDATE,BEFORE_DELETE,AFTER_UPDATE,AFTER_INSERT}` triggers, original names and bodies. |
| FTS4 behaviour | `unicode61` accent-folding + case-folding verified (`Ação` matches `acao`, `Ação Notícias`, `AÇÃO`); update/delete/update trigger chains verified; episodes keep simple-tokenizer semantics. |
| Constraints | Foreign keys enforced (`PRAGMA foreign_keys=ON`); orphan insert rejected; `ON DELETE CASCADE`, `ON DELETE SET NULL`, `ON UPDATE NO ACTION` per reference; unique indexes reject duplicates (e.g. `channels(sourceId,remoteId)`, profile-scoped item keys, natural keys). |
| Pragmas | `journal_mode=WAL`, `synchronous=NORMAL`, `foreign_keys=ON`, `busy_timeout=5000`, `temp_store=MEMORY`, `PRAGMA user_version`, `PRAGMA application_id`, connection pooling + 15 s timeout (same as legacy `StorageDatabase`). |
| Fresh creation | Schema + `windows_meta` created in one transaction on a **fresh** file only. `MigrateAsync` applies pending `MobileMigrations`, stamps version, **never deletes or recreates an existing file**, refuses a newer version. Re-running `MigrateAsync` keeps data. |
| FTS shadow tables | SQLite-created `*_content`, `*_segments`, `*_segdir`, `*_docsize`, `*_stat` are storage, not entities. |
| `room_master_table` | **Justified exclusion.** Room/Android bookkeeping; the identity hash is preserved in `windows_meta`. |

### Schema generation

`scripts/generate-mobile-schema.ps1` reads `reference/room-57.json` and writes
`MobileSchema.Generated.cs` (34 tables, indexes, FTS tables, triggers, reference version + hash).
Output reproducibility verified (regenerate + diff = no change). The generated file must not be
hand-edited.

### Windows-only additions

One Windows-only table, `windows_meta` (key/value; `db_role`, `core_reference_version`,
`core_reference_identity_hash`, `windows_schema_version`). Everything else matches Mobile. Future
Windows-only tables must go through `MobileMigrations` with justification (ADR-007). No Mobile
structure or logic is duplicated.

## 3. Inventory of implemented components

### Entities (38 + Windows meta)

- **Profiles:** `ProfileEntity`, `SourceEntity`, `ProfileSourceEntity`.
- **Catalog:** `CategoryEntity`, `ChannelEntity`, `MovieEntity`, `SeriesEntity`, `SeasonEntity`,
  `EpisodeEntity`, `ContentHashProjection`, `ChannelNumberProjection`, `CategoryItemCount` (DAO
  projection records are listed under DAOs).
- **User data:** `FavoriteEntity`, `WatchHistoryEntity`, `PlaybackProgressEntity`,
  `ContentOrderEntity`, `CustomCategoryMemberEntity`, `PlaybackPrefsEntity`, `PlaybackQuirkEntity`,
  `SeriesSortOrderEntity`, `UserDataTombstoneEntity`, `DownloadEntity`, `SeriesProgressRow`
  (projection; see `ProgressDao`).
- **Recordings/reminders:** `RecordingEntity`, `RecordingRuleEntity`, `ReminderEntity`,
  `TvProviderProgramEntity`.
- **Catalog backfill:** `CatalogBackfillEntity`.
- **EPG:** `EpgChannelEntity`, `EpgProgrammeEntity`, `EpgChannelIcon`, `EpgChannelName`,
  `EpgProgrammeLite`, `EpgProgrammeText`, `EpgProgrammeTitle`, `EpgHashProjection`.
- **Metadata:** `MetadataCacheEntity`, `MetadataMatchEntity`.
- **Trending:** `TrendingSnapshotEntity`, `TrendingItemEntity`, `TrendingSnapshot`,
  `TrendingCatalogRow`, `SeriesSeasonCountRow`.
- **Subtitles:** `SubtitleCacheEntity`, `SubtitleSelectionEntity`, `SubtitleTimingEntity`,
  `SubtitleLinkEntity`, `LinkedSubtitle`.
- **FTS4:** `channels_fts`, `movies_fts`, `series_fts`, `episodes_fts`.

### DAOs (24) and operations (566 methods; verified name-complete against Kotlin)

`CatalogBackfillDao` 13 · `CategoryDao` 11 · `ChannelDao` 80 · `ContentOrderDao` 13 ·
`CustomCategoryDao` 29 · `DownloadDao` 9 · `EpgDao` 39 · `FavoriteDao` 13 · `HistoryDao` 20 ·
`MetadataDao` 13 · `MovieDao` 64 · `PlaybackPrefsDao` 16 · `PlaybackQuirkDao` 23 · `ProfileDao` 12
(+1 `ProfileDaoExtensions.resolveExistingProfileId`, folded into `ProfileDao.ResolveExistingProfileIdAsync`) ·
`ProgressDao` 21 · `RecordingDao` 17 · `ReminderDao` 7 · `SeriesDao` 82 · `SeriesSortOrderDao` 8 ·
`SourceDao` 27 · `SubtitleDao` 24 · `TombstoneDao` 6 · `TrendingDao` 14 · `TvProviderProgramDao` 7.

Per-DAO `@Query`, inserts, updates, deletes, `@Transaction`, projections and exact SQL are preserved;
a reflection test invokes **every** DAO method and a name-diff script compares against Kotlin. Flow
methods are snapshot reads (ADR-004).

### Support

- `MobileConverters` (9 converters; Kotlin enum → persisted name / pinned `HlsSupport` integer):
  `MediaType`, `SourceType`, `DownloadStatus`, `DownloadReason`, `RecordingStatus`, `RecordingFailure`,
  `TvProviderSurface`, `TrendingSnapshotStatus`, `TrendingAttemptStatus`, `HlsSupport`.
- `MobileText` (`NameKey`, `TitleKey` matching `nameKeyOf` / `RecordingRuleMatcher.fold`; full
  Unicode lowercase; SQLite `LIKE`/`LOWER` fold ASCII only which is why `nameKey` exists).
- `MobileSql`, `MobileReader`, `MobileMappers`, `MobileTransactions` (nested SAVEPOINTs matching
  Room), `MobileMigrations`, `MobileDatabase`.
- `MobileBulkInsert` (`withOptimizedBulkInsert`, `analyzeTables`, `tableIsEmpty`,
  `updateChannelStreamUrls`, `Chunk`, `ChunkFresh`): on an empty table the first eligible writer drops
  **non-unique** indexes (unique indexes stay) and the FTS `AFTER_INSERT` trigger; last writer
  restores the **canonical** Room index set and rebuilds FTS; `ROLLBACK`-safe restore; concurrency
  guarded; cancellation-safe restore. Room's `episodes_fts` exclusion from bulk-eligible FTS tables
  is kept for parity; Android logging/clock/Log calls are dropped. Bulk inserts elsewhere simply
  loop one prepared statement per row inside one transaction; per Kotlin `RoomTransaction`, bulk
  batches must not nest inside `MobileTransactions.RunAsync` when it would hold a savepoint across
  thousands of rows.

## 4. Automated test results

**Build:** `dotnet build OwnTV.Windows.sln` — 0 warnings, 0 errors (warnings-as-errors on).

**Full test suite:** `dotnet test OwnTV.Windows.sln` - **526/526 passed** (repeat runs; see note).

**Mobile-parity tests (`OwnTV.Infrastructure.Storage.Tests`, 243 total, incl. pre-existing):**

| Test file | Covers |
|---|---|
| `MobileDatabaseSchemaTests` | Fresh creation; exact `CREATE TABLE`; every index; FTS tables + triggers; columns; pragmas; `windows_meta`; idempotence; no recreation; newer-version refusal; FK cascade + orphan rejection; FTS unicode61 + default tokenizer; insert/update/delete sync. |
| `MobileConvertersTests` | Every enum member round-trip; pinned `HlsSupport`; unknown-name behaviour; `DownloadReason` null; `MobileText`. `TitleKey` matching `RecordingRuleMatcher.fold`. |
| `MobileEntityCrudTests` | Insert + read + delete + update (where a mutable column exists) for **all 34 application tables**; composite-key tables; `profile_source`, `catalog_backfill`, `playback_prefs`, `subtitle_*`, `trending_*`; inserted values read back. |
| `MobileDaoSurfaceSmokeTests` | **Every** DAO method invoked; no missing table/column/function, syntax error, insufficient parameter, ambiguous name. |
| `MobileDaoQueryTests` | Concrete query correctness: profiles, sources, categories, channels (+FTS, favorites, history, ordering), movies (+FTS, projections), series + seasons + episodes, EPG window/search/prune, recordings + rules, reminders, downloads, metadata, trending, subtitles, playback prefs/quirks, `ContentOrderDao` `ReplaceContext`/`SaveMove`, `SeriesSortOrder`, tombstones, `TvProviderProgram`, `CatalogBackfill`. |
| `MobileTransactionsTests` | Commit, rollback, nested savepoint inner rollback, uncaught inner failure, DAO `@Transaction` inside outer transaction. |
| `MobileBulkInsertTests` | Index + FTS drop/restore, canonical restore, FTS rebuild, restore on failure, eligible/empty checks, `UpdateChannelStreamUrls`, `AnalyzeTables`. |

**Cross-checks:** `scripts/verify-mobile-dao-coverage.ps1` — 566/566 Room methods; schema regeneration
reproducible; solution-wide build + tests.

## 5. Traceability matrices

- `traceability-matrix.md` — every Room table/FTS/DAO/projection/converter → Windows implementation
  → consumer wave; justified exclusions; Windows-only tables.
- `consumer-inventory.md` — all legacy `StorageDatabase` consumers (settings, sources, catalog,
  VOD, EPG, recordings, reminders, trending, sync, etc.); tables; wave; dependencies (profile
  prerequisite, catalog id volatility, VOD shape change, no mixed reads/writes, two files during
  transition).
- `migration-plan.md` — Waves 0–7, ordering, dependencies, per-wave completion criteria, plan-change
  policy.
- `architecture.md` — target architecture; ADR-001…008.
- `validation.md` — reference comparison, lifecycle, CRUD, DAO, converter, consumer tests, commands.

## 6. What remains (migration waves, not Wave 0 gaps)

1. **Wave 1** catalog reads + profiles.
2. **Wave 2** catalog/VOD writes; legacy `vod_titles`/`vod_episodes` → `movies`/`series`/`seasons`/
   `episodes`; read+write sides together.
3. **Wave 3** user data; favorites (today `sync_facts`); local-sync merge + tombstones.
4. **Wave 4** EPG; `epg_feeds` Windows-only; guide-priority dedupe unaffected.
5. **Wave 5** recordings + reminders; `reminder_fired` Windows-only if needed; restart recovery.
6. **Wave 6** Windows-only settings + local sync into a documented `settings`/sync tables.
7. **Wave 7** delete `Migrations.cs`, `StorageDatabase`, `owntv.db`, legacy stores; single database.

## 7. Divergences, adaptations and known limitations

- **Flow (at Wave 0; superseded by revision on 2026-12-11).** Wave 0 shipped snapshot reads;
  ADR-004 was revised before consumer migration. Reactive consumers now use `MobileFlow` +
  `MobileDatabase.Observe`, invalidation-driven re-emission on committed watched-table changes, no
  polling; snapshot reads remain. Full Flow inventory: `flow-inventory.md`.
- **Paging.** `PagingSource` Mobile methods return bounded snapshots; ordering/`content_order`
  SQL preserved.
- **Consumer wiring.** Nothing in `AppServices`/views uses `MobileDatabase` yet (Wave 0 hard line);
  `AppPaths.DatabasePath` still points at legacy `owntv.db`.
- **`MobileMigrations` is empty.** Only the Room v57 baseline; Windows-only tables in later waves.
- **Name folding** uses `string.ToLowerInvariant()`, matching Kotlin `lowercase(Locale.ROOT)`.
  FTS `unicode61` diacritic folding is provided by SQLite itself.
- **`TitleKey`** reproduces `RecordingRuleMatcher.fold`; it is a helper only, no consumer yet.
- **Bulk insert helper** does not reproduce Android `Log`, `SystemClock`, or `NonCancellable`
  mechanics; restore uses `CancellationToken.None`. `KNOWN_TABLES` is derived from the generated
  canonical non-unique index map (as in Mobile); `episodes_fts` bulk omission kept for parity.
- **Pre-1.0 data policy.** No backwards compatibility with legacy data; `owntv-core.db` itself is
  freshly created; future schema changes are versioned but need not preserve pre-1.0 contents.
- **CRUD test granularity.** Every table has insert/read/delete and update on representative mutable
  columns; *every* column's byte-level persistence is implied by exact DDL + mapper order rather than
  a per-column assertion for all 380 columns. DAO query tests sample contracts; SQL text itself is
  checked for *preparation* on every method, not byte-for-byte diff against Kotlin (Room does not
  export generated DAO SQL).
- **Known intermittent test.** Existing `VodDownloadServiceTests.SessionLimitBacksOffThenRetries`
  (unrelated to this change) has, on some full-parallel runs, failed at `Directory.Delete` with
  `Filme.mp4` still in use, then passed on immediate re-run and in isolation. It stems from
  `VodDownloadService.DisposeAsync` not awaiting in-flight transfers; not changed in Wave 0. Final
  recorded run: **526/526 passed.**

## 8. Validation commands

```powershell
dotnet build OwnTV.Windows.sln
dotnet test OwnTV.Windows.sln
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\verify-mobile-dao-coverage.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\generate-mobile-schema.ps1
```
