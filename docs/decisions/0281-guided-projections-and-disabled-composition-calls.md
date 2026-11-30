# ADR-0281: Guided projections and disabled composition calls

## Status

Proposed

## Context

[#1373](https://github.com/gbaudrit/agentstration/issues/1373) needs guided property
selection after collection extraction, and the same editing behavior for Data
Sources, named Knowledge bindings and compatible global composition points.
The maintainer authorizes changing and reseeding the unreleased function catalogue.
Existing `json.project` already supports explicit name/path mappings. JSON record
projections and consumed Artifact manifests also carry declared business contracts;
their transport envelopes must not become the projected business object.

## Decision

Keep the common sequence editor. Function/version selection and parameters precede
contract details; compatibility belongs beside those contracts. Explicit card
collapse does not select, execute or edit a step. The activation switch changes a
saved `disabled` flag; omitted flags remain enabled. Drafts, names and parameters
survive collapse and deactivation. Missing configuration takes precedence over a
verified type relationship in the presentation. While contracts refresh, retain the
existing guided controls and draft values, retain rapid selections locally and
show the refreshing state instead of stale verified compatibility. Changed upstream
contracts are still checked against pinned derivation evidence before admission.

Disabled calls remain in authored bindings and accepted receipts, within existing
count/payload bounds. Admission creates no executable node and performs no target
resolution for them. Preview retains their position and passes through the same
immutable input value. Only active calls determine the next contract and first
acquisition-content consumer. A disabled call cannot satisfy a required composition
point or bypass the governed acquisition/projection boundary. Accepted definitions
and receipts retain their original choices; later edits never rewrite them.

`json.select` keeps selecting one JSON Pointer value. `json.project` adds a `paths`
mode that preserves selected property names and nested structure, applies to each
array item in order, and leaves absent optional properties absent. Its explicit
`properties` name/path mapping mode remains available for whole JSON values.
Record-content mappings apply independently to records. `target: contents` explicitly
selects governed Artifact content processing; default `target: value` preserves literal
JSON semantics, including ordinary objects with an `artifacts` property. Modes are exclusive;
selection is bounded to 64 distinct paths, 12 levels and the existing content
budgets. Array indexing inside a property projection is not implicitly inferred.

Reuse the standalone native JSON engine and the existing scoped Artifact content
reader. The platform adapter preserves record granularity, projects the declared
record contract and returns inline results; ordinary publication remains outside
the function. No preview writes Storage, registers production Artifacts, changes
freshness or activates a Knowledge Snapshot. Existing consumer authorization,
accepted schema snapshots, cancellation and execution budgets still apply.

Guided choices and output schemas come from declared input contracts, never observed
values. Derived schemas carry their own definition hash and explicit operation,
configuration and input evidence. They do not claim to be an unchanged published
Schema reference. Exact source version, hash and selected Schema path remain in
derivation evidence. Parent hashes alone do not identify the kind of derivation.

A SchemaBindingSnapshot may retain an `artifactContent` contract separately from
its actual manifest transport schema. Prepared Data Source inputs obtain it from
accepted record contracts. Standard Knowledge aggregation retains a common content
contract only when successful binding outputs have the same exact declared
identity; heterogeneous or unresolved content requires explicit configuration.
Projection can pin an optional `inputSchema` through the existing SchemaBinding
parameter mechanism and validate actual contents against it. This permits typed
Knowledge projection without claiming that a generic manifest is an item schema.

## Consequences

- No relational migration or additional runtime is introduced. Source resource
  JSON gains additive fields; default enabled calls preserve prior serialization.
- The unreleased `json.project` native descriptor changes at implementation/resource
  version 1.0.0. Reseed disposable development state with the new catalogue. Existing
  immutable versions, bindings and accepted executions are not rewritten in place.
  No compatibility adapter or automatic destructive reset is supplied.
- Sample details name the raw/consumed/aggregate boundary and capture/expiry times;
  the opaque sample ID stays in technical details.
- Reconcile merged #1376 through main: retain its durable 2.0.0 root selection,
  narrow source-owner admission and publication steps together with the exact
  operation output snapshots. All-disabled transformations preserve the unchanged
  raw contract. Known Artifact inputs retain manifest transport after json.explode;
  record-content contracts stay separate. Combined regressions remain required.
- Behavior/API/component regressions and implementation smoke remain required.
  Reusable UX scenario #1374 stays gated on explicit implemented-UX validation and
  merge of #1375; acceptance of a design direction is not that validation.
