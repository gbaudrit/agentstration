# Preview qualification

[Milestone 15](https://github.com/gbaudrit/agentstration/milestone/15) delivers
[Epic #1683](https://github.com/gbaudrit/agentstration/issues/1683) incrementally
into `main`. Use this guide to prepare fixtures and to find evidence for a specific
claim. **The operational reviews are still open.** Completing a local check or
following this guide does not authorize a live operation.

## Evidence at the implementation baseline

The [audited revision](https://github.com/gbaudrit/agentstration/tree/000666858041bb8137464a9ef7ecc311424f508f)
is `000666858041bb8137464a9ef7ecc311424f508f`. The [preparation record](https://github.com/gbaudrit/agentstration/issues/1885)
reports 441 preview passes, one optional Azure CLI skip and 46 packaging passes.
[Release CI](https://github.com/gbaudrit/agentstration/actions/runs/51373052227)
passed with 4,358 Fast and 1,246 Integration successes, 87 Integration skips.
[Documentation](https://github.com/gbaudrit/agentstration/actions/runs/51373052260)
and [desktop, mobile and locale checks](https://github.com/gbaudrit/agentstration/actions/runs/51373052211)
passed. CI skipped the OCI image and container jobs on this revision. A green browser
matrix establishes only the journeys it ran.

Each linked Stage or Feature holds its detailed acceptance record. Reuse an
observation only for the tested source, component identities, configuration and
operation. Compare the next candidate with this baseline, including workflow
permissions, published image inputs, startup and provider changes. Renew affected
checks and record why the others still apply. Historical Azure resources were
removed. Check current availability and permissions separately.

| Feature | Integrated delivery and evidence | Disposition at this baseline |
| --- | --- | --- |
| [#1281 OCI packaging](https://github.com/gbaudrit/agentstration/issues/1281) | #1309, #1343. [Same server and Worker, both databases](https://github.com/gbaudrit/agentstration/actions/runs/45365853617), deterministic execution and persistence. | Done. Applies to that private image pair. |
| [#1282 Portable contract](https://github.com/gbaudrit/agentstration/issues/1282) | #1351. [Local Docker lifecycle](https://github.com/gbaudrit/agentstration/actions/runs/45392766261) and [three target validations](https://github.com/gbaudrit/agentstration/actions/runs/46149540681). | Done. SSH accepts validation only. |
| [#1283 Azure VM](https://github.com/gbaudrit/agentstration/issues/1283) | #1355–#1358. [B2ms trials](preview-azure.md#live-qualification--2026-11-24) cover both stores, preserve, recreate and full reset. | Done. B4ms capacity and current pricing need separate measurements. |
| [#1284 Manual deployment](https://github.com/gbaudrit/agentstration/issues/1284) | #1359, #1366, #1368, #1371–#1372. [SQLite](https://github.com/gbaudrit/agentstration/actions/runs/45662275573) and [PostgreSQL](https://github.com/gbaudrit/agentstration/actions/runs/45663807588) on trusted tooling `ce2f64c7`. | Done. The tested route and login do not establish later access variants. |
| [#1285 Protected access](https://github.com/gbaudrit/agentstration/issues/1285) | [#1894](https://github.com/gbaudrit/agentstration/issues/1894) includes #1443 and group #1958 (#1445, #1448). [#1898](https://github.com/gbaudrit/agentstration/issues/1898) records the security review. | In review. Operational #1905 precedes final #1914. |
| [#1286 Automation](https://github.com/gbaudrit/agentstration/issues/1286) | [#1917](https://github.com/gbaudrit/agentstration/issues/1917) covers #1382, #1388, #1405 and #1959. [#1919](https://github.com/gbaudrit/agentstration/issues/1919) records the security review. | In review. Operational #1929 precedes final #1933. |
| [#1419 GUID profiles](https://github.com/gbaudrit/agentstration/issues/1419) | [#1934](https://github.com/gbaudrit/agentstration/issues/1934) covers #1960, with [#1935](https://github.com/gbaudrit/agentstration/issues/1935) for security. | In review. Operational #1939 precedes final #1941. |
| [#1287 Preview testing](https://github.com/gbaudrit/agentstration/issues/1287) | [#1942](https://github.com/gbaudrit/agentstration/issues/1942) awaits #1961–#1963. Existing readiness, Docker smokes and external Playwright configuration are prerequisites. | Paused. Security #1943, operational #1947 and final #1949 remain due. |
| [#1288 SSH/Docker](https://github.com/gbaudrit/agentstration/issues/1288) | [#1950](https://github.com/gbaudrit/agentstration/issues/1950) awaits #1964–#1966. `contract.operation` refuses remote execution without local fallback. | Paused. Security #1951, operational #1955 and final #1957 remain due. |

The approved [planning decision #1880](https://github.com/gbaudrit/agentstration/issues/1880)
preserves #1281–#1284 without retrospective Stages. That exception is structural.
Functional criteria, security obligations and invalidated evidence still require
review. Retain the three completed implementation and security results for this
revision within their documented source, offline and CI scope.

## Prepare the offline fixtures

Run from the repository root with Python 3. No cloud account, live model,
Docker daemon or registry access is needed for these tests.

```sh
python3 -m unittest discover -s scripts/preview -p 'test_qualification_fixtures.py' -v
python3 -m unittest discover -s scripts/preview -p 'test_*.py' -v
python3 -m unittest discover -s scripts/packaging -p 'test_*.py' -v
```

| Fixture under `scripts/preview/` | What it establishes |
| --- | --- |
| `test_qualification_fixtures.py` with `test_issue_commands.GitHub` and `test_deployment_profiles.Source` | Synthetic issue 17 discovers PR 123. A SQLite request with the internal PostgreSQL document extension and a PostgreSQL core request for the same head occupy distinct Azure namespaces. The portable validator reads the saved JSON. Only the PR selects the ordered profiles. |
| `test_manual.py`, `test_ci_images.py`, `test_extension_deployments.py` | Exact head versus unchanged image reuse, required CI aggregate, immutable archives, catalogue and recipe checks. The document database and core store have independent digests and volumes. |
| `test_administration_access.py`, `test_azure_credentials.py`, `test_preview_mail.py` | Simulated failed guest, verified administrative path, owner-bound receipt, private notification and redaction. No real account, mail or tenant policy is exercised. |
| `test_capacity.py`, `test_reconcile.py`, `test_deletion.py` | Fixed-time lifecycle, two reservations and a waiting request, stale ownership, expiry, retention, recovery and release. A fake does not measure concurrent Azure operations. |

For a local positive control run the [deterministic executable example](../reference/additional-settings.md#deterministic-executable-example).
It uses isolated SQLite storage, the published Web host and MAF Worker on
loopback. The public Development login is restricted to that local example.

Run the local negative control with the same published Web output. It stages the
second file in a temporary copy and uses a fresh SQLite directory. The local
contribution deadline is eight seconds. An authenticated startup snapshot and
its OpenAPI resource row must transition from waiting to failed in the same
attempt. The administration probe must return 204 while execution
readiness returns 503. Check the actual state through the startup API, since
the public probes alone cannot distinguish waiting from failure.

```sh
python3 scripts/preview/profile_example.py --published /tmp/agentstration-guid-publish --missing-openapi
```

### Prepare a disposable PR for later review

For a separately authorized remote case, start from the chosen source commit
on a disposable same-repository test branch. Copy the extra settings file
before building that PR's server image. It stays outside the normal deployment
catalogue until explicitly copied. Never merge this disposable branch.

```sh
wait_id=75676998-b05f-4341-bfeb-d7f5ea2970fa
dest="deploy/profiles/previews/$wait_id"
mkdir "$dest" && cp "scripts/preview/fixtures/$wait_id.appsettings.json" "$dest/"
```

Select both files in the PR's **Changes** section following the
[profile selection syntax](../reference/additional-settings.md#pr-selection-and-lifecycle).

````markdown
### Preview configuration

```json
{"profiles":["2e65e8a4-0f73-49b6-ae24-636a65d7e793","75676998-b05f-4341-bfeb-d7f5ea2970fa"]}
```
````

The first file supplies topology and the deterministic echo entry. The second
references the shared `openapi-configuration` profile with its `example.invalid`
allowlist. On fresh storage with SharedKeyFile enrollment enabled, omit the
OpenAPI extension to observe the required dependency wait and timeout. The
deployed Core timeout defaults to ten minutes. The guest can report a failed
readiness check before this deadline. Recheck the protected startup state after
the deadline before counting the failure case. Use the
first GUID alone as the initial healthy control. Do not select the Nantes profile
for this exercise because it requires external discovery. Never reuse a completed
composition when testing an initial wait. See [startup replay](../reference/additional-settings.md#pr-selection-and-lifecycle).

## Bound the authorized run

The operator and independent reviewer agree on a window **before** dispatch.
Record a named operator and backup, disposable issue `I`, same-repository PR
`P`, revision, cost ceiling in the billing currency and cleanup deadline in the
owning Review Task. A missing approval, budget, identity or recovery owner blocks
the affected row. Never start a second row merely to work around that block.

1. Recheck the [Azure prerequisites](preview-azure.md#one-time-azure-and-github-preparation),
   [Access policy and audit](preview-access.md#run-the-read-only-audit) and
   [credential prerequisites](preview-credentials.md) with their owners. Use
   protected `main` workflows, approved OIDC roles and private GHCR publications.
   Reserve an authorized member, a same-tenant nonmember and a human repository
   writer. Inbox, vault and administrative checks need separately authorized people.
   Do not copy passwords, tokens, private settings, recipient details or provider logs.
2. Use two empty slots at most, `issue-I` and `pr-P`. Verify their saved ownership
   and inventory first. Use size slot 1 only if configured as `Standard_B2ms`,
   at most four vCPU total, two OS and two data disks, two IPs and two protected
   routes. Respect lower available quota. No live model or external database is
   needed. A retained or partly deleted deployment still consumes capacity.
3. Proposed limit per session is two hours per slot, four B2ms VM-hours total.
   Schedule ordinary cleanup by minute 90, reserving 30 minutes for verification.
   Use a separate approved one-hour manual TTL for the expiry case. Recheck
   [regional rates and exclusions](preview-azure.md#west-europe-payg-cost-baseline)
   and include storage operations, egress, retained disks, addresses and delay
   in the approved ceiling. The historical fixed estimate for four VM-hours is
   about EUR 0.40 before those extras. Stop new work on projected overrun and
   escalate cleanup immediately. TTL and alerts cannot enforce a spending limit.
4. Verify the trusted [manual form](preview-on-demand.md#run-the-form) with
   `operation=validate`, the reserved ID, `revision=pr:P` (substitute the number),
   the selected database and `test_profile=readiness`. Compare its public request
   with the intended head, CI archive IDs and component digests. This step reads
   private registry metadata. It grants no permission to deploy. Command-specific
   labels and issue selection still need their own checks.

## Independent operational matrix

Use one row at a time after the relevant implementation and
[#1889](https://github.com/gbaudrit/agentstration/issues/1889) have reached their
targets and the operator has authorized the exact actions. Reuse an existing
approved healthy slot when appropriate. Start a fresh session if the next row
would exceed the current window. Save the evidence below for **each** variant.

| Review Task | Authorized sequence | Required observations and historical limits |
| --- | --- | --- |
| [#1930](https://github.com/gbaudrit/agentstration/issues/1930) Issue and extension | On `I`, check zero and two native closing PR links, then link only `P`. Select `preview:extension:postgresql` on `I`. A human writer posts `/preview`, then compares `/preview deploy ref=pr:P`. Test approved stale, fork and non-writer cases separately. | Ambiguous or unauthorized input causes no privileged execution. Verify the selection card precedes mutation, SQLite plus a distinct document database, enrollment and exact image identities. Remove and reselect the extension across preserving deploys. Compare identity and data, then check saved status and cleanup after metadata changes. [Extension CI](https://github.com/gbaudrit/agentstration/actions/runs/45813560049) cannot establish issue dispatch. |
| [#1931](https://github.com/gbaudrit/agentstration/issues/1931) PR lifecycle | Choose `P` with the echo GUID alone. Post `/preview` twice, recording a disposable marker between deploys. Check `/preview status`. With explicit reset approval, use `/preview redeploy database=postgresql`. | Same PR head, owned card per command, identity, marker and expiry preserved until reset. Check availability of images before one reset under one lease, fresh owner, no old marker and no changes to `I`. Record stopped, failed-reset and branch-deleted status separately. The [failed alias attempt](https://github.com/gbaudrit/agentstration/actions/runs/46378973818) still needs a successful counterpart. |
| [#1906](https://github.com/gbaudrit/agentstration/issues/1906) Protected route | On the healthy slot, have the authorized member use the protected Console. Check the existing Access probe and operator ingress evidence. Have the designated nonmember try the normal login flow. | Record application login, stable Blazor upgrade (101), closed origin, anonymous and invalid service-token denials. Record a same-tenant nonmember denial or flag the missing account. The historical outside-tenant denial covers a different case. |
| [#1908](https://github.com/gbaudrit/agentstration/issues/1908) Incomplete startup | Use the two-GUID fixture above on fresh storage. Observe before administration, during the wait and after the configured contribution deadline. Inspect the startup page as an authorized administrator. Restore the required OpenAPI extension via `preview:extension:openapi` and a preserving deploy. | Before administration, no details or verified link. Once protected, expect empty `/startup/ready` 204 with `/health/ready` 503, fenced execution, no successful deployment or applied-profile claim. Record pending and failed states independently. Recovery requires full readiness, enrollment, image and route checks. Record withdrawal on loss of protection or ownership only using an approved controlled case. |
| [#1912](https://github.com/gbaudrit/agentstration/issues/1912) Credential lifecycle | Reserve both slots for separate GUID installations using the [manual workflow](preview-on-demand.md) and distinct IDs. Have the operator verify the existing host guard and assignment inventory across restart, preserving update, reset and recovery. Have authorized humans confirm account continuity privately. | Require distinct identities, isolation, fresh slot after reset, retryable partial cleanup, and continued access to the other installation. [Retrieval](https://github.com/gbaudrit/agentstration/actions/runs/46246776083), [mail submission](https://github.com/gbaudrit/agentstration/actions/runs/46254981567), [no-send status](https://github.com/gbaudrit/agentstration/actions/runs/46255956349) and [cleanup](https://github.com/gbaudrit/agentstration/actions/runs/46257077741) apply only to that trial. Record inbox confirmation separately. In mail mode no public reference is allowed even on failure. |
| [#1940](https://github.com/gbaudrit/agentstration/issues/1940) GUID lifecycle | With OpenAPI present, reverse the two GUIDs, edit only the order while an old request waits, then test a new source with changed settings. Restart, preserve-update, explicitly reset if approved, then check saved status and cleanup without the head branch. | Compare requested and applied order, both content pins, rejection of stale intent before mutation, persisted resource IDs and operator edits. Unchanged successful restarts add no history. A metadata-only reorder preserves storage. Full reset starts fresh. The [six-service observation](https://github.com/gbaudrit/agentstration/actions/runs/46392223296) cannot prove all variants. |
| [#1932](https://github.com/gbaudrit/agentstration/issues/1932) Automatic lifecycle | Begin with [reconciliation dry run](preview-automation.md#qualification). With permission, use `preview:auto` on a non-draft `P`, synchronize one changed component, then compare preserve, `preview:auto:redeploy`, `preview:keep`, opt-out, closure and expiry in separate cases. | Verify [archive promotion](https://github.com/gbaudrit/agentstration/actions/runs/46389595138), unchanged component reuse, one reset per changed intent, and independent pending/error/deployed labels. Recheck status after [closure](https://github.com/gbaudrit/agentstration/actions/runs/46010617286) or [expiry](https://github.com/gbaudrit/agentstration/actions/runs/46418695673). Keep resists automatic cleanup but permits explicit removal. |

For #1932, use two contenders for a single free reservation in a dedicated,
operator-approved test scope with a one-slot limit. Do not change shared quotas
or create a third environment. Record waiting before allocation, release only
after confirmed cleanup, then admission of the waiter. Recheck stale requests,
interrupted cleanup and orphan recovery with approved fault fixtures. When
unavailable, record the missing live case and retain the fake-provider result
separately. Never induce an outage on shared infrastructure.

### Evidence and cleanup

Record the result on the linked Review Task. Capture the safe fields promptly.
The reusable workflow retains `preview-request-*` for one day and
`preview-result-*` for 30 days. `preview-reconciliation-*` lasts 14 days.

```text
Review Task / case / operator approval / UTC window / budget and estimate
Trusted tooling SHA / requested SHA / PR head / run URL and attempt / card link
Environment / provider / database / size / TTL anchor / ownership comparison
Component -> version, source SHA, index digest, observed digest, CI archive if used
Requested -> applied GUIDs in order, settingsSha256, contentSha256, Bootstrap outcome
Expected -> observed state, administrationReady, applicationReady, health, safe code
Human checkpoint / pass, expected denial, failed, blocked or skipped / remaining work
Cleanup owner / completion time and reason / residual resources / other slot intact
```

Read selection, provisioning, health, Bootstrap, protection and feedback results
separately. In [run 46389923787](https://github.com/gbaudrit/agentstration/actions/runs/46389923787),
the initial `status-unavailable` remains in `reconcile.py`'s failure list even
when a later observation succeeds. The aggregate failed. Preserve the earlier
attempt, collect the bounded code, phase and run ID, and investigate the cause
under #1932. A later healthy result cannot explain the earlier failure.

The named operator owns cleanup after success, timeout, cancellation or partial
failure. With explicit removal approval, use the owning issue/PR's
`/preview destroy` or the manual form's `destroy` with `data_mode=reset` for
the exact saved ID. A preserving stop leaves billable resources. Verify deletion
time, reason, owned VM, disks, IP, route, connector, assignment and credential
slot disposition through saved status and operator inventory. Check the other
slot and shared infrastructure remain intact. Respect vault soft-delete retention.
Hand incomplete cleanup to the backup with the original record and next check
time. Follow [lease recovery](preview-azure.md#failure-recovery-and-costs) only
after confirming the owner stopped. Never adopt or prune by name.

## Remaining delivery decisions

- Accepted ADRs 0255–0258 establish the original packaging, lifecycle, Azure and
  manual contracts. Flag two changes for maintainer reconciliation. The optional
  identity and scoped assignment in proposed ADR-0277 extend ADR-0257's identity
  restriction. Selective PR reuse in proposed ADR-0272 separates requested and
  image SHAs, changing ADR-0258's exact-server and independent Worker rule for PRs.
  Direct branch, tag and SHA selection keeps that rule.
- ADRs 0259, 0263, 0265–0269, 0272–0274 and 0276–0278 remain **Proposed**.
  ADR-0276 revises the publication gate in ADR-0259. Accepted ADRs 0309 and 0310
  govern versioning and completion on restart. Implementation does not change
  an ADR's approval status.
- After explicit resumption, #1948 needs deployed manual and PR runs on both
  databases, API, Console, a reachable Workplace and Worker checks, optional
  protected Playwright and sanitized evidence distinguishing infrastructure,
  Bootstrap and application failures. #1956 requires an authorized existing
  SSH host after adapter delivery, verified host identity, exact image transport,
  distinct projects, ports and volumes, and selective teardown. Prepare no host
  until scheduled. Both holds preserve the original criteria.
- [#1885](https://github.com/gbaudrit/agentstration/issues/1885) needs merged
  #1889 and #1891, a complete candidate and its checks. The independent
  [final review #1968](https://github.com/gbaudrit/agentstration/issues/1968)
  depends on all nine Features and both Epic Stages. Select the then-current
  complete `main` revision. No global branch or synthetic delivery PR is needed.
  [Bootstrap UX coverage #1967](https://github.com/gbaudrit/agentstration/issues/1967)
  owns #1440 separately. Its reusable journey and catalogue entry or an explicit
  waiver are required for milestone completion without blocking Epic delivery.
