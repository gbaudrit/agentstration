# Feature activation and scoped access smoke evidence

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

Current validation: full Release build passed with zero warnings/errors; all **3,400 Fast tests** and **42 Bootstrap project tests** passed. TypeScript validation and the complete documentation build passed with **305 ADRs**, LikeC4 validation/generation and Docusaurus. The existing affected browser campaign passed **14 checks in 14.3 min** and exposed one stale synchronous `201` expectation in Bootstrap provenance. Commit `8b800258` repairs that existing journey to require `202 Accepted`, poll the exact application to a terminal state, assert success and the exact target, then retain all editor/Pack provenance assertions. Its focused rerun passed (**1 check, 2.1 min**), validating all **15 distinct affected checks** without automatic retries. All **25 browser catalog/component checks** passed. Integration results are recorded after completion. System Chromium and FFmpeg are used for browser validation because the pinned download hosts are unavailable in this environment; no product assertion is relaxed.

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
