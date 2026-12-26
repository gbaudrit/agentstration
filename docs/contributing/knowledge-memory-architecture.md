# Knowledge and memory implementation plan

**Planned · [Milestone 22](https://github.com/gbaudrit/agentstration/milestone/22) · [Analysis #1570](https://github.com/gbaudrit/agentstration/issues/1570)**

## Decision map

The maintainer validated this target design on 2026-12-14. The
[current architecture](../architecture/implementation/current-state.md)
describes the running product. The decisions below guide implementation.

| Question | Decision |
|---|---|
| Who owns a space? | [ADR-0317](../decisions/0317-asc-store-governs-automatic-store-instance-provisioning.md) assigns logical identity, retention and recovery to Core. The provider materializes the allocation. Development and test state can be reseeded. |
| Which execution can reuse it? | [ADR-0320](../decisions/0320-initiators-isolate-knowledge-and-store-instances.md) puts visibility, lifetime, context selection and initiator isolation on each requesting binding. The [admission review](knowledge-memory-initiators.md) distinguishes verified paths from gaps. |
| Who selects the backend? | [ADR-0311](../decisions/0311-store-profiles-select-storage-and-store-type.md) moves Store operations to the independently versioned StoreType. A locally configured StoreProfileDefinition selects a Storage and a compatible StoreType before publication. |
| Which Tools may the Agent call? | [ADR-0312](../decisions/0312-agents-bind-tool-exposures-at-admission.md) records the approved offer and selection per unit. Core resolves a participant's effective Tools and protects their exact targets at admission. |
| What must happen before the first model call? | [ADR-0313](../decisions/0313-store-producers-govern-context-freshness.md) requires all selected contributions. Producer policy governs freshness. Approval suspends preparation before the protected effect. |
| What survives a change of Worker? | [ADR-0314](../decisions/0314-core-preserves-instance-identity-and-delegation.md) requires versioned AWP delivery of both verified origin values. Core preserves identity and enforces current delegation limits. |

In ADR-0317 the words `Store`, `StoreVersion` and `StoreInstance` referred
respectively to today's target `StoreProfileDefinition`,
`StoreProfileVersion` and `Store`. These are three roles. No fourth resource
called StoreProfile or StoreZone is needed. This change leaves the accepted
lifecycle guarantees intact. The naming review in
[#1601](https://github.com/gbaudrit/agentstration/issues/1601) has separate scope.

## Starting point

The integration baseline is [PR #1555](https://github.com/gbaudrit/agentstration/pull/1555)
at [53354eca](https://github.com/gbaudrit/agentstration/tree/53354eca815b6dfd04cc4877c379fabd7b03c2c5).
Its base is `25f7e158`. Branch from `integration/knowledge-memory-architecture`
for each increment. While #1555 is open, compare its head with the last
integrated revision before syncing. Review renamed tests, data rows, witness
tests and production changes together. After merge, compare the actual tree
on main with the final PR tree before updating the integration base. A squash
can change commit ancestry without changing the delivered files.

| Evidence at the baseline | Responsibility in the target |
|---|---|
| [Storage descriptors](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Storage.Contracts/StorageContracts.cs#L38-L54) allow a nullable mapping. [AEP validation](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/aep/src/Agentstration.Aep.Abstractions/AepStorage.cs#L119-L149) requires one of two profiles. | #1571 and #1572 coordinate the SDK, validators, protected exchange and callers. Keep a direct native-only test independently of Hindsight. Validate a Store-only provider and a provider with multiple profiles. |
| [DataSpace creation](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.DataSpaces/DataSpaceService.cs#L34-L141) already binds one concrete space to Storage. | Evolve this family into Store. Keep the Store UID, adopted StoreProfileVersion, Storage revision, optional model adoption and immutable content receipts distinct. Preserve structured mapping, EntitySets, relations, guarded mutations, direct Tool ingestion and historical queries where supported. |
| [KnowledgeSource](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Knowledge.Contracts/KnowledgeSourceContracts.cs#L69-L107) combines production and consumption. Its [projection record](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Knowledge.Contracts/KnowledgeSourceContracts.cs#L309-L344) describes a run. | Extract reusable Projection definitions and keep execution, transforms, retries and provenance in the existing orchestration. Knowledge describes consumer needs. KnowledgeInstance owns explicit unit bindings. The Agent selects from each approved offer. |
| [Acquisition selection](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Flows/KnowledgeProjectionAdapters.cs#L186-L245) already supports retained results and joining ongoing work. | Validate exact scope, source, parameters, freshness and available evidence after joining. Use independent leases for each reader. Direct results stay bound to the original request and expiry. |
| [Tool proposals](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Knowledge/KnowledgeSourceToolExposureService.cs#L38-L141) and [deferred replay checks](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Runtime/DeferredToolReplayVerifier.cs) already govern execution. | Review operation contracts and resolve each selected exposure at admission. A Context Provider uses one bounded operation and mapping. Preserve approvals, exact publication pins and current authority through AWP suspension and resumption. Keep MAF types in its adapter. |

## Design and installation

### Choose the technology once per profile publication

A [ModelProfile](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Models/ModelResources.cs#L137-L149)
selects a provider, model and options. A StoreProfileDefinition likewise
selects a configured Storage, a compatible StoreType and validated provider
options. StoreType describes the space the extension can supply. StorageType
describes the backend that can host it. A backend can host several StoreTypes.
A single type can serve many published profiles and many isolated Stores.

```mermaid
flowchart LR
    AEP[Managing extension] --> ST[StorageType]
    AEP --> T[StoreType]
    S[Configured Storage] --> ST
    T -->|compatible versions| ST
    T -->|profiles and native operations| M[Per-operation Tool mappings]
    D[StoreProfileDefinition] -->|selects| S
    D -->|selects| T
    D -->|publish locally| V[Immutable StoreProfileVersion]
    V -->|adopt| X[Store A]
    V -->|adopt| Y[Store B]
```

For example, a local `perpetual-memory` profile selects `hindsight-production`
and `hindsight.bank`. Its publication requires lifecycle support and two
native operations, `retain` and `recall`. Only the extension maps each
Store UID to a particular bank. Neither the KnowledgeUnit nor the Agent
chooses a backend or supplies bank names. Direct authorized use of a
Storage is still possible without provisioning any Store.

Keep the following evidence independent.

| Change | Record | Effect |
|---|---|---|
| Provider configuration or expected model changes | Publish a new immutable StoreProfileVersion with UID, version, digest, exact Storage, type, mappings and schema evidence. | Explicit adoption checks compatibility. A change of physical destination cannot silently move an existing Store. |
| Knowledge composition changes | Publish a distinct immutable KnowledgeVersion with stable internal unit keys. | Existing KnowledgeInstances retain their publication. Revalidate bindings and operation selections before adoption. |
| Model or ingestion mapping changes | Keep the exact adopted SchemaVersion, model revision and EntitySet UIDs on the Store. Bind DataMaterializationVersion on each producer–destination relationship. | Preserve selection, relations and guarded writes. Store profiles may omit a model. |
| Content changes | Keep immutable receipts and input evidence where supported. | Historical reads resolve the retained model and publication independently of the current definition. |

### Resolve only direct dependencies

An installation resolves portable requirements through the existing family
services. A Pack can supply a profile definition with a named Storage
requirement. Satisfy it locally **before publication**. If the Pack instead
requires an existing publication, validate it without rewriting it. A different
installation can produce another local publication from the same portable
input. An unchanged reapplication reuses the recorded choices. Attaching
another Storage requires an explicit new publication.

```mermaid
flowchart TD
    K[Knowledge with integral units] --> KV[Immutable KnowledgeVersion]
    KV --> KI[KnowledgeInstance]
    A[Agent revision] --> R[Knowledge requirement and operation selection]
    R --> KI
    KI --> U{Unit binding}
    U --> DS[Direct DataSource]
    U --> E[Existing authorized Store]
    U --> P[Provisioning request]
    A --> B[Private Store binding]
    B --> E
    B --> P
    V[Exact StoreProfileVersion] --> P
    P --> C[Core reserves a stable scoped UID]
    C --> L[Provider performs store.ensure]
    L --> I[Ready Store]
```

| Binding | Constraint and selection |
|---|---|
| Agent → Knowledge | The stable requirement and allowed operations are portable. Select an authorized local Knowledge and its instantiation policy. Preview the actual operations per unit. |
| KnowledgeInstance → unit target | Select one direct DataSource, an authorized managed Store, or provisioning from an exact StoreProfileVersion. A missing required binding blocks use. An absent optional binding exposes nothing. |
| Agent → private Store | Request a Store directly or alongside a particular Agent–Knowledge relationship. Keep the stable Agent and binding as owners of the private space. Splitting the work across Agents grants neither Agent the other's notes. |
| Store → infrastructure | Read the local publication. The Storage resolves its own connection and protected exports. The Agent never configures the ConnectedService, Secret or Vault. |
| Operation → input | Declare the protected input path, role and kind in the operation mapping. Resolve each named role through its own binding. Two resources of the same kind require distinct roles when used together. |

Use [family-owned descriptions](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.ResourceGraph/ResourceGraph.cs#L49-L123)
to explain dependencies. The baseline offers six
[Pack binding kinds](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Packs.Contracts/PackResources.cs#L67-L96)
and eleven [Bootstrap kinds](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.ResourceManagement.Contracts/BootstrapResourceContracts.cs#L36-L52).
Neither list covers the new local choices. #1590 and #1591 must validate
them against exact family evidence. The broader classification belongs to
[#1602](https://github.com/gbaudrit/agentstration/issues/1602). Keep secrets,
locators, leases, admitted targets and accumulated content out of Packs.

[#1590](https://github.com/gbaudrit/agentstration/issues/1590) covers portable
Projections with a direct result. Structured output is a separate increment.
A portable structured Projection needs a declared output model and an EntitySet
selector. Installation must resolve an authorized local Store, verify the model
and EntitySet, and pin the resulting local references.

### Separate production from consumption

A DataSource can feed a Store directly. A reusable Projection can compose
acquisitions, transformations and Flows into a direct result or a Store
publication. A ProjectionRun retains the inputs, mappings, output evidence
and authority used. Direct unit binding to a Projection is deferred.
Converge on one structured Store owner for collections and EntitySets.
Preserve existing unstructured content paths.

Declare freshness and input mappings per producer and destination. The Store
coordinates refresh and consolidates status. A write by an Agent cannot certify
an unrelated acquisition as fresh. V1 allows one producer per verifiable
write scope. Reject overlap, including replacement and cleanup. If the
provider cannot enforce disjoint writes, allow one producer for the Store.
Independently validate acquisition joins, caches and derived
results against scope, partition, source and current rights. A shared input
cannot widen access to a result containing private data.

## Runtime and recovery

The same lifecycle service resolves every provisioned space. In each case,
include the installation, owning scope and normalized resource namespace in
the reservation key. As in [ADR-0068](../decisions/0068-triggers-submit-work-through-quartz-projection.md),
a namespace distinguishes resource identities within a scope without granting
access. Retain the exact Storage and record approved version evidence separately
from the stable identity. Editing a Storage label changes its ETag and preserves
the technical generation. A different binding requires explicit reconciliation.
Each use still checks current permissions.

| Use | Base identity within the authorized scope, before initiator isolation |
|---|---|
| Shared durable | Stable shared owner and approved local binding |
| Shared contextual | Same shared coordinates plus one selected logical context |
| Private durable | Stable Agent UID and private Store requirement |
| Private contextual | Same Agent and binding plus one selected logical context |

The two shared rows apply to KnowledgeInstances and Stores. The private
rows apply only to Stores. A KnowledgeInstance can have a single authorized
consumer. Reject private Knowledge requests. Management persists one
immutable `InstallationUid` across restart and same-installation restore.
Independent clones need distinct namespaces and local provider bindings.

For each KnowledgeInstance and Store, `InitiatorIsolationMode`
selects `None`, `PerInitiatorIdentity` or `PerInitiatorRun`. Respectively,
omit the discriminator, add the stable initiator or add the logical occurrence.
Retention remains independent. An isolated KnowledgeInstance may explicitly
borrow common documentation while requiring a separate personal Store.
Validate each binding against its declared target policy. The
[matrix](knowledge-memory-initiators.md#complete-instantiation-matrix)
expands all contextual choices.

With `RetireOnExpiry`, the Store's `RetainUntil` is the cutoff for new
admissions, including borrowers. A KnowledgeInstance reference expires no
later than that cutoff. An already admitted execution keeps its own lease
while active or suspended. It can finish bounded operations on the same
target after Core rechecks its lease and current permissions. Once these
leases end, normal retirement checks still apply.

When a borrowed Store adopts a compatible profile, explicitly adopt the
updated evidence on its KnowledgeInstance before the next use. The Store and
KnowledgeInstance retain their UIDs. If a binding replaces a unit, record the
references to release with the new binding generation. Keep the old Store
protected until all replacements are ready. Retry pending releases after
interruption without withdrawing references established by a later adoption.

An inherited Knowledge Tool offer pins the publisher's exact Tool and provider.
Core checks the consuming scope's rights on both at use time. A same-named
Workspace Tool cannot substitute for an approved Instance Tool after revocation.

Core verifies and records both origin facts at admission. The new AWP version
transmits the pair to compatible Workers from V1. Authorized children, retries
and resumes preserve it. Check the original delegation ceiling and current
rights before use or result delivery. A revoked or expired PAT blocks further
protected access under that delegation. Preserve completed effects.
Reject missing or ambiguous evidence without changing
isolation, scope or target. Keep physical location and origin selection out of
Agent arguments and provider control.

```mermaid
sequenceDiagram
    participant A as Authorized consumer
    participant C as Core
    participant R as Store records
    participant P as Storage provider
    A->>C: Resolve approved binding
    C->>R: Verify origin, scope, policy and target authority
    C->>R: Resolve a compatible instance or reserve its key
    alt New or pending allocation
        C->>P: store.ensure with lifecycle authority
        P-->>C: Same compatible allocation on retry
        C->>R: Record ready only for the current intent
    else Previously ready target lost
        C->>R: Record unavailable
        C-->>A: Explicit recovery required
    end
    opt Ready and still authorized
        C->>P: Selected operation with usage authority
        P-->>C: Bounded result
        C-->>A: Governed Tool or Context Provider result
    end
```

A crash after the provider commits leaves a pending reservation. Retry using the
same identity. If the provider cannot establish which allocation it owns, keep
the outcome uncertain. After retirement starts, stop new admissions and protect
valid active or suspended uses. A provider offering deletion must account for
requests already in flight, including business writes. In Hindsight, a repeated
bank PUT can update configuration and a late retain can create a bank.
Test both effects before claiming support for a policy that depends on them.

Both local content Store types require `store.ensure`. Discovery and profile
validation apply the Storage envelope to the operations available locally.
The local provider records the allocation in both the directory marker and
the inventory. A partial restore with conflicting ownership blocks use and
deletion. An inventory without its marker requires recovery unless a matching
retirement fence already exists. A completely absent partition can be fenced
without deleting data. Replaying a ready binding persists a failed inspection
under the same concurrency check as an explicit provisioning request.

### One source, two authorized calls

Suppose Incidents and Procedures both offer `recall` in the Support
Knowledge. An Agent selects both operations. The
[catalog](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Tools.Mcp/McpToolCatalog.cs#L270-L280)
resolves that Tool once by UID. Keep that behavior, then expand the uses
for the admitted participant. The [Worker](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Worker.MicrosoftAgentFramework/AwpModelAndToolAdapters.cs#L213-L243)
uses an ID to invoke it. Names alone cannot route the request.

| Public call | Durable Core evidence for this invocation | Technical call |
|---|---|---|
| `support_incidents_recall(query)` | E1 → binding U1 → Store A | `recall(storeUid=A, query)` |
| `support_procedures_recall(query)` | E2 → binding U2 → Store B | `recall(storeUid=B, query)` |

1. Review the unit offer. Check the Agent's subset, names, tool count and
   schemas alongside ordinary Tools, ToolSets and execution-specific Tools
   before provisioning. Provision a Store only for a valid unresolved request.
2. Keep an exposure ID distinct from the source Tool UID, public name and
   per-call ID. Bind it to the Run, logical invocation, participant, approved
   operation, exact source and target evidence in protected Core material.
   Do not generate catalog resources for each combination.
3. Reuse [relay argument validation](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Tools/ToolRelayArguments.cs#L13-L113).
   The Tool schema still declares `storeUid`. Only Core supplies the reserved
   path `/storeUid` from the admitted role `target`. Reject caller overrides.
   In the [existing adapter](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Storage/StructuredDataSpaceStorage.cs#L118-L125)
   the Storage UID can be common to both spaces. It cannot identify Store A.
4. Restore the source identities for hooks, policy, approvals and dispatch.
   The extension must verify a separate usage grant for the exact operation
   and Store. Deny lifecycle calls through every Agent route. Filter the view
   in Core without spinning up an MCP server per Agent.
5. The [deferred path](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Runtime/RuntimeExecutionMaterialResolver.DeferredTools.cs#L9-L56)
   currently requires a published ToolDefinition and one match per source
   revision. Before enabling a deferred route, bind the protected exposure
   proof to the checkpoint, approval and result. Resume E1 against A even if
   U1 now selects C for new Runs. Revocation blocks use and result delivery.
   Never replay an uncertain write without an explicit guarantee.

A component probe at the baseline found one catalog source for two identical
pins. With two preselected synthetic targets, the same relay code projected
identical public schemas and reconstructed the two distinct calls. It rejected
overrides, case variants, duplicate keys and missing values. This covers JSON
binding only. #1594 still needs real admission, AEP and Worker recovery tests.

### Context before the first model call

An unbound optional Knowledge need contributes no provider. Every selected
provider is mandatory. Prepare each contribution once per logical Agent
invocation using the source acquisition or producer refresh policy. Reuse
the authorized results across Tool loops and recovery. A new invocation
evaluates freshness again.

If a second contribution needs approval, protect the first result and
suspend before the second effect. Resume the unfinished work only after a
valid approval and fresh authorization checks. No prior model turn exists
at this point. A refusal, expiry or missing contribution prevents the first
model call. Test this boundary in #1589 and #1594 with a Worker change.

## Delivery order and verification

| Increment | Exit evidence |
|---|---|
| #1571–#1572 and #1580 | Version the two type contributions independently. Compose operation mappings and reject invalid routes. Run a direct native operation with no ASC. Publish portable Knowledge independently. |
| #1573–#1576 | Preserve structured behavior. Check typed keys before provisioning. Verify durable uniqueness, lost replies, ownership, retention after completion and blocked cleanup. |
| #1577–#1579 | Reuse an eligible acquisition twice, retain direct access and prevent a stale refresh from overwriting an authorized write or recreating a retired target. |
| #1581–#1585 | Verify independent Knowledge and unit policies, borrowed common Stores and recovery. Review per-unit offers and reject lifecycle operations even through a relay or context mapping. |
| #1586–#1589 | Verify independent initiators and occurrences across Work, Trigger, Flow, Runtime and AWP. Select per-unit operations and resume both calls on a new Worker with private notes separate. Recheck revoked authority. |
| #1590–#1592 | Install the same Pack in two isolated environments. Reapply Bootstrap. Qualify the autonomous Hindsight extension with offline endpoints and complete context execution with #1589. |
| #1593–#1595 | Consolidate fresh-install checks, reference scenarios and the final documentation comparison. Update fixtures, tests and decision records with each earlier increment. |

Use the [test-level guidance](testing.md#choosing-a-test-level) and
[existing Knowledge coverage](knowledge-test-migration.md). Check policy and
forbidden effects in memory. Keep real persistence, restart, AEP, MCP and AWP
boundaries in Integration. A double returning a constant ID cannot establish
durable provider behavior. Record the original test or data row, guarantee,
replacement, retained integration witness and successful execution before
retiring coverage. Keep the default path offline.

### Clean reseed

1. Rebuild initial schemas, provider descriptors, Bootstrap profiles, Packs,
   fixtures and clients from the new contracts. Choose empty disposable local
   state and an isolated provider namespace. Remote cleanup is separate and
   requires explicit authorization.
2. Bind Storage, validate its StoreType and publish the local profile. Review
   unit operations and Agent selections. Reapply without duplicating a
   definition, publication, binding, Store or acquisition.
3. Create and retain a publication, adopt a subsequent version and restart.
   Read the earlier publication, resume admitted work and verify revocation.
   Repeat installation in another scope and check isolation.

No upgrade of old data or wire formats is required. Do not retain aliases or
dual readers for old resources. Do not wipe existing state at startup.

### Decision boundaries and remaining reviews

| Topic | Settled for milestone 22 | Review before expanding the scope |
|---|---|---|
| A1–A3 and C1 | Every Store adopts an exact, independently persisted StoreProfileVersion. A single-use wizard can chain definition, publication and provisioning. Direct Storage access remains available. | The wizard cannot promise an atomic transaction with a remote provider. Confirm the editor flow in #1574. |
| A4–A5 | Bind a direct DataSource or Store. Require one producer per verifiable write scope and keep mapping and freshness on that binding. | #1579 must demonstrate disjoint effects before allowing multiple producers. Direct Projection bindings and overlapping writes are outside V1. |
| A6–A7 | The binding owns policy. Preserve the Work anchor and Trigger identity across independent submissions. Knowledge is shared. Agent-only memory uses private Stores. | Review [technical admission details](knowledge-memory-initiators.md#technical-choices-for-maintainer-review) before transverse Runtime work. #1588 must prove both verified origin values reach compatible Workers and revocation survives a restart. |
| A8 | Freeze selected operations and targets. Prepare every selected contribution once per invocation under the source policy. Suspend for approval and block incomplete context. | #1585 and #1589 must demonstrate durable preparation before inference, without replay or partial injection. |

An extension can expose more than one version of a contract. Under the
[compatibility review #1603](https://github.com/gbaudrit/agentstration/issues/1603),
an optional operation in 1.1.0 could satisfy an explicitly flexible 1.x
requirement after validation. A new required operation needs a major version.
Keep exact dependencies exact and preserve the original material for admitted
Runs. Never infer additional Agent rights from a version update. Named custom
contracts are deferred to [#1604](https://github.com/gbaudrit/agentstration/issues/1604).
Native operations remain available independently.

Agree on the representation of origin evidence before #1575 and #1581. Wire
existing execution paths through #1588 and #1589. Keep unverified paths
disabled for these bindings. #1595 owns the comparison of the delivered
system with the DAT, LikeC4 and accepted decisions.

The needs behind #194–#199 are covered by explicit private Stores, governed
operations, context injection, distribution and lifecycle administration.
Keep those issues open pending maintainer review. #1156 remains on hold.
