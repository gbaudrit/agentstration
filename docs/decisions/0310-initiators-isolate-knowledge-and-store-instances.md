# ADR-0310 — Initiators isolate Knowledge and Store instances

## Status

Accepted

On 2026-12-14 the maintainer confirmed the functional isolation rules for
[#1570](https://github.com/gbaudrit/agentstration/issues/1570). This decision
complements [ADR-0309](0309-asc-store-governs-automatic-store-instance-provisioning.md).
It uses the operational `Store` of
[ADR-0311](0311-store-profiles-select-storage-and-store-type.md) and governs
the targets exposed under
[ADR-0312](0312-agents-bind-tool-exposures-at-admission.md). The
[admission review and policy matrix](../contributing/knowledge-memory-initiators.md)
separate these decisions from remaining implementation choices. Runtime and
AWP changes require their own technical review.

## Context

A scheduled watch may remember what it learned across launches or preserve a
separate durable history for every occurrence. Two Agents in one investigation
may use the same KnowledgeInstance and still need separate private notes.
An Interaction can contain several independent submissions. A suspended Run can
change Workers. These examples require separate answers to three questions.
Who may share the space? How long does it live? Which launches can find it?

The [durable execution scope](0048-flow-runs-carry-a-durable-execution-scope.md)
identifies an authorized principal. A Trigger runs under a configured execution
scope. A retry or approval may involve another actor. None of these facts alone
identifies the original launch throughout the chain.

## Decision

### Record two facts at admission

Core establishes and verifies a typed pair for every admitted execution.

| Fact | Meaning | Examples |
|---|---|---|
| `InitiatorIdentity` | Stable, scoped identity of the entity that started the chain | User UID for a direct human launch, Trigger UID for a Trigger dispatch, verified technical identity for an autonomous service or system operation |
| `InitiatorRun` | One logical occurrence in the origin's namespace | Initial direct RuntimeRun, initial manual FlowRun, independent Interaction submission or Trigger occurrence |

Two independent launches by one entity share the first value and have different
second values. A retry, authorized child, suspension, resume or reassignment
preserves both. A participant in a Flow can inherit them without a separate
RuntimeRun. An attempt, assignment, Worker, technical turn or model call can
never establish an occurrence.

The effective **Principal** supplies authority. **ResourceScope** identifies
administrative governance. **LogicalContext** selects a functional boundary.
Keep all three separate from origin. Preserve
[Work ownership](0135-work-conversations-and-tasks-are-principal-owned.md)
and the distinction between operational Workspace and administrative scope
in [ADR-0186](0186-triggers-use-operational-workspaces-for-administrative-contexts.md).
Scheduled firings and **Run Now** both use the Trigger UID. Each independent
command gets its own occurrence. Redelivery of an admitted occurrence keeps
its identity. Audit the manual operator separately. Never infer the initiator
from the Trigger creator, owner or configured execution principal.

A service, system job or event source must prove its stable origin, logical
occurrence and authority before autonomous execution. A transport credential
or event payload alone is insufficient. Verify each supported entry path
without adding a Service or System resource family for hypothetical callers.

If Alice asks about Bob, Alice initiates the execution. Bob remains business
data. Introduce no Subject resource, SubjectReference, semantic owner
resolution or user selector in a binding. Existing authentication claims keep
their authentication meaning. Prompts, Tool arguments, model output, Workers,
extensions and caller-supplied metadata cannot set or override either fact.

### Place the policy on the instantiating binding

The approved local binding requesting a KnowledgeInstance or Store determines
the effective policy. A `KnowledgeVersion` or `StoreProfileVersion` may limit
the compatible choices. Validate the binding against the adopted publication,
owner, scope and provider guarantees before any provisioning effect.

| Axis | Choices | Effect |
|---|---|---|
| Visibility | `Private`, `Shared` | Stable private owner or explicit sharing domain. An Agent's private Store needs no Knowledge wrapper. |
| Lifetime | `Durable`, `Contextual` | Only a contextual instance adds one authorized `Interaction`, `Work`, `FlowRun` or `RuntimeRun` reference. |
| `InitiatorIsolationMode` | `None`, `PerInitiatorIdentity`, `PerInitiatorRun` | Add no origin discriminator, the stable entity, or the individual occurrence, respectively. |

Require an explicit isolation choice. Sharing a KnowledgeInstance among
authorized Agents can coexist with isolation by user, Trigger or occurrence.
Private Agent memory uses a separate Store binding, either directly or
alongside the Agent's use of a Knowledge. Associating private memory with
that relationship gives other consumers no access to the private Store.
This decision leaves private Knowledge compositions open.

### Resolve each instance independently

Within each family, reserve one unique identity from the following tuple.

```text
InstanceResolutionKey(
    Installation, OwningScope, FunctionalOwner, Binding,
    LogicalContext?, InitiatorIsolation?)
```

Use typed, scoped, unambiguous coordinates for each component. Distinguish
the stable installation namespace from the system Tenant, host and
administrative scope. Preserve it on restart or restoration of the same
installation. Independent installations sharing a provider need separate
namespaces. Include the owning WorkspaceId in each Workspace lookup. The key
includes the stable requirement or local binding identity. Agents sharing a binding
must agree on its common owner and key. Private requirements include the
stable Agent UID.

Resolve each requested logical context through verified relationships. For
`Work`, use the WorkItem anchoring the public Task after validating its
Workspace, owner and lineage. A new request in that case retains the anchor
and starts a new occurrence. A technical resume preserves both. A standalone
WorkItem admitted independently can anchor its own case. A broken continuation
cannot establish a new anchor. Select an authorized FlowRun or RuntimeRun
explicitly when multiple ancestors are eligible. A missing, ambiguous or
unauthorized selection fails before allocation or use. Never
substitute another context, switch isolation mode, or fall back to a common
space. `None` deliberately omits one key component. It grants no access and
does not exempt execution admission from origin checks.

Record the adopted `KnowledgeVersion`, `StoreProfileVersion`, Agent revision,
configuration and digests separately from the key. Explicit compatible
adoption retains logical and physical identity. Reject incompatible reuse.
A change of isolation or owner requires
an explicit binding decision. Never silently widen a partition or copy data.

An isolated KnowledgeInstance may explicitly borrow a common documentation
Store. Alice and Bob can read that same authorized reference and have distinct
preference Stores. Check each unit's declared sharing boundary, exact target
and allowed operations independently. Reject a common Store for a personal
unit, a private Store belonging to another Agent, and an isolated target from
another partition. Neither a shared parent nor an isolated parent overrides
its units' contracts. Verify the partition of direct DataSources, shared
acquisitions, caches, prepared context, Tool results and derived outputs
before use. Combining common documentation with personal preferences must
never publish personal details to a shared result.

### Preserve origin and revalidate authority

Persist origin before dispatch. Bind the pair and selected targets to immutable
execution material. Verify them on replay and on every authorized child edge,
including relays and Tool-created roots. Recheck the effective principal,
delegation limits, current permissions, exact resources and operation before
use or reuse, including after suspension. Inheritance grants no rights.
If the evidence is absent or conflicting, refuse the operation. Record the
actor of a retry or approval separately. Core verifies the origin and binds
each authorized Tool exposure to its exact target. A Worker needs only the
permitted operation view and references. No new AWP fields are assumed.

Core retains ownership, reference tracking and disposal under ADR-0309.
A durable `PerInitiatorRun` space survives completion until its explicit policy
permits disposal. Context closure alone cannot destroy a borrowed Store or
invalidate a legitimate suspended use. Providers receive the authorized scoped
Store identity. They have no role in choosing the origin.

## Consequences

- The existing Work, Flow and Runtime admissions, governed dispatch and
  checkpoints need a shared meaning for origin. Keep the evidence inside
  those paths and preserve family boundaries. No new identity catalog,
  execution-context service or memory protocol is required.
- [ADR-0022](0022-interaction-durable-conversation-flow-continuation.md)
  remains applicable. A new submission within a conversation can select the
  same Interaction and a different occurrence. A technical resume preserves
  both. [AWP placement](0168-runtime-execution-is-placed-on-independent-awp-workers.md)
  remains independent of instance identity.
- Confirm shared type placement, durable installation metadata, delegation
  continuity and material compatibility before changing Runtime. The linked
  review maps the decisions to issue owners and regression tests.
- Use fresh development and test state. No historical migration, inference
  from legacy metadata or automatic destructive reset.
