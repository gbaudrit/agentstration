# GitHub governance

Agentstration uses trunk-based development: short-lived branches are merged through pull requests into `main`, normally with squash merge. For a coherent milestone requiring coordinated delivery, a designated temporary integration branch may collect validated Tasks before a consolidated pull request into `main`. Permanent GitFlow-style integration branches are not part of the workflow.

## Versioned repository configuration

The repository keeps reviewable governance files in Git:

- `.github/workflows/ci.yml` classifies changed paths, restores, builds, tests, verifies formatting on changed .NET files, checks Windows host lifecycle behavior, and builds the container on Linux;
- `.github/workflows/pull-request-metadata.yml` validates pull request titles and descriptions whenever their content or source revision changes;
- `.github/workflows/codeql.yml` scans C# on pull requests, `main`, and a weekly schedule;
- `.github/workflows/dependency-review.yml` blocks pull requests that introduce known vulnerabilities of moderate severity or higher;
- `.github/workflows/release.yml` validates version tags, rebuilds and retests the product, packages the server and Workplace, and creates GitHub prereleases;
- `.github/workflows/release-source-registry-tool.yml` independently rebuilds, tests, packages, and publishes timestamped development or version-aligned release packages of the Source Registry tool;
- `.github/dependabot.yml` checks the root and autonomous AEP NuGet manifests plus GitHub Actions each week;
- `.github/CODEOWNERS`, the pull request template, and issue forms provide lightweight contribution ownership and prompts;
- `.github/rulesets/main.json` is the reproducible source definition for `main` protection;
- `.github/labels.json` is the reproducible catalog for issue classification, priority, and AI-defect labels.

Documentation validation and publication remain independent in `documentation.yml` and `publish-documentation.yml`. Publication is manual and has the only workflow permissions needed for GitHub Pages.

## Issue intake and triage

Blank issues are disabled. Contributors choose one of the structured forms under `.github/ISSUE_TEMPLATE/`:

| Form | Use when | Default label |
|---|---|---|
| Bug report | Existing behavior contradicts an expectation and can be reproduced | `bug` |
| Feature request | The primary outcome is a new user-facing or product capability | `enhancement` |
| Technical task | The primary motivation is architecture, refactoring, performance, testing, security, technical debt, technical documentation, or developer experience | `technical-task` |
| Security review — Stage | Coordinated security qualification of an implementation Feature | `technical-task` |
| Security review — specialized Task | Evidence-backed review of a defined security objective within a review Stage | `technical-task` |

Issue titles and bodies use English. Use short, explicit noun phrases (typically 2–6 words) for Epics and Features, contextual capability-and-phase titles for Stages (e.g. `Store management security review`), action-oriented titles for Tasks, and observable incorrect behavior for Bugs. Avoid redundant parent context and type, milestone or priority prefixes. The forms collect the affected area and classification as structured fields; maintainers may translate them into more specific labels during triage.

Priority is assigned through labels after impact, urgency, dependencies, and scope have been reviewed. Do not encode priority in the title.

| Priority | Criteria |
|---|---|
| `priority:P1` | Critical or blocking impact with no safe workaround, including confirmed high-impact security, data loss or corruption, broken workspace isolation, or an unusable essential path |
| `priority:P2` | Important correctness, reliability, performance, maintainability, or committed-roadmap impact, with a viable workaround and no immediate critical risk |
| `priority:P3` | Non-urgent improvement, localized technical debt, documentation, cleanup, or low-impact optimization |
| No priority label | Impact or urgency is not sufficiently evidenced |

Use exactly one priority label when evidence is sufficient. The issue's impact must justify it. Effort, implementation size, and dependency position do not determine priority by themselves.

For feature requests, reserve `priority:P1` for a missing capability that blocks a committed release or essential product use with no safe workaround. Use `priority:P2` for an important committed-roadmap or core-product capability that is not immediately blocking. Use `priority:P3` for optional, exploratory, incremental, or currently uncommitted capabilities.

