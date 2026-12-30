# GitHub governance

Agentstration uses trunk-based development: short-lived branches are merged through pull requests into `main`, normally with squash merge. For a coherent Epic requiring coordinated delivery, a designated temporary integration branch may collect qualified Features before a consolidated pull request into `main`. A staged Feature may also have an explicitly designated implementation/candidate branch before final delivery to its own target. Permanent GitFlow-style integration branches are not part of the workflow.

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

| Form | Use when | Default labels |
|---|---|---|
| Bug report | Existing behavior contradicts an expectation and can be reproduced | `bug` |
| Feature request | The primary outcome is a new user-facing or product capability | `enhancement` |
| Technical task | The primary motivation is architecture, refactoring, performance, testing, security, technical debt, technical documentation, or developer experience | `technical-task` |
| Task Group | Optional cohesive and delegable group of Tasks or Review Tasks under a Stage | `technical-task` |
| Security review — Stage | Coordinated security qualification of an implementation Feature | `technical-task` |
| Security review — specialized Review Task | Evidence-backed review of a defined security objective within a review Stage | `review:security` + `review:security:<specialization>` |
| UX review — Stage | Coordinated UX qualification of an implementation Feature | `technical-task` |
| UX review — specialized Review Task | Qualification of applicable user experience objectives, not reusable Playwright scenario work | `review:ux` + `review:ux:<specialization>` |
| Feature / Stage readiness Review Task | Independent qualification of prerequisites to begin work | `review:readiness` + `review:readiness:feature` or `review:readiness:stage` |
| Operational review | Evidence-backed qualification in an approved operational context | `review:operational` |
| Epic architecture and planning Stage | Frame and approve an Epic before implementation | `technical-task` |
| Epic integration preparation Stage | Coordinate transverse production and consolidated candidate preparation | `technical-task` |
| Epic delivery validation Review Task | Independently qualify the consolidated candidate before main integration | `review:delivery` + `review:delivery:epic` |
| Remediation Stage | Coordinate corrective Bugs discovered during qualification | `technical-task` |
| Feature delivery validation | Final evidence-based convergence Review Task directly under a Feature | `review:delivery` + `review:delivery:feature` |

Issue titles and bodies use English. Use short, explicit noun phrases (typically 2–6 words) for Epics and Features, contextual capability-and-phase titles for Stages (e.g. `Store management security review`), concise explicit outcome-oriented noun phrases for Task Groups (e.g. `Context Provider contracts`), action-oriented titles for Tasks and Review Tasks, and observable incorrect behavior for Bugs. Avoid redundant parent context and type, milestone or priority prefixes. The forms collect the affected area and classification as structured fields; maintainers may translate them into more specific labels during triage.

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

Native types express the delivery role independently of the selected issue form and its classification label.

| Native type | Role | Completion target |
|---|---|---|
| `Epic` | Required root of a structured development initiative, grouping one or more Features | `main`, after aggregate qualification |
| `Feature` | Independently deliverable and qualifiable capability within its delivery target; independent UX coverage is standalone | Explicit Feature delivery target, normally the inherited Epic integration branch or `main` |
| `Stage` | Coordinated phase within an Epic or Feature, owned by one responsible agent | Implementation/remediation target for code work; verified evidence for review |
| `Task Group` | Optional non-recursive, independently coordinable and delegable group of Tasks or Review Tasks inside a Stage | Verified common outcome, required child completion and applicable target/evidence |
| `Task` | Executable work producing or changing a deliverable, including reusable Playwright scenarios | Verified deliverable and applicable implementation target |
| `Review Task` | Evidence-backed qualification, including security review, UX review and direct Epic or Feature delivery validation | Verified evidence, conclusion, prerequisites and dispositions |
| `Bug` | Confirmed defect | Verified correction delivered to designated target |

