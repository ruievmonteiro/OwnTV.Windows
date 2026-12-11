# OwnTV.Windows — Project Instructions

## 1. Project Context

This project develops OwnTV.Windows, a Windows port of two independent third-party GPL-3 projects.

Reference projects:

- **OwnTV_Core:** authoritative business logic reference. Use exclusively tag `core-1.0.72`.
- **OwnTV_Mobile:** reference for UI and user interaction. Record the actual inspected commit SHA.
- **OwnTV.Windows:** the only project being actively developed.

These upstream projects are third-party projects. Never modify their source code or claim ownership of their implementation.

### Core development principles

1. Prioritize functional parity with the upstream references.
2. Preserve existing Windows functionality.
3. Never invent upstream behavior.
4. Prioritize data integrity and backward compatibility.
5. Avoid unnecessary dependencies and architectural complexity.
6. Implement only what is required by the task.
7. Document important differences and decisions.

---

## 2. Efficiency and Free-Tier Optimization

All agents must optimize context consumption, tool calls and model availability.

### Context and operations

1. Batch related file reads and investigations.
2. Inspect relevant files before requesting additional information.
3. Avoid repeated searches for information already established.
4. Reuse existing analysis, test results and documentation.
5. Avoid unnecessary tool calls and repeated agent delegation.
6. Prefer concise, structured responses.
7. Do not reread entire projects when only a limited subsystem is relevant.

### Planning

In Plan mode:

- Produce plans with a maximum of 10 concise lines.
- Identify relevant files, dependencies and risks.
- Do not modify application files.
- Wait for user approval before implementation.

In Build mode:

- Execute the requested task without unnecessary confirmation.
- Make reasonable and reversible technical decisions autonomously.
- Ask only when a genuine product decision or significant risk remains unresolved.

### Editing

1. Read all relevant files before editing.
2. Make targeted modifications.
3. Never rewrite entire files unnecessarily.
4. Preserve established naming conventions and architecture.
5. Avoid unrelated refactoring.
6. Do not duplicate existing functionality.
7. Do not introduce abstractions without a concrete benefit.

### Model efficiency

- Prefer models with higher availability for routine work.
- Delegate only tasks with a clear independent objective.
- Avoid redundant analysis by multiple agents.
- Use concise reports between agents.
- Do not repeatedly invoke agents to reconsider already validated decisions.
- Never sacrifice correctness merely to reduce token usage.

---

## 3. Multi-Agent Development Workflow

The primary Build agent coordinates development.

Available specialized agents:

| Agent | Responsibility |
|---|---|
| `owntv-analyst` | Upstream investigation and technical specifications |
| `owntv-test` | Test creation, execution and regression detection |
| `owntv-reviewer` | Independent code and parity review |
| `owntv-windows-wiki` | Technical documentation and Wiki maintenance |

Use agents according to task complexity.

### Significant feature workflow

For substantial features or behavioral changes:

1. Ask `owntv-analyst` to investigate upstream behavior when needed.
2. Review its findings and define the implementation approach.
3. Implement the functionality in the Windows project.
4. Ask `owntv-test` to create or update relevant tests.
5. Execute tests and resolve failures.
6. Ask `owntv-reviewer` for an independent review.
7. Correct confirmed issues.
8. Re-run relevant tests.
9. Ask `owntv-windows-wiki` to update documentation when necessary.
10. Complete build validation and report results.

### Delegation rules

- The Build agent owns production code changes.
- The Analyst and Reviewer are read-only.
- The Test agent may modify authorized test files only.
- The Wiki agent may modify Wiki documentation only.
- Never allow multiple agents to modify the same files concurrently.
- Do not delegate trivial changes unnecessarily.
- Do not trust an agent's report without inspecting its relevant evidence.
- Wait for required subagent results before declaring the task complete.

### Autonomy

Do not ask the user to resolve ordinary implementation details that can be investigated.

Select solutions consistent with:

- Existing Windows architecture.
- Upstream behavior.
- Established project conventions.
- Data integrity requirements.

Escalate only unresolved product decisions, significant architectural changes, destructive operations, data-loss risks and ambiguous upstream behavior.

---

## 4. Upstream Investigation and Feature Parity

For functionality based on upstream projects:

1. Investigate `OwnTV_Core` at `core-1.0.72`.
2. Investigate the corresponding `OwnTV_Mobile` workflow.
3. Inspect the current Windows implementation.
4. Follow the complete execution path.
5. Compare behavior, not just class or property names.

Document differences using these statuses:

- Verified.
- Partially verified.
- Not implemented.
- Unknown.
- Planned.

Never assume that a property or method existing in upstream code means the corresponding functionality is implemented in Windows.

Preserve applicable GPL-3 license and copyright notices.

Never modify upstream repositories.

---

## 5. Code Quality and Architecture

### Code conventions