For agent-initiated issues, record the proposed classification, impact and priority in the issue with supporting evidence. Keep incompletely framed proposals in `Draft`, and framed proposals awaiting maintainer confirmation in `Backlog`. Promote to `Todo` only after the maintainer confirms the need or authorizes execution and all prerequisites are satisfied. A decision already supplied by the maintainer needs no additional review. Record material triage and review decisions in the issue history rather than maintaining separate triage or provenance labels. Existing implementation and review statuses reflect actual execution progress.

GitHub API clients do not execute issue forms. Automation and coding agents must therefore reproduce the selected form's required sections, labels, and ordering explicitly. Repository-wide instructions for coding agents are maintained in `AGENTS.md`.

### Native issue types and milestone delivery

Native GitHub issue types express the delivery role, independently of the form and its required label:

| Native type | Role | Delivery target for completion |
|---|---|---|
| `Epic` | Strategic initiative grouping related Features toward a functional or architectural outcome, potentially across milestones | `main`, after complete scope integration and overall validation |
| `Feature` | Independently deliverable product, architectural or technical qualification capability; a UX coverage Feature is standalone | `main`, after its own complete delivery and validation |
| `Stage` | Coordinated delivery phase within a Feature, owned by a responsible agent and grouping one or more Tasks | Designated delivery target for implementation; verified evidence for review-only Stages |
| `Task` | Independently executable work, including user-facing slices, technical work and deferred UX qualification | Designated temporary integration branch, otherwise `main`, after its own validation; verified evidence for review-only Tasks |
| `Bug` | Existing defect | Its designated delivery target, after verification of the fix |

Prefer the native Epic → Feature → Stage → Task hierarchy for coordinated implementation. Create or reuse contextual implementation and security review Stages for new and actively reconciled implementation Features, even for one Task per Stage. Other stages are optional; pure qualification Features (including standalone UX coverage) and non-product administration do not require the pair. Use the Technical task form and `technical-task` for general coordination Stages, and the dedicated security review form for security review Stages; keep direct Feature → Task decomposition for unstaged work. A milestone represents planning, not a hierarchy level. Create a Feature umbrella for coordinated delivery of a single capability, or an Epic umbrella for several related capabilities. Use native Sub-issues for genuine decomposition and keep standalone work standalone. An Epic may span multiple milestones, and a milestone may contain several initiatives or independent issues. Define overall acceptance criteria, the designated integration branch if any, and the consolidated delivery PR when known. A mixed release or unrelated collection of issues does not require an artificial umbrella. Select the form according to the primary outcome: a user-facing slice may use the feature form and `enhancement` label while being a native Task; technical work uses the technical form and label. Preserve those classification labels. Deferred UX Tasks belong to a separate standalone coverage Feature, linked to each implementation issue by an execution dependency rather than its implementation hierarchy.

Close a Task when its own acceptance criteria, implementation, required tests, review, validation (including explicit maintainer UX validation when applicable), and integration into its designated delivery target are evidenced, and its genuine Sub-issues and blocking dependencies are resolved or explicitly waived by the maintainer. A required PR must have merged into that target. Do not keep such a Task open only because the milestone's consolidated PR has not merged into `main`. An isolated work branch, an open PR, or an implementation claim is insufficient. Work without an explicit integration branch is delivered into `main`. Explicitly designate a temporary delivery branch for staged implementation Features (reuse the milestone branch when applicable), allowing the implementation Stage to close and its required security review to complete before final merge into `main`. Never require final merge before its own pre-merge review. Apply the same evidence and delivery-target requirements to standalone Bug fixes and technical Tasks.

Close an implementation Stage only after its required Tasks, dependencies, acceptance and validation gates, and delivery into its designated target are evidenced. Close a review-only Task or qualification Stage when its evidence and required outcomes are verified and blocking findings are resolved or explicitly waived; a separate merge into `main` is not required for review evidence. Any code remediation follows normal implementation gates. Sub-issue progress alone does not establish completion.

Close a Feature only after all genuine Sub-issues are completed or explicitly waived, its own acceptance criteria, validation and blocking dependencies are satisfied (or the blockers explicitly waived), and the complete Feature delivery is integrated into `main`. Close an Epic only after the equivalent gates are satisfied for its complete scope, including its required Features. Neither an intermediate Task merge nor completion of one Feature or milestone closes an Epic. A Feature delivered independently to `main` may close before its Epic. Independent coverage Features and their scenario Tasks do not block implementation Feature or Epic closure solely by being linked to implementation, but still count toward milestone completion.

