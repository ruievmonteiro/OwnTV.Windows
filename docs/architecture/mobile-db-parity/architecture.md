# Target architecture and decisions

> Status: Wave 0 (foundation). Last updated: 2026-12-11.

## 1. Goal

Windows must persist exactly what OwnTV Mobile persists, with the same tables, columns,
constraints, indexes, FTS behaviour and DAO queries. The reference is the Room database shipped by
OwnTV_Core `core-1.0.72` (commit `2f5ff5368fd9218511a7632f44a3a97847aca359`), **version 57**:
34 application tables plus 4 FTS4 tables (38 entities), 24 DAOs and 9 type converters.

Missing Mobile *features* are not implemented here. The database layer supports them so that a
future Windows feature can use it without another schema port.

## 2. Component layout

```
src/OwnTV.Infrastructure.Storage/
  Mobile/
    MobileSchema.Generated.cs     exact Room v57 DDL (generated, never hand-edited)
    MobileDatabase.cs             connection string, pragmas, fresh creation, versioned migrations
    MobileMigrations.cs           Windows-owned migrations after the v57 baseline
    MobileEnums.cs                persisted enums + MobileConverters
    MobileText.cs                 nameKey/titleKey folding (full Unicode lowercase)
    MobileSql.cs                  command/bind/IN-list/insert-rowid helpers
    MobileTransactions.cs         explicit write transaction (Room's transaction())
    MobileReader.cs               null/bool column readers
    MobileMappers.cs              SELECT * row mappers in Room column order
    Entities/                     one C# type per Room entity
    Daos/                         one C# class per Room DAO
```

## 3. Decisions (ADRs)

### ADR-001 — Port into a separate file first, migrate consumers gradually

The Mobile-parity schema lives in `owntv-core.db`, created by `MobileDatabase`. The legacy
`owntv.db` (schema in `Migrations.cs`) is untouched during the port. Stores and repositories move to
the new layer one functional flow at a time; both the read and write side of a flow move together.

**Why:** the Windows app has working features on the legacy schema. A big-bang switch would put every
feature at risk at once and make regressions impossible to attribute. A separate file also lets the
new layer be validated against the Room reference before any consumer depends on it.

**Cost:** during the transition two database files exist. This is temporary and tracked in
`progress.md`; Wave 7 removes the legacy file.

### ADR-002 — DDL is generated from the Room exported schema

`scripts/generate-mobile-schema.ps1` reads
`docs/architecture/mobile-db-parity/reference/room-57.json` and writes
`MobileSchema.Generated.cs`. The generated file contains the exact `createSql` of every entity and
index plus Room's FTS content-sync triggers.

**Why:** hand-copying 34 `CREATE TABLE` statements invites silent drift (a default, a `NOT NULL`, an
index column order). Generating makes the reference the single source of truth and makes a future
Room version upgrade a regeneration plus review.

**Rule:** never hand-edit the generated file; change the reference or the script.

### ADR-003 — Windows schema version is independent from the Room reference version

`MobileDatabase.SchemaVersion` is the version of the Windows-owned file (8 since the Room v58
alignment). `RoomReferenceVersion` (58 since migration v8; 57 before) and Room's identity hash are
stored in `windows_meta`, and the v58 values are stamped only after the v58 migration completes.
`PRAGMA user_version` only tracks Windows migrations.

**Why:** a Windows-only table or migration must not pretend to be a Room version. Keeping both numbers
separate allowed the Room 58 port (migration v8, additive `local_file_progress`) without renumbering
Windows-local migrations.

**Note:** `room_master_table` and Room's identity hash table are Room/Android bookkeeping, not
application data. They are deliberately not recreated; the hash is recorded in `windows_meta` for
traceability instead.

### ADR-004 - Flow-returning DAO methods keep snapshot reads plus invalidation-driven reactivity

Room DAOs return `Flow<T>` for observers. Windows exposes the same SQL in two shapes:

1. **Snapshot read.** The C# DAO method (`ObserveXAsync`, `CountXAsync`, …) returns the current
   result as `Task<T>`; one-shot consumers call it directly.
