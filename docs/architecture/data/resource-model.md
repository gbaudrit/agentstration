# Resource model

The Control Plane uses a small Agentstration-native declarative envelope: `uid`, `apiVersion`, `kind`, `metadata`, and a kind-specific `definition`. Each resource family owns its validation and lifecycle; the server generates immutable UIDs and persists desired state behind provider-neutral ports. An immutable `ScopeId` associates each persisted resource with the canonical instance, Tenant, or Workspace scope hierarchy without duplicating scope columns in the public envelope.

Agent definitions, revisions, and deployments remain separate durable concepts. An Agent definition directly declares its handler, instructions, model profile, Tools, middleware, behaviors, context providers, and settings. Publication produces an immutable resolved revision with a deterministic definition hash. Deployment records desired, provisioning, operational, and observed revision state separately. Runtime objects are reconstructed from that durable chain and are never persisted.

The [interactive L3 view](../interactive.mdx) owns the structural relationship between resource-family services, storage, Runtime, and reconciliation. This page owns the data invariants rather than a second structural diagram.

`apiVersion` selects the schema and equals `agentstration.io/v1`, including Runtime Run documents. Autonomous AEP uses the same wire identifier in `protocolVersion` through its own constant. Dated identifiers have no compatibility or migration path; see [ADR-0188](../../decisions/0188-canonical-agentstration-api-version.md). Exact logical identity is `(scope, namespace, kind, name)`. References use `name` plus optional `scopeRef` and `namespace`; omitted scope uses the authorized current scope, while an omitted namespace inherits the owner's namespace. Reference resolution never grants cross-scope use by itself. ETags protect concurrent mutations. See the [resource reference](../../reference/resources/overview.md) and [versioning strategy](../../reference/versioning.md).

## Implemented scope matrix

| Resource responsibility | Allowed owner scope | Operational-state scope |
| --- | --- | --- |
| Model Provider, discovered Model, Runtime Profile, Source Registry registration and observations | Instance | Provider observations remain attached to the exact Instance resource. |
| Model Profile, Agent and immutable Agent revision, Flow and immutable Flow version, Tool Provider, Tool, Tool Definition and published version, ToolSet and immutable ToolSet version, Data Source and profile revisions, Data Source Query and version, Projection, Knowledge definition and published version, Knowledge binding, StorageType, Storage, Store profile and published version, DataMaterialization, Source resources, Schema, Parameter, Vault, Secret, installed Pack, and Extension registration | Instance, Tenant, or Workspace according to the family policy | Invocations and family-specific execution records remain in the consuming Workspace, including a protected operational Workspace for Instance or Tenant administration. |
| Store and KnowledgeInstance | Instance, Tenant, or Workspace | The scoped allocation or instance retains its own identity and partition across authorized uses. |
| Trigger, Agent Deployment, Tool Category, Tool execution hook, Data Source discovery/acquisition target, Pack Project, and Pack build | Workspace | The same exact Workspace. Administrative Trigger state uses the protected operational Workspace selected by the logical Instance or Tenant context. |
| Work Items, Flow Runs, Runtime Runs, conversations, sessions, assignments, input requests, artifacts, projection runs and snapshots, acquisitions, and retrieval state | Not reusable definitions | Business Workspace or protected operational Workspace. These records are never inherited by descendants. |

An owner-scoped reusable resource may depend only on an exact same-scope resource or an explicitly authorized ancestor resource. `discover` controls descendant catalogue visibility and `use` controls functional resolution; neither action changes ownership. Publication pins the exact owner scope, UID, namespace, generation or immutable version, and integrity evidence required by that family. The later execution context cannot rebind those dependencies by name.

Definition ownership, administrative context, authorization scope, operational placement, principal ownership, and visibility are therefore independent coordinates. Their implementation-backed interpretation is detailed in the [hierarchical resource-access reconciliation](../implementation/hierarchical-resource-access-reconciliation-2026-10-26.md).

## Information resources

| Resource | Responsibility |
| --- | --- |
| StorageType | Describes backend configuration, connection requirements, limits and direct Storage capabilities. |
| Storage | Configures a backend at an exact StorageType revision with an operation envelope and any required Connected Service exports. |
| StoreType | Describes a kind of logical space, compatible StorageType revisions, option schemas and mappings for ASC profiles and native operations. |
| StoreProfileDefinition and StoreProfileVersion | The definition selects a Storage and StoreType. Its immutable publication pins their exact revisions, options, selected operations, deletion guarantee and any expected model. |
| Store | Owns one logical allocation, its adopted profile and model, collection and EntitySet identities, lifecycle state, and producer bindings. |
| DataMaterialization | Publishes a reviewed mapping from a logical input schema to a target model and EntitySet. |
| Knowledge and KnowledgeVersion | Publish a composition of named information units with stable unit identities and required capabilities. |
| KnowledgeBinding and KnowledgeInstance | Record local Data Source and Store selections, resolve shared information within the requesting isolation policy, and retain exact evidence for each resolved unit. |
| Projection and ProjectionRun | Define independent acquisition and transformation, and record exact input and output provenance for each execution. |

