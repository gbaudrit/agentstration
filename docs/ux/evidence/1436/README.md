# Feature activation and scoped access smoke evidence

## Activation headers and retained scopes (UX follow-up)

Flow (native and extension-governed) and ToolProvider headers now read effective operational state and use the exact-resource operational command. The real Release executable verified enable/disable, reload persistence, unchanged definition bodies/content ETags and retained definition drafts (component regression). Revoking the Extension parent's access leaves collection-default-only scopes visible, disabled and expandable; regranting restores their valid decisions. Empty guidance explains immediate preview instead of an intermediate parent save.

The disposable governed-inventory host supplies `qa-inventory/qa-managed`, and `UX gap` is a synthetic Workspace. All four screens (native Flow, managed Flow, ToolProvider, retained Extension access) passed en-US/fr-FR at 1600 × 1100 and 390 × 844: **16 views**, no document overflow or uncaught page errors. Inspection confirmed the native family layout and localized disabled/retained states.

- [Native Flow, desktop English](activation-native-flow-desktop-en.png)
- [Managed Flow, mobile French](activation-managed-flow-mobile-fr.png)
- [ToolProvider, mobile French](activation-provider-mobile-fr.png)
- [Retained scopes, desktop French](retained-access-desktop-fr.png)
- [Retained scopes, mobile English](retained-access-mobile-en.png)

Full Release build: zero warnings/errors. Fast lane: **3,433 passed** after the localized activation-error follow-up. Conflicts request refresh, authorization refusals remain explicit, and both preserve local definition edits (en-US/fr-FR component regressions). Focused API and persistence regressions: **one each passed**. The complete **210-test Runtime project** passed outside the outer command sandbox, retaining its native Bubblewrap isolation; the ordinary sandbox rejects its nested user namespaces. Documentation validation/build passed (307 ADRs, LikeC4 and Docusaurus). Maintained browser checks and the remaining integration results are recorded with the final PR validation. Initial ad-hoc scripts had fixture-credential/synchronization errors and are superseded by the successful complete smoke; no product assertion was removed.

No maintainer UX approval is implied. #1437 remains deferred until the existing validation/merge gate.


## Native Flow and ToolSet access (latest)

Code: `d8f1c6a0` and `6f43e6fa`. The local Release executable uses a fresh deterministic Development instance and a dedicated user Workspace. The published Knowledge retrieval Flow saves its all-descendants policy with its actual published version. Staged artifacts uses its live catalog identity and exposes nine exact published Core Tool members, even when the composing Core components differ. Foreign authorities/owners, stale pins and ambiguous publications remain excluded.

The maintained resource-access regression now opens both native resources, grants descendants through the real Console, expands the scope and ToolSet rows, checks API authorization and reload persistence, and compares governed bodies and ETags before/after. An additional deterministic component regression blocks the first related preview, edits the parent rule and then releases it: the lower panel must replay the latest draft without an intermediate save or a write during preview. That regression fails before the presentation fix and passes after it.

Ad hoc executable smoke passed both saves, nine verified members, saved grants after reload, unchanged governed definitions and eight English/French desktop/mobile views. All views have no horizontal document overflow and no uncaught page errors. Full-page captures start at the top so fixed shell navigation retains its normal position.

| Resource / locale | Desktop 1600 × 1100 | Mobile 390 × 844 |
| --- | --- | --- |
| Published Flow, English | [Capture](native-flow-en-US-1600.png) | [Capture](native-flow-en-US-390.png) |
| Published Flow, French | [Capture](native-flow-fr-FR-1600.png) | [Capture](native-flow-fr-FR-390.png) |
| Native ToolSet members, English | [Capture](native-toolset-en-US-1600.png) | [Capture](native-toolset-en-US-390.png) |
| Native ToolSet members, French | [Capture](native-toolset-fr-FR-1600.png) | [Capture](native-toolset-fr-FR-390.png) |

Exact final suite results are recorded in PR #1438. Reusable journey #1437 remains blocked by maintainer UX validation and merge; the existing browser regression is maintained independently of that gate.

## Unified Access draft


Code: `6fcf701e`, including the transactional implementation `f99188de`, valid shared action rendering `fdeb9724` and grouped refusal/inheritance refinement `c1105659`. The earlier sections below record previous iterations.

