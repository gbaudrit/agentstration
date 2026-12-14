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
| Runtime Runs, attempts, and events | `runtime-plane.db` |

The same data directory also contains bounded file-backed state where relational storage is not the owning abstraction: encrypted local secret material under `secrets/`, ASP.NET Core data-protection keys, Pack archives, Source snapshots and caches, Work artifacts, and the default Workspace-isolated staged and durable Artifact content stores. Artifact metadata, leases, retention, integrity hashes, provenance, ToolSet bindings, and opaque receipts remain canonical resources; filesystem paths are never public contracts. Data Source acquisitions, Knowledge projections, and immutable Snapshot metadata remain control-plane resources that reference those governed Artifact receipts rather than embedding document bodies. These are not a legacy JSON content store.

PostgreSQL is an optional server storage profile. It may consolidate relational infrastructure physically, but module ownership remains separated by the `management`, `work`, `flow`, `runtime`, `identity`, and `scheduler` schemas. Resource planning remains an explicit module boundary in either profile.

Every owned query carries its canonical instance, Tenant, or Workspace scope. Published Flow versions and Agent revisions are immutable. Raw content acquired by a Data Source remains distinct from transformed or projected output. A Knowledge Snapshot contains only the durable, publishable Artifacts emitted by its projection Flow, while exact input acquisitions and transformations remain immutable provenance.

Management metadata persists the installation UID. A restored instance preserves the UID and a separately seeded installation receives its own. Runtime, Flow and Work stores persist the verified origin, while public resource JSON excludes protected delegation evidence. Runtime preserves required context and participant-specific Tool selections in protected execution state. The Store allocation records its exact adopted profile and any protected provider locator. A producer refresh uses its own binding policy and updates its evidence without changing the Store identity.

The Knowledge and Store cutover uses fresh development and test state. The offline Bootstrap example exercises explicit Store and Knowledge publications and a common Store alongside deferred occurrence-specific allocation. Reuse an existing development directory to verify restart and repeat application. Use a new disposable data directory to test a clean installation. [Offline Knowledge and Store example](https://github.com/gbaudrit/agentstration/tree/integration/knowledge-memory-architecture/deploy/bootstrap/profiles/knowledge-memory-offline)

These stores are implementation details behind provider-neutral ports; no external database is required by default. See [ADR-0007](../../decisions/0007-sqlite-control-plane.md) and [ADR-0078](../../decisions/0078-postgresql-is-an-optional-server-storage-profile.md).