2. **Reactive Flow.** `MobileDatabase.Observe(query, tables…)` returns `MobileFlow<T>`
   (`IObservable<T>`). It emits the current value, then **re-runs the same query and re-emits whenever
   a transaction touches a watched table and commits**. No polling. An empty table list watches all
   tables.

**Change tracking.** `MobileDatabase.OpenAsync` registers SQLite `sqlite3_update_hook`,
`sqlite3_rollback_hook`, and a WAL `sqlite3_wal_hook`, plus a `mobile_invalidation_notify` SQL
function. The application already requires `PRAGMA journal_mode=WAL` (and the schema test verifies
it); `sqlite3_wal_hook`, unlike `sqlite3_commit_hook`, runs **after** a committed transaction.
SQLitePCL raw does not wrap the hooks, so `NativeSqlite` uses a narrow `DllImport("e_sqlite3")`
declaration for `sqlite3_wal_hook`. Table invalidations are collected per connection and published
only when the **outermost transaction commits**, matching Room's invalidation tracker. Nothing is
emitted for transient or in-transaction states. Rollback discards pending invalidation and re-emits
`*` so observers re-read reverted state. Invalidation granularity is per table; any watched table
change re-runs the query whether or not its result changed; unwatched tables cause no re-query.

**WITHOUT ROWID.** SQLite's update hook does not report `WITHOUT ROWID` tables. On `MigrateAsync`,
every discovered `WITHOUT ROWID` table receives `AFTER INSERT`, `AFTER UPDATE`, `AFTER DELETE`
triggers named `mobile_invalidation_<table>_*`; each trigger calls `mobile_invalidation_notify`.
Conditional-weak-table tracking does not rely on extra SQLite `Flow`s. Regular-row tables rely on
native invalidation. Concrete verification tests in `MobileFlowRoomSemanticsTests` cover
WITHOUT ROWID; `ON CONFLICT REPLACE`; truncate `DELETE FROM`; `SAVEPOINT`; `RELEASE`; `ROLLBACK TO
SAVEPOINT`; outer commit/rollback; no intermediate/reverted states; multiple connections; native
callback rooting and disposal.

**Savepoint precision.** `RELEASE` of an inner savepoint does not publish; only outer commit does.
`ROLLBACK TO SAVEPOINT` removes the named savepoint's uncommitted changes but keeps earlier outer
changes; any pending table invalidation causes a re-query, and because it is a re-query (not a
cached emission) no reverted content can leak. Inner rollback in `MobileTransactions` removes inner
changes; outer can continue + commit; outer rollback restores original. Extra invalidation is harmless
because final output is re-read from committed state; reverted changes are never emitted.

**Connection pooling + lifecycle.** `MobileDatabase` uses pooled connections. `StateChange.Closed`
unregisters update/rollback/WAL hooks, removes callback roots, and detaches itself; `OpenAsync`
registers fresh callbacks per checkout. Native delegates are rooted per checkout and are not called
after unregistration. `WITHOUT ROWID` triggers are persistent schema triggers and safely share
per-checkout `mobile_invalidation_notify`. `MobileFlow` subscribers independently unsubscribe on
`Dispose`. Callback registration does not require a single shared connection; multiple connections
to one database share committed invalidation. `MobileDatabase` connections opened outside
`MobileDatabase.OpenAsync` must register these hooks to participate.

**Which Flows need it.** Room has **75 Flow-returning methods across 20 DAOs** (47 distinct query
names; snapshot DAOs remain available); full inventory in `flow-inventory.md`. All can be wrapped;
reactive consumers name the tables their query reads. Consumers that are already one-shot in Mobile
(`.first()`, `.firstOrNull`, `async` reads, backup/restore, sync snapshots, launcher lookups) do not
need an observable. Streaming consumers in Mobile (`combine`, `flatMapLatest`, `collect`,
`collectLatest`, `stateIn`, `emitAll`, exposed streaming `Flow`s; e.g. `SourceRepository`,
`ActiveSources`, `ReminderManager`, `DownloadManager`, `RecordingManager`, `EpgLogoStore`,
`LibraryLoading`, `CategoryLockView`, `HomeFeed`, `LiveQueries`, `VodQueries`, `SearchReader`,
`TvHomeRepository`, `PlaybackPrefsStore`, `ForceMpvStore`, `VodEngineStore`, `AudioOnlyStore`) map
onto `MobileDatabase.Observe` wrappers when their Windows counterparts need live refresh. Full
`MobileFlow` restoration of every Room Flow method is a mechanical consumer-time step; query
SQL/projection equality is already guaranteed by the ported DAO snapshot methods.