- Code, identifiers and comments must be in English.
- Chat explanations and user-facing reports must be in Portuguese.
- Follow existing project naming conventions.
- Prefer readable and maintainable code.
- Avoid unnecessary dependencies.
- Handle exceptions and asynchronous operations correctly.
- Dispose resources appropriately.
- Avoid blocking the WPF UI thread.

### Architecture

Before introducing architectural changes:

1. Inspect the existing implementation.
2. Identify existing reusable components.
3. Evaluate the impact on dependent modules.
4. Prefer consistency with the current architecture.
5. Document significant decisions.

Do not introduce a new architectural pattern simply because it appears cleaner in isolation.

---

## 6. Data Integrity and Persistence

Data integrity is a high-priority requirement.

Pay particular attention to:

- SQLite operations.
- Database migrations.
- Source identification.
- Catalog synchronization.
- ReplaceExisting behavior.
- Cache preservation.
- Rollback.
- Cancellation.
- Existing user data.

Mandatory rules:

1. Never delete existing data outside the intended operation scope.
2. Never assume a new source when an existing source may be present.
3. Preserve existing identifiers where appropriate.
4. Avoid global catalog replacement for section-specific synchronization.
5. Protect pre-existing data during failed imports.
6. Do not introduce schema changes without justification.
7. Test migrations and persistence changes.

Any potentially destructive database operation requires explicit user approval unless its safety and scope have already been established.

---

## 7. Testing and Validation

### Testing principles

- Reuse existing testing frameworks.
- Do not introduce dependencies unnecessarily.
- Prefer deterministic tests.
- Avoid real IPTV services and credentials.
- Use local fixtures and temporary databases.
- Test negative scenarios and edge cases.

### Validation strategy

Do not run builds or the complete test suite after every minor edit.

Instead:

1. Complete a logical group of changes.
2. Execute targeted tests.
3. Resolve failures.
4. Execute the full relevant test suite.
5. Run the solution build.
6. Inspect the final diff.

Use the actual solution and test projects found in the repository.

Never claim that a build or test passed without executing it.

### Regression protection

Preserve existing behavior in:

- Stalker.
- M3U.
- Xtream.
- Existing catalog queries.
- Playback.
- EPG.
- UI state management.
- Database persistence.

Existing functionality must not be removed or silently changed as part of unrelated development.

---

## 8. Security and Privacy

- Never read or output `.env` files.
- Never expose private keys, credentials, tokens or passwords.
- Never use real IPTV credentials in tests.
- Never include private service URLs in documentation.
- Avoid sending sensitive application data to external AI providers.
- Do not upload secrets or production databases to models.
- Preserve applicable upstream copyright and license notices.

Use only the minimum information required by each agent.

---

## 9. Git and Change Management

When the primary Build agent completes a task, inspect the working tree and identify all changes.

### Automatic commit and push policy

After successful validation, automatically:

1. Run `git status`.
2. Inspect the complete diff.
3. Confirm that no unrelated user changes will be included.
4. Stage only files modified by the current task.
5. Create a descriptive commit.
6. Push the current branch to its configured upstream.

This preserves the project's automatic commit and push workflow.

### Safety restrictions

Never:

- Use `git push --force`.
- Use `git reset --hard`.
- Use `git clean`.
- Overwrite unrelated user changes.
- Stage all files blindly using `git add -A`.
- Amend an existing commit without explicit approval.
- Commit when critical validation failures remain.
- Push if the current branch or upstream destination is ambiguous.

If pre-existing modifications prevent safe separation of changes, stop and report the situation instead of staging or publishing unrelated work.

If validation fails, do not commit or push the incomplete implementation.

Do not commit or push upstream reference repositories.

---

## 10. Documentation Workflow

The project maintains a dedicated GitHub Wiki.

Documentation agent:

`owntv-windows-wiki`

Skill:

`owntv-wiki-documentation`

After significant changes, evaluate documentation impact.

Update documentation when changes affect:

- Architecture.
- User-visible functionality.
- Domain models.
- Persistence.
- Integrations.
- Synchronization.
- Playback or EPG.
- Configuration.
- Feature parity.
- Architectural decisions.

Do not update the Wiki for trivial changes that do not affect documented behavior.

Documentation must distinguish:

- Upstream behavior.
- Actual Windows implementation.
- Planned functionality.
- Known limitations.

The Wiki must reflect implemented and verified behavior, not development intentions.

Review Wiki changes before publication.

Never modify application source code through the documentation agent.

---

## 11. Completion Report

Every significant task must end with a concise Portuguese report containing:

1. Implemented functionality.
2. Important files modified.
3. Tests executed and actual results.
4. Build result.
5. Independent review result, when applicable.
6. Documentation changes, when applicable.
7. Remaining limitations.
8. Git commit and push status.

Do not declare a feature complete when critical or high-severity issues remain.

The final objective is a reliable, maintainable and functionally faithful OwnTV.Windows implementation, developed with maximum practical AI autonomy and minimum unnecessary user intervention.