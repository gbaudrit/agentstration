# Persistence

Standalone mode deliberately separates module-owned persistence. The default SQLite profile uses distinct local database files:

| Responsibility | Current local store |
| --- | --- |
| Resource families and desired state | `control-plane.db` |
| Resource planning | `resource-planning.db` |
| Identity, authorization, preferences, and security audit | `identity.db` |
| Trigger scheduling projection | `scheduler.db` |
| Work Plane and Workplace projections | `work-plane.db` |
| Flow definitions, versions, drafts, Runs, and events | `flow-plane.db` |
| Runtime Runs, assignments, attempts, events and execution state | `runtime-plane.db` |

The same data directory contains encrypted local secret material under `secrets/`, ASP.NET Core data-protection keys, Pack archives, Source snapshots and caches, Work artifacts, and the default Workspace-isolated staged and durable Artifact content stores. Artifact metadata, leases, retention, integrity hashes, provenance, ToolSet bindings and opaque receipts remain canonical resources. Filesystem paths are private to the adapter.

The optional PostgreSQL server storage profile uses separate `management`, `resource_planning`, `work`, `flow`, `runtime`, `identity` and `scheduler` schemas. The [PostgreSQL document extension](../implementation/storage-vertical.md#structured-document-extension) is an independent choice. A server using SQLite can use it for structured content.

Every owned query carries its canonical Instance, Tenant or Workspace scope. Published Flow versions and Agent revisions are immutable.

## Knowledge and Store state

Management persists the installation UID. A restore preserves it and an independently seeded installation receives its own. The control plane stores [instance identities](resource-model.md#instance-identity-and-adoption), exact profile adoptions, provisioning intent, use leases and producer evidence. Core protects any provider locator separately, binding it to the installation, scope, Store UID, Storage binding and configuration. Recovering a managed allocation requires the corresponding data-protection keys and provider state.

Data Source acquisitions, Projection Runs and immutable Snapshot metadata are Workspace-owned control-plane records. A retained Snapshot references its published Artifacts and preserves the exact input acquisitions and transformations as provenance. Structured members retain the Store publication receipt, adopted model, EntitySet and membership. Borrowing an input preserves its original producer. A direct Projection result remains on the Run.

For [versioned Snapshot Queries](resource-model.md#knowledge-releases-and-snapshot-queries), the Snapshot records the producing Knowledge release. Observed state tracks the designated Snapshot per Knowledge identity and major within the Projection history. A paged discovery search stores expiring membership and metadata fingerprints in the control plane. Neither a search nor a new publication changes an invocation's selection.

Runtime, Flow and Work persist the verified origin. Public resource JSON excludes protected delegation evidence. Runtime protects participant admission receipts and required context. For `Current`, a conditional write to Runtime execution state records just the logical Snapshot name and UID. Concurrent first reads converge on that reference. Recovery rechecks the admitted release, original targets and current access before use or delivery. See [ADR-0314](../../decisions/0314-core-preserves-instance-identity-and-delegation.md) and [ADR-0324](../../decisions/0324-snapshot-discovery-and-current-reads.md).

The Knowledge and Store cutover requires fresh development and test state. Startup neither migrates nor wipes earlier data. The [offline Bootstrap example](https://github.com/gbaudrit/agentstration/tree/29c7a4b52d73630a33d2c7733f65f09972f1b385/deploy/bootstrap/profiles/knowledge-memory-offline) exercises explicit publications and a common Store alongside deferred occurrence-specific allocation. Start with a new disposable directory and reuse that directory to verify restart and repeat application.

The default installation requires no external database. See [ADR-0007](../../decisions/0007-sqlite-control-plane.md), [ADR-0078](../../decisions/0078-postgresql-is-an-optional-server-storage-profile.md) and [ADR-0144](../../decisions/0144-resource-plans-are-reviewed-proposals.md).
