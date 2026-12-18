# ADR-0316 — Namespace and Storage revision in Store resolution

## Status

Proposed in [PR #1614](https://github.com/gbaudrit/agentstration/pull/1614).

## Context

A manual Store binding can be submitted in two resource namespaces in the
same administrative scope. The catalogue distinguishes the two addresses.
The resolution key from [ADR-0310](0310-initiators-isolate-knowledge-and-store-instances.md)
must distinguish them too. Otherwise two allocations have the same logical
identity.

A Store also pins a Storage revision for provisioning and retirement.
Incrementing that revision for a display name change makes a valid allocation
unreachable even though the provider configuration is unchanged.

## Decision

Include the normalized resource namespace alongside the owning scope in
`InstanceResolutionKey` for Stores and KnowledgeInstances. Resolve the name
and reserve the address using the same coordinates. Concurrent requests
within that namespace converge on one UID. Distinct resource namespaces
can own independent instances. A namespace grants no access. Borrowing an
existing Store still requires its exact address, UID, compatible partition
and current use permission.

Use the Storage ETag for concurrency on every edit. Advance the Storage
generation when its binding digest or enabled state changes. The digest
covers the provider type, connection, configuration, policy envelope and
service bindings. A display name edit keeps the technical generation stable.
An incompatible binding change or deactivation still checks for live
references before the write. Resolution checks the exact technical revision
and current permissions on each use.

## Consequences

- Repeated requests in the same namespace preserve identity across retries
  and compatible adoption. A version change alone cannot move an allocation.
- An operator can rename a Storage and still inspect or retire the Stores
  attached to it. Stale technical references continue to fail closed.
- The managed local inventory carries its allocation marker. Core verifies
  it against the directory evidence before using or deleting retained data.
  An interrupted retirement can resume from matching retirement evidence.
- Development and test installations start with fresh metadata and managed
  inventories under the [reseed plan](https://github.com/gbaudrit/agentstration/issues/1593).
  Existing provider allocations require separate, authorized cleanup.
