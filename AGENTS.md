# Project instructions — OwnTV Windows

## Pre-1.0 user-data policy

The app is **pre-1.0** and still in development. Backwards compatibility for user data is **not** a requirement until the 1.0 release:

- Local data (SQLite schemas, backups, exported/imported files) may change shape between builds.
- Schema changes still go through `MobileMigrations.cs`, but no effort is spent on repairing or preserving data written by earlier unreleased builds.
- Restoring a backup produced by a pre-1.0 build on a newer pre-1.0 build may lose fields, associations or whole tables. That is acceptable; correctness of the current format wins.
- Tests for migration/backup compatibility are only required for formats that exist **after** 1.0 ships.

Once 1.0 is released, every change to persisted user data requires a real migration path and backup compatibility tests.

## Mobile database parity initiative

The OwnTV Mobile (Room v57) database layer port is **complete** (Waves 0–7): `owntv-core.db`
is the only persistence file, and `MobileDatabase` is the only database handle. Read
`docs/architecture/mobile-db-parity/README.md` before changing persistence code or adding new
data tables. The Room v57 schema must be preserved; Windows-only additions go through versioned
`MobileMigrations` and are recorded in the parity matrices.

## Working agreements

- Code and comments in English; chat explanations in Portuguese.
- Keep changes consistent with the surrounding structure, naming and style.
- Validate with `dotnet build OwnTV.Windows.sln` and the test suite at the end of a logical change set.