The local Release executable uses the governed-inventory fixture, a newly created user Workspace and an independently refused Tool. Upper global and targeted Workspace/Tenant grants immediately preview verified feature access without writing a policy. Lower scope changes share that draft. One native bottom `UnsavedChangesBar` saves or discards both panels, including when a resource definition is governed. The Workspace remains partially authorized when its independent refusal applies.

The smoke verified read-only preview through the policy/default/member APIs, shared discard, targeted Workspace and propagated Tenant saves, retained governed definition and operational-state payloads, and an external collection-activation-default ETag conflict. The conflict rejects the complete access save, keeps the original parent/default state and leaves the draft and review action visible. No real GitHub credentials, external provider or LLM are used.

- [French desktop draft and shared save bar](shared-access-draft-desktop-fr.png)
- [French mobile draft and shared save bar](shared-access-draft-mobile-fr.png)
- [English desktop draft and shared save bar](shared-access-draft-desktop-en.png)
- [English mobile draft and shared save bar](shared-access-draft-mobile-en.png)

Captured at 1600 × 1100 and 390 × 844, with no horizontal document overflow or uncaught page errors. The mobile full-page capture includes the standard sticky save bar above the fixed mobile navigation; its viewport position is retained in the capture. Focused component/persistence tests also cover refusal priority, collection-owned exception cleanup, forged membership, owner isolation and transaction rollback. Exact final suite totals are recorded in PR #1438. Reusable journey #1437 remains blocked by maintainer UX validation and merge.


