# Documentation Evidence Policy

## Mandatory source identification

Every technical page must identify the sources used.

Record:

- Repository.
- Version or commit SHA.
- File path.
- Class.
- Method, when relevant.
- Verification status.

## Reference hierarchy

OwnTV_Core:
- Tag core-1.0.72.

OwnTV_Mobile:
- Actual inspected commit SHA.

OwnTV.Windows:
- Actual inspected commit SHA.

## Source links

Prefer immutable GitHub links pinned to a commit or tag.

Do not use a moving branch as the only evidence
for important implementation claims.

## Evidence classification

Verified:
Directly confirmed by source code or tests.

Partially verified:
Only part of the behavior was confirmed.

Inferred:
Behavior inferred from available evidence.

Unknown:
Insufficient information.

Planned:
Future functionality that has not been implemented.

## Important restrictions

A model property does not prove that functionality exists.

A class does not prove that its code is executed.

A UI control does not prove that its backend behavior works.

An upstream implementation does not prove that Windows
has implemented the same functionality.

Never invent test results.

Never invent commit SHAs.

Never invent line numbers.

If evidence is unavailable, state that explicitly.
