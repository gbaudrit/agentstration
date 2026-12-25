# ADR-0327 — Knowledge collection reads retain the exact acquisition

## Status

Accepted

The maintainer [approved this decision under #2118](https://github.com/gbaudrit/agentstration/issues/2118#issuecomment-8078051715)
on the [`2b4a32c3` candidate](https://github.com/gbaudrit/agentstration/commit/2b4a32c34fa77dc39775ea32a41873d2e9601653).
Implementation is tracked in [#1649](https://github.com/gbaudrit/agentstration/issues/1649).

## Decision

The adapter handles acquisition Queries. Snapshot Queries and discovery
keep the selection and member identity defined in
[ADR-0323](0323-knowledge-versions-govern-snapshot-queries-and-tools.md)
and [ADR-0324](0324-snapshot-discovery-and-current-reads.md). They remain
available through their own Tools and are excluded from acquisition traversal.

A Knowledge collection source resolves a local binding, a unit, and a reviewed
Query offer. The authority verifies the binding and offer generation, the exact
Tool and its provider, the caller schema, and current Use permissions. It pins
the Query version and contract produced by the published relay and applies the
saved Query configuration and caller arguments before the first read. An
explicit retained acquisition selects that acquisition. A latest selection must
satisfy the Dataset lifetime and producer freshness policy when admitted.
When on-demand refresh is allowed, Core prepares the acquisition in the
authorized acquisition stream before pinning it. The scheduled acquisition
needs available Worker capacity while the collection Flow waits.

A Projection Flow reads the acquisition admitted for the selected Data Source.
Core verifies the Flow run and its orchestration parent against the persisted
Projection before using the recorded acquisition ID and UID. The request can
disambiguate multiple admitted acquisitions of the same source. A conflicting
Query pin, a different source generation, or an unadmitted request is rejected.

The document access service acquires a twenty-minute durable lease on the
selected acquisition and records its exact retained Store publication.
It reuses the acquisition's existing read lease limit and retirement check.
The lease is independent of the Worker assignment and the four-minute cursor.
A durable position identifies a bounded page in the frozen Query. Core keeps
the provider continuation with that position and uses it until expiry. It then
seeks the same page in a fresh query against the exact retained publication. The Worker receives
neither provider coordinates nor a cursor.

The authority checks the same execution initiator, delegated permissions, Tool
offer, Query, acquisition and Store Use rights during replay. An expired lease
or withdrawn offer produces an execution failure even for an already admitted
page. Replacement acquisitions do not change the selected publication.

## Consequences

The existing Query API, publication and cursor contracts still apply to
interactive and Agent-driven calls. This traversal uses the retained
Data Source Query path and the existing Runtime state store. Its bounded seek
can reread provider pages while completed Flow units retain their results.
