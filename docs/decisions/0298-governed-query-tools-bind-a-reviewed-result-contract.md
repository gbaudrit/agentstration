# ADR-0298 — Governed Query Tools bind a reviewed result contract

## Status

Proposed

## Context

[#1462](https://github.com/gbaudrit/agentstration/issues/1462) adds Queries over structured Data Source acquisitions. A DataSpace model describes a stored record, while a Query can expose only a subset of that record and allow callers to filter or sort on separately approved fields. A direct Data Source has a declared logical result but no intermediate publication to query.

## Decision

A Query version pins its source, query profile, model or declared logical schema, projection, and approved filter and sort fields. The server derives the record JSON Schema and the projected result JSON Schema separately. The OData profile compiles and validates typed parameters against approved properties and operators before execution. Fixed filters and caller filters are combined conjunctively. The effective OData options are inspectable in the Console. Draft preview can read a selected successful acquisition without publishing the draft.

The automatically managed `get` Query exposes all declared properties and permits filtering and sorting on the types the current profile supports. Its identity belongs to the Data Source and logical acquisition scope. In the retained case, a Query published from the model can execute once a compatible publication is available. The caller can select an exact acquisition for a historical read.

The Query exposure switch controls a managed Relay. Its immutable versions pin the approved input and result contracts. A managed Relay selects the most recently published Query version with its contract digest. An incompatible Query publication can explicitly create a new Relay version. Previously published Relay versions keep their contracts. The Relay and its Tool projection use the live Query policy as their policy source. Execution also verifies current Source Use and run permissions. Named relays from [ADR-0228](0228-data-source-queries-evolve-independently-from-tool-exposures.md) retain their version-selection semantics.

A direct Query runs the Data Source's read-only acquisition against the connected service using the declared operation and treatment contracts. For the first profile the platform evaluates supported predicates, sorts and projections over a bounded ephemeral result. Each continuation identifies that exact acquisition and the original effective query, and expires with the receipt. Root collections of declared JSON records are supported. Provider-side pushdown requires a separately declared capability.

## Consequences

The DataSpace adoption and the Query and Tool publications evolve independently. Operators can review the two schemas and inspect an exact sample before publishing. Previously published acquisition data remains immutable. Direct reads obey the content and execution limits of the selected environment.