Reference the delivery PR or commit and validation evidence in each implementation Task; review-only Tasks instead identify the reviewed revision and the accepted review deliverable. Close Tasks explicitly when their non-default integration branch receives the validated change; do not rely on automatic issue closure for a non-default PR target. Use auto-closing keywords in PRs into `main` only when the merge satisfies every closure prerequisite, and never close a Stage, Feature or Epic umbrella on an intermediate Task or Feature PR. Reference the review Stage and reviewed revision in the final Feature delivery PR. Reconcile existing milestones from evidence; a hierarchy or type migration does not establish completion. Report client limitations for native issue types rather than creating replacement labels.

### Stage ownership and security review

- A Stage is the unit of coordinated agent responsibility. One responsible agent owns scope, Task selection and allocation, prerequisites, progress, evidence and completion. The owner may delegate bounded, authorized Tasks to sub-agents and remains accountable for verifying results, coordinating remediation, maintaining native statuses and closing the Stage. Record responsibility and handoffs in the issue; separate GitHub identities are not required.
- The security review Stage is a required pre-final-delivery gate for implementation Features. Make it natively `Blocked by` the implementation Stage, not every implementation Task; decompose review work into one or more native Tasks beneath the review Stage. Add Task-to-Task dependencies only for genuine ordering. Prefer an independent reviewer; disclose limitations. Use `technical-task` and the dedicated native security review forms. Select applicable reviews proportionately, justify exclusions and record the scoped conclusion, reviewed commit, evidence, findings, dispositions and limitations.
- Limit reviews and delegated work to authorized repository source, documented design, configuration, approved deterministic local fixtures and CI evidence. Do not perform intrusive or external testing, disclose credentials or exploit details, or claim unsupported assurance. Escalate sensitive findings privately through approved channels. The Stage owner coordinates remediation and re-review, records explicit maintainer exceptions with rationale and remaining risk, and leaves incomplete or blocking work open. If material changes invalidate the review, reopen affected review Tasks and the Stage as needed before final delivery. A completed review is scoped assurance, not a guarantee of security.

