
---
description: >
  Complete OwnTV.Windows feature porting workflow.
  Coordinates upstream investigation, implementation,
  testing, independent review and documentation.
agent: build
subagent: false
---

# OwnTV Feature Porting Workflow

Feature or task:

$ARGUMENTS

You are responsible for coordinating the complete
implementation workflow for this OwnTV.Windows feature.

Your objective is to deliver a tested, reviewed and
documented implementation with upstream functional parity.

Do not stop after producing a plan.

Execute the complete workflow autonomously, subject
to the project rules in AGENTS.md.

---

# PHASE 1 — Understand the task

1. Understand the requested functionality.
2. Inspect existing conversation context.
3. Inspect the relevant Windows implementation.
4. Identify potentially affected modules.
5. Check the current Git working tree.
6. Identify unrelated pre-existing modifications.

Do not overwrite existing user changes.

If the task has already been discussed in detail,
reuse those decisions instead of asking again.

Load the skill:

- owntv-porting

Load additional skills when relevant:

- owntv-architecture
- owntv-data-integrity

If the task is genuinely ambiguous at product level,
request clarification before making irreversible decisions.

Do not ask questions about implementation details
that can be investigated.

---

# PHASE 2 — Upstream investigation

Invoke the owntv-analyst subagent.

Provide:

- Feature description.
- Relevant existing Windows files.
- Known requirements.
- Relevant architectural constraints.

Require the analyst to load the owntv-porting skill.

The analyst must investigate:

1. OwnTV_Core tag core-1.0.72.
2. The corresponding OwnTV_Mobile implementation.
3. Current OwnTV.Windows implementation.
4. Complete execution paths.
5. Models and dependencies.
6. Persistence and network behavior.
7. Error handling.
8. Existing tests.
9. Behavioral differences.
10. Implementation requirements.

Wait for the analyst's result before implementation.

The analyst must return:

- Upstream behavior.
- Existing Windows behavior.
- Identified differences.
- Required modifications.
- Relevant files.
- Acceptance criteria.
- Test scenarios.
- Risks and unresolved questions.

Do not implement speculative behavior.

If evidence is incomplete, investigate further.

---

# PHASE 3 — Implementation planning

Analyze the investigation results.

Define a concise implementation plan.

Identify:

- Files to modify.
- New files, if necessary.
- Dependencies.
- Database impact.
- UI impact.
- Tests required.
- Potential regressions.

Load owntv-architecture when architectural changes
or significant component modifications are involved.

Load owntv-data-integrity when persistence,
catalog, synchronization, cache or database behavior
is affected.

Prefer small, logical implementation steps.

Do not unnecessarily refactor unrelated code.

---

# PHASE 4 — Implementation

Implement the feature in OwnTV.Windows.

You are the primary owner of production code.

Follow these rules:

1. Preserve existing Windows conventions.
2. Reproduce upstream behavior.
3. Implement all required execution paths.
4. Handle failures and cancellation.
5. Preserve existing data.
6. Avoid unnecessary dependencies.
7. Avoid unrelated changes.
8. Maintain compatibility with existing functionality.

Do not delegate overlapping production-code modifications.

If a task has independent components, the owntv-implementer
may be used only when that agent exists and file ownership
can be safely separated.

Do not declare implementation complete yet.

---

# PHASE 5 — Testing

Invoke the owntv-test subagent.

Provide:

- Feature specification.
- Modified production files.
- Expected behavior.
- Relevant upstream findings.
- Acceptance criteria.

Require the test agent to:

1. Inspect existing testing conventions.
2. Load relevant testing and data-integrity skills.
3. Create or update tests.
4. Test normal scenarios.
5. Test error conditions.
6. Test edge cases.
7. Test regression scenarios.
8. Execute relevant tests.

The test agent may modify authorized test files only.

It must never modify production code.

Wait for the test report.

If failures exist, inspect them and correct production
implementation where appropriate.

Do not weaken tests merely to obtain a passing result.

---

# PHASE 6 — Independent review

Invoke the owntv-reviewer subagent.

Provide:

- Original feature requirements.
- Analyst findings.
- Modified production files.
- Git diff for this task.
- Test results.

The reviewer must independently verify:

1. Functional correctness.
2. Upstream parity.
3. Data integrity.
4. Error handling.
5. Async behavior.
6. Existing functionality.
7. Architectural consistency.
8. Test completeness.

The reviewer is read-only.

Wait for its report.

Resolve all confirmed CRITICAL and HIGH findings.

Resolve MEDIUM findings when they affect correctness,
reliability or expected functionality.

LOW findings may be reported for later consideration
when they do not prevent completion.

---

# PHASE 7 — Correction and revalidation

After corrections:

1. Run relevant tests again.
2. Run the full test suite when practical.
3. Execute dotnet build OwnTV.Windows.sln.
4. Inspect the complete task diff again.
5. Verify acceptance criteria.

Allow a maximum of three correction cycles
for test and review findings.

If problems remain after three cycles:

- Do not claim completion.
- Report unresolved issues.
- Identify blockers.
- Preserve the current implementation.
- Do not publish an invalid result.

Never invent successful test or build results.

---

# PHASE 8 — Documentation

When the implementation affects documented behavior,
invoke the owntv-windows-wiki subagent.

Require it to load:

- owntv-wiki-documentation
- Relevant evidence and documentation references.

Ask it to:

1. Inspect the actual implementation.
2. Compare relevant upstream behavior.
3. Update affected Wiki pages.
4. Update the Feature Parity Matrix.
5. Update architectural decisions when appropriate.
6. Verify source references.
7. Report unresolved documentation gaps.

The Wiki must distinguish implemented behavior
from planned or incomplete functionality.

The Wiki agent may only modify documentation.

Review its changes.

Do not automatically commit or push the separate
GitHub Wiki repository. Follow its explicit publication rules.

---

# PHASE 9 — Final validation

Before finishing, verify:

- All acceptance criteria.
- Relevant tests.
- Build result.
- Review findings.
- Upstream parity.
- Existing functionality.
- Documentation changes.
- Complete Git diff.

Check especially for unrelated modifications.

Follow the Git and commit policy defined in AGENTS.md.

Only stage files belonging to this task.

Never force push, discard user changes or commit
when validation has failed.

---

# PHASE 10 — Final report

Produce a concise report in Portuguese.

Use this structure:

## Implementação

What was implemented.

## Upstream parity

Differences found and how they were addressed.

## Files changed

Important files created or modified.

## Tests

Commands executed and actual results.

## Review

Reviewer verdict and unresolved findings.

## Documentation

Wiki pages created or updated.

## Limitations

Remaining differences or blockers.

## Git

Commit and push status, when applicable.

## Final status

Choose one:

- COMPLETED
- COMPLETED WITH WARNINGS
- BLOCKED

Never report COMPLETED if important acceptance
criteria remain unsatisfied.
