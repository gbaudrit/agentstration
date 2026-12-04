# ADR-0294: Resource graphs project named requirements onto pure dependency algorithms

## Status

Proposed

## Context

[#1473](https://github.com/gbaudrit/agentstration/issues/1473) requires named,
described resource requirements and explicit bindings before physical creation.
Its native child [#1474](https://github.com/gbaudrit/agentstration/issues/1474)
separates reusable graph algorithms so task planning need not import resource or
Bootstrap semantics. The implementation branch starts from SystemGraph PR #1205
at `cc846685` and includes structured ingestion `42fb7f33` for the Nantes proof.

Resource Planning already has DFS ordering over proposals. Reconciliation has
selected-consumer ordering over impact paths. Their models, missing-target rules,
comparers and cycle behavior are not generic resource contracts.

## Decision

Use three projects with one-way dependencies:

```text
Resource families -> ResourceGraph.Contracts -> Resources
ResourceGraph -> ResourceGraph.Contracts + DependencyGraph
Bootstrap adaptation -> ResourceGraph + owning family contributions
Task dependency consumer -> DependencyGraph
```

`DependencyGraph` has no product-domain dependency. Edges point from dependent to
prerequisite. The caller supplies a comparer defining key equality and canonical
ordering. Kahn dependency layers provide deterministic order and independent
groups; iterative Kosaraju identifies cyclic components without consuming the
call stack. Cyclic members are distinct from downstream blocked nodes. Missing
endpoints and duplicate node identities invalidate a complete order. Duplicate
edges are idempotent. Traversal excludes the root and terminates on cycles;
subgraphs are induced by an explicit selected set.

Keep this implementation internal to the product solution, in one focused
algorithm project, with no external package initially. The algorithms needed are
small, existing code provides review material, and the behavior needs stronger
diagnostics than those business-specific helpers. An external implementation can
be evaluated later; its types must not replace public product contracts.

`ResourceGraph.Contracts` adds no second editable resource language. A family
describes explicitly selected native fields, requirement names/descriptions,
target kinds, cardinality, references, publication evidence and named outputs.
`ResourceGraph` holds native definitions and logical scoped addresses without
fabricating physical UIDs. `Uses(name, target)` binds an existing named requirement
by updating its native authoring reference. Conflicting references, incompatible
targets and mutation of persisted snapshots are rejected. Typed definitions can
be supplied without teaching the structural algorithms their CLR types.

Logical satisfaction, verified persisted evidence, expected output and unchecked
external reference remain different states. A reference with a physical pin must
match that evidence; the graph never substitutes a replacement UID by name.
Scope ancestry is supplied by the existing consumer boundary. External resolution
is an explicit port whose implementation must already enforce visibility/use;
the graph does not read privileged stores or redeem values.

SystemGraph Agents and Models reuse the family descriptions for current declared
references. Their adapters retain current resolution and endpoint authorization.
Immutable Agent/Flow/Tool publication extraction is unchanged: historical pins
must never be reconstructed from current authoring descriptions. The persisted
adapter selects reference fields and does not serialize opaque provider options,
Agent settings or instructions to discover dependencies.

Bootstrap adapts its native documents after profile-binding substitution and
before physical preparation. All supported declarations are indexed before
ordering. Discovery outputs have producer/output identities, with an application
edge to their producer, not invented operation UIDs. Preview, execution
preparation and application consume the same canonical order; original source
digests/provenance and physical fingerprints remain intact.

The initial explicit family descriptions cover Agent, ModelProfile,
ModelProvider and the complete Nantes declaration cohort (Schema, Storage,
ConnectedService, ConnectedServiceOperationDiscovery, DataSource,
KnowledgeSource). This is not a completeness assertion for every native family
or opaque setting. A composition containing unmodeled kinds retains its entire
original sequence and native validation, and reports those kinds through
`BootstrapGraphPlan.UnmodeledKinds`. It must not move known nodes across an opaque
producer. Additional family coverage belongs with the owning family contribution.

Bootstrap graph calculation does not certify external availability. Existing
family preview/preparation/application services continue those checks, extension
readiness, discovery, authorization, idempotency and stale-preview protection.
Graph structural blockers become named preview details; known descriptions are
localized by the existing Bootstrap presentation catalog. Native requirement
description and diagnostic code remain available as structured API metadata.

## Consequences

- Resources and future tasks share algorithms, not definitions or execution state.
- Adding a family extends its descriptor and composition, not graph algorithms.
- The authoring graph is mutable and caller-confined; build it before validation
  and do not mutate it concurrently with an asynchronous calculation.
- Functional links can be excluded from application ordering. Only the projected
  prerequisite constraints must be acyclic.
- Dependency layers describe structural independence, not runtime readiness or
  authority to run in parallel. Bootstrap stays sequential.
- Exact scope ownership is known when entering the graph. Existing staged
  Bootstrap handling of not-yet-created topology targets stays outside this
  initial graph adaptation; no placeholder physical scope IDs are introduced.
- No renderer, graph store, scheduler, publication/adoption policy or new Console
  journey is introduced. Broader family/lifecycle coverage remains explicit work.

## Validation

Deterministic tests cover shuffled graphs, task-owned keys, long chains, cyclic
components, blocked consumers, traversal, missing endpoints and subgraphs; named
resource requirements, native binding conflicts, scopes, physical pins and
deferred outputs; shuffled Nantes manifests and the existing Bootstrap
preview/digest/execution/idempotence boundary. Architecture checks keep the pure
algorithm assembly independent of every product-domain assembly.
