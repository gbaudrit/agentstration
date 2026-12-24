# ADR-0300 — Knowledge retains exact DataSpace publications

## Status

Proposed

## Context

ADR 0224 pinned immutable document publications for Knowledge. Data Source
materialization subsequently moved to DataSpaces under
[ADR-0287](0287-dataspaces-replace-storage-owned-document-collections.md), and ADR 0299
placed publication under the observable Knowledge orchestration. After PR
#1511, Data Source Artifacts had exact DataSpace evidence, but Knowledge copied
their content to a separate Storage collection. That discarded the adopted model
and supplied the same query schema for inputs with different structures.

## Decision

Document execution negotiates operational bounds independently of adoption and
immutable publication evidence. The Web host and the PostgreSQL extension each
validate their own configured bounds. A Storage envelope can restrict the
resulting policy further. PostgreSQL publishes Storage type 1.1.0 to allow
configurable numeric bounds while preserving the original 1.0.0 contribution
digest. The existing provider protocol, target identity, and publication format
are shared by both pins.

An immutable Knowledge Snapshot retains the authorized DataSpace publication
reference for each structured Artifact, with its exact contribution, adopted
revision, entity set, mapping, digest and member list. A retained input stays
owned by the original publisher. Acquisition retirement defers while a live
Snapshot borrows its publication.

New structured outputs use the existing structured ingestion boundary. The
projection records its admitted design and uses deterministic publication
identities. ASC checks that each receipt fits the effective reply budget before
preparing its publication. Knowledge checks the encoded Artifact references for
all prepared outputs before sealing them, then registers their Artifacts and
activates the Snapshot. The logical visibility boundary is the Snapshot. Providers can already have sealed publications while Snapshot
registration is retried. The existing Flow phase records publication success
or failure independently of the projection Flow.

Each query selects one exact publication. An explicit historical Snapshot always
binds against the retained adopted model. Query validation uses the same OData
profile as the ASC provider. Describe uses authorized model metadata and never
runs a projection or fetches result documents.

Storage collection output is removed from Knowledge. Existing DataSpace
Snapshots preserve their own immutable evidence across later adoptions and
projections. The file Storage path serves nonstructured content.

## Consequences

Nantes preserves the alerts and news models and shares one PostgreSQL JSONB
Storage. Contributions expose their own record contracts and query capabilities.
Across entity sets, callers query the contributions independently. A caller
selects a specific publication when a contribution spans multiple publications.
Structured limits and authority/provider validation remain separate from page
limits. Correctable query errors have a bounded public diagnostic, and the Tool
execution remains a reported failure at the authority.

- [ADR 0224](0224-structured-snapshots-pin-immutable-document-publications.md)
- [ADR 0299](0299-knowledge-snapshot-orchestration-records-authority-owned-phases.md)
- [Issue #1461](https://github.com/gbaudrit/agentstration/issues/1461)
