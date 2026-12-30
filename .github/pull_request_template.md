<!-- PR title: type(scope): description. Allowed types: feat, fix, refactor, docs, test, build, ci, chore, perf. -->

## Summary

<!-- Describe the delivered outcome in one short paragraph. Link related issues or pull requests where useful. -->

## Changes

<!-- Use concise bullets for the implemented behavior, relevant tests, and documentation. For ai-defect remediation, link the numbered AI Defect CAR here and apply ai-defect to this pull request. -->

## Validation

- Build succeeds
- Tests pass
- Relevant documentation updated
- No unnecessary breaking change introduced
- Desktop and mobile smoke test completed against the local executable
- UX test scenario follow-up: #<linked scenario Task> under #<standalone UX coverage Feature> (starts after implementation closure, completed applicable UX review with explicit maintainer acceptance, and implementation merge into the relevant delivery branch; unstaged work records acceptance directly), or Not applicable — <reason>

<!-- Keep only truthful results. Include test totals/skips when known. For checks not run or not applicable, say so explicitly; the smoke-test bullet is expected for UI changes. A Console or Workplace UX PR must link its independent test-scenario-task and the standalone UX coverage Feature that owns it, even for a single scenario (the Task is blocked by the implementation issue but is a Sub-issue only of the coverage Feature), or explain why an existing journey already covers the change. The UX PR still maintains existing tests. Close the implementation issue on merge only if its implementation closure prerequisites are satisfied; staged work records explicit maintainer UX acceptance in UX review, while unstaged UX work retains direct acceptance. UX review does not own reusable Playwright scenarios. -->

<!-- Reference the owning Epic and Feature for structured initiative work; independent work may use its own issue. Record the planned release milestone only when explicitly assigned; the milestone is not the Git delivery target. Identify the Feature delivery target (inherited designated Epic integration branch, otherwise main unless explicitly overridden), implementation/remediation target when different, and implemented Tasks (with their owning Task Group where applicable). For non-default targets reference and explicitly close issues after verifying gates; only use auto-closing keywords for main when every closure prerequisite is satisfied. Do not prematurely close Task Group, Stage, Feature or Epic umbrellas on intermediate PRs. For final staged Feature delivery link the direct final validation Review Task, required review and remediation Stages, accepted candidate revision, and scoped maintainer exceptions if any. Reassess materially changed reviewed scope after corrections or rebases. For a final Epic delivery PR, link the mandatory architecture and planning and integration preparation Stages, all required Features and direct Epic delivery validation Review Task, any required Remediation, accepted consolidated revision and scoped exceptions. Do not close the Epic on preparation or readiness alone. Close a Feature when its complete qualified scope is integrated into its own designated target; the Epic closes only after aggregate validation and integration into main. -->

<!-- When splitting or removing integration coverage, use this section to map each affected case or data row and its guarantee to the named replacement and any retained integration test. Include the commands, profiles and results that establish equivalence. See "Migrating integration tests" in docs/contributing/testing.md. -->

## Breaking changes

None.
