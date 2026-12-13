# Knowledge and memory implementation plan

**Planned · [Milestone 22](https://github.com/gbaudrit/agentstration/milestone/22) · [Analysis #1570](https://github.com/gbaudrit/agentstration/issues/1570)**

[ADR-0309](../decisions/0309-asc-store-governs-automatic-store-instance-provisioning.md)
settles StoreInstance provisioning and the clean development reseed.
[Proposed ADR-0310](../decisions/0310-initiators-isolate-knowledge-and-store-instances.md)
records the selected isolation rules. The
[admission review](knowledge-memory-initiators.md) maps current evidence,
the complete matrix and outstanding technical decisions to the milestone. The
[current architecture](../architecture/implementation/current-state.md) remains
the reference for implemented capabilities.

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
| [DataSpace creation](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.DataSpaces/DataSpaceService.cs#L34-L141) already binds one concrete space to Storage. | Evolve this family into Store. Keep the instance UID, adopted StoreVersion, Storage revision, optional model adoption and immutable content receipts distinct. Preserve structured mapping, EntitySets, relations, guarded mutations, direct Tool ingestion and historical queries where supported. |
| [KnowledgeSource](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Knowledge.Contracts/KnowledgeSourceContracts.cs#L69-L107) combines production and consumption. Its [projection record](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Knowledge.Contracts/KnowledgeSourceContracts.cs#L309-L344) describes a run. | Extract reusable Projection definitions and keep execution, transforms, retries and provenance in the existing orchestration. Knowledge describes consumer needs. KnowledgeInstance owns explicit unit bindings and selected exposures. |
| [Acquisition selection](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Flows/KnowledgeProjectionAdapters.cs#L186-L245) already supports retained results and joining ongoing work. | Validate exact scope, source, parameters, freshness and available evidence after joining. Use independent leases for each reader. Direct results stay bound to the original request and expiry. |
| [Tool proposals](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Knowledge/KnowledgeSourceToolExposureService.cs#L38-L141) and [deferred replay checks](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Runtime/DeferredToolReplayVerifier.cs) already govern execution. | Publish only selected business operations. An individual Context Provider uses one concrete operation, bounds and mapping. Preserve approvals, exact publication pins and current authority through AWP suspension and resumption. Keep MAF types in its adapter. |

## Design and installation

Publish portable needs separately from local choices. A KnowledgeUnit has a
stable key within its Knowledge and no independent publication or lifecycle.
An Agent can request a private Store directly. A Pack carries definitions and
requirements. Physical locations, retained content and execution grants stay
local.

```mermaid
flowchart TD
    S[Store] --> SV[Immutable StoreVersion]
    K[Knowledge with internal units] --> KV[Immutable KnowledgeVersion]
    A[Agent revision] --> R[Shared Knowledge requirement]
    A --> P[Private Store requirement]
    KV --> KI[Local KnowledgeInstance]
    R --> KI
    KI --> U{Explicit unit binding}
    U --> D[Direct DataSource]
    U --> E[Authorized existing StoreInstance]
    U --> B[Local provisioning policy]
    P --> B
    P --> E
    SV --> B
    T[Configured Storage at exact revision] --> B
    B --> C[Core reserves scoped identity]
    C --> L[Provider implements asc.store/1]
    L --> I[Isolated StoreInstance]
```

Selecting a managed instance requires compatibility and authorization, including
private ownership for an Agent. No external resource is adopted by name.
An acquired version can feed several independent Projection runs. Each run
can return a bounded direct result or publish to a ready StoreInstance. A new
publication must preserve the evidence needed to read a retained earlier one.

## Runtime and recovery

The same lifecycle service resolves every provisioned space. In each case,
isolate the installation and owning scope, retain the exact Storage and record
approved version evidence separately from the stable identity.

| Use | Base identity within the authorized scope, before initiator isolation |
|---|---|
| Shared durable | Stable shared owner and approved local binding |
| Shared contextual | Same shared coordinates plus one selected logical context |
| Private durable | Stable private owner and requirement, including the Agent UID for its memory |
| Private contextual | Same private coordinates plus one selected logical context |

For each KnowledgeInstance and StoreInstance, `InitiatorIsolationMode`
selects `None`, `PerInitiatorIdentity` or `PerInitiatorRun`. Respectively,
omit the discriminator, add the stable initiator or add the logical occurrence.
Retention remains independent. An isolated KnowledgeInstance may explicitly
borrow common documentation while requiring a separate personal Store.
Validate each binding against its declared target policy. The
[matrix](knowledge-memory-initiators.md#complete-instantiation-matrix)
expands all contextual choices.

Core verifies and records both origin facts at admission. Authorized children,
retries and resumes preserve them. Recheck effective rights and any delegation
limits before use. Reject missing or ambiguous evidence without changing
isolation, scope or target. Keep physical location and origin selection out of
Agent arguments and provider control.

```mermaid
sequenceDiagram
    participant A as Authorized consumer
    participant C as Core
    participant R as StoreInstance records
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

## Delivery order and verification

| Increment | Exit evidence |
|---|---|
| #1571–#1572 and #1580 | Compose profiles and reject invalid routes. Run a direct native operation with no ASC. Publish portable Knowledge independently. |
| #1573–#1576 | Preserve structured behavior. Check typed keys before provisioning. Verify durable uniqueness, lost replies, ownership, retention after completion and blocked cleanup. |
| #1577–#1579 | Reuse an eligible acquisition twice, retain direct access and prevent a stale refresh from overwriting an authorized write or recreating a retired target. |
| #1581–#1585 | Verify independent Knowledge and unit policies, borrowed common Stores and recovery. Publish governed business Tools and reject lifecycle operations even through a relay or context mapping. |
| #1586–#1589 | Verify independent initiators and occurrences across Work, Trigger, Flow, Runtime and AWP. Resume shared work on a new Worker with private notes separate. Recheck revoked authority. |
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
2. Resolve local bindings, provision eligible instances and publish the selected
   operations. Repeat without creating duplicates or repeating acquisitions.
3. Create and retain a publication, adopt a subsequent version and restart.
   Read the earlier publication, resume admitted work and verify revocation.
   Repeat installation in another scope and check isolation.

No upgrade of old data or wire formats is required. Do not retain aliases or
dual readers for old resources. Do not wipe existing state at startup.

### Remaining decisions

Review the [technical choices for admission](knowledge-memory-initiators.md#technical-choices-for-maintainer-review)
before changing Runtime. Agree on the shape of the evidence before #1575 and
#1581. Wire execution paths through #1588 and #1589. Keep unverified paths
disabled for these bindings. Other decisions concern single-use Store
authoring, version persistence and model adoption (#1573–#1574), multi-producer
write conflicts (#1579), direct Projection exposure (#1581) and the injection
phase and failure policy for individual providers (#1589).

The needs behind #194–#199 are covered by explicit private Stores, governed
operations, context injection, distribution and lifecycle administration.
Keep those issues open pending maintainer review. #1156 remains on hold.
