# Progress

> Live status of the Mobile database parity initiative. Updated at the end of every wave.
> Last updated: 2026-12-11.

## Current wave: 1 — Profiles — **complete** (Wave 0 foundation complete; plan revised)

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

Everything except **Wave 1 profiles**; see `consumer-inventory.md`. Legacy `profiles` rows/tables are
still created by `Migrations.cs`, but **no profile consumer reads or writes them**. Legacy
`profile_id`-scoped user data on `owntv.db` is not migrated yet; profile ids are shared integers
during the transition and those consumers remain legacy. `owntv.db` is still required by Catalog,
EPG, user data, recordings, settings and sync. The legacy `profiles` table is only a Wave-7 removal
candidate, not a fallback.

## Open problems and decisions

- **Flow.** ADR-004 revised 2026-12-11. Room's **75 Flow methods / 20 DAOs / 47 query names** are
  inventoried; snapshot reads remain and `MobileFlow` re-emits on committed watched-table changes
  (no polling), backed by SQLite hooks. Consumers that need no reactivity can read once. Full
  migration wave boundaries revised; Catalog is one unit; Profiles independent; see
  `migration-plan.md` + `flow-inventory.md`.
- **Two database files during the transition.** Accepted in ADR-001. No consumer may mix files inside
  one functional flow.
- **No new table for Wave 1.** `windows_meta.active_profile_id` stores the active profile; other
  Windows-only tables are defined by their wave (ADR-007).

## Next steps - Wave 2 (Catalog, one complete unit)

1. Migrate `SqliteSourceRepository`, `SqliteCategoryQuery`, `CategoryVisibility`, `SqliteChannelQuery`,
   `SqliteCatalogStats`, `VodCategoryVisibility`, `SqliteVodQuery`, `CatalogWriter`, `SqliteVodWriter`,
   `CatalogImportSession`, `XtreamCatalogRollback`, `CatalogText`, `CatalogBackfillDao`, `profile_source`
   and `CatalogImportSession`/staging **for each functional flow together**.
2. Include all M3U/Xtream/Stalker Live + VOD + series importers; `movies`/`series`/`seasons`/`episodes`
   mapping; `nameKey`/`titleSignature`/`contentHash`/`remoteId`/`sortOrder`; FTS; rollback; atomic
   replacement; `vod_incoming_*`; query + ordering + statistics + hidden visibility + `MobileFlow`.
3. No importer may write `owntv.db` while readers read `owntv-core.db`, nor vice versa; no
   `owntv.db` fallback; no partial read-only or write-only migration.
4. Regression + functional tests; retain read + write + importer + rollback + staging + query + stats
   acceptance criteria in `migration-plan.md`; update this file.

## History

| Date | Event |
|---|---|
| 2026-12-11 | Initiative started; Mobile source pinned to `core-1.0.72`; architecture and waves approved. |
| 2026-12-11 | Wave 0 complete: schema, entities, converters, DAOs, bulk insert, tests, docs, report; full suite green. |
| 2026-12-11 | Plan revised (Flow + catalog boundaries); Wave 1 Profiles migrated and validated; **530/530**. |
| 2026-12-11 | Flow verified for WITHOUT ROWID, REPLACE, truncate, SAVEPOINT, rollback, commit, multi-connection, callbacks; after-commit WAL + invalidation triggers; **538/538**. |