**Why revise ADR-004.** Wave-0 called Flow→snapshot acceptable; consumer re-evaluation shows many
Mobile Flows *are* reactive (`combine`, `flatMapLatest`, `collect`, `collectLatest`, `stateIn`,
`emitAll`, exposed streaming `Flow`s), and several are also used one-shot. Dropping invalidation would
change observable behaviour. An invalidation-driven observable preserves both shapes without polling.

**Why:** the SQL, joins and projections are what must be faithful. WPF/Windows consumers can render
from `IObservable<T>` or re-invoke the snapshot on `MobileDatabase.TableChanged`.

### ADR-005 — DAOs take an explicit connection

Every DAO method receives the `SqliteConnection` it must use. `MobileDatabase.OpenAsync` creates a
connection with the same pragmas as the legacy database (WAL, `synchronous=NORMAL`, `foreign_keys=ON`,
`busy_timeout=5000`, `temp_store=MEMORY`). `MobileTransactions.RunAsync` groups statements in one
transaction and passes the same connection to nested DAO calls.

**Why:** this mirrors Room's `useWriterConnection { immediateTransaction { … } }` contract and keeps
transactions visible at the call site instead of hidden in a repository.

### ADR-006 — Pre-1.0 destructive changes are allowed, automatic deletion never

Schema changes before 1.0 may recreate tables or drop data written by earlier unreleased builds.
`MigrateAsync` never deletes or recreates an existing file on startup: it creates on a fresh file,
applies pending migrations otherwise, and refuses a file written by a newer build.

**Why:** the project's pre-1.0 user-data policy allows breaking formats, but silent data loss on every
launch is never acceptable.

### ADR-007 — Windows-only tables are explicit and minimal

The first Windows-only table is `windows_meta` (database role, Room reference version/identity,
Windows schema version). Future Windows-only data (device settings, local sync, EPG feeds, import
staging, reminder deduplication) is added through `MobileMigrations` with a documented justification.

**Rule:** a Windows-only table must not duplicate a Mobile structure or reimplement Mobile logic. If a
Mobile table can hold the data, use the Mobile table.

### ADR-008 — Names and casing follow the Room schema

Tables and columns use the exact camelCase names from Room, including `nameKey`, `hlsSupported`,
`watch_history`, and the `room_fts_content_sync_*` triggers. C# types use PascalCase; only SQL
identifiers are camelCase.

**Why:** identical identifiers keep DAO SQL copyable from Kotlin and make schema comparisons
mechanical.

## 4. Entity and DAO conventions

- One C# type per Room entity, one static class per Room DAO.
- `SELECT *` uses `MobileMappers`, whose ordinals follow the Room column order.
- Projections are C# records with explicit ordinal mapping; never a full-row mapper.
- Enums are stored by their stable Kotlin name through `MobileConverters`; `HlsSupport` keeps the
  pinned 0/1/2 integer codes (0 = unknown).
- Boolean columns are SQLite integers; `MobileReader` centralizes the conversion.
- Inserts use `INSERT OR REPLACE` / `INSERT OR IGNORE` matching `OnConflictStrategy`; an
  auto-generated primary key is bound as `NULL` when its entity value is 0.

## 5. Final state (Wave 7)

One SQLite file with the Room v57 schema, a small set of documented Windows-only tables, and no
legacy stores, `Migrations.cs` or `owntv.db`. The consumer matrix in `progress.md` must be empty
before the legacy database is deleted.
