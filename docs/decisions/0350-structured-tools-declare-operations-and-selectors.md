# ADR-0350 — Structured Tools declare operations and selectors

## Status

Accepted

## Context

A provider may support writes that an Agent cannot invoke. Likewise, a
Knowledge reader may resolve a historical Snapshot that a published Query
cannot select directly. Both cases require a deliberate publication decision
before an Agent or Flow can use the capability through a Tool.

## Decision

### Ingestion

Limit direct Agent and Flow ingestion in
[#1469](https://github.com/gbaudrit/agentstration/issues/1469) to immutable
publication. A published Tool fixes or constrains the DataSpace, EntitySet,
adopted model or mapping, and permitted input. Admission checks current Tool
execution and destination write authority. The caller needs no Data Source.
Return an exact receipt and authorized producer provenance. Keep submitted
content and credentials out of diagnostics.

The governed application writes in
[#1468](https://github.com/gbaudrit/agentstration/issues/1468) confer no
mutable Tool exposure. Append, replace, upsert, create, update and delete
remain separate application operations. The conditional mutable Tool criterion
in #1469 applies only when such an exposure is separately enabled. Future
exposures must define their own capability, authorization, preconditions,
conflicts and results.

### Historical reads

Keep exact acquisition and publication selection in
[#1462](https://github.com/gbaudrit/agentstration/issues/1462). Knowledge
retains its own Snapshot and member resolution under
[#1461](https://github.com/gbaudrit/agentstration/issues/1461). Each path
preserves the original selection across pages and checks current authority.

Transfer only the exact Snapshot/member selector for published Queries and
Tools and its shared continuation with acquisition selection to
[#1991](https://github.com/gbaudrit/agentstration/issues/1991) for milestone 22
qualification. A publication identifier alone cannot prove membership of a
particular Snapshot. The public selector shape and its integration with the
Store and Projection model remain open for that qualification.

## Consequences

The milestone 19 contract tests still need a seeded DataSpace, sealed
publications and an exact acquisition read through a published Query and Tool
without authoring or running a Data Source. Existing Knowledge history,
access checks and integrated RSS reads stay in scope. Two independent cursors
returning the same records demonstrate consistency of the evidence. They
leave the common Query continuation requirement to #1991.
