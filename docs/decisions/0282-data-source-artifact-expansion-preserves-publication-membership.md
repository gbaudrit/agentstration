# ADR-0282: Data Source Artifact expansion preserves publication membership

## Status

Proposed

## Context

The maintainer clarified [#1373](https://github.com/gbaudrit/agentstration/issues/1373):
RSS conversion, `json.explode`, `json.project` and `artifact.explode` must compose
inside a Data Source and produce one retained Artifact per news item. ADR-0279's
durable publication pipeline has merged through #1376. Ordinary record-producing
Data Sources must continue to expose one logical Artifact containing their records.

## Decision

Extend the existing native `artifact.explode` engine to accept the explicit
`json.records/v1` result, selecting paths against its logical collection. The empty
JSON Pointer selects that collection's root. Preserve its declared item contract
and derivation; an explicit different `itemSchema` remains a deliberate validation
choice. Guided paths come from the declared record schema, keeping the real schema
path separate from the logical data path. Expand into the established bounded
inline, publishable JSON Artifact manifest. Preview may invoke this engine under
the existing function authorization and governed content-read boundary. It neither
prepares Storage nor registers Artifacts or publishes a Snapshot. Arbitrary Flow
preview remains unsupported.

At Data Source publication, recognize the explicit inline manifest by its sole
`artifacts` field and inline content entries. An ordinary business object's
`artifacts` property without inline content remains ordinary JSON. Validate the
entire manifest, bounded unique identities, content digests, object contents,
declared contracts and metadata before any publication write. Non-JSON or scalar
Artifact contents remain outside this JSON dataset publication path.

Reuse `PrepareRecordsAsync`, immutable membership, deadlines and sealing. Retain
compact expansion metadata beside the existing accepted acquisition receipt;
never persist inline content in that metadata. At registration, create one stable
Artifact identity per acquisition/member ordinal, referencing the existing exact
Storage member. A replay after lost registration acknowledgement reuses those
identities. Artifact validation retains schema derivation evidence and immutable
receipt comparison checks it structurally. The existing single-Artifact path keeps its identity and collection
contract. No new storage adapter, worker message, Tool surface or root Flow version
is needed: governed publication Tools still accept only the acquisition identity.

Keep aggregate content reads and history retirement attached to the complete
accepted publication. Knowledge and consumed samples share the same conversion
from that exact retained record set to inline inputs: expanded outputs retain one
object per Artifact, order, identities, declared item contracts and provenance;
ordinary record outputs remain one collection Artifact. The bounded direct handoff
retains the same logical cardinality but creates no durable Data Source Artifact.
Raw prepared samples follow the current sequence once and retain this same result
shape without publication. No upstream transformations are replayed when consuming
a retained acquisition.

A transformation draft may be created at an unconstrained composition boundary.
Reuse available declared contracts; absent constraints initialize `{}` rather
than disabling draft creation or inventing a contract from sample values. Draft
creation validates these declarations through the existing bounded JSON Schema
engine, as ordinary Flow nodes do. Conservative composition assignability is not
a schema-definition validator: it must not reject empty, nullable or derived
record contracts before the draft exists. Identical validated declarations are
compatible even when conservative subtype analysis cannot interpret their nullable
or derived shape, allowing the published transformation to join its originating
sequence without weakening either contract.

## Consequences

- Accepted resource JSON gains optional expansion metadata; no relational migration
  or rewrite of immutable publications is required.
- The unreleased `artifact.explode@1.0.0` descriptor changes. As with ADR-0281,
  disposable Development catalogues may be reseeded explicitly; user data and
  accepted versions are never reset automatically.
- Existing Storage and Artifact authorization, acquisition leases, cancellation,
  retry fencing, physical Workspace and logical scope checks remain in force.
- The JSON dataset limit remains 100 object outputs, 64 KiB per expanded member
  and 512 KiB total, further constrained by existing source and Storage budgets.
- Tests must distinguish ordinary record collections from explicit expansion and
  cover file/structured publication, direct input, preview and consumed Knowledge
  inputs. UX scenario #1374 remains gated by explicit implemented-UX validation
  and merge of #1375.
