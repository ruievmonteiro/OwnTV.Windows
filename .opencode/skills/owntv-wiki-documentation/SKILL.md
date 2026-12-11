---
name: owntv-wiki-documentation
description: >
  Methodology for investigating, documenting and maintaining
  the OwnTV.Windows technical GitHub Wiki. Use when creating
  or updating technical documentation, architecture pages,
  feature parity reports or architecture decision records.
---

# OwnTV Wiki Documentation Methodology

## Objective

Maintain accurate and useful technical documentation
for OwnTV.Windows.

The Wiki must describe the actual Windows implementation
and distinguish it from the upstream projects.

## Source hierarchy

Use:

1. OwnTV_Core tag core-1.0.72.
2. OwnTV_Mobile actual verified commit.
3. OwnTV.Windows current implementation.

Never silently substitute another Core version.

## Mandatory investigation process

Before documenting a feature:

1. Find the Windows entry point.
2. Find relevant classes and methods.
3. Follow important callers and dependencies.
4. Inspect the relevant data models.
5. Inspect persistence operations.
6. Inspect relevant HTTP operations.
7. Inspect error handling.
8. Inspect tests.
9. Compare with upstream behavior.
10. Identify remaining differences.

Do not document unverified assumptions.

## Documentation organization

Follow the structure defined in:

`references/wiki-structure.md`

## Evidence

Follow the rules defined in:

`references/evidence-policy.md`

## Writing conventions

Follow the rules defined in:

`references/documentation-rules.md`

## Feature parity

For every important feature document:

- Upstream behavior.
- Windows implementation.
- Verification status.
- Known differences.
- Remaining work.

Maintain the central Feature Parity Matrix.

## Architecture Decision Records

Create an ADR for important architectural decisions.

Each ADR must include:

- Title.
- Status.
- Context.
- Decision.
- Alternatives.
- Consequences.
- References.

Do not create an ADR for every minor implementation detail.

## Updating the Wiki

When code changes:

1. Identify affected features.
2. Inspect existing documentation.
3. Update only affected pages.
4. Update source commit references.
5. Update parity status.
6. Update related ADRs when necessary.
7. Check internal links.

Do not unnecessarily rewrite unrelated pages.

## Quality check

Before finishing, verify:

- Markdown formatting.
- Internal links.
- Mermaid syntax.
- Source references.
- Technical terminology.
- Consistency between pages.
- No unsupported statements.

Read the three reference files before performing
substantial documentation tasks.
