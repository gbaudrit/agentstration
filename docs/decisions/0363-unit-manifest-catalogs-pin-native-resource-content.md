# ADR-0363 — Unit manifest catalogs pin native resource content

## Status

Proposed

## Context

Provisioning needs to discover independently versioned native resource definitions before composing or applying a Bootstrap. The staged work is tracked in #1616 and #1619 under the approved #2029 planning Stage. ADR-0075 governs ordered local Bootstrap files. ADR-0086 restricts Source discovery to paths declared by a pinned Source Version. The new catalog needs the same containment and trust boundaries across origins.

## Decision

- Introduce the native `ResourceManifestCatalog` index as an additional explicit Source catalog kind. A local adapter reads the same index from an operator-controlled directory. The common read-side contract also serves later AEP adapters.
- The logical identity consists of provider, catalog, kind, namespace, name, manifest version and exact locale. The index pins raw content with SHA-256 and canonical JSON with a separately identified versioned digest. The Source adapter additionally retains the exact Source Version, Channel, snapshot UID, archive digest and paths. These pins establish reproducibility. Authorization and Source verification remain with their current owners.
- Index metadata can advertise capability requirements, minimum Agentstration version and intended management. Each file contains a single native v1 resource envelope. Exact reads and Source publication verify the envelope and require stateless validation by the owning family. A family can register one or more `IResourceManifestDefinitionValidator` implementations through service composition. Parameter is the first supported family. Materialization remains responsible for authorization, bindings and full family validation. Catalog intent grants no management authority.
- A Source refresh validates declared unit catalogs and freezes their advertisements in the snapshot. Reject divergent bytes or contract fields at an already advertised identity and version in retained snapshots of the same installed Source, across its Versions and Channels. Legacy snapshots continue to read unchanged. The local adapter rejects conflicting successor advertisements while the catalog is open and requires live revisions to keep earlier versions available. Local files are operator-managed. Preserve archived indexes and contents to inspect earlier pins across releases.
- Discovery reads bounded indexes. Exact reads reject stale index pins and verify both digests. Source and local reads do not enroll extensions or write operational resources. Generated manifests are frozen into files and digests before advertising them.
- Validate raw bytes before parsing, preserve array order and string values, reject ambiguous keys and aliases, and sort object properties by ordinal name. Canonical encoding uses compact UTF-8 JSON with stable escaped strings and base-ten numbers normalized to a coefficient and exponent. Values absent from the source remain absent.
- Keep profile composition and application separate. #1619 owns the versioned mixed-origin composition path and cumulative plan budget. Its starting allowance is 512 declarations and 32 MiB of expanded content, subject to resource-budget tests. The legacy profile formats and limits retain ADR-0075 behavior.

## Consequences

Catalog enumeration and retrieval are provider-neutral and explicit. Source snapshots retain the published index metadata alongside the immutable artifact with no management storage migration. A publisher can release updated definitions by changing manifest versions independently of the Bootstrap or extension version. AEP transport, references between installed resources, composition and application are delivered by their own work.

## Native materialization evidence

#1617 carries the verified catalogue reference and concrete origin into the owning family’s write. The family records its receipt in the same transaction as the native resource or publication. Parameter receipts pin the Workspace, UID, generation and ETag. Flow receipts pin the exact published version, its ETag and definition hash separately from the editable Flow definition. Replay uses the recorded identity and verifies current authorization. An unrelated resource with the same name cannot satisfy a receipt.

An explicit AEP installation selection pins the scoped registration and available enrollment at their observed native revisions. A managed unit requires a verified Core authority at the approved target. An advertised extension version alone supplies no authority or content proof. #1625 owns authenticated catalogue and descriptor evidence. Existing fixed-profile selection continues through the established Bootstrap path. [Origin, management authority and application provenance](0181-managed-resources-record-origin-and-management-authority.md)
