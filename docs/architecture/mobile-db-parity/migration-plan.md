# Migration plan, waves and completion criteria

> Status: Wave 0 (foundation) in progress. Last updated: 2026-12-11.

The port is split into waves so that each consumer migration is small enough to validate and revert.
A wave is only complete when its completion criteria are met and `progress.md` is updated.

## Wave 0 — Foundation (current, hard gate)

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

## Wave 1 — Catalog reads and profiles

**Consumers:** `SqliteSourceRepository`, `SqliteCategoryQuery`, `CategoryVisibility`,
`SqliteChannelQuery`, `SqliteCatalogStats`, `VodCategoryVisibility`, `SqliteProfileRepository`
(with `ProfileManager` and the active-profile resolution).

**Dependencies:** Wave 0; one active profile must be chosen during the switch so profile-scoped
lookups keep working.

**Done when:** sources, categories, channels and profiles are read from `owntv-core.db`; the legacy
tables are no longer read by these classes; regression tests cover each migrated query and the app's
profile switching.

## Wave 2 — Catalog and VOD writes

**Consumers:** `CatalogWriter`, `CatalogImportSession`, `XtreamCatalogRollback`, `SqliteVodWriter`,
`SqliteVodQuery`, the Xtream/M3U/Stalker importers and `CatalogText` where it feeds persisted fields.

**Dependencies:** Wave 1; the flat `vod_titles`/`vod_episodes` model must be mapped to
`movies`/`series`/`seasons`/`episodes` (including the provider's series/season structure and
`contentHash`/`nameKey`/`titleSignature` computation).

**Done when:** a full import writes only the new schema, imports are idempotent (unique indexes),
rollback leaves no partial source, and read paths (Wave 1) still return identical results.

**Risk:** this is the largest wave. Split into 2a (movies) and 2b (series/episodes) if needed; both
sides of each sub-flow move together.

## Wave 3 — User data

**Consumers:** `SqliteChannelFavoriteStore` (today `sync_facts`), `SqliteWatchHistory`,
`SqliteVodLibraryStore` (favorites, history, progress, hidden, locked categories, metadata),
`SqliteVodDownloadStore`, `SqliteTrendingStore`.

**Dependencies:** Waves 1–2 (favorites/history reference catalog item ids). The Mobile `favorites`,
`watch_history`, `playback_progress`, `content_order`, `custom_category_members`,
`playback_prefs`, `playback_quirks`, `series_sort_order`, `user_data_tombstones`, `downloads`,
`trending_snapshots` and `trending_items` tables hold the data.

**Done when:** one functional flow at a time is migrated (e.g. favorites first, then progress), each
with regression tests; no flow writes the legacy store while reading the new tables.

## Wave 4 — EPG

**Consumers:** `SqliteEpgStore`, `SqliteEpgSettings`, `SqliteEpgFeedStore`,
`SqliteProgrammeQuery`.

**Dependencies:** Wave 1 (sources/channels). `epg_channels`/`epg_programmes` replace the legacy
`epg_programmes` shape; `epg_feeds` remains Windows-only (feed URLs and refresh state have no Mobile
counterpart) and is documented as such.

**Done when:** EPG import is transactional, the rolling window and indexes match Mobile, channel
matching reads `epg_channels`, and reminders/recordings see the same programme identities.

## Wave 5 — Recordings and reminders

**Consumers:** `SqliteRecordingScheduleStore`, `SqliteRecordingStore`.

**Dependencies:** Wave 4 (programme identities). Mobile tables: `recordings`, `recording_rules`,
`programme_reminders`, `tv_provider_programs`.

**Windows-only:** `reminder_fired` may stay as a local deduplication table if it cannot be expressed
with Mobile rows.

**Done when:** scheduled/running/finished recordings and reminder rules persist in the Mobile tables,
restart recovery is covered by tests, and no legacy recording table is read.

## Wave 6 — Windows-only settings and sync

**Consumers:** `SqliteGeneralSettings`, `SqliteUiSettings`, `SqliteLanguageSettingsStore`,
`SqliteOverlaySettings`, `SqliteNetworkSettingsStore`, `SqlitePlaylistPreferences`,
`SqliteUpdateSettings`, `SqliteSourceConnectionTestStore`, `SqliteSourceFilterStore`,
`SqliteDeviceIdentity`, `SqliteSyncPayloadStore`, `SqliteSyncSettings`, `SqliteSyncStateStore`.

**Nature:** Mobile has no equivalent (Android uses DataStore/SharedPreferences for these). They keep
an explicitly Windows-owned schema in `owntv-core.db`: the `settings` key/value table and the local
sync tables (`paired_devices`, `auto_sync_agreements`, `sync_nonces`, `sync_facts`). Justification
and final table list are recorded in `traceability-matrix.md` and ADR-007.

**Done when:** settings/sync no longer open `owntv.db`, a single `settings` table stores the
key/value data, and sync tests pass against the new file.

## Wave 7 — Cleanup

**Actions:** delete `Migrations.cs`, `StorageDatabase` and `owntv.db`; delete legacy stores; remove
`AppPaths.DatabasePath`; rename `MobileDatabase` if the name is no longer meaningful; update
`AGENTS.md` and this directory.

**Gate:** the consumer matrix is empty, no code references the legacy file, and the full suite passes
with only `owntv-core.db` present.

## Plan change policy

Any change to wave order, scope or a documented exclusion must be recorded here with its reason and
reflected in `progress.md`. A task is only marked complete after it is validated.
