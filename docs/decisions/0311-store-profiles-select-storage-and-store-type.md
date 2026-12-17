# ADR-0311 — Store profiles select Storage and StoreType

## Status

Accepted

Approved on 2026-12-14 for
[#1570](https://github.com/gbaudrit/agentstration/issues/1570). This decision
updates the [milestone 22 design](../contributing/knowledge-memory-architecture.md).
It supersedes the placement of Store operations on `StorageType` in
[ADR-0264](0264-storage-contract-identity-and-mcp-exposure.md) and
[ADR-0317](0317-asc-store-governs-automatic-store-instance-provisioning.md),
and the Store terminology and point of Storage selection in ADR-0317. The
contract, transport, authorization and lifecycle guarantees remain in force.

## Context

One configured backend can support several kinds of space. A PostgreSQL
extension could offer structured documents and vector search through the
same connection, with different configuration schemas and Tools. Publishing
a new kind of space should leave the connection contract unchanged.

Agentstration already lets an Agent request a `ModelProfile`. The profile
selects a concrete `ModelProvider`, a model and provider options. Apply the
same division of responsibility to Stores. A Store also has durable data and
must retain the exact configuration it adopted when the profile changes.

## Decision

### Separate backend configuration from Store provisioning

| Resource | Responsibility |
|---|---|
| `StorageType` | Describe backend configuration, connection requirements, limits and capabilities available directly on a Storage. |
| `Storage` | Configure one backend at an exact StorageType revision, including its envelope and any protected Connected Service exports. |
| `StoreType` | Declare a kind of space, compatible StorageType versions, its provider option schema, supported contracts and operation bindings. |
| `StoreProfileDefinition` | Select one concrete Storage and one compatible StoreType. Declare required contracts, operations, provider options and any expected data model. |
| `StoreProfileVersion` | Persist an immutable publication of those choices with its own identity, version and digest. |
| `Store` | Own one scoped logical space with a stable UID, an exact adopted StoreProfileVersion, lifecycle state and any adopted model. |

ADR-0317 called the last three resources `Store`, `StoreVersion` and
`StoreInstance`, respectively. The definition itself holds the two selections.
There is no intermediate `StoreProfile` resource or separately managed binding
between a profile and its type.

### Declare operations on the StoreType

An extension contributes StorageTypes and StoreTypes independently through
AEP. Each has its own identity, immutable versions and contribution evidence.
Several StoreTypes can declare compatibility with the same StorageType.
Publishing a new StoreType or mapping leaves unrelated StorageType versions
and other StoreTypes unchanged. A change to a published mapping requires
new versioned evidence. Never mutate the old mapping in place.
Direct Storage consumers can continue to use an authorized backend operation
without a Store or a lifecycle profile.

Group standard operations by ASC profile and supported version. The content
and document profiles remain independently optional. For each
operation, identify the managing extension's declared MCP server and Tool,
its schemas, required capabilities, limits and protected argument bindings.
Declare provider-native operations explicitly alongside the profiles. Verify
the extension's identity, generation and contribution digest, Tool ownership,
schema compatibility and unambiguous routing. A shared operation name alone
cannot establish compatibility. AEP discovers and protects the implementation,
ASC defines standard behavior and MCP carries the call.

Automatic provisioning requires `asc.store/1` with `store.ensure`.
`store.inspect` and `store.delete` remain optional. Check the actual deletion
guarantee before accepting a policy that requires physical cleanup. Only Core
may invoke lifecycle operations. Preserve the durable reservation before
dispatch, idempotent recovery from a lost reply and protection against late
effects after retirement from ADR-0317. Business operations use separate
authority under [ADR-0312](0312-agents-bind-tool-exposures-at-admission.md).

### Publish before provisioning

Even a single-use Store requires a published version. A creation wizard may
chain definition, publication and provisioning. These remain separate steps.
A local transaction cannot cover an effect committed by a remote provider.

1. Validate the selected Storage revision and binding digest, compatible
   StoreType contribution, required profiles and operations, effective limits
   and options against the declared schema. Reject missing or incompatible
   choices. Record the exact dependencies and schema digests at publication.
   Keep credentials and protected connection values out of the publication.
2. A KnowledgeUnit binding or private Agent requirement can reference an
   authorized existing Store or request provisioning from an exact
   StoreProfileVersion. A unit may also use a DataSource directly. A consumer
   cannot override the profile's backend. Recheck access and current provider
   evidence before use. Borrowing a Store leaves its ownership unchanged.
3. The requesting binding determines sharing, lifetime, logical context and
   initiator isolation under
   [ADR-0310](0310-initiators-isolate-knowledge-and-store-instances.md).
   Many contextual Stores can adopt one publication without creating any
   definitions. Keep Agent, Knowledge and profile versions outside the stable
   resolution key.
   Publishing a new version affects no existing Store. Explicit compatible
   adoption preserves its UID and allocation. Reject incompatible reuse or
   redirection to another backend.

### Preserve structured data evidence

Evolve DataSpace into the operational Store. Keep one owner for structured
collections, model adoptions and stable EntitySet UIDs. A profile may require
a particular `SchemaVersion`. The Store records the exact adopted model
revision, including the EDM dialect where applicable. A DataSource or
Projection binds its input mapping to its destination through the
`DataMaterializationVersion`.
Profile publication, model adoption and content publication are independent.
Retain exact query and write preconditions, mapping evidence and sealed
receipts for historical reads wherever supported.

The producer binding owns its input mapping, write selection and freshness
requirement. A Store coordinates refresh and reports the state of its inputs.
Preserve the acquisition or ProjectionRun that proves each contribution.
An Agent's write cannot mark unrelated inputs fresh. Validate the destination
against the adopted model and access rules before publication. Review conflict
handling for overlapping producer writes in
[#1579](https://github.com/gbaudrit/agentstration/issues/1579).

### Example

The `perpetual-memory` definition selects Storage `hindsight-production` and
StoreType `hindsight.bank`. Version `1.0.0` requires ASC Store and the native
`retain` and `recall` operations. Two Agents can adopt this same publication
for their private notes. Core resolves two distinct Store UIDs from their
bindings. The extension maps each UID to its bank and receives no Agent or
Knowledge naming convention. Neither Agent can select a bank through Tool
arguments. Sharing a third Store requires an explicit authorized reference.

## Consequences

- Packs carry portable requirements. Resolve a local Storage selection and
  verify the StoreType **before** publishing the local profile. Reapplying
  Bootstrap cannot rewrite a publication or substitute a new Storage under
  the same name. Use the clean reseed from ADR-0317 without migrating data.
- Multiple versions of a contract can coexist in one extension. An optional
  operation can be a minor addition. A new mandatory operation requires a
  major version. [#1603](https://github.com/gbaudrit/agentstration/issues/1603)
  owns compatible resolution for explicitly flexible requirements. Until
  supported, enforce exact references. A version range alone never authorizes
  new operations, changes an admitted Run or overrides an exact dependency.
- [#1604](https://github.com/gbaudrit/agentstration/issues/1604) defers named,
  versioned custom contracts. Native Tools can be bound independently. No
  standard memory profile or generic contract registry is needed for Hindsight.
