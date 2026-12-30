# Validation and testing strategy

> Status: Wave 0. Last updated: 2026-12-11.

Validation is layered: schema parity first (the DDL is the contract), then entity/DAO behaviour, then
consumer regression tests in later waves. No wave is complete on a successful build alone.

## 1. Reference comparison

The authority is `reference/room-57.json`, copied byte-for-byte from OwnTV_Core `core-1.0.72`
(`schemas/tv.own.owntv.core.database.OwnTVDatabase/57.json`). Tests compare the **effective database**,
not a hand-written expectation:

| Check | Mechanism |
|---|---|
| Every Room entity table exists | `sqlite_master` (`type = 'table'`) contains each `tableName` |
| `CREATE TABLE` is identical | `sqlite_master.sql` equals the reference `createSql` after whitespace normalization |
| Every index is identical | `sqlite_master.sql` equals each `indices[].createSql` (name, uniqueness, column order) |
| FTS4 tables are identical | `sqlite_master.sql` equals each entity `createSql` (tokenizer, content table) |
| Content-sync triggers are identical | `sqlite_master.sql` equals each `contentSyncTriggers` statement, original Room names |
| Columns/nullability/types | `PRAGMA table_info` compared to `fields[]` (`columnName`, `affinity`, `notNull`) |
| Primary keys/foreign keys/defaults | covered by the exact `CREATE TABLE` comparison |
| Pragmas | `PRAGMA user_version`, `application_id`, `foreign_keys`, `journal_mode` |
| Room identity | `windows_meta.core_reference_version` = 58, `core_reference_identity_hash` = `d58236ae6447eccb84108a174d452697` (Room v58 alignment, migration v8; the generated baseline statements remain Room v57) |

FTS behaviour is tested separately because the DDL alone does not prove the tokenizer works:
`unicode61` tables match `acao` against `Ação`; `episodes_fts` (default tokenizer) does not. Insert,
update and delete paths exercise Room's triggers.

## 2. Database lifecycle tests

- Fresh file: full schema created in one transaction, `user_version = 1`, application id set.
- `MigrateAsync` twice: existing rows survive; the file is never recreated or deleted.
- A file with a newer `user_version` is rejected instead of opened.
- Windows migrations apply in order, stamp the version and are idempotent for existing objects.
- `PRAGMA foreign_keys = ON` is enforced: orphan inserts fail, `ON DELETE CASCADE` /
  `SET NULL` behave as declared.
- Unique indexes reject duplicates (`sources` + `remoteId`, profile-scoped item keys).
- Room v57→v58 (Core 1.0.73): `local_file_progress` created with the exact PK/FK from
  `58.json`; populated v7 files migrate with all rows preserved, meta stamped to 58/hash only
  after the migration, `integrity_check`/`foreign_key_check` clean, and re-runs are no-ops
  (including partially stamped replays) — `MobileV58MigrationTests`.
- Schema heal (`MobileSchemaHealer`): a healthy schema is a no-op (object snapshot unchanged);
  a missing FTS table is recreated and rebuilt, a missing non-unique index is recreated only
  when its columns exist, unique indexes are never recreated, and repeated heals are stable —
  `MobileSchemaHealTests`.
- `LocalFileProgressStore` Core-contract parity: upsert/update, per-profile isolation,
  delete, 90-day retention/prune, exact 5 s/2 s thresholds, resume size+recency rule,
  concurrent saves and pre-cancelled tokens — `LocalFileProgressStoreTests`. Known limits:
  `ObserveAsync` is a point-in-time read, not a reactive `Flow` subscription, and `Enqueue`
  has no lifetime cancellation token.
- Integrated parity on a migrated, populated database (structure vs 58.json expectations,
  store behavior, heal after drift, reopen idempotency) — `MobileV58ParityTests`.

## 3. Entity persistence and CRUD tests

For every one of the 38 entities:

1. Insert through the DAO and read it back with `SELECT *`; assert every column/property round-trips
   (including nulls, `REAL` ratings, booleans, enum names and `HlsSupport` codes).
2. Update through the DAO; assert the change persists and the primary key is unchanged.
3. Delete through the DAO; assert it is gone.
4. For list inserts, assert returned rowids and conflict behaviour (`REPLACE` updates, `IGNORE`
   returns -1 and leaves the row untouched).
5. For composite-key tables (`profile_source`, `playback_prefs`, `playback_quirks`,
   `catalog_backfill`, `trending_snapshots`, `trending_items`, `subtitle_*`), insert twice and assert
   upsert/ignore semantics.

## 4. DAO query tests

Each DAO query with a non-trivial contract gets a seeded test:

- filters/ordering/limits, joins and projections (favorites/history flags, content lists, EPG window,
  recording schedule lookups);
- aggregate reads (`COUNT`, `SUM`, `EXISTS`, `MAX`);
- bulk operations and `@Transaction` methods (rollback on error, all-or-nothing);
- `ContentHash`/`EpgHash` resync projections;
- export rows used by Backup & Restore/local sync.

Tests assert values, not just "no exception". Flow-returning methods are tested through their
snapshot equivalent (same SQL); reactive equivalence is tested in `MobileFlowTests` (initial +
change emission, table filtering, commit-inside-transaction, rollback, unsubscribe) and
`MobileFlowRoomSemanticsTests`. Reactive consumers are covered per flow in later waves.

## 5. Converter and text tests

- Every enum member round-trips through `MobileConverters`.
- Unknown names fail loudly, except `DownloadReason` (reads as null) and `HlsSupport` (reads as
  unknown), matching Mobile.
- `MobileText.NameKey`/`TitleKey` use full Unicode lowercase and trimming.

## 6. Consumer regression tests (Waves 1–6)

Each migrated store/repository must keep its existing tests green and add:

- a test proving it reads/writes `owntv-core.db` (no legacy table access in the flow);
- a functional test for the feature it serves (import, playback resume, favorites, EPG window,
  recording, settings round-trip);
- for imports: idempotency, rollback, and no partial source;
- for user data: timestamp/merge semantics and profile scoping.

A flow is only migrated when its read and write sides move together.

## 7. Commands and gate

```powershell
dotnet build OwnTV.Windows.sln
dotnet test tests/OwnTV.Infrastructure.Storage.Tests/OwnTV.Infrastructure.Storage.Tests.csproj
```

Wave 0 gate: build succeeds and the storage test suite (existing tests + Mobile parity tests) passes.
Test counts and results are recorded in `progress.md`.

## 8. Known limits of the validation

- The Room reference JSON does not include DAO queries; those are compared against the Kotlin source
  by review and by behaviour tests, not byte-for-byte.
- SQLite stores the `CREATE` text as typed; SQLite version differences (FTS4 availability, bundled
  SQLite) are validated through behaviour (FTS tests) on the Windows runtime actually shipped.
- Android-only behaviour (Room invalidation tracker, `Flow`) is not reproduced and is out of scope
  (ADR-004).
