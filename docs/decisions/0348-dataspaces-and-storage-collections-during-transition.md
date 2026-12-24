# ADR-0348 — DataSpaces and Storage collections during the Store transition

## Status

Accepted

## Context

[ADR-0287](0287-dataspaces-replace-storage-owned-document-collections.md)
coupled independent DataSpace adoption with removal of all Storage-owned
document collections. Structured ingestion already uses DataSpaces while
other consumers still depend on the Storage contract. Moving those consumers
first to DataSpaces and then to Stores would require two migrations.

## Decision

Keep the independent DataSpace boundary in
[#1457](https://github.com/gbaudrit/agentstration/issues/1457). The adopted
model defines the EntitySets. Adding a DataSpace or adopting a compatible
model in another space must preserve the shared Storage binding, existing
receipts and historical reads. No producer owns the destination.

This decision supersedes the **removal schedule** in ADR-0287.
[#1970](https://github.com/gbaudrit/agentstration/issues/1970) owns the final
removal of Storage-owned declarations and their specific contracts during
the milestone 22 Store transition. That work supersedes acceptance criterion 5
of #1457 and no longer gates milestone 19. Collections owned by a Store and
model-derived EntitySets are outside the removal scope.

## Consequences

Until removal, changing a legacy collection can still affect the Storage
binding digest. Keep existing dependency and access checks. Use separate
DataSpaces for new structured destinations. A successful DataSpace adoption
does not establish retirement of the old configuration.

Reconcile the [consumer inventory](https://github.com/gbaudrit/agentstration/issues/1457#issuecomment-8024128563)
against actual Store delivery. Cover contracts, provider descriptors, direct
document access, Tool relays, acquisition, retained reads, Bootstrap, Console
and fixtures. Record each replacement or explicit functional deferral. Preserve
authorization, isolation, immutable evidence and direct nonstructured content
access. Ordinary startup must never delete historical data. Explicit reseeding
remains available for disposable development environments.