### Instance identity and adoption

V1 supports only `Shared` Knowledge instances. Each participant needs permission. A unit can select a Data Source directly, borrow an exact authorized Store or provision one from a published profile. A Projection can supply a Store or return a direct result. It cannot bind directly to a unit. See [ADR-0312](../../decisions/0312-agents-bind-tool-exposures-at-admission.md) and the [Store lifecycle](../implementation/storage-vertical.md#store-lifecycle-and-business-operations).

Core resolves each instance using the immutable Management installation UID, owning scope, resource namespace and the following stable identities.

| Instance | Functional owner | Binding identity |
| --- | --- | --- |
| Shared KnowledgeInstance | Knowledge UID | Local Knowledge binding UID |
| Store provisioned for a unit | Local Knowledge binding UID | Unit UID |
| Private Agent Store | Agent UID | Private binding UID |

A contextual binding adds the verified Interaction, Work, Flow Run or Runtime Run. Initiator isolation independently adds the initiator identity, the launch occurrence or neither. Isolated Knowledge instances can borrow a common Store where the unit permits it. Sharing Knowledge gives no access to another Agent's private Store. Exact revisions and digests record adoption separately. Publishing a new version cannot move an allocation. See [ADR-0320](../../decisions/0320-initiators-isolate-knowledge-and-store-instances.md), its V1 clarification in [ADR-0314](../../decisions/0314-core-preserves-instance-identity-and-delegation.md) and [ADR-0311](../../decisions/0311-store-profiles-select-storage-and-store-type.md).

### Publication and retention

Structured Projection output history is scoped to the Projection, Workspace, caller, logical scope and exact destination. Local output uses its own history. The Console identifies active outputs in earlier destinations separately. Cleanup follows each history's ledger, the retention promised at publication and the Store's current references. Flow Run reads and event history withhold payloads once output retirement begins or the reader loses access to the inputs. Run identifiers, progress and publication provenance remain available under the applicable permissions. See [ADR-0321](../../decisions/0321-projections-own-publication-and-govern-run-payloads.md).

Core provides governed local listing and text reads. For a PostgreSQL profile with one pinned EntitySet, the Core query reads the latest authorized producer publication. [ADR-0315](../../decisions/0315-governed-store-reads-and-projection-output-retirement.md) describes the implemented reads and retirement rules and remains **Proposed**.

A Storage display name change advances the ETag and preserves the technical revision. Binding or activation changes advance the generation. Managed local inventories identify their allocation. A missing or inconsistent ownership marker blocks removal of an existing inventory unless a matching retirement record proves an interrupted deletion. [ADR-0316](../../decisions/0316-namespace-and-storage-revision-in-store-resolution.md) describes the implemented namespace and revision rules and remains **Proposed**.

For structured Data Source acquisitions, sealing a publication creates an immutable provider receipt. Core advances the producer only after successful acquisition and manifest registration. It can resume a pending promotion using the same receipt and timestamps. A failed replacement leaves the previous successful producer publication available under the applicable [freshness policy](../../decisions/0313-store-producers-govern-context-freshness.md).

At call time, an eligible [Knowledge Tool](../../decisions/0318-knowledge-tool-calls-prepare-bound-data-sources.md) can acquire a bound Data Source when retained data is missing or stale. Core checks the exact source revision, execution authority, source lifetime and producer policy. It can join equivalent work or start a deferred acquisition with a call-specific idempotency key. Exact acquisition selections, cursor continuations and release-bound Snapshot operations skip this preparation.

### Knowledge releases and Snapshot Queries

A [Knowledge release](../../guides/knowledge-releases.md) publishes a manifest of exact Query contracts, logical Tools, permitted members and selection modes. Local review supplies the target and approved operations. At new admission an Agent can pin the approved release or follow its major to the highest compatible semantic version. Core records the exact release and digest and checks return, filter and sort rights separately. A new Tool, broader access or another major requires explicit approval. A refresh produces new evidence under the existing contract. See [ADR-0323](../../decisions/0323-knowledge-versions-govern-snapshot-queries-and-tools.md).

The Projection records the producing release. A [Snapshot Query](../../guides/knowledge-snapshot-queries.md) requires the same scoped Knowledge identity and major. Each read verifies one authorized, direct contribution from a single Data Source, its Artifact and sealed Store publication. Derived or mixed contributions are ineligible. Missing, ambiguous or retired evidence stops the read without acquisition or substitution.

| Operation | Selection boundary |
| --- | --- |
| `Current` | On first use, pin the designated Snapshot for this logical Agent invocation, Projection, release, scope and partition. Independent Tools and retries share the pin, including after Worker replacement. Each Query keeps its own member, arguments and continuation. |
| `Exact` or fixed Tool | Read the caller's permitted retained selection or the Tool's fixed selection. Neither changes `Current`. |
| `ListSnapshots` | A separately approved operation lists authorized member metadata by Snapshot publication time. Each search keeps its membership and order across pages and rechecks access on every page. Discovery grants no content access and leaves `Current` unchanged. |

Each major has a separate lifecycle. **Active** allows publication, refresh and reads. **Historical** allows retained reads only, including the designated Current Snapshot if still available. **Retired** permanently blocks use and delivery without purging evidence. Disabling Knowledge or withdrawing permission also blocks further protected access and result delivery. Completed effects remain recorded. See [ADR-0324](../../decisions/0324-snapshot-discovery-and-current-reads.md) and [ADR-0322](../../decisions/0322-disabled-knowledge-withholds-admitted-results.md).

### Resuming required context preparation

Core verifies the selected Agent against the admitted Flow step and its routing decision. When preparation suspends, the next Worker restores the completed path from persisted step results and transitions. Core checks the Flow version and definition digest before allowing the Worker to continue. A completed Tool step on that path keeps its original result.

A Flow using Context Providers must support this checkpoint before its first effect. Core rejects transient payloads, inline child Flows without a parent checkpoint, graphless Microsoft Agent Framework orchestration and graphs with automatic artifact cleanup with `context_preparation_shape_unsupported`. Use a durable graph with explicit retention for staged artifacts.

Producer refresh preserves the admitted initiator, occurrence and delegation through acquisition, Projection and recovery. Public resource responses omit this evidence. Core checks the original producer configuration, current source access and the delegation before reusing a prepared contribution. Revocation blocks further protected access. Completed effects remain recorded.

A required Context Provider that reads a retained Data Source through a named query applies the source lifetime from successful completion. The governed relay carries a Core-only preparation identifier. When a dynamic selection needs a new acquisition, Core checks the caller and source again and uses the preparation identifier to deduplicate the request. An expired pinned input or cursor cannot silently select a replacement. A regular historical query can still read retained content. A failed mandatory contribution stops later preparation calls and prevents inference.

### Milestone #22 implementation coverage

The [initial implementation range](https://github.com/gbaudrit/agentstration/compare/4743d6bf20dc4f740c05d37131b13b9243ad8598...72dbcf45d4c52ca236b0339079d0f1b190bd4065) is historical. The [implementation record](../implementation/knowledge-memory-implementation-validation.md#additional-implementation-tasks) also covers Store collection ownership (#1970) and versioned Snapshot Queries (#1991) in [PR #1614](https://github.com/gbaudrit/agentstration/pull/1614).

- The Hindsight extension offers ensure, inspect and recall. Reflect is optional. The managed development profile also enables retain and requires a provider-side lifecycle proof to create a bank. Lifecycle routes appear only for a valid lifecycle lease. Offline AEP and Core restart tests check the persisted locator and bank reuse, including after a SQLite backup restore. Inspection alone cannot distinguish a bank recreated by an external administrator with the same identifier and options. The extension offers no managed deletion. [#1592](https://github.com/gbaudrit/agentstration/issues/1592)
- Pack export preserves the publication matching the current Knowledge or Store profile definition and exports portable contract evidence for selected Agent operations. Uninstallation checks retained publications before removing managed resources. An interrupted installation compensates drafts and preserves sealed publications in a degraded Pack. Cross-installation tests exercise Storage selection and independent publication identity. The portable Projection path returns a direct result. Binding structured output to a local Store and EntitySet is a separate increment. [#1590](https://github.com/gbaudrit/agentstration/issues/1590)
- Bootstrap configures versioned Store profiles, Knowledge definitions and local unit bindings. The offline example combines a common Store, occurrence-isolated Stores, a direct Data Source acquisition and a Projection. Its companion Agent profile pins an approved Knowledge Tool and a private Store profile. Admission allocates contextual Stores. For structured destinations, Bootstrap assigns a declared Data Source or Projection to its exact Store, EntitySet and materialization with a freshness policy. [#1591](https://github.com/gbaudrit/agentstration/issues/1591)
- The Core gates the first model call on required preparation and applies the Store producer freshness policy. Flow preparation approvals are listed and answered on the root assignment through `/api/runtime/flow-runs/{runId}/inputs`. A Store can be withdrawn after applicable use leases and retention obligations end. A compatible new Knowledge binding generation can be adopted on the exact KnowledgeInstance using its ETag. Offline AWP tests exercise approval before a required Data Source refresh, recovery on a replacement Worker and denial after withdrawal of the Query grant or revocation of the original PAT. PostgreSQL tests exercise the governed query relay and structured publication. [#1589](https://github.com/gbaudrit/agentstration/issues/1589) · [#1594](https://github.com/gbaudrit/agentstration/issues/1594)
