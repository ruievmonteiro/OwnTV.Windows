---
description: Audit OwnTV.Windows Wiki against source code and upstream references
---

Use the owntv-windows-wiki subagent.

Load the owntv-wiki-documentation skill.

Perform an audit of the existing OwnTV.Windows Wiki.

Arguments:

$ARGUMENTS

Check:

1. Incorrect technical statements.
2. Outdated source references.
3. Missing source references.
4. Incorrect upstream attribution.
5. Feature parity inaccuracies.
6. Pages describing planned behavior as implemented.
7. Missing architecture documentation.
8. Broken internal links.
9. Broken Mermaid diagrams.
10. Duplicate documentation.
11. Missing known limitations.
12. Missing architectural decisions.

Compare against:

- OwnTV_Core core-1.0.72.
- The actual OwnTV_Mobile reference commit.
- Current OwnTV.Windows implementation.

Do not assume the Wiki is correct.

Do not modify application source code.

For this audit, report findings before applying corrections.

Never commit or push.
