# ADR-0384 — Resource listing is independent of publication

## Status

Proposed in [#1615](https://github.com/gbaudrit/agentstration/issues/1615).

## Context

Operators need to withdraw a resource or an immutable publication from new selections while preserving exact references already used by definitions and executions. Discovery, use, resource ownership, family-specific enablement and the integrity of a publication have separate contracts.

## Decision

- Store listing, deprecation and an optional exact replacement in the control-plane database. The native UID, owner address and publication version identify the target. For a Flow publication the Flow UID and the exact version identify the publication jointly. The metadata has its own ETag and independent persistence in SQLite and PostgreSQL. Existing resources start listed and without deprecation.
- Authorize writes through the existing resource scope operation and exact management authority. Changes to replacement metadata require a deprecated source and an exact same-kind target visible and usable in the source scope. Relisting and deprecation are independent. Undeprecation clears the replacement. Record each committed lifecycle change in the audit stream.
- Apply listing in discovery and selection. Exact reads continue to apply their existing scope, access and family validation. A replacement is an administrative reference. Runtime resolution and existing dependencies retain their pinned identities.
- Show lifecycle metadata with the existing resource Identity and in the authorized exact-scope inventory. Lifecycle mutation compares the metadata ETag loaded by that view.
- An administrator of the registration’s scope verifies the advertised option contracts through the authenticated enrolled installation. The local identity pins the exact registration, enrollment, contribution, option scope, set, version, and schema digest. The lifecycle overlay and publisher deprecation are read together. Renewing a stale proof requires an explicit observation of the same installed peer at the same endpoint. A descriptor with the same digest keeps its UID and lifecycle metadata across the renewal and extension software upgrades. A conflicting digest is refused.

## Consequences

Publication bytes and definition hashes stay stable across lifecycle changes. Store and role policies continue to protect the underlying resources. Bootstrap can later combine this operation with an approved successor, exact consumer impact and a durable journal. [#1624](https://github.com/gbaudrit/agentstration/issues/1624)
