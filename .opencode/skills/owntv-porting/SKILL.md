
---
name: owntv-porting
description: >
  Methodology for porting OwnTV_Core and OwnTV_Mobile functionality
  to OwnTV.Windows. Use when investigating, implementing or reviewing
  features that require upstream behavioral parity.
---

# OwnTV Porting Methodology

## 1. Objective

Reproduce the functional behavior of the upstream applications
in OwnTV.Windows, adapting implementation details to Windows
without changing the intended behavior.

The objective is functional parity, not source-code translation.

## 2. Authoritative references

OwnTV_Core:
- Use exclusively tag core-1.0.72.
- Authoritative reference for business logic and behavior.

OwnTV_Mobile:
- Reference for UI, navigation and user interaction.
- Record the actual inspected commit SHA.

OwnTV.Windows:
- The only actively developed project.
- Preserve existing Windows architecture and functionality.

Never modify upstream repositories.

## 3. Investigation procedure

Before implementing a feature:

1. Identify the corresponding Windows functionality.
2. Locate the equivalent Core implementation.
3. Locate the corresponding Mobile workflow.
4. Follow the actual execution paths.
5. Inspect models, interfaces and dependencies.
6. Inspect persistence and network operations.
7. Inspect error handling and cancellation.
8. Inspect relevant tests.
9. Identify behavioral differences.
10. Define acceptance criteria.

Do not assume equivalent class names imply equivalent behavior.

## 4. Porting rules

- Preserve upstream business rules.
- Preserve defaults and configuration semantics.
- Preserve error handling behavior where relevant.
- Preserve existing data compatibility.
- Adapt platform-specific implementation details.
- Use existing Windows abstractions whenever appropriate.
- Avoid unnecessary dependencies.
- Avoid unrelated refactoring.
- Never introduce invented functionality.

Do not copy entire upstream classes when a smaller
Windows implementation is appropriate.

Preserve applicable GPL-3 notices and attribution.

## 5. Feature parity classification

Classify every relevant behavior:

- Implemented and verified.
- Partially implemented.
- Not implemented.
- Different from upstream.
- Unknown.
- Planned.

Never describe planned functionality as implemented.

## 6. Implementation specification

For every investigated feature, define:

- Expected behavior.
- Relevant upstream classes and methods.
- Relevant Windows files.
- Required modifications.
- Persistence impact.
- Network impact.
- Error scenarios.
- Dependencies.
- Acceptance criteria.
- Regression tests.

Keep specifications concise and actionable.

## 7. Final verification

After implementation, verify:

1. Functional behavior against Core.
2. UI behavior against Mobile.
3. Existing Windows functionality.
4. Error handling.
5. Edge cases.
6. Regression tests.

Report any unresolved difference explicitly.

## 8. Important restrictions

Never modify OwnTV_Core or OwnTV_Mobile.

Never invent missing upstream behavior.

Never change product requirements silently.

Never compromise data integrity to achieve superficial parity.

Functional correctness takes priority over superficial
similarity or unnecessary code reuse.
