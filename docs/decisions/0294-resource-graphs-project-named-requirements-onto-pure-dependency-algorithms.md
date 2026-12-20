# ADR-0294: Resource graphs project named requirements onto pure dependency algorithms

## Status

Proposed

## Context

[#1473](https://github.com/gbaudrit/agentstration/issues/1473) requires named,
described resource requirements and explicit bindings before physical creation.
Its native child [#1474](https://github.com/gbaudrit/agentstration/issues/1474)
separates reusable graph algorithms so task planning need not import resource or
Bootstrap semantics. This library increment is based directly on `main` at
`b8df22b5`. SystemGraph and structured-ingestion branches are not prerequisites.
Their earlier consumer adaptations are retained separately on
`codex/resource-graph-integration-base` and in Bootstrap PR #1477.

Resource Planning already has DFS ordering over proposals. Reconciliation has
selected-consumer ordering over impact paths. Their models, missing-target rules,
comparers and cycle behavior are not generic resource contracts.

## Decision

Use three projects with one-way dependencies:

```text
Resource families -> ResourceGraph.Contracts -> Resources
ResourceGraph -> ResourceGraph.Contracts + DependencyGraph
Future consumer adapters -> ResourceGraph + owning family contributions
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

SystemGraph can reuse family descriptions for current declared references through
a future adapter. Existing persisted consumers retain their own resolution,
endpoint authorization and immutable publication evidence. Historical pins must
never be reconstructed from current authoring descriptions. Any persisted adapter
must select reference fields without serializing opaque provider options, Agent
settings or instructions merely to discover dependencies. No existing SystemGraph
contributor or production composition is changed in this increment.

The initial explicit family descriptions cover Agent, ModelProfile,
ModelProvider, Schema, Storage, ConnectedService, DataSource and KnowledgeSource.
This is not a completeness assertion for every native family or opaque setting.
Additional family coverage belongs with the owning family contribution.

Bootstrap remains a future consumer. Its adapter, discovery-instruction
contribution, production registration, diagnostics and Nantes acceptance tests
are retained in PR #1477 on its separate integration base. This increment
does not change Bootstrap documents, preparation, preview or application.

A future Bootstrap adapter must substitute profile bindings, index declarations
and retain symbolic producer/output identities before calculation. The native
family services must retain external checks, discovery, authorization,
idempotency and stale-preview protection. An incomplete graph must not be
presented as a complete executable composition. These are integration constraints,
not delivered Bootstrap behavior in this increment.

## Consequences

- Resources and future tasks share algorithms, not definitions or execution state.
- Adding a family extends its descriptor and composition, not graph algorithms.
- The authoring graph is mutable and caller-confined; build it before validation
  and do not mutate it concurrently with an asynchronous calculation.
- Functional links can be excluded from application ordering. Only the projected
  prerequisite constraints must be acyclic.
- Dependency layers describe structural independence, not runtime readiness or
  authority to run in parallel. Consumers retain execution policy.
- Exact scope ownership is known when entering the graph. Existing staged
  Bootstrap handling of not-yet-created topology targets stays with its future
  adapter; no placeholder physical scope IDs are introduced.
- No renderer, graph store, scheduler, publication/adoption policy or new Console
  journey is introduced. Broader family/lifecycle coverage remains explicit work.

## Validation

Deterministic tests cover shuffled graphs, task-owned keys, long chains, cyclic
components, blocked consumers, traversal, missing endpoints and subgraphs; named
resource requirements, native binding conflicts, scopes, physical pins and
deferred outputs. Nantes manifest and Bootstrap preview/digest/execution tests
are retained with the deferred integration branch. Architecture checks keep the pure
algorithm assembly independent of every product-domain assembly.