Every structured development initiative must have exactly one native root Epic, even if only one Feature is initially identified or no release milestone has been assigned. Create or reuse the Epic before implementation planning; attach the known implementation Features directly beneath it and create the mandatory Epic Stages and final validation Review Task. Architecture and planning may identify additional independently deliverable Features; add them to the same Epic without creating artificial Features or a new milestone. Search for an existing owning Epic before creating one. Only genuinely isolated small changes, independent Bugs, non-product administration, independent qualification and standalone deferred UX coverage may remain outside an Epic; do not use these exceptions to avoid framing a development initiative.

Prefer Epic → Feature → Stage → Task for implementation and Epic → Feature → Stage → Review Task for qualification. Review Task is a leaf role at the same level as Task, not an extra hierarchy level. Security and UX review Stages group Review Tasks directly or in optional Task Groups, and implementation Stages group Tasks directly or in optional Task Groups. Remediation Stages group only direct Bugs, and the final delivery validation Review Task is a direct child of its Feature or Epic. Use direct Feature → Task for independent UX coverage (including reusable Playwright test code); unstaged work may use direct Feature → Task or Feature → Review Task according to its deliverable. Create exactly one implementation Stage and one security review Stage for implementation Features, UX review when Console or Workplace UX changes, and Remediation dynamically on the first confirmed in-scope review defect requiring correction. Avoid unnecessary additional Stages and select relevant Review Tasks proportionately even where only one is required. Pure qualification Features, independent UX coverage and non-product administration do not require implementation Stages. Consider review requirements from design and implementation onwards.

A Stage represents a distinct delivery responsibility, not a way to subdivide implementation. Each staged implementation Feature has exactly one contextual implementation Stage (`<capability> implementation`), even when it spans contracts, APIs, persistence, runtime, UI, providers, test authoring, several components, agents or workstreams. Decompose implementation into native Tasks directly under that one Stage or in optional Task Groups. Model real sequencing and inter-Feature handoffs with native dependencies on the smallest independently deliverable prerequisite (normally a Task; the Task Group only when its full outcome is required); do not create extra implementation Stages or block whole Features or Stages merely to express a dependency between individual Tasks. For example, keep #1585 (Context Provider contract) and #1589 (Runtime execution) under the single implementation Stage of #1697, directly or in justified optional Task Groups; place genuine handoffs to and from Agent information bindings (#1696) on the particular delivered prerequisite Tasks. Task closure still requires its own delivery and validation gates; Feature qualification remains independent and mandatory. Multiple independently deliverable outcomes can justify genuine separate Features, not artificial Features or additional implementation Stages. When reconciling duplicate implementation Stages, consolidate existing Tasks under one Stage while preserving scope, history, evidence, status and genuine prerequisites. Reconcile superseded issues explicitly; never infer completion from moving Tasks.

A Task Group is an optional, non-recursive native Sub-issue of a Stage, not a phase, Feature or substitute for the single implementation Stage. Use it for a cohesive unit of work with a meaningful shared outcome, common prerequisite, cross-Feature handoff or delegated coordination responsibility. Normally group multiple related leaf issues; justify a single-child group only for a real independent handoff or delegation boundary. Leave simple work directly under its Stage, and do not generate groups mechanically per component, agent or Task. A Stage may contain both direct leaves and Task Groups. Each group contains only native Tasks for engineering work or only native Review Tasks for qualification, consistent with the parent Stage; never mix roles or nest Task Groups, Stages, Features, Epics or Bugs. Remediation Stages still contain only direct Bugs; standalone deferred UX coverage still contains direct scenario Tasks. Final Feature and Epic delivery validation remain direct Review Tasks of their parent.

Task Groups do not imply execution order. Use the smallest genuine native prerequisite: link a Task or Review Task when only its result is needed; link a Task Group when its complete shared outcome is needed by a consumer, or when all its children share the prerequisite. Do not duplicate inherited Stage or Task Group prerequisites on every child, substitute broader groups for true leaf dependencies, block a group on its own children or parent, or introduce circular cross-Feature dependencies. Preserve genuine links when regrouping.

