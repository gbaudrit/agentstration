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

The generic upper Access panel continues to administer the Extension itself. The lower panel uses a native Tenant/Workspace selector. Its scope switches always target the complete reviewed collection; no detached selection changes their meaning. Expanding Production shows unit rules in that exact scope, grouped by verified membership. Server-calculated previews update switches, counts and unit decisions together before Save. Usable counts require positively confirmed availability; an unknown technical state is not assumed ready. Discard returns to the saved exception. Folding/filtering preserves the shared draft.

The checks compare actual API decisions before and after Save: previews write no policies; a unit denial reduces only its Workspace; restoring inheritance previews the allowance before saving. Saving parent revocation makes the retained proposed grant ineffective and unsavable. Re-grant preserves that draft. An initially empty Services Tenant is selectable and its later Operations Workspace inherits the saved Tenant rule.

Features supports individual activation, all-feature activation and verified ToolSet member deactivation. The exact Tool API response remains unchanged after activation, including its definition and identity. Flow deactivation and Tool deactivation leave authorization unchanged. Returning to the retained Access panel updates disabled badges; disabled resource rules remain editable. Application/storage/API tests additionally cover Agent activation and enforcement, conflicts and foreign membership.

The shared native collection layout supplies identity, family icon, logical owner scope, governance badges, operational state and contextual controls. Desktop captures exercise the actual table with four valid cells per feature row and verify column fit. Mobile cards give unit selectors the full available width. The smoke also checks a 1024px viewport, keyboard Space on scope disclosure, en-US/fr-FR, light/dark themes, desktop 1600 × 1100 and mobile 390 × 844, no document horizontal overflow and no uncaught browser errors.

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

## Earlier managed Tool activation evidence

The provider captures below predate this Features/per-scope preview refinement. The separate disposable `access-smoke` fixture contains a provider, two exact-identity governed ToolSets and three Tools, including one ungrouped Tool, without an installed bundle.

- `/tools/providers/access-smoke?scopeRef=/instance&context=/instance#tools`: verified ToolSet groups and an ungrouped section; authorized group activation while the provider definition remains read-only.
- `/tools/tracking-read?scopeRef=/instance&context=/instance#overview`: individual managed activation; API comparison confirms unchanged Tool definition, identity, generation and content ETag.
- [English desktop provider groups](provider-desktop-en.png)
- [French mobile provider groups](provider-mobile-fr.png)

No maintainer UX approval is implied by implementation smoke checks. The deferred reusable journey has not started.
