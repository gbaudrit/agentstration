# ADR-0321 — Attribute inclusive execution usage through durable links

## Status

Accepted

## Context

Direct execution accounting records observations in Runtime and Flow journals. Flow children, independently dispatched Tool Flows, and Knowledge preparation can consume model tokens under separate Run identities. Several callers can read the same retained publication, and a replay can encounter an admitted Tool Flow again.

## Decision

- Start at the selected Run. Verify each child attachment against its exact owner, including authority-coordinated children admitted as roots. Record independent governed dispatches as internal execution-journal evidence. For retained AWP deferred work, resolve the deterministic WorkItem Flow ID and verify the corresponding durable Tool owner. Correlation IDs provide diagnostic context.
- Authorize each Run lookup, require matching exact execution coordinates and logical scope, and return a generic incomplete indicator for unresolved relationships. Traverse at most eight descendant levels, 64 additional Run lookups and 256 candidate edges. Handle cycles and converging paths within those limits.
- Sum the canonical direct metrics once per execution. Deduplicate model-call IDs across journals. When legacy aggregates on overlapping observations cannot be separated, retain a provable lower bound and mark the field partial. A collecting child contributes its observed consumption with incomplete coverage. Each selected root has an independent calculation.
- Attribute Knowledge preparation only to the operation proven to have admitted the acquisition or reserved the refresh. Record the Flow identity at admission, including preparations that later fail. Report pre-existing publications as reused and concurrent refreshes as shared. Where the source Run is known and authorized, show its observed direct usage alongside that provenance. When evidence cannot identify the triggering operation, expose unknown attribution. Attributed preparation is a subset of inclusive usage.
- Keep opaque Tool/provider consumption separate from the observed model boundary, including Hindsight operations. Tool payload estimates are separate metrics. Journal evidence stays internal so ordinary event responses do not disclose target IDs or authority coordinates.

## Consequences

SQLite and PostgreSQL use the same optional journal fields and exact lookups. Historical runs without trusted evidence retain partial or unknown coverage. An authority coordinator finalizes usage from attached terminal children and can refresh an incomplete legacy summary when replayed. Comparison transport, provider-internal instrumentation and amortization of shared work are separate increments.