Related feature: [#1436](https://github.com/gbaudrit/agentstration/issues/1436).
Implementation: [#1438](https://github.com/gbaudrit/agentstration/pull/1438).
Deferred reusable journey: [#1437](https://github.com/gbaudrit/agentstration/issues/1437), blocked by maintainer UX validation and implementation merge.

These are captures of the local Release executable, not design mockups. Disposable Development fixtures use deterministic AI, SQLite and local authentication without a live GitHub service or LLM. Resource names are user-authored content and remain verbatim across locales.

## Bootstrap administration and wider Features search

Production change: `ca88811c`. Independent local profiles initialize own Extension access, related-feature access and operational activation after verified contribution materialization. The seven startup stages place `administration` between `extensions` and `resources`; the native progress component renders its English/French heading. The runtime still validates consumer authorization, activation, availability and pins after administration. Snapshot/future selection, retained overrides, changed reviewed inventory, live registration refresh and owner isolation are covered by behavior tests.

An ad hoc smoke against the local Release executable uses the disposable `GovernedInventoryHost` and the real Console, API, services and SQLite. It applies three YAML documents through `/api/bootstrap/profiles/preview` and `/api/bootstrap/applications`; the receipt reports `succeeded` with both ResourceAccessPolicy documents and ResourceActivation created. It also reads the actual startup-stage order. This smoke is not the deferred reusable journey in #1437.

Eight Features captures cover 1600 × 1100 desktop and 390 × 844 mobile, English/French and light/dark. The complete native search control measures about 804px on desktop and 320/320px of its mobile toolbar. Filtering finds the disabled Tool, and clearing restores the collection. All dimensions have no document horizontal overflow or uncaught browser errors. Captures precede the administrative application and retain the fixture's initial disabled/unavailable distinctions.

| Locale/theme | Desktop | Mobile |
| --- | --- | --- |
| English, light | [Capture](bootstrap-features-en-US-light-desktop.png) | [Capture](bootstrap-features-en-US-light-mobile.png) |
| English, dark | [Capture](bootstrap-features-en-US-dark-desktop.png) | [Capture](bootstrap-features-en-US-dark-mobile.png) |
| French, light | [Capture](bootstrap-features-fr-FR-light-desktop.png) | [Capture](bootstrap-features-fr-FR-light-mobile.png) |
| French, dark | [Capture](bootstrap-features-fr-FR-dark-desktop.png) | [Capture](bootstrap-features-fr-FR-dark-mobile.png) |

Current validation: full Release build passed with zero warnings/errors; all **3,402 Fast tests** and **42 Bootstrap project tests** passed. TypeScript validation and the complete documentation build passed with **305 ADRs**, LikeC4 validation/generation and Docusaurus. The existing affected browser campaign passed **14 checks in 14.3 min** and exposed one stale synchronous `201` expectation in Bootstrap provenance. Commit `8b800258` repairs that existing journey to require `202 Accepted`, poll the exact application to a terminal state, assert success and the exact target, then retain all editor/Pack provenance assertions. Its focused rerun passed (**1 check, 2.1 min**), validating all **15 distinct affected checks** without automatic retries. All **25 browser catalog/component checks** passed. The full Integration lane on `6e2fa869` passed **2,183 tests**, with **0 failures** and **28 optional skips** (**2,211 total**, **27m 00s**). It ran outside the command sandbox so the product's nested Bubblewrap could create its UID map; the product sandbox was retained. The subsequent implementation-only store query refinement (`a1cfe2df`) filters writes by the already-validated exact owner/namespace/kind tuple. After that refinement, the full Release build passed with zero warnings/errors, all **3,402 Fast tests** passed again, and all **85 storage project tests** passed. The full Integration result above precedes that query-predicate refinement; its affected storage boundary was rechecked afterwards. System Chromium and FFmpeg are used for browser validation because the pinned download hosts are unavailable in this environment; no product assertion is relaxed.

### Localized Bootstrap preview

Preview correction: `6e2fa869`. Activation and related-access members use ordinary resource plan details rather than connection-requirement fields. Requested enablement/disablement, collection-access defaults and deferred consumer validation resolve through the Bootstrap diagnostic catalog in both languages. The two new localized component cases and real handler-plan assertions cover the classification. Standalone composition tests include the additional activation handler in both backend/provider combinations; the Web project passed **127 tests** with **2 optional skips**.

A separate read-only smoke on `/settings/bootstrap?context=%2Finstance` previews two activation declarations, one collection policy and a deferred Schema. It checks all four messages, absence of connection-review fields and untranslated administration codes, no horizontal overflow and no uncaught browser errors. It submits no application. The same Console also rejected an Instance profile containing a Tenant-only Parameter before application, preserving the existing scope restriction.

| Locale | Desktop | Mobile |
| --- | --- | --- |
| English | [Preview](bootstrap-preview-en-US-desktop.png) | [Preview](bootstrap-preview-en-US-mobile.png) |
| French | [Preview](bootstrap-preview-fr-FR-desktop.png) | [Preview](bootstrap-preview-fr-FR-mobile.png) |

## Features and Access

The `GovernedInventoryHost` fixture supplies the exact Instance registration `qa-inventory/qa-managed`, eleven governed resources, one installed bundle, direct Tool contributions and immutable ToolSet, workflow and DataSourceProfile publications. Eight functional resources appear in five verified ToolSet/family groups; three technical resources retain their separate disclosure. Deliberately disabled and degraded contributions distinguish authorization, activation and availability.

Routes preserve exact owner, namespace and administrative context:

- `/extensions/qa-managed?namespace=qa-inventory&scopeRef=%2Finstance&context=%2Finstance#access`
- `/extensions/qa-managed?namespace=qa-inventory&scopeRef=%2Finstance&context=%2Finstance#resources` (Features)
- The activation link adds the exact `featureUid` and opens Features with that resource filtered.

The generic upper Access panel continues to administer the Extension itself. The lower panel uses a native Tenant/Workspace selector. Its scope switches always target the complete reviewed collection; no detached selection changes their meaning. Expanding Production shows unit rules in that exact scope, grouped by verified membership. Server-calculated previews update switches, counts and unit decisions together before Save. Authorization counts remain separate from disabled, unavailable and unreported technical availability; the ambiguous aggregate usable count is removed. Discard returns to the saved exception. Folding/filtering preserves the shared draft.

The checks compare actual API decisions before and after Save: previews write no policies; a unit denial reduces only its Workspace; restoring inheritance previews the allowance before saving. Saving parent revocation makes the retained proposed grant ineffective and unsavable. Re-grant preserves that draft. An initially empty Services Tenant is selectable and its later Operations Workspace inherits the saved Tenant rule.

Features supports individual activation, a native all-features Actions menu and compact three-dot menus for verified groups. Other family bands retain their native icons and right-aligned counters. ToolSets share one native table/card collection: their rows align exact identity, member activation summary, access badge and rule/action controls; the row disclosure reveals verified member Tools. The top uses native feature/activation metrics; mobile bands preserve whole fixture words. The exact Tool API response remains unchanged after activation, including its definition and identity. Flow deactivation and Tool deactivation leave authorization unchanged. Returning to the retained Access panel updates disabled badges; disabled resource rules remain editable. The smoke also toggles provider activation. Application/storage/API tests additionally cover Agent and Connected Service type activation and enforcement, conflicts, foreign membership and unchanged provider/type content. Type activation blocks new service validation/use and discovery/acquisition without deleting services or changing schemas.

The shared native collection layout supplies identity, family icon, logical owner scope, governance badges, operational state and contextual controls. Desktop captures exercise three-cell inventory tables and four-cell unit-access tables, with distinct authorization and rule columns. Scope remains on the identity icon instead of a redundant owner column. Repeated inherited-from-ToolSet/ancestor captions are omitted beneath unit selectors; scope-row origins remain visible. Mobile cards align activation switches with their labels and give unit selectors the full available width. Measurements wait for the responsive view swap; the width assertion is unchanged. The smoke also checks a 1024px viewport, keyboard Space on scope disclosure, en-US/fr-FR, light/dark themes, desktop 1600 × 1100 and mobile 390 × 844, no document horizontal overflow and no uncaught browser errors.

### Current captures

- [French desktop Access, inheritance preview before Save](access-desktop-fr.png)
- [French mobile Access, saved unit denial and disabled resources](access-mobile-fr.png)
- [English desktop Access, dark theme](access-desktop-en-dark.png)
- [English mobile Access, dark theme](access-mobile-en-dark.png)
- [French desktop Features, grouped activation](features-desktop-fr.png)
- [French mobile Features](features-mobile-fr.png)
- [English desktop Features, dark theme](features-desktop-en-dark.png)
- [English mobile Features, dark theme](features-mobile-en-dark.png)
- [English desktop inventory table](inventory-desktop-en.png)
- [French mobile inventory](inventory-mobile-fr.png)

## Connected Service type consultation

The disposable `qa-inventory/qa-inspection-type` fixture is created through the existing type API. Its native exact-owner page preserves namespace/scope/context and inspects two versioned schemas. Identity/configuration and YAML remain read-only; generic Access retains its independent authority.

- `/connected-service-types/qa-inspection-type?scopeRef=%2Finstance&namespace=qa-inventory&context=%2Finstance#overview`
- [French desktop type consultation](service-type-desktop-fr.png)
- [French mobile type consultation](service-type-mobile-fr.png)
- [English desktop type consultation, dark theme](service-type-desktop-en-dark.png)

## ToolSet grid refinement

Production change: `d778d7d2`. A single ToolSets grid replaces one floating identity/control block per set. Rows start collapsed; each native disclosure reveals that exact set's verified members. Member search opens its parent, and refresh/filtering retains exact-UID expansion within the same parent. Unit access still uses the shared scoped draft. Root sets outside the mutable collection remain inspection-only.

The current executable smoke uses one ToolSet and checks root/member column positions on desktop (less than 4px difference), row disclosure, table/cards, en-US/fr-FR, keyboard controls, scope draft preview and unchanged activation/access semantics. Independent expansion of two ToolSets is covered by the component tests. Nested cards reset the native CollectionCard cascade before rendering child tables, preventing invalid table cells during responsive transitions. The updated captures above show the real Release executable.

Targeted component tests: **19 passed**, including two ToolSets with independent expansion, aligned access/rule cells, localized member headings, search/refresh retention, parent replacement and nested card/table semantics. TypeScript and **7** collection/application catalog checks passed. The full Release build passed with zero warnings/errors. The Fast functional lane passed all **3,384** tests, and all **8** existing affected browser regressions passed in **13.8 min** without retries or weakened assertions. The full documentation build passed, including **304** ADRs, LikeC4 validation/generation and Docusaurus. The complete Integration lane passed **2,175** tests with **0** failures and **28** optional integration skips (**2,203** total, **25m 39s**). Live provider/PostgreSQL workloads and the complete historical browser catalog were not run. The new reusable scenario remains gated in #1437.

## Earlier managed Tool activation evidence

The provider captures below predate this Features/per-scope preview refinement. The separate disposable `access-smoke` fixture contains a provider, two exact-identity governed ToolSets and three Tools, including one ungrouped Tool, without an installed bundle.

- `/tools/providers/access-smoke?scopeRef=/instance&context=/instance#tools`: verified ToolSet groups and an ungrouped section; authorized group activation while the provider definition remains read-only.
- `/tools/tracking-read?scopeRef=/instance&context=/instance#overview`: individual managed activation; API comparison confirms unchanged Tool definition, identity, generation and content ETag.
- [English desktop provider groups](provider-desktop-en.png)
- [French mobile provider groups](provider-mobile-fr.png)

No maintainer UX approval is implied by implementation smoke checks. The deferred reusable journey has not started.
