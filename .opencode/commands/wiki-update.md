---
description: Update OwnTV.Windows Wiki after code changes
---

Use the owntv-windows-wiki subagent.

Load the owntv-wiki-documentation skill.

Investigate the recent OwnTV.Windows changes.

Arguments:

$ARGUMENTS

Identify which documented features are affected.

For each affected feature:

1. Inspect the existing Wiki page.
2. Inspect the changed Windows source code.
3. Compare relevant upstream behavior.
4. Update the existing page.
5. Update the Feature Parity Matrix when necessary.
6. Update relevant source references.
7. Update an ADR only if a real architectural decision changed.

Do not rewrite unrelated pages.

Do not document planned work as implemented.

Do not commit or push.

Report all modifications.
