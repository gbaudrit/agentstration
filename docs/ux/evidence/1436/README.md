# Feature activation and scoped access smoke evidence

Related feature: [#1436](https://github.com/gbaudrit/agentstration/issues/1436).
Implementation: [#1438](https://github.com/gbaudrit/agentstration/pull/1438).
Deferred reusable journey: [#1437](https://github.com/gbaudrit/agentstration/issues/1437), blocked by maintainer UX validation and implementation merge.

These are captures of the local Release executable, not design mockups. Disposable Development fixtures use deterministic AI, SQLite and local authentication without a live GitHub service or LLM. Resource names are user-authored content and remain verbatim across locales.

## Features and Access

The `GovernedInventoryHost` fixture supplies the exact Instance registration `qa-inventory/qa-managed`, eleven governed resources, one installed bundle, direct Tool contributions and immutable ToolSet, workflow and DataSourceProfile publications. Eight functional resources appear in five verified ToolSet/family groups; three technical resources retain their separate disclosure. Deliberately disabled and degraded contributions distinguish authorization, activation and availability.

Routes preserve exact owner, namespace and administrative context:

- `/extensions/qa-managed?namespace=qa-inventory&scopeRef=%2Finstance&context=%2Finstance#access`
- `/extensions/qa-managed?namespace=qa-inventory&scopeRef=%2Finstance&context=%2Finstance#resources` (Features)
- The activation link adds the exact `featureUid` and opens Features with that resource filtered.

The generic upper Access panel continues to administer the Extension itself. The lower panel uses a native Tenant/Workspace selector. Its scope switches always target the complete reviewed collection; no detached selection changes their meaning. Expanding Production shows unit rules in that exact scope, grouped by verified membership. Server-calculated previews update switches, counts and unit decisions together before Save. Authorization counts remain separate from disabled, unavailable and unreported technical availability; the ambiguous aggregate usable count is removed. Discard returns to the saved exception. Folding/filtering preserves the shared draft.

The checks compare actual API decisions before and after Save: previews write no policies; a unit denial reduces only its Workspace; restoring inheritance previews the allowance before saving. Saving parent revocation makes the retained proposed grant ineffective and unsavable. Re-grant preserves that draft. An initially empty Services Tenant is selectable and its later Operations Workspace inherits the saved Tenant rule.

Features supports individual activation, a native all-features Actions menu and compact three-dot menus for verified groups. Group bands reuse family icons, show the ToolSet type explicitly and align one activation counter on the right. The top uses native feature/activation metrics; mobile bands preserve whole fixture words. The exact Tool API response remains unchanged after activation, including its definition and identity. Flow deactivation and Tool deactivation leave authorization unchanged. Returning to the retained Access panel updates disabled badges; disabled resource rules remain editable. The smoke also toggles provider activation. Application/storage/API tests additionally cover Agent and Connected Service type activation and enforcement, conflicts, foreign membership and unchanged provider/type content. Type activation blocks new service validation/use and discovery/acquisition without deleting services or changing schemas.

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

## Validation on 2026-11-30

- Full Release build: zero warnings/errors. Final Fast lane: **3,381 passed**.
- Full Integration run: **2,169 passed, 6 failed, 28 optional skips** (2,203 total). All six failures were the Web registration contract still expecting three relationship providers after the type provider raised the count to four. The corrected Web project was replayed completely: **127 passed, 2 optional skips, zero failures**. All **2,175 unique Integration cases** have passing results across those runs; a full green Integration batch was not repeated after the test-only expectation correction. The subsequent mobile change affects presentation only and has a fresh Fast/build/browser validation.
- Final executable smoke passed after the mobile header refinement, including a whole-word check, card control alignment, right-aligned single group counters, compact menus and native type inspection. The first mobile retry measured a selector before the responsive view swap; it now waits for visibility/layout before applying the same width assertion.
- Existing browser regressions: **8 passed** in two quiet campaigns (3 desktop cases, then 5 mobile/French cases), without changing assertions or test timeouts. Inventory, Knowledge/ToolSet and exact resource-access journeys remain operational. These captures and temporary implementation smoke checks do not introduce the deferred reusable scenario.
- Production commits: `0a5e9a37` and `a352ea58`; Web test expectation: `e391bd9b`. Both parent #1436 and native UX child #1437 remain open.

## Earlier managed Tool activation evidence

The provider captures below predate this Features/per-scope preview refinement. The separate disposable `access-smoke` fixture contains a provider, two exact-identity governed ToolSets and three Tools, including one ungrouped Tool, without an installed bundle.

- `/tools/providers/access-smoke?scopeRef=/instance&context=/instance#tools`: verified ToolSet groups and an ungrouped section; authorized group activation while the provider definition remains read-only.
- `/tools/tracking-read?scopeRef=/instance&context=/instance#overview`: individual managed activation; API comparison confirms unchanged Tool definition, identity, generation and content ETag.
- [English desktop provider groups](provider-desktop-en.png)
- [French mobile provider groups](provider-mobile-fr.png)

No maintainer UX approval is implied by implementation smoke checks. The deferred reusable journey has not started.
