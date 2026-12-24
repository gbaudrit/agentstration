# Durable Agent execution · Qualification evidence

The Security and UX reviewers assessed [b5c541be611536bc68998683a7769c0a0fedb617](https://github.com/gbaudrit/agentstration/commit/b5c541be611536bc68998683a7769c0a0fedb617) on `integration/m21-qualification`. The two reviews used the [same implementation baseline](https://github.com/gbaudrit/agentstration/issues/1971#issuecomment-8029471190). The intervening merge brought in governance changes. The implementation, tests, qualification matrix and ADRs 0301–0307 remained unchanged.

- [Security evidence and test filters](security.md) · [Stage #1972](https://github.com/gbaudrit/agentstration/issues/1972)
- [UX review #1978](https://github.com/gbaudrit/agentstration/issues/1978) · [Remediation #1983](https://github.com/gbaudrit/agentstration/issues/1983)
- [Feature delivery gate #1984](https://github.com/gbaudrit/agentstration/issues/1984) · [Architecture decision #2158](https://github.com/gbaudrit/agentstration/issues/2158#issuecomment-8037320616)

**[Corrections and visual comparison for PR #2642](recheck.md)** · [Security reassessment](security-recheck.md)

## Initial Console review

Independent UX reviewer, separate Run fixture support. Local .NET 10 Release Console, two disposable SQLite hosts, deterministic scripted AWP/MAF, en-US and fr-FR. Chromium desktop and mobile CSS viewports. No reusable journey authored.

Published and reread 1.1.0, inspected worker release, ordered completion, second attempt, model links and stop. Viewer restrictions were visible. #1985 passed reinspection.

Chromium 154 on Linux, 1440 × 1000, 390 × 844 and selected 320 × 700 checks. Both languages and both themes were exercised. The screenshots use disposable fixture identifiers. Expand a capture for the original resolution.

| Observation | Evidence | Review |
| --- | --- | --- |
| The Tool editor rejected a 10 s budget for a 75 s attempt. The alert had insufficient contrast. | [English](baseline/tool-invalid-en.png) · [Français](baseline/tool-invalid-fr-mobile.png) | #2632 |
| History confirms the new publication. Save and Publish removed the focused action without confirmation. | [After save](baseline/tool-after-publication-en.png) · [History](baseline/tool-versions-en.png) · [Published Tool](baseline/tool-effective-fr-mobile.png) | #2633 |
| The French editor reported a stale write in English. Discard showed an old version. | [Conflict](baseline/tool-conflict-fr-mobile.png) | #2640 |
| Navigation overlapped on Tool and Flow pages. The draft bar covered keyboard focus. | [Tool](baseline/tool-editor-fr-mobile.png) · [Flow](baseline/comparison-flow-focus-fr-mobile.png) · [Focus](baseline/tool-focus-en-mobile.png) | #2631, #2636 |
| The worker was released. The Tools view showed empty history during the approval wait. | [Activity](baseline/run-wait-activity-en.png) · [Tools](baseline/run-empty-fr-mobile.png) | #2639 |
| The same Run resumed with two ordered results. Both model links survived reload. | [Activity](baseline/run-resumed-detail-en.png) · [Worker](baseline/run-resumed-worker-en.png) · [Model exchanges](baseline/run-causality-both-en.png) | #1985 rechecked |
| After a stop or a failure the Response tab continued to invite the operator to wait. | [Cancellation](baseline/run-cancelled-reload-fr-mobile.png) · [Failure](baseline/run-failed-fr-mobile.png) | #2637 |

## [Review Tool publication and Run supervision](https://github.com/gbaudrit/agentstration/issues/1979)

In the local Console an operator saved a draft and published Deferred 1.1.0 at 75 s per attempt, 600 s total. Reload showed the persisted settings. Versions and the generated Tool confirmed 1.1.0, with 1.0.0 still Immediate (90/900 s). Viewer saw values and a read-only notice, disabled publish switch and no Save.

A real scripted mixed batch entered Waiting for Tools. Activity event 7 showed worker release before and after reload. Two API approvals in reverse order yielded first-echo then second-echo at events 11 and 15, new attempt 2 at 16, and success on the same Run. Worker showed suspended attempt 1 and successful attempt 2. Viewer Stop was disabled in both languages.

On reload Causality grouped both calls under the first model request and both returns under the next exchange. Enter and Space toggled each second-echo disclosure with the retained-response notice. Both cultures passed the repeated-ID component cases. Four supplemental synthetic legacy cases preserved correct links when the old call ID matched and used Other tool calls otherwise.

Enter on Stop ended an independent waiting Run in each language. Stop disappeared, but the default Response still invited the operator to wait, even on reload.

- #2637 — Cancelled and failed Runs still display waiting copy when the answer is empty. Recheck terminal and active states after correction.

Scripted AWP/MAF and local SQLite only. Approval decisions used the authorized Runtime API. Older histories and repeated provider IDs used component checks. No independent adoption UX or live provider claim.

[1 · tool versions en](baseline/tool-versions-en.png) / [2 · tool effective en](baseline/tool-effective-en.png) / [3 · tool reader en](baseline/tool-reader-en.png) / [4 · run reader fr mobile](baseline/run-reader-fr-mobile.png) / [5 · run wait worker en](baseline/run-wait-worker-en.png) / [6 · run resumed detail en](baseline/run-resumed-detail-en.png) / [7 · run resumed worker en](baseline/run-resumed-worker-en.png) / [8 · run causality both en](baseline/run-causality-both-en.png) / [9 · run cancelled reload fr mobile](baseline/run-cancelled-reload-fr-mobile.png)

## [Review policy and timeline layouts](https://github.com/gbaudrit/agentstration/issues/1980)

Tool, ToolDefinition, Run and an independent Flow page use consistent headings, scope labels and section navigation. Budget fields stack on mobile. Readback uses cards. The timeline wraps, preserving order and event numbers. Causality tables use internal scrolling (748 px over 276 px on French mobile), including by arrow key. No page-wide horizontal overflow in the measured mobile views.

At 390 × 844, the menu spans x=24–60 but the picker begins at x=40 and intercepts its center. Platform status extends from y=814 to 855 across the bottom row. Focus and scrolling do not remove the overlap. This also occurs on Flow details and at 320 × 700.

After editing the version and switching to Deferred, Tab focuses attempt and total at y=648–690 and 729–771. Both are under sticky actions at y=631–772. Manual scrolling recovers them.

- #2631 — Shared navigation overlap. Recheck the neighboring Flow as well as both journeys.
- #2636 — Keyboard focus behind the draft bar. Retest both tab directions with and without errors.

Headless Chromium 154.0.8037.57 on Linux, CSS viewports only. No physical phone or virtual keyboard.

[1 · comparison flow focus fr mobile](baseline/comparison-flow-focus-fr-mobile.png) / [2 · tool editor fr mobile](baseline/tool-editor-fr-mobile.png) / [3 · tool focus en mobile](baseline/tool-focus-en-mobile.png) / [4 · tool scrolled en mobile](baseline/tool-scrolled-en-mobile.png) / [5 · tool effective fr mobile](baseline/tool-effective-fr-mobile.png) / [6 · run release fr mobile](baseline/run-release-fr-mobile.png) / [7 · run resumed fr mobile](baseline/run-resumed-fr-mobile.png) / [8 · run causality fr mobile detail](baseline/run-causality-fr-mobile-detail.png)

## [Review policy and Run accessibility](https://github.com/gbaudrit/agentstration/issues/1981)

Chromium's accessibility tree exposed labeled version textbox, Publish switch, invocation combobox, timeout spinbuttons and Stop. Tab, Shift+Tab, Enter, Space and End exercised editing, section navigation, disclosure and cancellation. The invalid total created an alert. Run state was named with role=status and Activity used aria-live=polite. Both updated on resumption. Text and icons supplement color.

Compared computed foreground and alpha-composited backgrounds with the WCAG AA 4.5:1 normal-text threshold. The 13.12 px budget alert measured about 4.1:1 light and 3.6:1 dark. Run header text (11.68 px) measured 3.15:1 for light success, 3.95:1 light failure/cancellation, 4.02:1 dark waiting, 4.42:1 dark success and 3.48:1 dark failure. The light Deferred help text measured 4.76:1.

The menu focus ring is partially covered. Both timeouts can be wholly hidden on Tab. After successful Save or Stop, the removed action leaves focus on the document body.

- #2631 and #2636 — Mobile targets and focus visibility.
- #2632 — Alert and status contrast.
- #2633 and #2637 — Recover keyboard focus after saving, publishing and stopping.

DOM accessibility semantics, keyboard and sampled contrast only. No screen-reader speech test, other engine or blanket WCAG certification.

[1 · tool invalid en](baseline/tool-invalid-en.png) / [2 · tool invalid fr](baseline/tool-invalid-fr.png) / [3 · tool focus en mobile](baseline/tool-focus-en-mobile.png) / [4 · comparison flow focus fr mobile](baseline/comparison-flow-focus-fr-mobile.png) / [5 · run wait fr mobile](baseline/run-wait-fr-mobile.png) / [6 · run failed fr mobile](baseline/run-failed-fr-mobile.png) / [7 · run reader en](baseline/run-reader-en.png)

## [Review execution status and validation feedback](https://github.com/gbaudrit/agentstration/issues/1982)

Observed context and resource loading, then localized required fields and Deferred guidance. A 75 s attempt with 10 s total produced actionable English and French alerts without changing the existing 1.0.0 publication. Correcting to 600 s worked. Save and Publish removed the dirty strip with no explicit success announcement.

Two tabs opened 1.0.0. Saving a 1.2.0 draft after 1.1.0 was published kept the edits, but French showed the English ETag error. Discard returned to stale 1.0.0. Full reload recovered 1.1.0.

With two pending decision inputs, Tools reported an empty history in both languages while Activity showed the worker released for two calls. After approval, both browser contexts received the ordered outcomes, attempt 2 and success. No checkpoint, protected arguments or retained Tool reply was needed.

The failed Run showed a localized undeclared-parameter diagnostic. Both failure and cancellation retained contradictory waiting copy after reload.

- #2633 — Distinguish save from publication.
- #2637 — Replace stale terminal waiting feedback.
- #2639 — Distinguish pending Tools from empty history without inferring approval.
- #2640 — Localize and recover stale edits.

Deterministic local browser observations. Approval was supplied through the scoped API, with no new approval authoring UX.

[1 · tool invalid fr mobile](baseline/tool-invalid-fr-mobile.png) / [2 · tool after publication en](baseline/tool-after-publication-en.png) / [3 · tool conflict en](baseline/tool-conflict-en.png) / [4 · tool conflict fr mobile](baseline/tool-conflict-fr-mobile.png) / [5 · run wait tools en](baseline/run-wait-tools-en.png) / [6 · run empty fr mobile](baseline/run-empty-fr-mobile.png) / [7 · run resumed fr](baseline/run-resumed-fr.png) / [8 · run cancelled reload en](baseline/run-cancelled-reload-en.png) / [9 · run failed fr mobile](baseline/run-failed-fr-mobile.png)

## Decision

The baseline requires correction. The maintainer's explicit UX acceptance must reference the reviewed revision in #1978. No waiver or approval is assumed. The independent scenarios #1566 and #1567 stay under #1691.
