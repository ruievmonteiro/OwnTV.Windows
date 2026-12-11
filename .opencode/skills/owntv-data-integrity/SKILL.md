
---
name: owntv-data-integrity
description: >
  Protects OwnTV.Windows data integrity. Use when modifying SQLite,
  persistence, catalog imports, source management, synchronization,
  cache, transactions, migrations, rollback or deletion operations.
---

# OwnTV Data Integrity Guidelines

## 1. Objective

Protect existing application data during all operations.

Correct behavior must never result in accidental deletion,
corruption or loss of unrelated information.

## 2. Mandatory investigation

Before changing persistence or catalog behavior, inspect:

1. Existing database schema.
2. Relevant entities and relationships.
3. Primary and foreign keys.
4. Unique constraints.
5. Existing migrations.
6. Transaction boundaries.
7. Repository and query implementations.
8. Catalog import operations.
9. Cache ownership and invalidation.
10. Relevant tests.

Never infer database semantics from property names alone.

## 3. Source identity

Preserve source identity correctly.

- Use actual persisted SourceId values.
- Never reconstruct identifiers from source names.
- Respect existing unique-name behavior.
- Distinguish new sources from existing sources.
- Avoid duplicate source creation.
- Preserve relationships with dependent records.

A display name is not necessarily a stable identifier.

## 4. Catalog synchronization

Understand the full synchronization lifecycle.

Pay particular attention to:

- Sync Now.
- Sync Later.
- Sync Off.
- Auto Refresh.
- ReplaceExisting.
- Background operations.
- Cancellation.
- Failed imports.
- Cache preservation.

The meaning of these options must follow
OwnTV_Core core-1.0.72.

Never invent synchronization semantics.

## 5. Scoped replacement

A synchronization must only affect the data
covered by its intended scope.

Never allow synchronization of one section to
unintentionally remove data belonging to another section.

Pay particular attention to:

- Live TV.
- Movies.
- Series.
- Categories.
- Series episodes.
- EPG.
- Existing cached content.

Preserve sections that are not being synchronized,
according to the upstream behavior.

Do not use a global deletion strategy when
the operation is section-specific.

## 6. Transactions and atomicity

Use transactions where appropriate.

Ensure that multi-step operations do not leave
the database in an inconsistent state.

Consider:

- Partial imports.
- Multiple catalog sections.
- Failed database writes.
- Cancellation during import.
- Application shutdown.
- Background synchronization.

Use the existing transaction infrastructure.

Do not introduce nested or overlapping transaction
strategies without understanding current behavior.

## 7. Rollback

A rollback must distinguish:

- Records created by the current operation.
- Records that existed before the operation.
- Modified pre-existing records.
- Operations handed to background processing.

Only remove resources that belong to the failed operation.

Never clean up an entire source or catalog merely
because an import step failed.

Preserve pre-existing data.

## 8. Cache management

Understand cache ownership and lifetime.

Before invalidating cache, identify:

- Which source owns the data.
- Which section owns the data.
- What operation invalidates it.
- Whether the data must be retained.
- Whether it can be safely reconstructed.

Avoid unnecessary cache invalidation.

Never assume that deleting cache entries is equivalent
to refreshing data.

## 9. Database migrations

Do not modify schema without a demonstrated requirement.

Before introducing a migration:

1. Confirm upstream and Windows data semantics.
2. Inspect existing migration conventions.
3. Evaluate existing user databases.
4. Consider upgrade and downgrade implications.
5. Preserve existing records.
6. Add migration tests.
7. Verify application startup with an existing database.

Never silently remove or rename persisted fields.

Schema changes require explicit user approval.

## 10. Testing requirements

Prioritize tests for:

- Existing source updates.
- Duplicate source detection.
- Name collisions.
- Partial import failures.
- Transaction rollback.
- Section-specific replacement.
- Sync Off cache preservation.
- Sync Later behavior.
- Cancellation.
- Database migrations.
- Existing user records.
- Concurrent synchronization where applicable.

Tests must use isolated temporary databases
and deterministic local fixtures.

Never use real IPTV accounts or production databases.

## 11. Destructive operations

Before deleting or replacing persisted data:

1. Identify the exact affected records.
2. Identify ownership and relationships.
3. Verify operation scope.
4. Confirm transactional safety.
5. Confirm rollback behavior.
6. Confirm the expected result with tests.

If the impact cannot be established, stop and report
the risk instead of proceeding.

## 12. Restrictions

Never prioritize convenience over data preservation.

Never delete pre-existing data during failure cleanup.

Never perform global replacement for section-specific work.

Never introduce schema changes without approval.

Data integrity has priority over implementation speed.
