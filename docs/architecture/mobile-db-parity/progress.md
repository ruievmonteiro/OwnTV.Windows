# Progress

> Live status of the Mobile database parity initiative. Updated at the end of every wave.
> Last updated: 2026-12-11.

## Current wave: 0 — Foundation — **complete**

Full report: `wave-0-report.md`. Summary:

- Room v57 schema (34 tables + 4 FTS4 + 98 indexes + 16 triggers) generated from `reference/room-57.json`.
- `MobileDatabase`, `windows_meta`, pragmas, fresh creation, versioned migrations (`MobileMigrations`, empty baseline).
- 38 entities + `MobileMappers`, 24 DAOs / 566 methods + projections, 9 converters, `MobileText`, `MobileSql`,
  `MobileReader`, `MobileTransactions` (nested savepoints), `MobileBulkInsert`.
- Tests: schema parity (DDL/`sqlite_master`/`PRAGMA`/FTS/constraints), converters, CRUD for all
  tables, DAO surface + query tests, transactions, bulk insert.
- Validation: `dotnet build OwnTV.Windows.sln` 0/0; `dotnet test OwnTV.Windows.sln` **521/521**;
  `verify-mobile-dao-coverage.ps1` 566/566; schema regeneration reproducible.
- Known intermittent failure in an unrelated pre-existing test
  (`VodDownloadServiceTests.SessionLimitBacksOffThenRetries`, file-lock in `Directory.Delete`); passes
  on immediate re-run; recorded in `wave-0-report.md`. Final recorded run: green.

## Migrated components

**No consumer migrated.** Wave 0 changes nothing at runtime; `AppPaths.DatabasePath` still points at
`owntv.db` and every existing feature keeps using the legacy stores.

## Components still on the legacy database

All of them. See `consumer-inventory.md` for the full list and wave assignment. This section shrinks
as waves complete and must reach zero before Wave 7.

## Open problems and decisions

- **Flow → snapshot.** Recorded as ADR-004. Consumers that need live updates will add their own
  notification; the SQL and persistence behaviour are unchanged.
- **Two database files during the transition.** Accepted in ADR-001. No consumer may mix files inside
  one functional flow.
- **`windows_meta` is the only Windows-only table in Wave 0.** Other Windows-only tables are defined
  by their wave (ADR-007).

## Next steps — Wave 1

1. Catalog reads + profiles (`SqliteSourceRepository`, `SqliteCategoryQuery`, `CategoryVisibility`,
   `SqliteChannelQuery`, `SqliteCatalogStats`, `VodCategoryVisibility`, `SqliteProfileRepository`,
   `ProfileManager`); choose the active profile; regression tests; legacy reads removed per flow.
2. Follow `migration-plan.md` Wave 1 gate; update this file.

## History

| Date | Event |
|---|---|
| 2026-12-11 | Initiative started; Mobile source pinned to `core-1.0.72`; architecture and waves approved. |
| 2026-12-11 | Wave 0 complete: schema, entities, converters, DAOs, bulk insert, tests, docs, report; full suite green. |