The Stage owner remains accountable for its full scope, allocation, validation and completion. A Task Group owner may coordinate and delegate its bounded child work to sub-agents; identify the shared outcome, scope, child references, applicable target, genuine prerequisites, owner and handoff evidence. Native type and assignment are routing signals, not authorization or evidence of readiness. Use the dedicated `task-group.yml` form with native `Task Group` and `technical-task`. API clients explicitly reproduce its required sections, criteria, evidence and native relationships. Keep leaf classification, status, milestones, evidence, and history when reconciling; regrouping never proves completion.

Every Epic requires contextual Architecture and planning and Integration preparation Stages and a final delivery validation Review Task, directly under the Epic, using the dedicated native forms even when a Stage has one child. Do not invent Features solely to group transverse tasks. Architecture and planning captures the maintainer-approved framing, affected architecture and ADRs, Feature decomposition, dependencies, delivery strategy and acceptance/validation plan. Each implementation Feature has a native Blocked by dependency on this Stage; its owner retains detailed task planning. Close planning on verified evidence, children and explicit maintainer approval.

Integration preparation owns transverse test and fixture production, architecture/documentation reconciliation, consolidated candidate and PR preparation, applicable CI and rebase on `main` as required. Its Tasks may progress on available increments; use only genuine dependencies and avoid circular prerequisites when preparation work is needed by Features. Close after verified prepared deliverables and required child completion or documented waivers, not after the independent Epic qualification. Create one direct Epic Remediation Stage dynamically only for confirmed transverse findings without a single owning Feature; otherwise correct via the owning Feature and revalidate affected scope. Relate Epic Remediation non-blockingly to integration preparation; native Bug children block affected Review Tasks, and final validation depends on required Remediation.

The direct Epic Review Task `Validate <capability> delivery` is natively blocked by all required direct Features and Stages, including planning, preparation and any required Remediation. It is not blocked by the Epic itself, the final merge or every lower-level issue. The Epic owner keeps the set current, and an independent reviewer verifies the consolidated candidate revision, actual included Feature results, cross-Feature interactions, current main/merge-policy compatibility, aggregate acceptance, CI, documentation and scoped exceptions. Reuse valid evidence; renew affected review following material changes. Close this gate on verified readiness, not on actual merge; only close the Epic on complete qualified integration into `main`. Independent UX coverage remains separate.

A milestone represents a planned release or delivery increment only, not a development initiative, hierarchy level, execution-readiness signal or branch. Do not create a milestone to organize development work. An Epic may exist without a milestone and may span releases; a release milestone can contain Features from multiple Epics and independently scheduled work. Assign milestones to the explicitly planned delivery scope (including its applicable decomposition and coverage), not mechanically to an entire Epic or every child across different releases. Do not infer release assignment from a parent, branch, issue status or integration into `main`. Record the Feature/Epic delivery targets separately from release assignments. An Epic's closure continues to mean qualified integration into `main`, not publication of a release.

During the migration of historical development-grouping milestones, create or reuse one root Epic for each coherent initiative, including initiatives with a single initial Feature. Preserve current milestone assignments, issue IDs, native relationships, scope, status and evidence while reconciling; do not move or close historical milestones until the maintainer explicitly authorizes that migration. Once authorized, remove historical grouping assignments and assign the relevant deliverables to actual release milestones without changing their qualification state. A historical milestone is not evidence that a release has been planned.

Native types are independent of labels: use `enhancement`, `technical-task` or `bug` according to the non-review form. Dedicated review forms set the exact native type and their classification; API clients set and verify both explicitly. When actively reconciling existing issues, retype evidence-only Tasks to Review Task without replacing the issue or changing status, milestones, relationships or evidence, and retain Task for implementation and reusable test authoring. Report client limitations rather than inventing substitute labels.

### Review Task classification

