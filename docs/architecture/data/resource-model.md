# Resource model

The Control Plane uses a small Agentstration-native declarative envelope: `uid`, `apiVersion`, `kind`, `metadata`, and a kind-specific `definition`. Each resource family owns its validation and lifecycle; the server generates immutable UIDs and persists desired state behind provider-neutral ports. An immutable `ScopeId` associates each persisted resource with the canonical instance, Tenant, or Workspace scope hierarchy without duplicating scope columns in the public envelope.

Agent definitions, revisions, and deployments remain separate durable concepts. An Agent definition directly declares its handler, instructions, model profile, Tools, middleware, behaviors, context providers, and settings. Publication produces an immutable resolved revision with a deterministic definition hash. Deployment records desired, provisioning, operational, and observed revision state separately. Runtime objects are reconstructed from that durable chain and are never persisted.

The [interactive L3 view](../interactive.mdx) owns the structural relationship between resource-family services, storage, Runtime, and reconciliation. This page owns the data invariants rather than a second structural diagram.

`apiVersion` selects the schema and equals `agentstration.io/v1`, including Runtime Run documents. Autonomous AEP uses the same wire identifier in `protocolVersion` through its own constant. Dated identifiers have no compatibility or migration path; see [ADR-0188](../../decisions/0188-canonical-agentstration-api-version.md). Exact logical identity is `(scope, namespace, kind, name)`. References use `name` plus optional `scopeRef` and `namespace`; omitted scope uses the authorized current scope, while an omitted namespace inherits the owner's namespace. Reference resolution never grants cross-scope use by itself. ETags protect concurrent mutations. See the [resource reference](../../reference/resources/overview.md) and [versioning strategy](../../reference/versioning.md).

## Implemented scope matrix

| Resource responsibility | Allowed owner scope | Operational-state scope |
| --- | --- | --- |
| Model Provider, discovered Model, Runtime Profile, Source Registry registration and observations | Instance | Provider observations remain attached to the exact Instance resource. |
| Model Profile, Agent and immutable Agent revision, Flow and immutable Flow version, Tool Provider, Tool, ToolSet and immutable ToolSet version, Data Source and profile revisions, Knowledge Source, Source resources, Schema, Parameter, Vault, Secret, installed Pack, and Extension registration | Instance, Tenant, or Workspace according to the family policy | Invocations and family-specific operational records remain in the consuming Workspace, including a protected operational Workspace for Instance or Tenant administration. |
| Trigger, Agent Deployment, Tool Definition, Tool Category, Tool execution hook, Data Source discovery/acquisition target, Pack Project, and Pack build | Workspace | The same exact Workspace. Administrative Trigger state uses the protected operational Workspace selected by the logical Instance or Tenant context. |
| Work Items, Flow Runs, Runtime Runs, conversations, sessions, assignments, input requests, artifacts, Knowledge Snapshots, acquisitions, projections, and retrieval state | Not reusable definitions | Business Workspace or protected operational Workspace. These records are never inherited by descendants. |

An owner-scoped reusable resource may depend only on an exact same-scope resource or an explicitly authorized ancestor resource. `discover` controls descendant catalogue visibility and `use` controls functional resolution; neither action changes ownership. Publication pins the exact owner scope, UID, namespace, generation or immutable version, and integrity evidence required by that family. The later execution context cannot rebind those dependencies by name.

Definition ownership, administrative context, authorization scope, operational placement, principal ownership, and visibility are therefore independent coordinates. Their implementation-backed interpretation is detailed in the [hierarchical resource-access reconciliation](../implementation/hierarchical-resource-access-reconciliation-2026-10-26.md).

## Information resources

| Resource | Responsibility |
| --- | --- |
| StorageType | Selects the extension connection contract and supported Storage operations. |
| Storage | Binds exact connection configuration and scope to the StorageType. |
| StoreType | Declares supported StorageType revisions, option schemas and mappings for ASC profiles and native operations. |
| StoreProfileDefinition and StoreProfileVersion | Describe a configured Store, publish an immutable selection of Storage and StoreType, and pin the supported operation set. |
| Store | Owns one logical allocation, its adopted profile and model, collection and EntitySet identities, lifecycle state, and producer bindings. |
| Knowledge and KnowledgeVersion | Publish a composition of named information units with stable unit identities and required capabilities. |
| KnowledgeBinding and KnowledgeInstance | Record local Data Source and Store selections, resolve shared information within the requesting isolation policy, and retain exact evidence for each resolved unit. |
| Projection and ProjectionRun | Define independent acquisition and transformation, and record exact input and output provenance for each execution. |

Instance resolution includes the immutable Management installation UID, the owning scope and resource namespace, the functional owner, the stable binding, and any required logical context or initiator partition. Exact publications are retained as adoption evidence. An Agent may use a shared Knowledge instance and separate private Stores. A binding can authorize a common Store across multiple isolated Knowledge instances. See [ADR-0309](../../decisions/0309-asc-store-governs-automatic-store-instance-provisioning.md), [ADR-0310](../../decisions/0310-initiators-isolate-knowledge-and-store-instances.md) and [ADR-0311](../../decisions/0311-store-profiles-select-storage-and-store-type.md).

