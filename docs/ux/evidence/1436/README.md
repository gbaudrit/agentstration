# Resource access and managed Tool activation smoke evidence

Related feature: [#1436](https://github.com/gbaudrit/agentstration/issues/1436).
Implementation: [#1438](https://github.com/gbaudrit/agentstration/pull/1438).
Deferred reusable journey: [#1437](https://github.com/gbaudrit/agentstration/issues/1437), blocked by maintainer UX validation and implementation merge.

These are captures of the local Release executable, not design mockups. Disposable Development fixtures use deterministic AI, SQLite and local authentication without a live GitHub service or LLM. Resource names are user-authored content and remain verbatim across locales.

## Access and inventory refinement

The `GovernedInventoryHost` fixture provides the exact Instance registration `qa-inventory/qa-managed`, eleven governed resources, one installed bundle, direct Tool contributions and immutable ToolSet, workflow and DataSourceProfile publications. Its deliberately absent/degraded contributions exercise the distinction between authorization and operational availability.

Routes preserve exact owner, namespace and administrative context:

- `/extensions/qa-managed?namespace=qa-inventory&scopeRef=%2Finstance&context=%2Finstance#access`
- `/extensions/qa-managed?namespace=qa-inventory&scopeRef=%2Finstance&context=%2Finstance#resources`

Checks cover the generic all-descendants rule, a separate governed-resource panel, native Tenant/Workspace selection, staged Save/Discard, Tenant propagation, Workspace denial and Restore inheritance. Saving a parent change retains the lower panel's pending draft; no collection changes are written before its explicit save. Filtering and returning to all scopes preserves the exact row/control identity and independent Tenant and Workspace rules. A Tenant without a Workspace is selectable, and a later-created Workspace inherits its saved Tenant grant. Discard retains the previously saved exception.

The inventory uses the shared collection identity layout with family-specific icons, logical scope and governance badges. Real table rows contain three valid cells. Local column widths keep the complete table inside its viewport, including longer localized resource types; inventory search reports filtered counts against the complete bounded snapshot. French and English rendering, light/dark themes, keyboard Space on the generic switch/disclosures, an intermediate 1024px viewport, desktop 1600 × 1100 and mobile 390 × 844 are checked. No document-level horizontal overflow or uncaught browser errors is accepted.

### Updated captures

- [French desktop access, changes pending](access-desktop-fr.png)
- [French mobile access, saved rules](access-mobile-fr.png)
- [English desktop access, dark theme](access-desktop-en-dark.png)
- [English mobile access, dark theme](access-mobile-en-dark.png)
- [English desktop governed inventory, dark theme](inventory-desktop-en.png)
- [French mobile governed inventory](inventory-mobile-fr.png)

## Earlier managed activation evidence

The provider captures below are retained from the earlier implementation smoke, before this access/inventory refinement. That separate disposable `access-smoke` fixture contains a provider, two exact-identity governed ToolSets and three Tools, including one ungrouped Tool, without an installed bundle.

- `/tools/providers/access-smoke?scopeRef=/instance&context=/instance#tools`: verified ToolSet groups and an ungrouped section; authorized group activation while the provider definition remains read-only.
- `/tools/tracking-read?scopeRef=/instance&context=/instance#overview`: individual managed activation; API comparison confirms unchanged Tool definition, identity, generation and content ETag.
- [English desktop provider groups](provider-desktop-en.png)
- [French mobile provider groups](provider-mobile-fr.png)

No maintainer UX approval is implied by implementation smoke checks. The deferred reusable journey has not started.