Review Tasks are classified by exactly one family label (`review:security`, `review:ux`, `review:readiness`, `review:delivery`, or `review:operational`) and exactly one matching specialization when the family defines one. The dedicated template fixes both labels, as declared in `.github/labels.json`; use only the family for operational qualification until specialized forms are defined. Do not apply `technical-task`, `enhancement`, or `bug` as a Review Task classification label. Stage, Task Group, Task, Feature, Epic and Bug issues do not carry `review:*` labels. Retain the appropriate non-review classification label on those issues, including `technical-task` on review Stages/Task Groups and Playwright coverage Tasks. When creating via API, reproduce and verify the template labels and native type explicitly. On active reconciliation of an existing Review Task, add its evidence-backed family and specialization, remove `technical-task` and any obsolete review classification, and preserve other applicable labels, history, status, scope, relationships and evidence. Do not infer completion or bulk relabel ambiguous work. If no approved template/family matches, request maintainer classification rather than inventing a label or misclassifying the work.

Security and UX specialized forms map directly to their family and filename suffix. Readiness uses `feature-readiness-review.yml` or `stage-readiness-review.yml` (before execution, not final candidate validation), delivery uses `feature-delivery-validation.yml` or `epic-delivery-validation.yml` (after implementation and required reviews, before final integration if pending), and operational qualification uses `operational-review.yml`. Readiness reviews are optional where an independent entry gate is genuinely needed; relate the review to its target and create a native blocking dependency only if required. Do not add a cycle or create a review for every Feature/Stage mechanically. Neither the family nor specialization changes existing Stage or delivery closure gates. Operational review requires actual evidence for live checks and explicit authorization; do not infer operational success from offline checks.

| Family | Specializations | Color |
|---|---|---|
| `review:security` | `authorization`, `isolation`, `data-protection`, `input-validation`, `trust-boundary`, `execution-safety`, `dependency`, `secrets`, `auditability` | Red |
| `review:ux` | `user-journey`, `visual-consistency`, `responsive-layout`, `accessibility`, `interaction-feedback` | Blue |
| `review:readiness` | `feature`, `stage` | Orange |
| `review:delivery` | `feature`, `epic` | Green |
| `review:operational` | None yet | Violet |

Use the family label for broad GitHub Projects views and the full specialization label for focused views. Labels express review competency, not native issue status or automatic authorization.

`main` is the default Feature delivery target; an Epic may designate a temporary branch inherited by its Features unless explicitly overridden. An Epic itself always delivers into `main`. A standalone Feature (including independent UX coverage) normally delivers into `main`. Distinguish the Feature delivery target from its implementation/candidate integration target. For staged direct-to-main work, explicitly designate a temporary working delivery branch for implementation and remediation, enabling review before the final Feature merge. An Epic integration branch may serve both roles; no separate Feature PR is required solely for qualification if all required code is already integrated there. Do not count arbitrary topic branches or required unmerged PRs as delivery. Do not create permanent integration branches or one branch per Epic by default. Rebase temporary integration branches on `main` as required before final delivery, with validation of material changes.

Close code-producing Tasks and Bugs only after criteria, tests, implementation review, blockers, required children and delivery to the designated implementation/remediation target are evidenced; a required PR must be merged there. Staged implementation does not await explicit overall maintainer UX acceptance; that acceptance is owned by UX review, while existing regression tests, behavior tests and smoke checks remain required in implementation. Unstaged UX work retains explicit maintainer UX acceptance in its implementation issue or PR. Close implementation and Remediation Stages after their own gates and required children are satisfied, including delivery of corrections. Review Tasks (including final delivery validation) and review Stages close on verified evidence, satisfied prerequisites and required dispositions, not a separate code merge.

Close a Feature when its complete qualified scope is integrated into its own designated Feature delivery target, all required Stages and direct validation Review Task are complete (or explicitly waived), its own criteria and validation are met, and blocking dependencies are resolved or waived. A fully validated Feature on the Epic integration branch is Done even if the Epic has not merged into `main`. Close an Epic only after its complete scope is integrated into `main`, required Features, both mandatory Epic Stages, direct final Epic delivery validation Review Task and any other required children are done or explicitly waived, and aggregate validation and blockers are resolved. Reassess review evidence on merged/rebased candidates, rerun affected checks and reopen invalidated work before final integration. A closed Feature on an Epic branch is a valid prerequisite only where that delivery target can be consumed. An independent UX coverage Feature and its scenarios do not block implementation closure solely by being linked to it; they still count toward milestone completion.

