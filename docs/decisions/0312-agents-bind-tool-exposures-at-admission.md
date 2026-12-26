# ADR-0312 — Agents bind Tool exposures at admission

## Status

Accepted

The maintainer approved the design for
[#1570](https://github.com/gbaudrit/agentstration/issues/1570) on 2026-12-14.
For the new Knowledge and Store bindings, this supersedes the requirement to
materialize source-specific ToolDefinitions and ToolSets in
[ADR-0150](0150-toolsets-compose-governed-tools.md),
[ADR-0155](0155-knowledge-tools-use-the-governed-internal-mcp-path.md) and
[ADR-0183](0183-knowledge-source-definitions-use-hierarchical-ownership.md).
Independent Tools, published relays and ToolSet assignments keep their existing
publication and authorization rules.

## Context

Two units of a support Knowledge can offer the same `recall` operation on
different Stores. The catalog resolves a pinned Tool once per UID. The Worker
indexes Tools by ID. Two display names alone cannot tell Core which Store to use.
Publishing a new relay for each contextual Store would turn every new launch
into a change to the managed Tool catalog.

## Decision

### Separate the functional unit from its local supply

Publish a reusable `Knowledge` as an independently stored, immutable
`KnowledgeVersion`. Its named units have stable keys within the definition.
Each describes one functional need and the operations a consumer can request.
The `KnowledgeInstance` adopts an exact publication by identity and digest.
Publishing another version never changes an existing instance. Explicit
adoption must revalidate its local bindings and the selected operations.

Each unit binding selects one authorized DataSource, an existing managed
Store or a provisioning request using a published Store profile. Many
Agents may share a unit. Grant each Agent access through its own binding.
A Projection can supply a Store or return a direct result to its caller.
Direct binding of a unit to a Projection is deferred.

### Publish the allowed operations

Under [ADR-0311](0311-store-profiles-select-storage-and-store-type.md), the
StoreType maps each operation to a Tool contributed by its managing extension.
The Store adopts a StoreProfileVersion. A KnowledgeUnit can instead bind a
DataSource directly, using that family's governed operation.

Keep the reviewed operation contract on the existing publications and
bindings. The Agent's Knowledge requirement selects an explicit subset of
operations per unit. The local Agent–Knowledge binding supplies the approved
Knowledge target. Preview the resulting names, schemas, restrictions and
approval requirements without provisioning, reading content or granting access.
Adding a provider operation never expands a published selection.

A [private Store](https://github.com/gbaudrit/agentstration/issues/1587) can
belong directly to an Agent or serve its use of a particular Knowledge.
Keep that requirement on the Agent side of the relationship.
Two Agents can use the same shared unit and keep distinct private notes.
Both paths use the same Tool execution boundary.

### Resolve one exposure per selected operation and binding

At admission of a logical Agent invocation, Core validates the published
selection, local bindings, scope, initiator isolation and current authority
under [ADR-0320](0320-initiators-isolate-knowledge-and-store-instances.md).
An absent optional binding contributes no Tool. Reject a missing required
binding or an ambiguous, incompatible or unauthorized selection.

Resolve each exact source once. Expand its uses into the participant's Tool
list. Qualify public names by requirement and unit. Check the complete list
against independent Tools, ToolSet members, execution-specific Tools and
model limits. Reject collisions before allocation. Resolve ready targets or
provision eligible Stores through [ADR-0317](0317-asc-store-governs-automatic-store-instance-provisioning.md).

| Model-visible call | Exposure | Unit binding | Protected source call |
|---|---|---|---|
| `support_incidents_recall(query)` | E1 | U1 | `recall(storeUid=A, query)` |
| `support_procedures_recall(query)` | E2 | U2 | `recall(storeUid=B, query)` |

E1 and E2 illustrate distinct identifiers within the admitted invocation.
Before dispatch, protect the mapping in durable Core execution material and
cover it with the material's integrity checks. Record the scope, Workspace,
Run, participant, invocation, Agent revision, binding identities, alias and
operation. Retain the exact source Tool and provider revisions, contract,
mapping and schema digests, execution policy and authorized targets. For a
Store include its logical UID, adopted profile, Storage revision and StoreType
evidence. Distinct calls to E1 have distinct logical Tool call IDs. Attempts
of one logical call retain its ID.

### Bind protected inputs once at dispatch

In this example, the source input schema declares `storeUid`. The StoreType
operation mapping declares the protected path `/storeUid`, role `target`,
expected kind `Store` and value `uid`. The role selects the resource within
the admitted binding. The kind validates it. The same mapping works for U1
and U2. If an operation requires multiple resources of one kind, each role
needs its own authorized selection. Resource families resolve their
dependencies. The generic Tool pipeline never interprets a Knowledge
hierarchy. The Hindsight extension alone maps a Store to a bank.

Reuse [relay argument rules](0202-tool-definitions-publish-independent-governed-relay-versions.md)
to remove protected inputs from the public schema, reject overrides and
duplicate or overlapping paths, inject verified values and validate the full
request. Use the Store UID even when several Stores share one Storage UID.
Create no intermediate Knowledge relay, per-target ToolDefinition or ToolSet,
or persistent `ContextualizedTool` resource.

For AWP, Core verifies current Worker ownership, participant and exposure.
Use canonical Tool and provider identities for authorization, approval, hooks,
audit and [governed invocation](0055-agentstration-owns-tool-execution-boundary.md).
Check current rights, target readiness and contribution identity before the
effect. The extension must verify the protected AEP grant for this operation
and target, including native MCP calls. Reject unbound Store calls. Only Core
can invoke lifecycle operations, even through aliases or relays. Keep protected
inputs, locators, credentials and leases out of public results, prompts and
ordinary logs.
The HTTP MCP endpoint remains Principal-scoped. Caller metadata cannot claim
an Agent's exposure. No per-Agent MCP server is needed.

### Preserve the target across suspension

Bind checkpoint, approval and result to the original exposure and logical
call. A new Worker restores that mapping. A later change of U1 to Store C
cannot redirect a suspended call from A. Revalidate authority before dispatch
and before returning retained data. Renew short-lived grants only for the
original target. Missing evidence or revocation blocks use. Preserve existing
deferred eligibility and [replay guarantees](0304-deferred-tool-replay-requires-an-explicit-guarantee.md).
Provisioning idempotence cannot justify replay of an uncertain business write.

## Consequences

- [#1583](https://github.com/gbaudrit/agentstration/issues/1583),
  [#1584](https://github.com/gbaudrit/agentstration/issues/1584) and
  [#1586](https://github.com/gbaudrit/agentstration/issues/1586) separate
  operation mappings, unit offers and Agent selections. The AWP encoding and
  Context Provider refresh behavior remain open.
- An offline probe confirmed source deduplication and relay reconstruction
  with two preselected values. It used a simulated resource store. It did
  not exercise dynamic admission, AEP enforcement or Worker recovery.
  [#1594](https://github.com/gbaudrit/agentstration/issues/1594) must test
  both aliases, independent Tool collisions, target substitution, cross-Workspace
  denial, revocation and restart on another Worker. The current deferred path
  requires a published ToolDefinition and assumes one match per source
  revision. Reject unsupported modes until the exact exposure can be recovered.
