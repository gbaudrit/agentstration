# ADR-0317: ASC Store governs automatic StoreInstance provisioning

## Status

Accepted

The maintainer approved this design for [#1570](https://github.com/gbaudrit/agentstration/issues/1570)
on 2026-12-13. The [implementation plan](../contributing/knowledge-memory-architecture.md)
covers [milestone 22](https://github.com/gbaudrit/agentstration/milestone/22).
This decision supersedes only the requirement in
[ADR-0264](0264-storage-contract-identity-and-mcp-exposure.md) that every AEP
StorageType version declare a single ASC mapping. The independent contract,
revision and transport identities and strict validation of declared mappings
remain in force.

## Context

A Store describes a reusable information need. A StoreInstance adopts an
immutable StoreVersion and binds to one exact configured Storage. Multiple
instances can share that Storage while keeping their data isolated. A provider
may allocate a bank, reserve a directory or simply enforce a logical partition.
An MCP Tool name alone tells Core neither which operation provisions that space
nor whether a retry is safe after the provider committed and the reply was lost.

At the [#1555 baseline](https://github.com/gbaudrit/agentstration/tree/53354eca815b6dfd04cc4877c379fabd7b03c2c5),
the AEP validator requires a content or document profile. Neither profile
describes the lifecycle of the containing space. A memory provider needs to
participate in that lifecycle while keeping its own business operations.

## Decision

### Compose capabilities per StorageType version

ASC defines semantics, request and result schemas and guarantees. AEP declares
versioned profiles, their capabilities, limits, mappings and protected binding
requirements. MCP carries the calls to an extension. A local implementation can
honor the same semantics in process. Core never selects a provider by name.

A StorageType version can declare zero or more distinct ASC profiles and
provider-native operations. Validate each declared profile against its exact
supported contract, revision, server, transport and executable schemas. Reject
ambiguous routes, undeclared capabilities and unsupported contracts. Preserve
the identity, exact binding and authorization checks of the Storage resolver.

| Use | Required guarantee |
|---|---|
| Direct use of a Storage | The selected operation and its protected binding. Native operations can work without ASC. |
| Reuse of a managed StoreInstance | A compatible, authorized, ready instance. Reusing it does not call provisioning. |
| Automatic provisioning | `asc.store/1` with `store.ensure`. |
| Independent observation | `store.inspect` on that profile. |
| Policy requiring physical cleanup | `store.delete` with evidence that the actual deletion guarantee satisfies the policy. Check this before allocation. |

`asc.content/1` and `asc.documents/1` remain optional and independently
selectable. Structured queries, writes and immutable publication evidence
remain conditional on actual support. We defer `asc.memory/1` and adoption of
unmanaged external resources. Reusing a managed instance never transfers its
ownership.

### Reserve one identity before invoking the provider

Core owns the logical identity, desired state, scope, authorization, references
and retention policy. Knowledge unit bindings and private Agent Stores use the
same provisioning service. For a contextual binding, use its approved logical
context owner. A private binding also identifies the stable Agent. Keep the
installation, owning scope, owner and requirement key isolated. Workers, retries
and Agent or Store revisions cannot change the allocated identity.

1. Validate the binding and policy. Atomically reserve a unique logical key,
   stable StoreInstance UID and pending intent before any external effect.
   Record the exact StoreVersion, Storage revision and provisioning configuration
   digest separately. Incompatible reuse is a conflict. Adoption of another
   definition version requires an explicit decision and cannot move data.
2. Invoke a bounded, synchronous `store.ensure` through the protected binding.
   The provider receives the stable scoped identity and expected configuration.
   It guarantees one usable, isolated allocation, including for concurrent
   requests, restarts and lost replies. A logical partition can satisfy this
   guarantee without an immediate physical write. An existing target requires
   verified ownership and compatibility. Never overwrite it to make it fit.
3. Persist readiness only if the original intent is still current. The provider
   may return an opaque locator when the target cannot be derived. Protect it
   and bind it to the scoped UID and exact Storage. A temporary AEP lease grants
   limited authority and cannot serve as a durable locator.

| Observation | Required response |
|---|---|
| Initial response lost | Resume the pending intent with the same identity. Recover the same allocation. Keep unresolved effects uncertain until verified. |
| Conflicting ownership, configuration or destination | Reject the request without changing the existing allocation. |
| Previously ready allocation missing or replaced | Mark it unavailable. Require explicit recovery. Never silently substitute an empty space, including on an ordinary write. |
| Deletion started | Reject new use and stale provisioning results. A late reply cannot restore readiness. |

The provider can use a deterministic key with ownership checks or a durable
association and recovery mechanism. A short-lived request cache cannot establish
this guarantee. A provider unable to recover safely cannot advertise automatic
provisioning. The guarantee for `ensure` grants no permission to replay a
business mutation.

### Enforce separate authority for management and use

Reuse AEP protected configuration with distinct grants for lifecycle operations
and business operations. Only Core can invoke lifecycle operations. Check the
operation, target, scope, current permissions, authenticated contribution,
generation, digest and lease at dispatch and enforce the authorized operation
and target at the extension. A usage grant cannot manage a space.

Exclude lifecycle operations from Agent Tool discovery, ToolDefinitions, relays,
ToolSets and Context Providers, including manually configured aliases. Keep
physical locators, configuration, credentials and leases out of public arguments,
outputs, prompts, portable manifests and ordinary logs. Audit decisions using
logical identities. Preserve existing approval, publication and revocation rules
for explicitly selected business operations.

### Observe and retire safely

`store.inspect` is optional and read-only. Report unavailable observation
honestly. Never use `ensure` as a health check. Core decides when cleanup is
due. Removing a reference never deletes a borrowed allocation. Protect remaining
references, retained evidence and valid rights held by active or suspended runs.

`store.delete` is optional, authorized and idempotent. Persist retirement before
dispatch. Prevent further admissions and make earlier requests harmless before
confirming destruction. This includes delayed provisioning, business writes and
provider jobs capable of recreating the target. Conditional Core state changes
alone cannot stop remote effects. The provider must enforce the guarantee it
advertises, for example by rejecting obsolete requests or draining them safely.
Distinguish confirmed deletion from pending or uncertain cleanup. Retry safely
and report blocked cleanup. Document the extent of removal, including backup
limitations. Never equate forgetting a locator with destroying the space.

## Consequences

- [#1571](https://github.com/gbaudrit/agentstration/issues/1571) and
  [#1572](https://github.com/gbaudrit/agentstration/issues/1572) change the
  contracts, validators and bindings together. Test direct native use without
  ASC separately from provisioning. [#1575](https://github.com/gbaudrit/agentstration/issues/1575)
  and [#1576](https://github.com/gbaudrit/agentstration/issues/1576) own
  recovery and retirement. No additional orchestration protocol is required.
- [Hindsight](https://github.com/gbaudrit/agentstration/issues/1592) implements
  ASC Store in its autonomous .NET extension. It maps instances to banks and
  exposes native operations such as `retain`, `recall` and `reflect` separately.
  The reviewed API can [update an existing bank on PUT](https://github.com/hindsightai/hindsight/blob/46cdfe528a594c9635403a9346e24b2a05d8496a/hindsight-api-slim/hindsight_api/api/http.py#L8675-L8697)
  and [create a missing bank on retain](https://github.com/hindsightai/hindsight/blob/46cdfe528a594c9635403a9346e24b2a05d8496a/hindsight-api-slim/hindsight_api/engine/memory_engine.py#L7449-L7454).
  Verify guarantees per supported version before advertising them.
- [#1593](https://github.com/gbaudrit/agentstration/issues/1593) coordinates a
  clean reseed of disposable development and test state. Update schemas,
  extensions, Bootstrap profiles, Packs, fixtures and consumers together.
  No data migration, legacy readers, compatibility aliases, old UID mapping or
  resumption across the format break. Startup never wipes state automatically.
  External resource cleanup requires a separate authorized operation.
- [#1594](https://github.com/gbaudrit/agentstration/issues/1594) verifies
  concurrency, response loss after allocation, restart, missing targets,
  authorization and late effects at real boundaries. Preserve functional
  coverage and history created under the new model. Keep the default suite
  deterministic and offline, with live providers opt-in.