Autonomous Projection output history is scoped to the Workspace, caller, logical scope and exact destination. The latest successful output in each history remains active. Cleanup of older output preserves referenced publications and the immutable provenance for retired results. The Core also provides governed local listing and text reads, and a PostgreSQL query on the authorized producer publication for a profile with one pinned EntitySet. [ADR-0315](../../decisions/0315-governed-store-reads-and-projection-output-retirement.md)

A Storage display name change advances the ETag and preserves the technical revision. Binding or activation changes advance the generation. Managed local inventories identify their allocation. A missing or inconsistent ownership marker blocks removal of an existing inventory unless a matching retirement record proves an interrupted deletion. See [ADR-0316](../../decisions/0316-namespace-and-storage-revision-in-store-resolution.md).

For structured Data Source acquisitions, sealing a publication creates an immutable provider receipt. Core advances the producer only after successful acquisition and manifest registration. It can resume a pending promotion using the same receipt and timestamps. A failed replacement leaves the previous successful producer publication available under the applicable freshness policy.

### Resuming required context preparation

Core verifies the selected Agent against the admitted Flow step and its routing decision. When preparation suspends, the next Worker restores the completed path from persisted step results and transitions. Core checks the Flow version and definition digest before allowing the Worker to continue. A completed Tool step on that path keeps its original result.

A Flow using Context Providers must support this checkpoint before its first effect. Core rejects transient payloads, inline child Flows without a parent checkpoint, graphless Microsoft Agent Framework orchestration and graphs with automatic artifact cleanup with `context_preparation_shape_unsupported`. Use a durable graph with explicit retention for staged artifacts.

Producer refresh preserves the admitted initiator, occurrence and delegation through acquisition, Projection and recovery. Public resource responses omit this evidence. Core checks the original producer configuration, current source access and the delegation before reusing a prepared contribution. Revocation blocks further protected access. Completed effects remain recorded.

A required Context Provider that reads a retained Data Source through a named query applies the source lifetime from successful completion. The governed relay carries a Core-only preparation identifier. When a dynamic selection needs a new acquisition, Core checks the caller and source again and uses the preparation identifier to deduplicate the request. An expired pinned input or cursor cannot silently select a replacement. A regular historical query can still read retained content. A failed mandatory contribution stops later preparation calls and prevents inference.

### Milestone #22 implementation coverage

The integration review covers the initial implementation and the subsequent fixes for publication, execution authority, identity, retention and deployment planning in [PR #1614](https://github.com/gbaudrit/agentstration/pull/1614). The LikeC4 model and dynamic views trace shared Knowledge and private Store paths through admission and AWP. [Initial implementation range](https://github.com/gbaudrit/agentstration/compare/4743d6bf20dc4f740c05d37131b13b9243ad8598...72dbcf45d4c52ca236b0339079d0f1b190bd4065)

- The Hindsight extension declares ensure, inspect, recall and reflect. Its MCP catalogue includes the exact lifecycle route for a valid lifecycle lease. Lifecycle routes stay outside the ordinary catalogue. Inspection checks the deterministic bank identifier and options. An external administrator could recreate a bank with identical values, so these checks alone cannot prove allocation continuity. Live-provider qualification, writes with a durable no-recreation guarantee, and provider deletion remain open. [#1592](https://github.com/gbaudrit/agentstration/issues/1592)
- Pack export preserves the publication matching the current Knowledge or Store profile definition and exports portable contract evidence for selected Agent operations. Uninstallation checks retained publications before removing managed resources. An interrupted installation compensates drafts and preserves sealed publications in a degraded Pack. Cross-installation tests exercise Storage selection and independent publication identity. Portable structured Projection destinations and Store profiles with installation-specific schema bindings remain open. [#1590](https://github.com/gbaudrit/agentstration/issues/1590)
- Bootstrap configures versioned Store profiles, Knowledge definitions and local unit bindings. The offline example combines a common Store, occurrence-isolated Stores and a direct Data Source acquisition executed by an AWP Worker. Declarative Agent information requirements and producer mappings remain open. [#1591](https://github.com/gbaudrit/agentstration/issues/1591)
- The Core gates the first model call on required preparation and applies the Store producer freshness policy. Flow preparation approvals are listed and answered on the root assignment through `/api/runtime/flow-runs/{runId}/inputs`. A Store can be withdrawn after applicable use leases and retention obligations end. A compatible new Knowledge binding generation can be adopted on the exact KnowledgeInstance using its ETag. A SQLite test runs two AWP executors with simulated transport and a counted Tool, both with and without approval. A PostgreSQL test exercises reacquisition through the governed query relay. The combined restart, approval and revocation path for a direct Data Source still needs end-to-end transport coverage. [#1589](https://github.com/gbaudrit/agentstration/issues/1589) · [#1594](https://github.com/gbaudrit/agentstration/issues/1594)
