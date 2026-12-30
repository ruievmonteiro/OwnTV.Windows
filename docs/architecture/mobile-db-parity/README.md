# Mobile database parity (Room v57) — initiative index

> Status: **Wave 0 complete** (foundation validated); **Wave 1 next**. Last updated: 2026-12-11.
> Wave 0 report: `wave-0-report.md`.
>
> This directory is the single entry point for the OwnTV Mobile → OwnTV Windows database port.
> Any agent or developer touching persistence must read this file first.

## Why this exists

OwnTV Mobile persists its data in a Room database owned by `OwnTV_Core`. The authoritative
reference is Core tag `core-1.0.72` (commit `2f5ff5368fd9218511a7632f44a3a97847aca359`),
which exports database **version 57**: 34 application tables plus 4 FTS4 tables (38 entities),
24 DAO surfaces, 9 type converters and initialization/query behaviour.

The goal is to port the **entire** database layer to Windows — schema, entities, DAOs, queries,
converters, FTS, initialization and constraints — including tables/features not yet used by
Windows. Missing application features are **not** implemented as part of this work.

## Approved architecture

- A new, Mobile-faithful database (`owntv-core.db`, schema **exact Room v57**) is implemented
  first, as a self-contained persistence layer.
- The current Windows database (`owntv.db`, schema in `Migrations.cs`) stays untouched during
  the port so existing features keep working.
- Stores/repositories migrate to the new layer **incrementally**, one functional flow at a time
  (read and write sides together). New features must use only the new layer.
- When no consumer depends on the legacy database any more, it and its stores are deleted.
- Final state: one persistence architecture faithful to Mobile, plus explicitly justified
  Windows-only tables that have no Mobile counterpart (settings, local sync, EPG feeds,
  import staging, reminder deduplication, core metadata).

## Migration waves

1. **Wave 0 — foundation (complete).** Exact Room v57 schema, entities, converters, DAOs,
   FTS/triggers, initialization, bulk-insert/transactions, tests, parity/traceability docs.
   No consumer is refactored and no existing feature changes behaviour. Report: `wave-0-report.md`.
2. **Wave 1 — profiles (complete; independently migrated).** `SqliteProfileRepository`,
   `ProfileManager`, active profile; no catalog prerequisite; read + write + tests together.
3. **Wave 2 — catalog (current; one complete unit).** Live + VOD; `SqliteSourceRepository`,
   `SqliteCategoryQuery`, `CategoryVisibility`, `SqliteChannelQuery`, `SqliteCatalogStats`,
   `VodCategoryVisibility`, `SqliteVodQuery`, `CatalogWriter`, `SqliteVodWriter`, `CatalogImportSession`,
   `XtreamCatalogRollback`, `CatalogText`, `CatalogBackfillDao`, `profile_source`, FTS, ordering +
   statistics + hidden visibility, **all** M3U/Xtream/Stalker importers, rollback, staging (incl.
   `vod_incoming_*` replacement) and read paths. Flat `vod_titles`/`vod_episodes` →
   `movies`/`series`/`seasons`/`episodes`. **Readers + writers + importers + rollback + staging +
   query + stats move together**; no mixed reads/writes per functional flow.
4. **Wave 3 — user data.** Favorites (today in `sync_facts`), watch history/progress, VOD
   library (favorites/history/progress/hidden/locked/metadata), downloads, trending, content order,
   custom categories, playback prefs, series order, tombstones.
5. **Wave 4 — EPG.** `SqliteEpgStore`, `SqliteEpgSettings`, `SqliteEpgFeedStore`,
   `SqliteProgrammeQuery`; `epg_feeds` remains a Windows-only table.
6. **Wave 5 — recordings/reminders.** `SqliteRecordingScheduleStore`, `SqliteRecordingStore`;
   `reminder_fired` remains a Windows-only table.
7. **Wave 6 — Windows-only settings/sync.** General/Ui/Language/Overlay/Playlist/Update/
   Network/SourceConnectionTest/SourceFilter/DeviceIdentity/Sync* stores. No Room equivalent;
   they keep an explicitly identified app schema in the new database.
8. **Wave 7 — cleanup.** Remove `Migrations.cs`, legacy stores and `owntv.db`; verify the
   dependency matrix is empty.

Wave 0 completion is a hard gate: consumer migration only starts after schema parity,
DAO inventory, automated tests and the tracking documents are validated.

## Post-port alignment: Room v58 (2026-12-30)

The reference has moved from Core `core-1.0.72` (Room v57) to **Core `core-1.0.73`** (Room
**v58**), the version pinned by the current Mobile app (`owntvCore = "1.0.73"`). Windows
alignment is additive and versioned, not a regenerated baseline:

- Windows migration **v8** (`MobileMigrations`) creates `local_file_progress` with the exact
  Core 57→58 SQL (composite PK `(profileId, path)`, FK CASCADE to `profiles`); no existing
  Room table changes. The fresh-install baseline statements remain the generated Room v57 set;
  the v8 delta produces the effective v58 schema on both fresh and existing files.
- `MobileDatabase.SchemaVersion` is now **8**; `windows_meta` records
  `core_reference_version = 58` and identity hash
  `d58236ae6447eccb84108a174d452697`, stamped only after migrations complete.
- `MobileSchemaHealer` is the minimal equivalent of Core's
  `healSchema`/`healSchemaIfDrifted`: a cheap presence probe over the baseline FTS tables and
  non-unique indexes, recreating missing FTS tables (with rebuild) and missing non-unique
  indexes whose columns exist. Unique indexes and present-but-drifted structures are never
  replaced.
- `LocalFileProgressStore` mirrors the Core store contract (90-day retention, prune-on-save
  cadence, near-start/near-end thresholds of 5 s/2 s, size+recency resume rule), with two
  known differences: `ObserveAsync` is a point-in-time read, not a reactive `Flow`
  subscription; and `Enqueue` is fire-and-forget without a lifetime token, so writes are not
  cancelled on disposal (see `validation.md`).
- The Core heal list also names two `categoryId_titleSignature_parsedYear` indexes that do
  not exist in the Room 57/58 schema JSONs; the Windows healer derives its expectations from
  the baseline statements and does not create them.
- Room **v59** (Core `main`, unreleased: `sources.sortOrder`, recording programme details,
  trending key rebuild) is explicitly out of scope until a Core tag ships it.

## Documentation set

| Document | Contents |
|---|---|
| `README.md` (this file) | Context, approved architecture, waves, index |
| `architecture.md` | Target architecture and architectural decisions (ADRs) |
| `migration-plan.md` | Full plan, dependencies, per-wave completion criteria |
| `traceability-matrix.md` | Mobile → Windows mapping for every table/entity/DAO/operation |
| `epg-traceability-matrix.md` | Wave 4 EPG-specific traceability (entities, DAOs, queries, consumers) |
| `flow-inventory.md` | All Room Flow methods, consumers, reactivity analysis, `MobileFlow` contract |
| `consumer-inventory.md` | Legacy stores/repositories, tables and dependencies |
| `validation.md` | Test strategy and validation criteria |
| `progress.md` | Live status, migrated components, tests, issues, next steps |
| `wave-0-report.md` | Wave 0 completion report: schema comparison, inventory, tests, limitations |

Documents must reflect the real state of the code. A task is only marked complete after
validation. Any change to the approved plan must be recorded with its justification.
