# Durable execution · Console re-review

**All seven corrections passed independent local reinspection.** The maintainer decides whether to accept the UX in [#1978](https://github.com/gbaudrit/agentstration/issues/1978). The review covers the content of [PR #2642](https://github.com/gbaudrit/agentstration/pull/2642) at [`557d8dfe5c892eb0be213bcff14c5d496421c8e8`](https://github.com/gbaudrit/agentstration/commit/557d8dfe5c892eb0be213bcff14c5d496421c8e8), tree `c8f1a78830214ca225f6ba784c88c48f59d07c77`. Use the tree to verify a squash merge. Reassess any material change.

[Baseline on b5c541be](README.md) · [Security review](security.md) · [Security recheck](security-recheck.md) · [Corrective delivery](https://github.com/gbaudrit/agentstration/issues/1983)

## Maintainer review

The operator published version 1.1.0 at 75 seconds per attempt and 600 seconds in total. The Console identifies pending work before dispatch. A separate stop produced a terminal response that persisted on reload.

| Publication · French | Pending Tools · French | Cancelled after reload · French |
| --- | --- | --- |
| ![Saving confirms publication of version 1.1.0](after/tool-published-fr-mobile.png) | ![The pending panel suggests checking activity](after/run-wait-tools-fr-mobile.png) | ![No response following cancellation](after/run-cancelled-reload-fr-mobile.png) |

The resumed Run shows both Tool calls under the first model exchange and both results under the next. The [Worker view](after/run-resumed-worker-en.png) records the suspended first attempt and successful second attempt.

![English desktop inspection of the two model exchanges](after/run-causality-both-en.png)

## Before and after

| Finding | Observation | Original | Corrected |
| --- | --- | --- | --- |
| [#2631](https://github.com/gbaudrit/agentstration/issues/2631) | Separate mobile controls | [baseline](baseline/tool-editor-fr-mobile.png) | [after](after/flow-touch-picker-fr-320.png) |
| [#2632](https://github.com/gbaudrit/agentstration/issues/2632) | Readable alerts and Run badges | [baseline](baseline/tool-invalid-en.png) | [after](after/tool-invalid-en.png) |
| [#2633](https://github.com/gbaudrit/agentstration/issues/2633) | Draft and publication feedback | [baseline](baseline/tool-after-publication-en.png) | [after](after/tool-published-en.png) |
| [#2636](https://github.com/gbaudrit/agentstration/issues/2636) | Keyboard access to both timeouts | [baseline](baseline/tool-focus-en-mobile.png) | [after](after/tool-alert-back-en-320.png) |
| [#2637](https://github.com/gbaudrit/agentstration/issues/2637) | Accurate terminal response | [baseline](baseline/run-cancelled-reload-fr-mobile.png) | [after](after/run-cancelled-reload-fr-mobile.png) |
| [#2639](https://github.com/gbaudrit/agentstration/issues/2639) | Pending calls before dispatch | [baseline](baseline/run-empty-fr-mobile.png) | [after](after/run-wait-tools-fr-mobile.png) |
| [#2640](https://github.com/gbaudrit/agentstration/issues/2640) | Version conflict and recovery | [baseline](baseline/tool-conflict-en.png) | [after](after/tool-conflict-fr.png) |

## Review decisions

### [#1979](https://github.com/gbaudrit/agentstration/issues/1979) · Publication and supervision

Published and re-read the Deferred policy. Viewer saw disabled publication and no Save. On a waiting Run, Member could Stop and Viewer could not. Followed suspension, ordered calls and resumption to success and inspected Causality after reload. Separate keyboard cancellations now end unambiguously, including after reload. The supplemental four synthetic legacy checks also passed on the rebuilt assembly.

Corrections verified in [#2637](https://github.com/gbaudrit/agentstration/issues/2637).

[tool effective notify](after/tool-effective-notify.png) · [tool reader fr mobile](after/tool-reader-fr-mobile.png) · [run reader en](after/run-reader-en.png) · [run resumed worker en](after/run-resumed-worker-en.png) · [run causality both en](after/run-causality-both-en.png) · [run cancelled reload fr mobile](after/run-cancelled-reload-fr-mobile.png)

### [#1980](https://github.com/gbaudrit/agentstration/issues/1980) · Responsive layout

Desktop and mobile policy, Run and adjacent Flow views retain distinct controls and readable headings. Narrow shell targets and both timeout fields passed hit checks. Activity and Causality retain ordered content within the page width.

Corrections verified in [#2631](https://github.com/gbaudrit/agentstration/issues/2631), [#2636](https://github.com/gbaudrit/agentstration/issues/2636).

[comparison flow focus fr mobile](after/comparison-flow-focus-fr-mobile.png) · [flow touch picker fr 320](after/flow-touch-picker-fr-320.png) · [tool focus en 320](after/tool-focus-en-320.png) · [tool focus fr mobile](after/tool-focus-fr-mobile.png) · [run release fr mobile](after/run-release-fr-mobile.png) · [run causality fr mobile](after/run-causality-fr-mobile.png)

### [#1981](https://github.com/gbaudrit/agentstration/issues/1981) · Accessibility

Reviewed keyboard focus, labels, live notices and contrast in both locales. Navigation, fields and draft actions remained reachable. Keyboard submission focused validation or the distinct saved/published status. Stop restored focus to the Run status. All remeasured alert and status samples exceed 4.5:1, including the final nested badge change.

Corrections verified in [#2631](https://github.com/gbaudrit/agentstration/issues/2631), [#2632](https://github.com/gbaudrit/agentstration/issues/2632), [#2633](https://github.com/gbaudrit/agentstration/issues/2633), [#2636](https://github.com/gbaudrit/agentstration/issues/2636), [#2637](https://github.com/gbaudrit/agentstration/issues/2637).

[tool alert back en 320](after/tool-alert-back-en-320.png) · [tool invalid en](after/tool-invalid-en.png) · [tool saved fr mobile](after/tool-saved-fr-mobile.png) · [tool published en](after/tool-published-en.png) · [run cancelled en](after/run-cancelled-en.png) · [run causality both en](after/run-causality-both-en.png)

### [#1982](https://github.com/gbaudrit/agentstration/issues/1982) · Interaction feedback

Localized feedback now separates validation, draft, publication, conflict and recovery, pending work, success, failure and cancellation. The conflict preserves edits and offers an explicit recovery path. Activity shows progress while no call has yet been dispatched. Reload retains accurate terminal copy. The reviewed states needed no protected payloads.

On 557d8dfe the existing Discard guidance remains for retained edits. Both locales now advise Refresh if the user instead restores the original values and the draft bar disappears. Both recovery paths loaded the newer version.

Corrections verified in [#2633](https://github.com/gbaudrit/agentstration/issues/2633), [#2637](https://github.com/gbaudrit/agentstration/issues/2637), [#2639](https://github.com/gbaudrit/agentstration/issues/2639), [#2640](https://github.com/gbaudrit/agentstration/issues/2640).

[tool published fr mobile](after/tool-published-fr-mobile.png) · [tool conflict fr](after/tool-conflict-fr.png) · [tool conflict recovered fr](after/tool-conflict-recovered-fr.png) · [run wait tools fr mobile](after/run-wait-tools-fr-mobile.png) · [run resumed en](after/run-resumed-en.png) · [run failed en](after/run-failed-en.png) · [run cancelled reload fr mobile](after/run-cancelled-reload-fr-mobile.png) · [conflict draft fr mobile](after/conflict-draft-fr-mobile.png) · [conflict clean fr mobile](after/conflict-clean-fr-mobile.png) · [conflict clean en mobile](after/conflict-clean-en-mobile.png) · [conflict refresh en mobile](after/conflict-refresh-en-mobile.png)

## Reproduction and measurements

### [#2631](https://github.com/gbaudrit/agentstration/issues/2631) · Separate mobile controls

At 390 and 320 px the menu spans x=12–48 and the picker starts at 56. Both center hits return the intended controls. On a neighboring Flow, touch toggled the sidebar and opened the picker. The desktop Platform indicator no longer overlays the narrow bottom row. Desktop navigation remained available.

[comparison flow focus fr mobile](after/comparison-flow-focus-fr-mobile.png) · [flow touch picker fr 320](after/flow-touch-picker-fr-320.png) · [tool focus en mobile](after/tool-focus-en-mobile.png) · [run wait fr mobile](after/run-wait-fr-mobile.png)

### [#2632](https://github.com/gbaudrit/agentstration/issues/2632) · Readable alerts and Run badges

Computed foreground against alpha-composited background, 4.5:1 normal-text minimum. Alert 5.29:1 light and 9.48:1 dark. Run header waiting 5.69/11.12, success 5.89/11.98, failed or cancelled 5.08/9.22.

On 62b56315 the inner success badge still measured 3.36:1 in light mode. Verified 24024594 CSS in a fresh browser context. Both the Causality article and Tool row now measure 6.29:1 light and 10.34:1 dark. Localized status text and icons remain.

[tool invalid en](after/tool-invalid-en.png) · [tool invalid fr mobile](after/tool-invalid-fr-mobile.png) · [run wait en](after/run-wait-en.png) · [run failed fr mobile](after/run-failed-fr-mobile.png) · [run causality both en](after/run-causality-both-en.png) · [run causality fr mobile](after/run-causality-fr-mobile.png)

### [#2633](https://github.com/gbaudrit/agentstration/issues/2633) · Draft and publication feedback

Enter with 75 s per attempt, 10 s total focused a localized alert and preserved 1.0.0. Correcting total to 600 s and saving a draft focused a status confirming no publication. Editing cleared the old message. Publishing focused a separate confirmation naming 1.1.0. Verified both languages, history, and generated Tool readback of Deferred 75/600 with 1.0.0 still Immediate 90/900.

[tool invalid en](after/tool-invalid-en.png) · [tool saved en](after/tool-saved-en.png) · [tool published en](after/tool-published-en.png) · [tool saved fr mobile](after/tool-saved-fr-mobile.png) · [tool published fr mobile](after/tool-published-fr-mobile.png) · [tool versions notify](after/tool-versions-notify.png) · [tool effective fr mobile](after/tool-effective-fr-mobile.png)

### [#2636](https://github.com/gbaudrit/agentstration/issues/2636) · Keyboard access to both timeouts

With a dirty Deferred form the focused fields stayed visible in both tab directions. Each center hit the intended input. With validation visible, attempt and total occupied y=352–394 and 433–475 at 320 × 700, then 359–401 and 440–482 at 390 × 844. Enter on Save focused the alert. Discard remained usable.

[tool focus en mobile](after/tool-focus-en-mobile.png) · [tool focus fr mobile](after/tool-focus-fr-mobile.png) · [tool focus en 320](after/tool-focus-en-320.png) · [tool alert back en 320](after/tool-alert-back-en-320.png)

### [#2637](https://github.com/gbaudrit/agentstration/issues/2637) · Accurate terminal response

In each locale Enter on Stop in a waiting Run removed that action and focused the named status with a 2 px outline. Cancellation and missing answer remained explicit after reload. Failed Runs kept the localized contract diagnostic and reported no answer. Active Runs still showed pending copy, and success preserved the scripted reply.

[run cancelled en](after/run-cancelled-en.png) · [run cancelled fr mobile](after/run-cancelled-fr-mobile.png) · [run cancelled reload en](after/run-cancelled-reload-en.png) · [run cancelled reload fr mobile](after/run-cancelled-reload-fr-mobile.png) · [run failed en](after/run-failed-en.png) · [run failed fr mobile](after/run-failed-fr-mobile.png)

### [#2639](https://github.com/gbaudrit/agentstration/issues/2639) · Pending calls before dispatch

In both languages Tools flagged the wait, mentioned possible approval and pointed to Activity without inferring a decision. Worker release at event 7 survived reload. Two decisions via the scoped Runtime API in reverse order yielded first-echo then second-echo at events 11 and 15, attempt 2 at 16, and success on the same Run. Separate waiting Runs supported cancellation. No protected argument or checkpoint content was needed.

[run wait tools en](after/run-wait-tools-en.png) · [run wait tools fr mobile](after/run-wait-tools-fr-mobile.png) · [run wait activity en](after/run-wait-activity-en.png) · [run release fr mobile](after/run-release-fr-mobile.png) · [run resumed fr mobile](after/run-resumed-fr-mobile.png) · [run resumed worker en](after/run-resumed-worker-en.png) · [run cancelled fr mobile](after/run-cancelled-fr-mobile.png)

### [#2640](https://github.com/gbaudrit/agentstration/issues/2640) · Version conflict and recovery

Two tabs began at 1.0.0. After tab A published 1.1.0, Save in B preserved draft 1.2.0 and focused a localized conflict notice with copy-before-discard guidance. No false success or overwrite. Discard loaded server version 1.1.0 with Deferred 75/600 in both languages.

On 557d8dfe two stale editors in each language retained 1.2.0 and focused the warning after rejected saves. Manually restoring 1.0.0 in one editor hid Save and Discard and changed the status to refresh guidance. Reload there and keyboard Discard in the other editor each restored 1.1.0 Deferred 75/600 and cleared the warning. Only 1.0.0 and 1.1.0 remained published. Checked en-US light and fr-FR dark at 390 × 844.

[tool conflict en mobile](after/tool-conflict-en-mobile.png) · [tool conflict fr](after/tool-conflict-fr.png) · [tool conflict recovered en mobile](after/tool-conflict-recovered-en-mobile.png) · [tool conflict recovered fr](after/tool-conflict-recovered-fr.png) · [conflict draft en mobile](after/conflict-draft-en-mobile.png) · [conflict clean en mobile](after/conflict-clean-en-mobile.png) · [conflict refresh en mobile](after/conflict-refresh-en-mobile.png) · [conflict discard en mobile](after/conflict-discard-en-mobile.png) · [conflict draft fr mobile](after/conflict-draft-fr-mobile.png) · [conflict clean fr mobile](after/conflict-clean-fr-mobile.png) · [conflict refresh fr mobile](after/conflict-refresh-fr-mobile.png) · [conflict discard fr mobile](after/conflict-discard-fr-mobile.png)

## Scope and limitations

Independent UX re-review, #1978. Local .NET 10 Release Console, two disposable SQLite hosts, scripted AWP/MAF, en-US and fr-FR. Chromium 154 on Linux. 1440 × 1000, 390 × 844 and selected checks at 320 × 700. Desktop keyboard, mobile CSS viewports and an emulated touch check on the shared shell.

Repeated all seven affected interactions on 62b56315. The 24024594 delta only broadens three badge selectors. Verified the served CSS and remeasured nested statuses in both themes. The only subsequent change at 557d8dfe selects new English and French guidance when stale edits are undone and includes its component test. Repeated both conflict recovery paths and checked the resulting history on that build. The remaining evidence is applicable to the reviewed tree. No claim of merge or maintainer acceptance.

No physical device, virtual keyboard, screen-reader speech or blanket accessibility certification. No live model or external service. API-assisted approvals. Synthetic component coverage for legacy history. Platform status on the isolated Run host may reflect unrelated dashboard permissions. No operational readiness claim. Independent Playwright work #1691 remains separate.

These observations do not grant approval to merge. The separate coverage Feature [#1691](https://github.com/gbaudrit/agentstration/issues/1691) owns [#1566](https://github.com/gbaudrit/agentstration/issues/1566) and [#1567](https://github.com/gbaudrit/agentstration/issues/1567).
