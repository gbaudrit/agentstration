# ADR-0315 — Governed Store reads and Projection output retirement

## Status

Proposed in [PR #1614](https://github.com/gbaudrit/agentstration/pull/1614).

## Context

A configured Store can support an ASC operation through a protected adapter
even when the provider has no independent Tool contribution for that
operation. A published autonomous Projection can also retain physical
output owned by its producer. Both paths need exact target evidence.

## Decision

### Publish governed read contracts for the existing adapters

Extend [ADR-0312](0312-agents-bind-tool-exposures-at-admission.md) with
Core-owned Tool contributions for the local content adapter and the existing
PostgreSQL document binding. Use the same reviewed Knowledge offer,
canonical Tool and provider identities, and bound invocation as extension
contributions. Direct invocation of these Core contributions requires an
admitted Store binding. The public Tool inputs carry neither a Store
identifier nor a provider locator.

The local adapter offers bounded listing and UTF-8 reads when the adopted
profile and Storage policy authorize the required content operations.
The PostgreSQL adapter offers a bounded query against the latest authorized
producer receipt. Its profile pins a model with one EntitySet. Core resolves
the immutable adoption of that model and sends the exact EntitySet and
publication through the existing protected ASC/AEP document binding.
The caller supplies query options only. An unavailable or unauthorized
producer receipt blocks the query. A provider's own Tool contribution
continues to use the ordinary StoreType mapping.

### Retire autonomous Projection-owned output after replacement

The workspace owns a separate observed history per Projection, caller,
logical administrative scope and exact Store, model and EntitySet
destination. The latest successful output in that history remains active.
Older output is eligible under the retention accepted for its run and the
current definition's retention policy. A change of caller or destination
starts a separate history.

Reuse the existing Snapshot retirement claim. Defer retirement while a
read lease, Store use grant, producer head, acquisition or retained
Snapshot or direct result still references the publication. Preserve
immutable provenance and withhold the content of a retiring or retired
result on reads and idempotent replay. Borrowed content retains its
producer's lifecycle. Direct Projection output has no Projection-owned
physical publication to delete.

## Consequences

- A Store's supported ASC operations and its published Tool offers remain
  separate contracts. In particular, a multi-EntitySet Store needs an
  explicit EntitySet selection contract before it can offer this query.
- Autonomous snapshots and legacy Knowledge Source snapshots use independent
  observed histories. Workspace ownership and provider authorization remain
  mandatory throughout cleanup.
- The observed state and Tool catalog are provisioned through the existing
  application paths. The milestone uses clean reseeding.
