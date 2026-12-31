# Unified resource UX adoption at 52324dbb

This inventory describes [main at 52324dbb](https://github.com/gbaudrit/agentstration/commit/52324dbb684f5383dcef8aa44d10ec7af373b624) before the qualification fixes. It supplements the historical [form](../../formulaires-tous-ecrans/inventory.json), [collection](../../collection-surfaces-1121.json) and [Preview](../../collection-previews-1257.json) inventories. Code added in a follow-up branch needs qualification on its own revision.

## Reading the evidence

| File | Question | Limits |
| --- | --- | --- |
| [Adoption by source](adoption.csv) | Which routes, shared controls, native inputs and catalog entries belong to each file? | Direct references in Razor markup. A blank column can mean delegation to another component. |
| [Preview changes](preview-delta.csv) | Which collection IDs entered or left the inventory since the historical #1257 assessment? | Compares physical renderers and historical IDs, including the Knowledge Source alias. |
| [Summary reuse](summary-reuse.csv) | Which Preview component and other consumers reference each family Summary? | A reference alone cannot establish that the current Overview route renders it. |
| [Changed Preview sources](preview-source-drift.csv) | Which product files differ from [the original recorded hashes](../1257/validation.json)? | Matching file hashes say nothing about changed dependencies, test fixtures or route ownership. |

Run `python3 docs/ux/evidence/unified-ux/inventory.py` from the repository root with Python 3.10+ and the pinned Git object available. The [script](inventory.py) reads the committed files from Git, checks the concrete template and collection item types against the catalog and regenerates the four CSV files. The classifications for native controls and additional surfaces reflect inspection of this specific revision. Revisit them before advancing the pinned commit. The scan covers quoted `@page` declarations and selected component names in tracked `.razor` and `.cshtml` files under `src/`. It cannot follow runtime rendering conditions or virtual DOM composition.

The scan examined 482 files. It lists 315 source files with routes, selected components, native controls or inventory entries. The 162 route declarations belong to 124 files, including the alternate Console host. Multiple routes can lead to the same component. Product RESX checks found 81 neutral/French pairs across Console, Web and Workplace, with symmetric keys and no duplicates. Label quality and keyboard behavior require separate checks.

## Forms and editor adoption

The #1127 and #1128 delivery at `4d93297d` covered 50 routed sources with 75 route patterns. The #1174 promotion at `efbf247a` listed 62 sources, 90 patterns and 58 helpers. All 62 source paths still exist. The field catalog distinguishes 24 shared-field entries, 31 family regressions, one alternate server adapter and six pending entries. The last category covers Tool Definition editing, Connected Service details, Storage details, Storage Type details and editing, and Transformation Function editing.

| Area | Finding on main |
| --- | --- |
| Identity and clearing | Parameter and Model Profile use the common identity controls. Required numbers and enums keep an invalid parse separate from a valid zero or first choice. #1272 deliberately skips clear buttons in Tab order. The shared browser assertion checks traversal followed by a click. It does not demonstrate keyboard activation of the button. |
| Agent | `ResourceDefinitionForm` locks fields while saving. The saved snapshot is adopted before runtime preparation. `AgentResourceSummary` receives persisted data. Form and YAML draft paths remain explicit. |
| Trigger and Tool Definition | `TriggerDetails` owns the edit alias. `TriggerEditor` directly declares creation. The original Tool Definition creation case still opens `/tools/definitions/new` through `NewToolDefinition`. Its saved editor has a separate pending catalog record. |
| Sources and Storage | The publisher/name route moved to `SourceDetails`, which composes `Sources`. The two retired helpers are `StorageCollectionsEditor` and `StorageDocuments`. Their collection IDs are retained in the change table. |
| Extended editors | Secret, Vault, Tool Provider, Tool Category, Data Source, Data Source Profile, Knowledge Source, Entry and Schema still use shared fields or composed identity editors. Schema parsing, typed bindings, write-only replacement and file selection keep family-specific behavior. |
| Workplace, administration and static forms | Workplace Tasks uses a shared status filter. The shared filter group had a fixed English accessible name. Flow Runs lacked explicit names on four filters. The qualification change addresses both cases. The native-control column distinguishes filters, switches, checkboxes, uploads, specialized editors and Razor Pages tag helpers. |

The historical [Agent mobile capture](../../implementation/agent-edit-dark-390.png) shows the former horizontal tabs. The [Schema mobile capture](../../formulaires-complementaires/schema-light-390.png) predates the current creation workflow. The [Workplace capture](../1121/compact-all/collections-workplace-tasks.png) shows the populated status filter and scope disclosure. These establish historical layout only. Current labels, zoom, focus, permission changes and save outcomes require current behavior checks.

## Lists and previews

At promotion, the #1121 inventory described 88 shared frames and 258 active specialized renderers. The current catalog contains 101 concrete `CollectionView` instances, 41 concrete `ResourceCollectionTemplate` instances and 263 active specialized renderers. Four more are marked `unmounted-legacy`. The template's internal generic view is excluded. This gives **405 active entries and four unmounted entries**. The first 142 instances match the markup by path, renderer and item type. Specialized membership comes from the catalog. The presence of an entry establishes no populated browser assertion by itself.

The historical #1257 record has 42 adopted list entries and five non-resource decisions. Of its 395 surface IDs, 390 occur in the current inventory. Five are now historical, including a shared Knowledge Source renderer alias and four retired Storage surfaces. Nineteen further IDs appear in #1121. Seventeen represent history, values, controls, diagnostics or results. Two are later resource catalogs introduced by [#1511](https://github.com/gbaudrit/agentstration/pull/1511).

- `/data-spaces` and `/data-materializations` use the shared list template, bounded requests and owner-aware links. They lack the shared Preview at this revision. The former links to configuration and the latter to versions. Their detail capabilities need individual assessment before expanding the original scope.
- The standalone Data Source Query Overview uses `DataSourceQueryConfigurationSummary`. The embedded view and Preview use `DataSourceQueryResourceSummary`. This is a concrete exception to the apparent reuse in the static graph.
- Operation discovery, dataset queries and Flow output artifacts delegate Preview to `ConnectedServiceDetails`, `DataSourceDatasetEditor` and `FlowRunDetails` respectively.

The graph contains 38 Preview adapters and 37 distinct family Summaries. Registration and enrollment share the Extension Summary. Of 253 original product-source hashes in the #1257 validation record, 196 still match after LF normalization and 57 differ. This comparison uses the original hash set only. Later follow-up runs in that record keep their own revisions and dispositions.
