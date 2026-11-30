# ADR-0309: Feature administration previews access independently of activation

## Status

Accepted

## Context

The follow-up UX review of [#1436](https://github.com/gbaudrit/agentstration/issues/1436) found that a resource selection below the scope switches silently changed their targets. Pending inheritance operations also mixed proposed switches with saved counters. A single inactive/unavailable warning obscured which features could be administered. The maintainer requested a Features surface for activation and an Access surface with expandable Tenant/Workspace details and immediate preview.

[ADR-0308](0308-resource-access-composes-descendant-rules-and-verified-contributions.md) retains authority over authorization precedence, verified membership, parent eligibility and immutable operational overlays. This decision extends its administration and activation coverage without changing those authorization rules.

## Decision

### One verified inventory, two administrative surfaces

The Extension's Features section presents verified ToolSet groups and their members, other resource families, and separate technical materialization/publication evidence. Access reuses the same grouping and resource identities inside the expanded detail of each consumer scope. A Tool may appear in multiple verified groups, but mutations use its exact UID once. Provider and ToolSet projections can expose read-only grouping roots outside their actual mutable member collection; that presentation never adds policy targets.

A current immutable ToolSet publication with exact owning UID/generation/version supplies pinned members when present; otherwise governed drafts require exact member UID/generation and matching registration authority. Administrative grouping and Tool access inheritance use that same selection. Published pins may connect a bundle-managed ToolSet with directly contributed Tools when both carry the same exact source-registration UID; the publication must still belong to the exact ToolSet manager, scope and generation. Names and prefixes never supply that authority.

Scope switches always address the whole reviewed collection. There is no detached selection that changes their meaning. Unit access edits carry one exact resource UID and an explicit individual-operation flag. A deliberate individual edit can replace or remove that resource's own denial. Its newly authored rule is independent of a collection grant, so later ordinary bulk grants preserve it. A collection inheritance operation continues to preserve independently authored rules.

### Preview with the execution evaluator

The application service builds proposed policies through the same transformation used to save them, overlays them on an immutable copy of the current verified access graph, and evaluates that graph with the ordinary execution evaluator. The Console does not implement a second authorization engine.

Preview is administrative and read-only. It requires parent write authority, exact current membership and policy ETags, bounded changes and consumer scopes, and verified descendant ancestry. It returns per-resource discovery/use decisions, direct-rule state, operational activation and availability. Previewed grants remain ineffective when parent eligibility is absent; saving a new allowance still requires eligibility.

Switches, counters and expanded resource decisions all show the same proposed result. The panel has one unsaved-state indication and explicit Save/Discard. Folding or filtering rows retains drafts. Preview failures retain the draft and block Save until deliberate review. Membership or policy changes require review; fresh ETags between the operator's own successful writes do not silently accept a changed collection. Partial writes and conflicts remain visible.

### Family-owned operational activation

Tools, Agents and Flows advertise activation capability through their family-owned projections. Unknown resources, composition-only ToolSets, installations and immutable publications do not acquire a synthetic switch merely because an operational row exists.

Activation uses the existing exact-UID operational-state store, its independent ETag, owner authorization and audit. Group commands verify the reviewed collection, reject foreign or unsupported members, deduplicate identities and report individual conflicts. Definitions, generations, published versions and executable pins remain unchanged; enabling a resource does not publish it or make missing dependencies ready.

Tool activation falls back to its declared enabled value. Flow activation falls back to its declared enabled value and is enforced at new Flow resolution/admission and composition use. Agent activation defaults to enabled and is checked during exact runtime resolution and runtime access validation, including the owner scope. Disabling does not cancel an already executing run. It does prevent subsequent launches and newly resolved dependent invocations. Existing cancellation and deployment commands retain their separate meanings.

### Explainable state

Authorization, activation and technical availability are separate facts. Disabled resources remain visible and their access remains editable. The Access surface shows disabled/unavailable badges, authorization counts and usable counts from the same proposed decisions; it links back to the exact feature's activation controls. Features explains that activation affects every authorized consumer and preserves access settings. Flow publication and Agent revision presence inform readiness; unknown availability does not invent an affirmative readiness badge.

## Consequences

- Both administration surfaces share native Console collection identities and verified groups.
- A scope operation has a stable target; individual exceptions are edited where their scope is visible.
- Preview and actual authorization use the same policy transformations and evaluation rules.
- Existing SQLite/PostgreSQL operational storage supports the added families without a schema change, compatibility bridge or migration.
- Application/API/storage/component tests cover read-only preview, policy conflicts, foreign membership, individual denial preservation, activation conflicts and definition integrity. Required browser smoke checks remain distinct from deferred reusable scenario [#1437](https://github.com/gbaudrit/agentstration/issues/1437), which starts after UX validation and merge.