Reference delivery PR/commit and validation evidence; review-only issues identify the reviewed revision and accepted result. Explicitly close issues after verifying non-default-target delivery rather than relying on automatic closing keywords. Use auto-closing keywords in PRs into `main` only if all closure prerequisites will be satisfied; do not auto-close a Task Group, Stage, Feature or Epic umbrella from an intermediate PR. Reference the final validation Review Task, applicable review Stages and accepted candidate revision in the final Feature or Epic delivery context. Report client limitations rather than using substitute labels.

### Stage ownership, review and remediation

One responsible agent owns each Stage's scope, allocation, dependencies, progress, evidence and completion. Delegation of bounded, authorized Tasks, Review Tasks or Task Groups to sub-agents does not transfer accountability. The Feature or Epic owner coordinates Stages and final validation. Prefer an independent reviewer; disclose limitations. Route Tasks to implementation profiles, Review Tasks to independent qualification profiles, Bugs to correction profiles and Stages or Task Groups to coordination profiles. Type alone grants neither execution authorization nor readiness.

Security review and UX review (when applicable) are independent parallel Stages blocked directly by implementation; no duplicate implementation dependency per Review Task and no dependency between reviews. Use the applicable native specialized forms and scope review depth proportionately to risks; record exclusions. Security review is limited to authorized repository source, documented design, configuration, approved deterministic local fixtures and CI evidence. No intrusive or external testing, disclosure of credentials or exploit details. Escalate sensitive findings privately. UX review qualifies user journeys, visual consistency, responsive layouts, accessibility and interaction feedback with appropriate sanitized visual/manual evidence [and explicit maintainer acceptance](#ux-test-scenario-follow-up). It never creates or maintains reusable Playwright scenarios or contains Playwright-specific Tasks; those stay in independent coverage. Implementation retains required existing regression tests, behavior tests and smoke checks. Cite existing evidence without replacing maintainer UX acceptance.

For a confirmed review finding requiring correction within Feature delivery, create or reuse a Remediation Stage titled with the capability and phase, as a sibling of the review Stages under the Feature. Relate it non-blockingly to implementation. Use native Bug children, align milestone, and natively mark each blocking Bug as blocking the applicable Review Task(s); optionally relate it to the originating implementation Task. This avoids reopening completed implementation for new correction work or blocking every other review. Do not block Remediation by the review Stage or make the whole Remediation Stage block review. Reuse existing Bugs, record impact and authorized evidence without disclosing sensitive findings, and track explicitly deferred/out-of-scope defects separately. Close a Bug on verified delivered correction; do not depend on closure of the Review Task it blocks. The reviewer rechecks the affected scope when the fix is delivered. A started review Stage stays In progress throughout the review, correction and re-review cycle; final In review is for consolidated acceptance. Record maintainer-approved exceptions with scope, rationale and remaining risk.

Review results identify their reviewed revision. Material changes (including subsequent corrections or rebases) require impact assessment and renewed review of affected scope; record why unaffected evidence is still applicable. Reopen incomplete original work or invalidated Tasks, Review Tasks, Task Groups, Stages and ancestors, including final validation and Feature as applicable; do not reopen unaffected work merely because a Bug exists. Native dependency flags and child progress are not enforcement. Explicitly propagate invalidated readiness, keep affected Review Tasks in Backlog when no actionable work remains, and keep independent qualification active.

The direct native Review Task `Validate <capability> delivery` is blocked by every required Stage, including dynamically created Remediation and other applicable phases. The Feature owner keeps these native dependencies current, verifies acceptance, scope, qualified candidate revision, review evidence, correction disposition, applicable CI and maintainer exceptions, then records readiness. The Review Task is not blocked by the Feature itself and does not require the merge it must precede. When code already resides in the designated Feature target, record the accepted integrated revision. This validation is not authorization to bypass PR or maintainer review. Feature closure still requires actual qualified integration into its target. Revalidate affected results before Epic delivery into `main`.

Use the versioned native [issue forms](https://github.com/gbaudrit/agentstration/tree/main/.github/ISSUE_TEMPLATE): Task Group, security review Stage and specialized Review Tasks, UX review Stage and specialized Review Tasks, Feature/Stage readiness Review Tasks, operational Review Task, Remediation Stage, Feature delivery validation Review Task, Epic architecture and planning Stage, Epic integration preparation Stage, and Epic delivery validation Review Task. Their fixed objectives and evidence contracts are canonical. API-created issues reproduce required sections, prefilled checklist/result structure in order, labels and native types and relationships. Preserve mandatory objectives, record justified non-applicability and actual evidence; the forms frame work rather than enforce completion.

### Native issue status

Use the native GitHub issue status as the source of truth when available rather than duplicating it with labels or requiring a GitHub Project. Projects may provide optional planning and reporting views without a second manually maintained execution status. Use `Draft` for incomplete framing, `Backlog` for identified but not yet ready work (including pending confirmation or unmet prerequisites), `Todo` for a framed, validated and actionable issue with satisfied prerequisites, `In progress` for active implementation or qualification, and `In review` for work awaiting review or required validation. Completed issues are closed as `Done`; `Not planned` and `Duplicate` are distinct closure reasons. A milestone represents a planned release: backlog issues may already belong to a milestone. An unset native status is unclassified, not evidence of readiness. Agents actively update native issue statuses when evidence changes. When preparing or taking ownership of work, check readiness and promote a `Backlog` issue to `Todo` once the scope is validated and all native blocking dependencies and other prerequisites are satisfied. No redundant reconfirmation is required for work already approved by the maintainer. On each closure check dependent issues, move newly eligible dependents to `Todo`, and leave those still blocked or unvalidated in `Backlog`. Set `In progress` when implementation starts and `In review` while required review or validation is pending. Only close as `Done` once the applicable closure gates are satisfied. Do not overwrite a status reflecting active implementation or review. Base transitions on observed implementation and validation evidence. Report clients' status-update limitations rather than inventing a label.

Native blocking and progress are tracking signals, not enforced gates. The isolated [lifecycle experiment](https://github.com/gbaudrit/agentstration/issues/1705) verified that parents do not automatically reopen, statuses do not advance on unblocking, prerequisites do not propagate to children, and the REST API accepts closure of a blocked issue. Agents verify and explicitly maintain affected hierarchy, prerequisites and statuses on reopening as well as closure.

Apply native statuses and evidence gates at each level: a Stage prerequisite governs its Groups and all descendants; a Group prerequisite governs only that Group and its children. Keep unstarted blocked children in Backlog, promote eligible work to Todo and maintain In progress / In review from actual execution and acceptance. Close a Task Group as Done only when all required child Tasks or Review Tasks, the shared outcome, applicable delivery/evidence, prerequisites and dispositions are verified or explicitly waived; no separate PR is required solely for the group. A Stage closes only after its required direct leaves and Groups and its own gates are satisfied. On reopening or material invalidation, explicitly reevaluate and reopen affected groups, ancestors and dependent issues; native signals do not enforce cascading state changes. Independent unaffected groups and leaves continue. A started review Stage or review Task Group remains In progress across the review-correction-re-review cycle, while affected unready leaves wait; In review is for final consolidated acceptance.

### Issue hierarchy and relationships

When an issue is a genuine child or decomposition of a parent issue, create it and attach it to the parent with GitHub's native Sub-issue relationship. A textual `Parent: #123` or `Child of #123` reference, reciprocal links in issue bodies, or a checklist entry never replaces that relationship. Textual references may remain as a readability aid.

Use native `Blocked by` / `Blocking` relationships for established execution dependencies and `Related to` for non-hierarchical associations; verify dependency relationships on both issues. Textual dependency references do not establish native dependencies. These relationships serve different purposes: an issue can be a Sub-issue of one parent and also depend on another issue. Do not use the delivery umbrella as an execution blocker for its own child issues, encode execution order as hierarchy, or introduce circular dependencies. Before closing a parent, verify that all its required Sub-issues are Done or that an explicit maintainer-approved exception is documented on the parent issue. Place new review Bugs in the sibling Remediation Stage, not under completed implementation Tasks.

### UX test scenario follow-up

A feature request or other issue that adds or materially changes a Console or Workplace journey records its UX impact and planned browser scenario. After the implementation issue has a number, create a separate, independent issue with the Technical task form and both `technical-task` and `test-scenario-task` labels before opening the UX implementation pull request. Use the native GitHub dependency relationship: the scenario task is `Blocked by` the implementation issue, never the reverse. Verify both sides of the relationship and link the two issues in both bodies for readability. Do not attach the scenario as a Sub-issue of its implementation issue. The scenario task describes the routes, deterministic prerequisites, user actions, and observable success and expected-failure assertions. If an existing Playwright journey already covers the change, document that evidence and mark the follow-up `Not applicable` instead.

For every implementation initiative with at least one deferred scenario, create or reuse a standalone native `Feature` named `<initiative> UX coverage` (e.g. `Durable execution UX coverage`) using the Technical task form (Testing category) and `technical-task`. Only individual scenario Tasks use `test-scenario-task`. Attach all corresponding scenario Tasks as native Sub-issues of their coverage Feature, preserving the separate `Blocked by` dependency on each implementation issue. The coverage Feature has no parent; associate it with the implementation initiative using a non-blocking native `Related to` relationship. Do not make it an implementation Sub-issue or blocker, or create a duplicate umbrella scenario. Assign the coverage Feature and scenario Tasks to their implementation delivery milestone, reusing the Feature for the same initiative and milestone even for a single scenario. For initiatives spanning milestones, group the scenarios by their corresponding delivery milestone. If no milestone is assigned, do not invent one. Create or reuse the coverage Feature and verify its relationships before opening the UX implementation pull request.

The UX pull request links both the scenario task and its coverage Feature in its Validation section. It still includes tests for behavior changes, repairs affected existing Playwright tests, and reports desktop and mobile smoke results. Only the new reusable Playwright journey is deferred. Keep the scenario in `Backlog` until the implementation issue is closed as `Done`, the UX review Stage when applicable has completed with explicit maintainer acceptance of the relevant UX revision (otherwise the acceptance is recorded in the implementation issue or PR), and the corresponding UX implementation PR has merged into the relevant delivery branch. Record acceptance and merged PR in the scenario before promoting it to `Todo`. An unblocked implementation dependency or merge alone does not establish UX acceptance.

Close the implementation issue independently when its acceptance criteria, required implementation validation and integration into the designated delivery target are satisfied, and its genuine Sub-issues and other blocking dependencies are resolved or covered by an explicit maintainer-approved exception. Staged UX acceptance belongs to the UX review Stage, not the implementation Task or Stage; unstaged UX work retains explicit maintainer acceptance. Apply the default-branch auto-closing keyword rule above, or close the issue explicitly after verifying all closure gates. Do not wait for the deferred scenario or move a completed implementation issue back to `In progress` because the scenario remains open. Close the scenario task when its journey has merged and the catalog marks its surface `covered`, or with an explicit reasoned maintainer waiver. The coverage Feature closes independently only after all expected scenarios are completed or explicitly waived by the maintainer, the complete expected coverage is integrated into `main`, and required validation and catalog registration are evidenced. The milestone still includes both delivery axes and is not fully complete while its coverage Feature or required scenario Tasks remain open without a documented waiver.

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