Use the versioned native [security review issue forms](https://github.com/gbaudrit/agentstration/tree/main/.github/ISSUE_TEMPLATE): the Stage form and nine specialized Task forms. Their fixed review objectives and common result contract are canonical, not executable configuration. API-created issues must reproduce the selected form's required sections, prefilled objectives and result structure, with its native type and classification label; preserve the objectives and record actual evidence at execution. The form controls framing, not completion: the Stage owner verifies the checklist, result and native relationships. Reconcile existing issues in place rather than duplicate them.

### Native issue status

Use the native GitHub issue status as the source of truth when available rather than duplicating it with labels or requiring a GitHub Project. Projects may provide optional planning and reporting views without a second manually maintained execution status. Use `Draft` for incomplete framing, `Backlog` for identified but not yet ready work (including pending confirmation or unmet prerequisites), `Todo` for a framed, validated and actionable issue with satisfied prerequisites, `In progress` for active implementation or qualification, and `In review` for work awaiting review or required validation. Completed issues are closed as `Done`; `Not planned` and `Duplicate` are distinct closure reasons. A milestone represents planning: backlog issues may already belong to a milestone. An unset native status is unclassified, not evidence of readiness. Agents actively update native issue statuses when evidence changes. When preparing or taking ownership of work, check readiness and promote a `Backlog` issue to `Todo` once the scope is validated and all native blocking dependencies and other prerequisites are satisfied. No redundant reconfirmation is required for work already approved by the maintainer. On each closure check dependent issues, move newly eligible dependents to `Todo`, and leave those still blocked or unvalidated in `Backlog`. Set `In progress` when implementation starts and `In review` while required review or validation is pending. Only close as `Done` once the applicable closure gates are satisfied. Do not overwrite a status reflecting active implementation or review. Base transitions on observed implementation and validation evidence. Report clients' status-update limitations rather than inventing a label.

A Stage's prerequisites govern all its Tasks: keep not-yet-started Tasks in `Backlog` while the Stage cannot start, even without duplicate native blocking links on its children. When a Stage becomes eligible, its owner moves it and eligible Tasks to `Todo`; update it to `In progress` while work is active and `In review` when the consolidated deliverable awaits acceptance. Reevaluate the Stage and its Tasks on each relevant dependency or result change. Close as `Done` only after all applicable gates, then reevaluate successor Stages and their Tasks.

### Issue hierarchy and relationships

When an issue is a genuine child or decomposition of a parent issue, create it and attach it to the parent with GitHub's native Sub-issue relationship. A textual `Parent: #123` or `Child of #123` reference, reciprocal links in issue bodies, or a checklist entry never replaces that relationship. Textual references may remain as a readability aid.

Use native `Blocked by` / `Blocking` relationships for established execution dependencies and `Related to` for non-hierarchical associations; verify dependency relationships on both issues. Textual dependency references do not establish native dependencies. These relationships serve different purposes: an issue can be a Sub-issue of one parent and also depend on another issue. Do not use the delivery umbrella as an execution blocker for its own Tasks, encode execution order as hierarchy, or introduce circular dependencies. Before closing a parent, verify that all its genuine Sub-issues are closed or that an explicit maintainer-approved exception is documented on the parent issue.

### UX test scenario follow-up

A feature request or other issue that adds or materially changes a Console or Workplace journey records its UX impact and planned browser scenario. After the implementation issue has a number, create a separate, independent issue with the Technical task form and both `technical-task` and `test-scenario-task` labels before opening the UX implementation pull request. Use the native GitHub dependency relationship: the scenario task is `Blocked by` the implementation issue, never the reverse. Verify both sides of the relationship and link the two issues in both bodies for readability. Do not attach the scenario as a Sub-issue of its implementation issue. The scenario task describes the routes, deterministic prerequisites, user actions, and observable success and expected-failure assertions. If an existing Playwright journey already covers the change, document that evidence and mark the follow-up `Not applicable` instead.

For every implementation initiative with at least one deferred scenario, create or reuse a standalone native `Feature` named `<initiative> UX coverage` (e.g. `Durable execution UX coverage`) using the Technical task form (Testing category) and `technical-task`. Only individual scenario Tasks use `test-scenario-task`. Attach all corresponding scenario Tasks as native Sub-issues of their coverage Feature, preserving the separate `Blocked by` dependency on each implementation issue. The coverage Feature has no parent; associate it with the implementation initiative using a non-blocking native `Related to` relationship. Do not make it an implementation Sub-issue or blocker, or create a duplicate umbrella scenario. Assign the coverage Feature and scenario Tasks to their implementation delivery milestone, reusing the Feature for the same initiative and milestone even for a single scenario. For initiatives spanning milestones, group the scenarios by their corresponding delivery milestone. If no milestone is assigned, do not invent one. Create or reuse the coverage Feature and verify its relationships before opening the UX implementation pull request.

The UX pull request links both the scenario task and its coverage Feature in its Validation section. It still includes tests for behavior changes, repairs affected existing Playwright tests, and reports desktop and mobile smoke results. Only the new reusable Playwright journey is deferred. Keep the scenario in `Backlog` until the implementation issue is complete and closed as `Done`, the maintainer explicitly validates the implemented UX in the pull request or implementation issue, and the UX implementation pull request has merged. Record the validation and merged pull request in the scenario task before moving it to `Todo` and starting its implementation. Merge alone does not establish explicit UX validation.

Close the implementation issue independently when its acceptance criteria, required validation (including explicit UX acceptance), and integration into the designated delivery target are satisfied, and its genuine Sub-issues and other blocking dependencies are resolved or covered by an explicit maintainer-approved exception. Apply the default-branch auto-closing keyword rule above, or close the issue explicitly after verifying all closure gates. Do not wait for the deferred scenario or move a completed implementation issue back to `In progress` because the scenario remains open. Close the scenario task when its journey has merged and the catalog marks its surface `covered`, or with an explicit reasoned maintainer waiver. The coverage Feature closes independently only after all expected scenarios are completed or explicitly waived by the maintainer, the complete expected coverage is integrated into `main`, and required validation and catalog registration are evidenced. The milestone still includes both delivery axes and is not fully complete while its coverage Feature or required scenario Tasks remain open without a documented waiver.

Reevaluate the coverage Feature's native status whenever a scenario or prerequisite changes: `Backlog` while no remaining scenario can start and qualification is not active or awaiting review, `Todo` when at least one is eligible and no qualification work is active or awaiting final review, `In progress` during active qualification, and `In review` when the complete coverage awaits final review, required validation or integration into `main`. Keep it open until the Feature closure gates, including integration into `main`, are satisfied. Sub-issue progress alone does not establish completion.

For existing deferred scenarios, locate or create the applicable coverage Feature, migrate the existing Tasks as its native Sub-issues, and verify that the independent native dependencies and milestone assignments are preserved. Do not recreate scenario issues or infer completion from migration. Other genuine implementation Sub-issues remain subject to their normal closure rules.

### Architecture documentation reconciliation

Architecture documentation uses a transverse reconciliation task when a planned review is due or when accumulated implementation changes warrant a repository-wide comparison. Individual feature and technical issues still update directly affected documentation; they do not each need to audit the entire DAT.

Create the reconciliation with the Technical task form. Apply native `Task` and `technical-task` as its one form classification label, then add `documentation` and `documentation:architecture`. `documentation` identifies documentation work generally; `documentation:architecture` specializes it for DAT, C4, architectural diagrams, and related maintenance. This classification is independent from `test-scenario-task`, which is reserved for the deferred UX automation workflow.

The issue records a baseline or change range and inspects:

- executable composition, module/storage boundaries, architecture tests, and other implementation evidence;
- the shared LikeC4 model and published L1–L3 views;
- DAT narrative plus Mermaid dynamic and deployment views;
- links to accepted ADRs and whether the documented consequences still match implementation.

Reconciliation may update documentation to reflect behavior that is both implemented and already decided. It may also report a discrepancy or a missing decision. It must not silently rewrite an accepted ADR, normalize implementation drift as if it were intentional, or invent a product architecture choice. A significant missing choice remains owned by the feature or technical change that introduced or proposes it, and that owning change supplies the ADR.

Validation includes LikeC4 validation and the complete Docusaurus build. Run or cite focused architecture tests when the reconciliation touches or makes claims about enforced project boundaries.

## AI defect learning

The `ai-defect` label marks a structural, architectural, behavioral, or code-quality defect introduced by an AI-generated or AI-assisted change. It supplements the issue's type and priority labels; it does not replace either.

When an agent resolves a labeled issue, the corrective pull request must also carry `ai-defect` and add or update one [AI Defect CAR](../ai-defects/index.md). The CAR uses the issue number as its identifier and captures evidence, faulty assumptions, missed signals, safeguard gaps, the correction, prevention, and completed validation. This is distinct from an ADR: a CAR identifies and addresses the causes of a defect, while an ADR records a durable architectural decision.

The pull request metadata check runs when labels change and rejects an `ai-defect` pull request that does not change a numbered CAR under `docs/ai-defects/` or link that CAR from the pull request description.

## Apply the issue label catalog

GitHub stores labels remotely. Committing `.github/labels.json` documents the intended classification, priority, and AI-defect labels but does not create them by itself.

Preview the label catalog without changing GitHub:

```powershell
./scripts/github/apply-issue-labels.ps1 -DryRun
```

Create missing labels and update the color and description of existing labels:

```powershell
./scripts/github/apply-issue-labels.ps1
```

To target a repository explicitly:

```powershell
./scripts/github/apply-issue-labels.ps1 -Repository "gbaudrit/agentstration"
```

The script requires an authenticated GitHub CLI with permission to manage labels. It is idempotent, updates only labels declared in the catalog and the generated preview labels, and never deletes unrelated labels.

The former agent-triage labels are retired. Their historical assignments were not reliable evidence of readiness or confirmation; do not infer a review decision or bulk-change native issue statuses from them. Removing labels from the catalog prevents recreation but does not remove existing GitHub labels; delete the retired remote labels explicitly. Do not replace them with new status labels.

## Checks and pull requests

Pull requests to `main` run these workflows:

| Check | Purpose | Required by the prepared ruleset |
|---|---|---|
| `pull-request-metadata` | Require PR metadata and an AI Defect CAR for `ai-defect` remediation | Yes |
| `build-and-test` | Restore, Release build, tests, and changed-file formatting for Agentstration and the complete AEP solution | Yes |
| `container` | Validate the production Docker build after code validation | No |
| `CodeQL / C#` | Static security analysis | No; review after initial successful scans |
| `dependency-review` | Reject vulnerable dependency additions | No; recommended after repository feature availability is confirmed |

The stable required-check contexts are `build-and-test` and `pull-request-metadata`. Do not rename either job without updating the ruleset and reconfiguring GitHub.

The CI workflow keeps `build-and-test` present for documentation-only pull requests but short-circuits its expensive .NET steps when no product or build input changed. Complete AEP validation runs only when the autonomous subtree or its shared CI inputs change. Container validation is path-aware, runs independently from the required .NET check, and uses the GitHub Actions BuildKit cache. Linux and Windows .NET jobs cache the NuGet global-packages folder while still running restore and NuGet audit on every relevant revision. The C# CodeQL workflow also ignores documentation-only pull requests and pushes; its scheduled and manual scans remain complete.

Format verification is deliberately incremental: the current codebase has pre-existing `dotnet format` debt, so CI verifies every changed C# or Razor file without forcing an unrelated repository-wide rewrite. A separate cleanup can establish a clean full-repository baseline later.

Pull request titles use the same Conventional Commit form as commits: `type(scope): description`, with optional scope and optional `!` for a breaking change. Descriptions use the repository template in this order: `Summary`, `Changes`, `Validation`, then `Breaking changes`. Keep the summary outcome-focused and the changes concise. Validation must report only checks actually completed, with test totals and optional skips when known; UI changes also report desktop and mobile smoke testing against the local executable. Backward-compatible changes state `None.` under `Breaking changes`, while incompatible changes describe both impact and migration. The `pull-request-metadata` check enforces the title, exact section order, non-empty content, and bullet lists for Changes and Validation.

The ruleset requires pull requests, resolved review conversations, linear history, squash merges, an up-to-date branch, and the `build-and-test` and `pull-request-metadata` checks. It prevents branch deletion and force pushes. Because the project currently has one principal maintainer, it requests no mandatory approval and does not require a CODEOWNER approval; reviews remain strongly encouraged.

## Bootstrap and apply the ruleset

GitHub stores active rulesets remotely. Committing `.github/rulesets/main.json` documents the intended state but does not protect `main` by itself.

Rulesets and protected branches are not available for a private repository owned by a GitHub Free personal account. While this repository remains private on that plan, the definition stays prepared but cannot be applied. Application becomes available after making the repository public, upgrading the owner to GitHub Pro, or moving an organization-owned repository to an eligible Team/Enterprise plan. `CODEOWNERS` likewise remains versioned but cannot be enforced as a private-repository code-owner rule on GitHub Free.

Bootstrap in this order because GitHub may not accept or expose a status check until it has run:

1. Merge or push `.github/workflows/ci.yml`.
2. Let CI complete successfully at least once.
3. Verify that the `build-and-test` check exists.
4. Preview the ruleset application.
5. Apply the ruleset and confirm that `build-and-test` is required.

```powershell
./scripts/github/apply-main-ruleset.ps1 -DryRun
./scripts/github/apply-main-ruleset.ps1
```

To target a repository explicitly:

```powershell
./scripts/github/apply-main-ruleset.ps1 -Repository "gbaudrit/agentstration"
```

The script requires an authenticated GitHub CLI (`gh auth login`) whose token can administer repository rules. It discovers the current repository when `-Repository` is omitted, creates `main-protection` when absent, and updates the existing branch ruleset with that name. It never reads or stores a token in the repository.

`-DryRun` validates and prints the local definition without calling the Rulesets API, so it also works while the private repository is on GitHub Free. A real application reports the plan limitation explicitly when GitHub returns it.

## Private-repository feature availability

The core `build-and-test`, container, documentation, and Dependabot workflows remain usable for a private repository on GitHub Free. GitHub-hosted CodeQL code scanning and Dependency Review are different: for private repositories they require an organization with GitHub Code Security or GitHub Advanced Security; GitHub Pro alone does not enable them.

Consequently, the CodeQL and Dependency Review jobs run automatically for public repositories and are skipped while this repository is private. If the repository later moves to an eligible organization and Code Security is enabled, create the repository Actions variable `ENABLE_GITHUB_CODE_SECURITY=true` to activate both jobs without changing the workflows.

## GitHub settings

The following settings are remote and must be checked in the repository UI:

- enable squash merging and automatic deletion of head branches;
- disable merge commits; disable rebase merging unless maintainers deliberately want a second linear merge path;
- enable the dependency graph, Dependabot alerts, and Dependabot security updates;
- enable secret scanning, push protection, and private vulnerability reporting when available for the repository and plan;
- enable code scanning with this repository's advanced CodeQL workflow, not a duplicate default setup;
- confirm Actions workflow permissions remain read-only by default.

After CodeQL and Dependency Review have completed successfully and their repository features are available, maintainers may add them as required checks. Keep that decision separate from the initial bootstrap so a plan limitation or first-run setup cannot deadlock `main`.

## Product releases

The root `Directory.Build.props` is the product-version source of truth. A release requires a matching notes file under `docs/releases/` and a tag named `v<version>` on a commit already contained in `main`. The release workflow rejects mismatched versions and non-main commits before building artifacts.

Docker Hub publication requires an existing `agentstration/agentstration` repository and these GitHub Actions repository secrets:

- `DOCKERHUB_USERNAME`: the Docker Hub account allowed to push the repository;
- `DOCKERHUB_TOKEN`: a scoped Docker Hub access token with write permission. Do not store an account password.

For example, after the release change has merged, the version and release notes have been advanced to a new immutable version, and all required checks have passed:

```powershell
git switch main
git pull --ff-only
$version = "0.2.0-alpha.2" # Example; it must match Directory.Build.props and docs/releases/$version.md.
git tag -a "v$version" -m "Agentstration $version"
git push origin "v$version"
```

GitHub Actions then repeats restore, Release build, and tests; publishes framework-dependent server and Workplace ZIPs plus `SHA256SUMS`; pushes the server/Console image to Docker Hub for `linux/amd64` and `linux/arm64`; records its manifest digest; and creates a GitHub prerelease using the version-specific notes. Alpha container releases publish the immutable version tag and the moving `alpha` channel, never `latest`. Do not move or reuse a published tag. Correct a failed release through a reviewed commit and a new prerelease identifier.

## Source Registry tool releases

`Agentstration.SourceRegistry.Tool` deliberately shares the central product version because it implements the contracts accepted by that Agentstration release. The dedicated `release-source-registry-tool.yml` workflow has two publication paths:

- a relevant push to `main` publishes a development prerelease such as `0.3.0-alpha.1.dev.20260910213045.<run-id>.<attempt>`; the UTC timestamp makes the build recognizable, while the run identity and attempt make concurrent runs and reruns unique;
- the shared immutable `v<version>` tag publishes the exact central version. A suffix such as `-alpha.2` produces an official NuGet prerelease, while a version without a suffix produces a stable package.

Both paths run the focused tests and installed-package smoke test before publication. There is no independent tool tag or version file. Development packages are CI snapshots, not release identities, and consumers must pin their full exact version.

NuGet.org publication uses trusted publishing and does not use a long-lived API-key secret. The NuGet account `gbaudrit` must own `Agentstration.SourceRegistry.Tool` and configure a trusted publishing policy with:

- repository owner: `gbaudrit`;
- repository: `agentstration`;
- workflow file: `release-source-registry-tool.yml`;
- environment: empty, because the release job does not select a GitHub environment.

The policy may remain pending until its first successful publication. Create or reactivate it before merging a change that should publish the first development package, or before pushing the shared release tag. NuGet.org uses the dedicated workflow's GitHub OIDC identity to activate and bind the policy. The package and its `SHA256SUMS` are retained as workflow artifacts, while the product workflow remains responsible for the shared GitHub Release. Package versions are immutable and must never be reused.
