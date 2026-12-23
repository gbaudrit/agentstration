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
- UX test scenario follow-up: #<linked scenario Task> under #<standalone UX coverage Feature> (starts after implementation closure, maintainer UX validation and merge), or Not applicable — <reason>

<!-- Keep only truthful results. Include test totals/skips when known. For checks not run or not applicable, say so explicitly; the smoke-test bullet is expected for UI changes. A Console or Workplace UX PR must link its independent test-scenario-task and the standalone UX coverage Feature that owns it, even for a single scenario (the Task is blocked by the implementation issue but is a Sub-issue only of the coverage Feature), or explain why an existing journey already covers the change. The UX PR still maintains existing tests. Close the implementation issue on merge only if all implementation closure prerequisites, including explicit maintainer UX validation, are satisfied. -->

<!-- Identify the delivery target (main or designated temporary milestone integration branch) and link the implemented Tasks. For non-default targets, reference the Task and close it explicitly after verifying its closure gates; do not rely on auto-closing keywords. Only use auto-closing keywords for main when all closure prerequisites will be satisfied by the merge. Do not auto-close a Stage, Feature or Epic umbrella from an intermediate Task or Feature PR. For staged implementation, reference the relevant Stage; before final Feature delivery to main, link the completed security review Stage, reviewed revision and recorded conclusion or explicit maintainer exception. Material changes to the reviewed scope require reassessment before delivery. Feature and Epic closure requires complete scope integration into main and satisfaction of their respective acceptance and validation gates. -->

<!-- When splitting or removing integration coverage, use this section to map each affected case or data row and its guarantee to the named replacement and any retained integration test. Include the commands, profiles and results that establish equivalence. See "Migrating integration tests" in docs/contributing/testing.md. -->

## Breaking changes

None.
