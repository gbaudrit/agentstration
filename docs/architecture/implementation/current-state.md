# Architecture

## Outcome and constraints

Agentstration keeps explicit Management Plane, Runtime Plane, and Work Plane boundaries in one modular codebase and one authoritative standalone server. `Agentstration.Web` remains the all-in-one executable composition root, family-owned `Agentstration.*.Api` modules own REST, MCP, SignalR, request-context, and authorization transport, and the lightweight `Agentstration.Api` aggregator composes them with global OpenAPI and health conventions. `Agentstration.Console.Web` is an independently hostable operations Console process shell that consumes typed clients but owns no authoritative API, store, worker, or business service. The end-user Workplace remains a separate HTTP/SignalR client UI. The Management Plane is authoritative for definitions, revisions, and desired deployment state. The Runtime Plane owns technical execution. The Work Plane owns the functional lifecycle, history, interactions, and results of delegated work. Runtime `AIAgent` objects are reconstructible and never persisted. The default launch is fully local; Foundry, PostgreSQL, Ollama, and OTLP are optional profiles, while Aspire orchestrates the server, Workplace, and optional extensions.

Terminal [Work usage](../../reference/work-usage.md) explicitly captures historical Flow/AWP evidence
into the Work store before recoverable Project sharing publication. It reuses canonical nullable
Flow totals, deduplicates native observations, retains immutable corrections and separates measured,
estimated and unknown rollups. Portable producer attribution is captured at admission; physical
Workspace/private Project ownership remains local (ADR-0282).

Recoverable [Coding delivery](../../reference/coding-delivery.md) composes issue/shared-plan authority,
retained isolated CLI/check output, protected Git and draft-PR recovery, functional evidence and shared
usage. Work stores one frozen intent and CAS stage receipt per owned attempt; Coding coordinates the
existing boundaries. An explicit CodePublication binding constrains derived branches and code paths.
Response loss never authorizes execution replay, and delivery never accepts/merges/closes work
(ADR-0283).

## Solution tree

```text
src/
  Agentstration.AppHost/          Aspire orchestration and dashboard
  Agentstration.Api/              explicit API-module aggregation, global health and OpenAPI
  Agentstration.*.Api/            family-owned REST, MCP, SignalR and HTTP security transport
  Agentstration.Web/              authoritative standalone composition, lifecycle, Razor shell and workers
  Agentstration.Console.Client/   typed operations Console HTTP and SignalR clients
  Agentstration.Console.Components/ operations Console routes, presentation state and localization
  Agentstration.Console.Web/      independent operations Console/BFF process shell
  Agentstration.Web.Components/   reusable Razor components and console design system
  Agentstration.Web.FlowDesigner/ Flow-specific Razor UI, editor state, Z diagrams, Monaco
  Agentstration.Workplace.Client/ typed HTTP and reconnecting SignalR client
  Agentstration.Workplace.Components/ reusable Workplace business components
  Agentstration.Workplace.Web/    standalone end-user Blazor host
  Agentstration.Coding*/          repository/PR contracts, application service and family API
  Agentstration.Application/      use cases and module contracts
  Agentstration.Flows/             provider-neutral Flow definitions and references
  Agentstration.Flows.Application/ Flow CRUD, publication, activation, resolution
  Agentstration.Flows.Contracts/   public Flow API contracts
  Agentstration.Flows.Storage.Abstractions/
  Agentstration.Flows.Storage.Sqlite/
  Agentstration.Infrastructure/   JSON/EF storage, AI, HTTP, event bus, queues
  Agentstration.Bootstrap.Contracts/      composed Bootstrap profile/application contracts
  Agentstration.Sources.Contracts/       Source and Source Registry resources, policies and provider contracts
  Agentstration.Api.Contracts/    family-neutral HTTP collection contracts
  Agentstration.*.Contracts/      public contracts owned by each resource family
  Agentstration.ResourceManagement.Contracts/ generic resource and Bootstrap handler contracts
  Agentstration.Extensions/       Extension registration and inventory use cases
  Agentstration.Extensions.Aep/   AEP enrollment use cases
  Agentstration.Identity.Contracts/ identity, authorization and PAT contracts
  Agentstration.Identity/         Identity, authorization, scope and audit use cases
  Agentstration.Security.Contracts/ provider-neutral security audit contracts
  Agentstration.Models.Application/ Model administration use cases
  Agentstration.Packs.Contracts/    Pack installation, authoring and composition contracts
  Agentstration.Packs/            Pack authoring, installation and composition
  Agentstration.Parameters*/      scoped nonsecret Parameter resources, contracts and API
  Agentstration.ConnectedServices*/ scoped remote-service resources, contracts and API
  Agentstration.Schemas*/         format-neutral Schema drafts, immutable versions, contracts and API
  Agentstration.Sources/          Source and source-registry use cases
  Agentstration.ResourceManagement.Storage.Sqlite/
  Agentstration.ResourcePlanning*/ Resource Plan contracts, lifecycle, API and relational storage
  ../aep/                            autonomous AEP SDK, CLI, Inspector, samples and tests
  ../awp/src/Agentstration.Awp.Abstractions/ provider-neutral AWP v1 wire contracts
  extensions/                      autonomous AEP extension executables
    Agentstration.Extensions.Foundry/ optional Microsoft Foundry model provider
    Agentstration.Extensions.Ollama/   AEP-to-Ollama service
    Agentstration.Extensions.LlamaCpp/ AEP-to-llama.cpp service
    Agentstration.Extensions.LocalAI/  AEP-to-LocalAI service
    Agentstration.Extensions.Git/      bounded Git Source Provider service
    Agentstration.Extensions.Crawl4AI/ bounded web-acquisition Tool Provider service
    Agentstration.Extensions.OpenApi/ bounded OpenAPI schema-format and acquisition service
    Agentstration.Extensions.OpenDal/ native OpenDAL storage service
    Agentstration.Extensions.PostgreSql/ PostgreSQL document storage service
    Agentstration.Extensions.Utilities/ deterministic utility Tool Provider service
  Agentstration.ModelProviders/      provider-neutral model-provider resolution through AEP
  Agentstration.Tools.Mcp/           Tool catalog, AEP-to-MCP resolution, official MCP client
  Agentstration.Runtime.Abstractions/
  Agentstration.Runtime.Core/       Runtime Run lifecycle, observation, cancellation
  Agentstration.Runtime.Contracts/  Public Runtime Run HTTP contracts
  Agentstration.Runtime.MicrosoftAgentFramework/
  Agentstration.Runtime.Local/
  Agentstration.Runtime.Profiles/  Runtime-profile administration
  Agentstration.Runtime.Storage.Sqlite/
  Agentstration.Work/              WorkItem aggregate, execution event contracts, runtime port
  Agentstration.Work.Contracts/    versionable HTTP request/response contracts
  Agentstration.Work.Storage.Abstractions/
  Agentstration.Work.Storage.Sqlite/
tests/
  Agentstration.Awp.Tests/
  Agentstration.Api.Tests/
  Agentstration.Api.Flows.Tests/
  Agentstration.Api.Execution.Tests/
  Agentstration.Api.Resources.Tests/
  Agentstration.Application.Tests/
  Agentstration.ArchitectureTests/
  Agentstration.Console.Client.Tests/
  Agentstration.Console.Components.Tests/
  Agentstration.Console.Web.Tests/
  Agentstration.Tools.Tests/
  Agentstration.Management.Storage.Tests/
  Agentstration.Management.Sources.Tests/
  Agentstration.Management.Api.Tests/
  Agentstration.Management.Models.Api.Tests/
  Agentstration.Management.Bootstrap.Tests/
  Agentstration.Management.Security.Tests/
  Agentstration.Management.Aep.Tests/
  Agentstration.Performance.Tests/
  Agentstration.Web.Tests/
  Agentstration.Web.Components.Tests/
  Agentstration.Web.FlowDesigner.Tests/
docs/decisions/
```

Core dependency direction:

```text
Web ---> Infrastructure ---> Application ---> Work
Web ---> Management / Flow / Runtime public boundaries
Console.Components ---> Console.Client + shared UI + neutral contracts
Console.Web ---> Console.Components + Console.Client + shared UI
Web ---> Api ---> application/module services and public contracts

Web -> family-owned contracts + plural resource-family modules
Resource-family modules -> Resources + ResourceManagement + narrow family ports
Family contracts -> their public family models + neutral resource primitives
Bootstrap.Contracts -> ResourceManagement.Contracts + Sources.Contracts + Resources
ResourceManagement.Storage.* -> family-owned contracts + ResourceManagement + EF Core
Infrastructure -> SQLite control-plane storage + local/MAF runtime adapters
Web -> ModelProviders -> Aep.MicrosoftExtensionsAI -> Aep.Client
Extensions.Ollama -> Aep.AspNetCore + OllamaSharp
Extensions.LlamaCpp -> Aep.AspNetCore + native HTTP
Extensions.LocalAI -> Aep.AspNetCore + native HTTP
Extensions.Git -> Aep.AspNetCore + bounded Git process
Extensions.OpenApi -> Aep.AspNetCore + governed MCP + bounded HTTP/OpenAPI parser
AppHost -> provider extensions (configured local inference endpoints)
Awp.Abstractions -> BCL JSON contracts only
Runtime.MicrosoftAgentFramework -> runtime abstractions + ModelProviders + Microsoft Agent Framework
Application -> Work + Work storage abstractions
Flows.Application -> Flows + Flows.Storage.Abstractions
Flows.Storage.Sqlite -> Flows.Storage.Abstractions + EF Core SQLite
Web.FlowDesigner -> Web.Components + Flow + Flow.Contracts
Web -> Web.FlowDesigner (host adapters implement designer backend/resource ports)
Runtime.Local -> Work execution port
Runtime.Core -> Runtime.Abstractions
Runtime.Storage.Sqlite -> Runtime.Abstractions + EF Core SQLite
Work.Storage.Sqlite -> Work storage abstractions + EF Core SQLite
```

`Agentstration.Web/Program.cs` is deliberately limited to creating the builder, applying the standalone composition, initializing it, and running it. `StandaloneHostComposition` remains in the executable project, selects the standalone profile, delegates registration to named module/host extensions, orders startup initialization, and assembles `Agentstration.Api` with the Console libraries. The [service-registration ownership map](service-registration.md) records the validated Infrastructure options façade, focused host/Console extensions, explicit defaults/selections and intentional contributions; see ADR-0189. The independently runnable `Agentstration.Console.Web` hosts the same Console routes and shared static assets with interactive server rendering, its own antiforgery/culture pipeline, liveness/readiness endpoints, and separately configurable Management, Work, Flow, and Runtime origins. It intentionally contains no authoritative server implementation. Its dedicated signed workload client verifies local credentials through private identity operations and establishes an opaque BFF cookie backed by server-side session state. Active Principal and selected Tenant/Workspace state are revalidated by the authoritative server on every authenticated browser request. Server-side Console clients use short-lived, audience-bound API delegation; the API checks current authentication and authorization for each call. External OIDC login remains dependent on #204, so `Agentstration.Web` remains the functional standalone fallback. See ADR-0111, ADR-0112, ADR-0115, and ADR-0116.

Management abstractions and kind constants are owned by their resource families; the former compatibility assembly has been removed. Identity, authorization and PAT contracts are owned by `Identity.Contracts`, provider-neutral audit contracts by `Security.Contracts`, Extension registration and AEP contracts by `Extensions.Contracts`, and all Source and Source Registry contracts, policies, provenance and provider ports by `Sources.Contracts`. Generic Bootstrap documents, planning and handler ports are owned by `ResourceManagement.Contracts`; composed application and HTTP contracts live in the narrow `Bootstrap.Contracts` façade. Validation and use cases live in plural resource-family modules. SQLite and EF Core are confined to module-specific storage projects. Concrete `AIAgent` types are confined to `Runtime.MicrosoftAgentFramework`. Foundry is absent from every central project.

The optional Foundry AEP extension is process-stateless with respect to projects: contribution-scoped Value Requirements place project and inference endpoints, authentication mode and identity inputs on each Model Provider. Standard values bind Parameters or Secrets; the secured API credential binds only a Secret and is redeemed through a one-use AEP grant for each bounded operation. Operator configuration retains only timeouts, size/count limits and the private-network allowlist, so one extension can isolate concurrent providers without making Azure part of local startup. See ADR-0134.

`Agentstration.Resources` contains the neutral namespace, scope-reference, and address value types shared across boundaries. Management resources retain globally unique UIDs and use `(scope, namespace, kind, name)` as their exact logical identity. Canonical scope references are `/instance`, `/tenants/{tenantId}`, and `/workspaces/{workspaceId}`. The authenticated Console or API context supplies the exact current scope; compatibility callers without an explicit scope may default only to their authorized Workspace. Relative references inherit their owner's namespace; explicit cross-namespace references retain the supplied namespace. See ADR-0035, ADR-0079, and ADR-0184.

## Module responsibilities

| Module | Current responsibility | Planned extension |
|---|---|---|
| Management plane | canonical declarative agent and model-profile resources, typed references, desired state, generations, provisioning status, lifecycle events, deterministic revisions, deployments, ETag API | operations, policies, connections, identities, manifest import |
| Pack distribution | local ZIP importer, retained source artifacts, Pack Projects, workspace-resource Composer with dependency closure, deterministic builds, direct current-Workspace installation, logical Model Profile/Model Provider/Runtime Profile/Secret bindings retained by Pack identity, coordinated six-kind lifecycle, differential updates, provenance, compensation, and modification-safe uninstall | broader contained-resource authoring, fully scoped cross-Workspace install, dependency resolution, three-way merge, signatures, Gallery, and publisher verification |
| Control storage | SQLite by default or optional PostgreSQL in seven module-owned schemas, with optimistic concurrency and versioned migrations | richer relational projections and supported export/import |
| Resource Planning | durable Workspace-scoped Resource Plans, deterministic materialization with explicit per-Agent Model and Runtime Profile bindings, reviewable ChangeSets, validation, governed application through canonical services, planning Tools, specialist Flows, and Console review UX | an official installable Pack |
| Runtime plane | durable Run resources and events, SSE observation, cancellation/retry, durable Worker assignments with renewable leases and fencing, authenticated AWP registration and governed operations, independent MAF Worker processes, bounded pull-based claim/heartbeat transport, governed AWP model streaming over typed SSE events, Aspire/Compose/manual hosting, registry, reconciliation, and provider-neutral AWP v1 wire contracts | additional Runtime implementations, Kubernetes integration, and automatic checkpoint-based recovery after Worker loss |
| Model providers | SQLite-backed extension registrations and provider bindings with ETag CRUD and usage protection, explicit configuration/Aspire refresh, durable asynchronous AEP health/model discovery with bounded retries and cached status reads, exact-model staged Bootstrap dependencies, persisted logical profiles, and provider-neutral `IChatClient` resolution | additional AEP extensions |
| Storages | Governed immutable types, independent StorageType and Storage Console administration, explicit version publication, discoverable references, scoped generic Discover/Use grant administration/evaluation, manual Connected Service export mappings, JSON Schema validation, ETag lifecycle/reconciliation, Bootstrap, protected neutral resolution | ASC/AEP/Artifact adapters (#1040), dataset/Snapshot consumers (#1041/#1042), new user-permission work (#1077), UsePolicy administration (#1078), gated administration scenario (#1065) |
| Connected Services | Governed service and operation types (Core-, user-, Bootstrap- or extension-owned), exact type/Flow pins, Instance-/Tenant-/Workspace-owned remote-service definitions, durable Flow-backed operation discovery, schema-validated read-only operation materialization, typed Literal and late-bound Parameter/Secret inputs, scoped CRUD and reconciliation | invocation dispatch and explicit consumer export bindings, including Storage/OpenDAL adapters |
| Work plane | `WorkItem` lifecycle, interactions, idempotent runtime events, results, canonical REST API; atomic functional task trees, bounded subtree reads, evidence-based required-child acceptance; immutable WorkPlan revisions, graph validation, activation and readiness; explicit execution configuration, transactional admission intents, canonical root Flow dispatch, restart-safe completion projection, cancellation and explicit technical retry | Automatic functional acceptance or recovery of a lost AWP Worker |
| Work storage | independent SQLite/PostgreSQL snapshots, WorkPlan/Project/sharing tables, indexed query fields, optimistic version concurrency, SQLite upgrades and PostgreSQL migrations; private Projects group existing owned plans/tasks and retain exact authorized context references with per-attempt snapshots | richer projections |
| Flows | Instance-, Tenant-, and Workspace-owned typed graph drafts, immutable exact-scope versions, Workspace-owned durable Runs, opaque SQLite/PostgreSQL runtime state, interactive input suspension/recovery, visual editors and SignalR replay | distributed dispatch, arbitrary graph waits, HumanApproval nodes, and provider-level effect idempotency |
| Flow storage | independent readable JSON documents, ETags, active/current definition separation | migrations, indirect reference projections |
| Identity | local accounts, Principal mapping, Principal preferences, Workspace memberships/RBAC, bootstrap, account security, append-only security audit, bounded Console-BFF workload authentication and opaque local sessions | external-account provisioning/linking, recovery, general workload identity |
| Routing | deterministic stateless decision | rule catalog and LLM router |
| Agents | management definitions plus isolated MAF runtime adapter | sessions, execution budgets, richer tool policies |
| Workflows | normalize → analyze → remember | parallel, routing, handoff, supervisor, HITL |
| Scheduling | Workspace-owned Trigger resources, including placement in governed Instance/Tenant operational Workspaces, durable occurrences, exact Workspace-keyed Quartz.NET projection in the selected SQLite or PostgreSQL store, startup reconciliation, explicit misfire/concurrency policy, pinned Flow identity and authorized Work submission | webhook/event/condition sources, workload identities, clustered scheduling |
| Tools | hierarchical ToolProvider, Tool, ToolSet, and immutable ToolSet-version resources with exact Extension-registration scope; AEP contribution resolution, MCP schema catalog, governed execution, Instance/Tenant/Workspace ToolDefinitions with independently versioned Flow, relay and acquisition publications, typed literal/Parameter/Secret bindings, explicit consumer adoption, deterministic routing and pinned Agent assignment | richer permissions, credentials, connection policies, and additional built-in hook handlers |
| Artifacts | Workspace-scoped staged content, provenance, bounded leases and retention, ToolSet-backed temporary storage, brokered MCP access, immutable Flow Run artifacts, and composable Storage Flows with a local filesystem default | additional provider-supplied staging ToolSets and packaged storage recipes |
| Data Sources | Instance-, tenant-, and Workspace-scoped origins, reusable versioned acquisition profiles, schema-validated configuration, Workspace execution through `datasource.acquisition/v1`, and exact Flow, Tool, provider and policy provenance | source-usage policy and additional provider compositions |
| Knowledge | Instance-, Tenant-, and Workspace-owned reusable Knowledge Source definitions over exact Data Source and Flow pins; Workspace-isolated projection, acquisition, Artifact, Snapshot, retrieval, index, and session state; optional `artifact.transform/v1` bindings and governed internal MCP exposure | specialized projection and retrieval catalogs |
| Notifications | Work and Workplace notification records, the server-keyed `work.notification.create` internal MCP Tool, and reusable delivery Flows | packaged external-provider delivery recipes |
| MCP | generic governed provider/client infrastructure, bounded internal Tools, and dynamic `tools/list`/`tools/call` exposure of enabled immutable ToolDefinition publications through the ordinary governed pipeline; no generic Flow launcher or legacy platform tools | resources, prompts, and richer task progress |
| Observability | OTel traces/metrics/log correlation tags | dashboards and SLOs |

## Principal contracts

```csharp
public interface IIntentRouter
{
    ValueTask<RoutingDecision> RouteAsync(RoutingContext context, CancellationToken cancellationToken);
}

public interface IAgentRuntime
{
    Task<AgentExecutionResult> RunAsync(AgentExecutionRequest request, CancellationToken cancellationToken);
}

public interface ITriggerSchedulerProjection { Task ReconcileAsync(TriggerResource trigger, CancellationToken cancellationToken); }
```

Other important contracts are owned by their Management, Flow, Runtime, Work, Tool, Pack and identity modules. Expected business failures use explicit module results or exceptions translated at the HTTP boundary.

## Initial data model

The executable model is split across canonical Management resources, Work Items and Workplace interactions, Flow definitions and runs, Runtime Runs, identity records, Packs, Triggers, Tools and module-owned notifications and artifacts.

Every reusable definition carries its exact Instance, Tenant, or Workspace owner scope according to the family policy. Flow definitions, Agent revisions, Model Profiles, ToolSets, Data Source profiles, and Knowledge Sources retain that scope in immutable references and dependency evidence. Operational state remains Workspace-owned: a business Workspace for ordinary execution or the protected Instance/Tenant operational Workspace resolved from the authenticated administrative context. Queries include the physical Workspace and exact entity identity; definition scope, logical authorization scope, and principal ownership remain independent coordinates. HTTP scope comes from trusted request context rather than caller-controlled payload or query values, and background workers re-authorize the durable context before execution. See ADR-0050, ADR-0053, ADR-0172, and ADR-0185.

## Main flows

### Trigger vertical

```text
TriggerResource (Management desired state)
  -> Quartz projection in the selected relational store (reconstructible)
  -> durable TriggerOccurrence (idempotency and pre-Work outcome)
  -> current Principal and logical-scope authorization
  -> exact immutable FlowReference (scope, UID, version and hash)
  -> WorkItem origin/correlation
  -> FlowRun
  -> Runtime
  -> autonomous Task/result or existing task-scoped PendingAction
```

In an Instance or Tenant Console context, the Trigger and occurrence history remain physically owned by
the corresponding operational Workspace. The execution scope separately retains the logical
Instance/Tenant context used for Flow `Discover` and `Use` decisions. Quartz lookup includes the exact
operational Workspace so identical names in different Workspaces never rebind. See ADR-0185 and ADR-0186.

### Work vertical

```text
POST /api/work/workitems
  -> WorkItemService creates and persists Pending WorkItem
  -> IWorkExecutionGateway accepts the request
  -> WorkItem is persisted as Queued
  -> LocalWorkExecutionWorker delegates execution to the Runtime Plane
  -> idempotent WorkExecutionStarted and WorkExecutionCompleted/Failed events
  -> SQLite Work snapshot, immutable functional history, result
  -> GET /api/work/workitems/{id} and /result
```

The local queue is a standalone adapter, not the final distributed integration. It will be replaced or complemented by a durable Runtime connector without changing the Work aggregate, application service, or public API contracts.

### Flow definition vertical

```text
POST /api/flows
  -> FlowService validates the discriminated specification
  -> mutable current FlowDefinition persisted with ETag
POST /api/flows/{id}/versions
  -> immutable FlowVersion snapshot
  -> optional active-version pointer update
Entry / Trigger / REST / Console -> RootFlowSubmissionService
  -> trusted FlowRunScope authorization and exact published FlowReference
  -> one idempotent WorkItem plus one deterministic root FlowRun
WorkItem execution -> revalidates durable scope -> durable root Flow assignment
  -> independent MAF Worker executes the complete graph/tree through AWP
  -> authoritative server performs governed model, Tool, child-Flow, Artifact and projection operations
```

The Flow module is physically independent and owns editable typed graph drafts, immutable published snapshots, constrained expressions, and the provider-neutral Flow Run model. The graph vocabulary includes a generic `Flow` call, a direct governed `Tool` call, and `ToolRoute`, which resolves one member of an exact immutable ToolSet version by capability and route. Resource catalogs populate their targets without adding provider-specific node types. Flow Application validates their logical references, mappings, named output contracts, and published schemas while remaining independent of Runtime and MCP implementations. A Flow call can map fields explicitly or enable the Designer's passthrough checkbox to pass the output carried by the transition actually taken into the step (`${transition.output}`) unchanged. It discovers the called version's named outputs and routes on the output name preserved by the child Run. This remains correct when the initial Input step feeds the call and when several branches converge on the same Flow call. The independent Microsoft Agent Framework Runtime Worker traverses `Input`, `Agent`, `Flow`, `Repeat`, `Tool`, `ToolRoute`, `Router`, `Condition`, `Transform`, and named `Output` steps from pinned AWP v1 material; an Output's `success` or `error` outcome determines terminal Run status. Server-side narrow AWP adapters retain model credentials, resolve Management resources, execute governed Tools, create durable child Runs, capture Artifacts and project events. A Tool step records stable logical and per-attempt invocation identities, preserves Workspace and Principal scope, and projects Tool lifecycle and governance events into its owning Flow Run. ToolRoute additionally records the ToolSet version, pinned Tool revision, and provider selected for the step; execution and authorization still occur at Tool level. An Output without an outcome retains the historical successful behavior, while error termination uses a named Output with `outcome: error`; the unreleased `failure` discriminator has no persistence compatibility surface. See ADR-0148 and ADR-0175.

Knowledge Sources may publish a `KnowledgeSourceToolExposure` that binds their exact resolved retrieval Flow to one dedicated ToolSet and three source-specific Flow-backed Tools: `source.search`, `source.query`, and `source.read`. The source identity and operation are fixed ToolDefinition arguments and cannot be supplied or replaced by the caller. The remaining Flow input schema is the public Tool contract. Category, tags, and annotations aid discovery only.

Any Flow or Agent may create a `StagedArtifact` through the public artifact broker. Its metadata stays in the Artifacts family while an exact staging binding routes `create`, `write`, `read`, `stat`, and `delete` capabilities through a published ToolSet and the governed Tool pipeline. Consumer leases bound inspection and content reads across Flow and Agent transitions; low-level backend Tools remain hidden from MCP and reject direct Agent invocation. A producer persists content by calling a Storage Flow with the `artifact.storage.write/v1` contract, which returns a normalized receipt and completes an immutable `FlowRunArtifact`. The inverse `artifact.storage.read/v1` contract materializes durable content into a new staged artifact. The code-owned platform provisioner reconciles the suffixed built-in filesystem ToolSets and published read/write Storage Flows once at instance scope; every Workspace receives only its default staging binding, which explicitly references the instance ToolSet, while staged and durable Artifact state remains Workspace-isolated. See ADR-0151, ADR-0156, and ADR-0179.

Executable Agent, Tool, Tool-route, child-Flow, repeat and Flow-output steps may also opt into `artifactOutput`. After a successful result, the Flow executor captures the complete result or a mapped projection through the same broker, resolves optional `${step.name}` and `${step.displayName}` metadata, and exposes the current raw result through `${step.output...}` expressions. It defaults an omitted file name from the technical step name and declared media type, applies the declared encoding, byte limit and optional staging binding, retains the original result for graph execution, records the Artifact reference on the step run, and reuses a deterministic run/step/attempt capture during recovery. An optional `storageFlow` then persists that staged content through the standard durable child-Flow lifecycle without re-executing the producing step; the completed step reference identifies the resulting durable Artifact and storage Flow Run. The `clean` policy accepts `auto`, `true`, or `false`; its default `auto` removes the local copy when the Flow reaches any terminal status, whether or not durable storage is configured, while `false` preserves it through normal retention. Producer metadata pins the exact Agent revision, Tool generation/provider or child Flow version when applicable. MCP-aligned output normalization is tracked separately by #737. See ADR-0165.

A successful Knowledge projection publishes one atomic `KnowledgeSnapshot` containing only the durable, publishable Artifacts emitted by the projection Flow. Publication validates the exact Knowledge Source generation, projection Flow version and run, Data Source acquisition provenance, artifact lineage, Workspace, and integrity before the immutable write. Publication attempts and the active Snapshot pointer are separate mutable state, so failures, retries, recovery, activation, and supersession never rewrite a published Snapshot. Snapshot queries expose active, superseded, or unavailable state while retaining deterministic history. See ADR-0153 and ADR-0167.

New Data Source `dataset` compositions select an exact Storage, a narrowing logical rule and one saved Operation/parameter binding. Explicitly enabled read-only Operations run through a type-owned, exact durable Flow and the existing AWP worker. Bounded output is written through the neutral Storage gateway under the dataset UID and operational Workspace; content reads reauthorize exact identities and renew references. See [Data Source composition](data-source-composition.md) and ADR-0204. Independently versioned Tool relays are provided by #1044; native Knowledge Snapshot adoption is implemented by #1042 as described under Retained Knowledge output below.

The existing profile composition remains executable; historical resources, acquisitions and fixed acquisition Tools are preserved. Data Sources remain the governed acquisition boundary. `DataSource` and `DataSourceProfile` support instance, tenant, and Workspace ownership with ancestor-only visibility plus explicit descendant-use grants. Publishing a profile resolves its dependencies from the profile owner scope and immutably pins the exact Flow version and hash and every Tool and provider identity, generation, limit, and policy. A same-scope acquisition Flow needs no descendant grant; an ancestor Flow must authorize `use` for the profile owner through the shared access overlay. Acquisition executes in a consuming Workspace, validates those pins without resolving names again, and records the exact source and active profile revision before starting `datasource.acquisition/v1`. The protected Web, REST, and Artifact-import profiles and their complete acquisition composition are reconciled at instance scope and granted to descendant Workspaces through their tenant; operational acquisition state remains Workspace-isolated. Their underlying Tools remain generic and carry no Knowledge identity. See ADR-0164, ADR-0166, ADR-0167, ADR-0176, ADR-0172, and ADR-0179.

The Console discovery tab links the pinned discovery Flow and each scoped Flow Run, displays execution history and localized states, and refreshes active discovery and acquisition operations every two seconds without resetting editable form values. Successful discovery refreshes choices and target staleness together; transient refresh failures retain the last results and expose a retry action. Polling is cancelled when the editor is disposed. See ADR-0182.

AEP extensions may expose declarative Data Source Profile bundles. Agentstration resolves the extension Tool contributions to governed Tool resources and applies the bundle's ToolSets, Flows, and Data Source Profile through host-owned Bootstrap handlers. Extensions never receive direct access to the resource store. The Crawl4AI extension publishes one reusable `crawl4ai-web` bundle, so distinct Data Sources can reuse the same acquisition composition with different origin configuration.

Knowledge Sources project the Artifacts of one to thirty-two visible Data Sources. Each named binding selects an exact or latest successful acquisition and may apply an optional `artifact.transform/v1` Flow; omission is an identity transformation. One `knowledge.projection/v1` Flow receives every prepared input and emits the durable publishable Artifact set for a new immutable Snapshot. The built-in projection performs identity aggregation and intentionally preserves heterogeneous formats. Projection history pins the exact Data Source scopes and generations, acquisition composition, input Artifacts, optional transformation runs, projection run, retrieval Flow, output receipts, storage lineage, and integrity evidence. Input Artifacts remain provenance unless the projection emits them. See ADR-0167.

Structured Knowledge Snapshots retain exact, authorized DataSpace publications
per contribution, including their adopted revision, entity set, mapping and
members. A projection that writes new structured content pins a DataSpace
ingestion design at admission. Native Query and Describe use the appropriate
retained model. Correctable OData diagnostics cross the existing Tool and AWP
boundary without losing the error code. See [ADR-0300](../../decisions/0300-knowledge-retains-dataspace-publications.md).

Published Flow contracts use the Flow-owned `flow.contract` metadata key across resource families. Artifacts, Data Sources, and Knowledge retain ownership of their contract values and schema validation, while generic Flow tooling can discover the primary contract without family-specific metadata keys. Family qualifiers such as `knowledge.capabilities` remain separate. See ADR-0166.

The optional Crawl4AI `web.crawl` Tool owns site traversal and produces one bounded normalized corpus reference in addition to diagnostic page references. Data Source acquisition therefore does not require the target site to publish an Agentstration-specific aggregate file: the reusable `crawl4ai-web` Data Source Profile transfers the opaque corpus through StagedArtifact and Storage Flow boundaries. See ADR-0161 and ADR-0167.

Knowledge retrieval resolves the current source revision, one exact published retrieval Flow version, and the active or explicitly selected immutable Snapshot before starting a durable FlowRun. The shared `knowledge.retrieval/v1` envelope injects trusted source, operation, Snapshot, caller, and correlation data; declared `knowledge.search/v1`, `knowledge.query/v1`, and `knowledge.read/v1` capabilities determine the available source-specific Tools. REST and those governed Tools reuse the same retrieval service, which bounds results and rejects every item, citation, read range, or artifact outside the selected Snapshot. Every Workspace receives published `knowledge-projection-builtin` and `knowledge-retrieval-builtin` Flows. The projection default aggregates governed Artifact references without changing their formats, while the retrieval default provides bounded deterministic text search, query, and read over filesystem-backed Snapshot Artifacts without a model or network dependency. A source remains free to bind other compatible Flows composed from Tools, Agents, indexes, or APIs. See ADR-0154, ADR-0156, and ADR-0167.

Those source-specific Tools are dynamically described and invoked through the existing reserved internal MCP provider; Knowledge adds no parallel MCP handler or authorization system. Published Agent revisions pin the concrete members they receive, and the runtime resolves only those Tool identities before mapping them to model-callable functions. Runtime and Flow calls carry trusted Agent revision, owning Run, Flow step, logical call, physical invocation, Principal, Workspace, and correlation context into the retrieval Flow. MCP receipts retain the exact source revision, Snapshot, artifact set, retrieval Flow version, and FlowRun while transport errors suppress untrusted infrastructure details. Direct HTTP MCP remains Principal-scoped and never treats caller metadata as Agent authority. See ADR-0155.

The optional `agentstration-documentation` Bootstrap profile creates a Crawl4AI-backed Data Source and a separate Knowledge Source projection. It does not create an Agent, Entry, or source-specific Tool exposure. AEP enrollment installs the contributed `crawl4ai-web` Data Source Profile bundle at the registration's exact Instance, Tenant, or Workspace scope, protects its resources through extension-installation governance, and retains a durable bundle inventory for offline inspection.

A Flow call creates a deterministic durable child Flow Run for the parent step attempt. The child captures the resolved immutable version, parent/root causality, nesting depth, and the parent's Tenant, Workspace, Principal, interaction, and Work Task identities. AWP returns the child's pinned material to the Worker that owns the root assignment; that Worker executes the child and reports its events without offering it as an independent placement unit. Named child outputs select the parent transition. Cancellation walks the active descendant tree, and configured depth and descendant limits bound composition. Worker loss fails the active root assignment explicitly; automatic child replay or checkpoint recovery is not provided. Both local SQLite and optional PostgreSQL persist the durable child documents inside the existing Flow payload, so this integration adds no relational schema migration.

A `repeat` step reuses that child boundary for bounded iteration. Every iteration has a deterministic child identity and the parent projects the current iteration plus the ordered child identities. Its explicit `until` condition and maximum iteration count provide the loop boundary, while graph transitions remain acyclic. The last successful child output becomes the step output; earlier results remain in causal child Runs instead of accumulating unbounded parent state. See ADR-0158.

Root Flow callers share `RootFlowSubmissionService`, an Application-owned boundary distinct from child execution. It obtains Tenant, Workspace, and Principal scope from the authenticated execution context, reauthorizes submission, resolves active references to an immutable version, validates input before creating Work, and persists structured origin, caller, causation, correlation, and idempotency metadata. A caller-supplied idempotency key deterministically identifies the functional WorkItem; the root FlowRun derives from that Work identity. Submission and AWP assignment creation reuse the same idempotent root-run gateway, so concurrent queue delivery resolves the same pair. Trigger occurrences retain their existing WorkItem identifier. Execution revalidates the durable scope before observing the Run. The existing JSON Work metadata and Flow payload carry these fields, so no relational migration is required.

### Flow Run vertical

```text
Entry / Trigger / REST / Console
  -> RootFlowSubmissionService returns or recovers the WorkItem and published root Flow Run
  -> POST published Flow Run returns 202 Accepted
  -> bounded local Work and Flow queues
  -> persist the exact validated published definition snapshot
  -> traverse typed steps or execute a bounded provider-neutral orchestration through the runtime adapter
  -> persist differential events, transitions, diagnostics, usage, and failures
  -> SignalR updates with persisted replay, cancellation, global and per-Flow history
```

Flow Runs and direct agent Runtime Runs remain distinct resources and stores. A Flow Run may use an agent internally, while its public trace and lifecycle stay owned by Flow.

### Execution identities and ownership

The execution identifiers are intentionally not interchangeable:

| Identity | Owner | Lifetime | Relationship |
|---|---|---|---|
| `InteractionId` | Work | Durable user conversation | May create an initial task and later continuation executions. |
| `WorkTaskId` | Work | Durable functional task | Is the public identity of the anchor `WorkItem`; retries/continuations remain attached to it. |
| `FlowRunId` | Flow | One technical graph traversal | May be correlated to a Work task, but Flow owns its status, events, and trace. |
| Runtime Run ID | Runtime | One exact agent invocation | A direct Console/API invocation creates only this Run; a Flow may create one internally. |

Correlation never transfers ownership. Work stores functional history and results, Flow stores orchestration history, and Runtime stores agent-invocation telemetry. A retry creates a new technical Run while preserving the functional task or conversation correlation when one exists.

Within a Workspace, each durable conversation and WorkItem is owned by the authenticated principal captured from trusted server context. User-facing reads and mutations are scoped by both Workspace and owner, Tasks inherit the owner of their anchor WorkItem, and a conversation-backed WorkItem must retain the conversation owner. This user-data boundary is independent of Management resource scope and Entry visibility; public contracts expose neither an owner override nor an owner query filter. Internal execution and projection lookups remain explicit system paths. See ADR-0135.

### Declarative agent vertical

```text
PUT canonical Agentstration.Agents/agents resource
  -> validate route/body identity, schema, API version, and typed resource references
  -> compare only desired state with the stored declaration
  -> preserve generation and ETag when identical, otherwise increment generation
  -> persist through the generic SQLite control-plane store
  -> publish AgentCreated or AgentUpdated (DELETE publishes AgentDeleted)
Console save-and-apply / explicit Runtime preparation
  -> create or reuse the immutable revision for the current generation
  -> expose readiness of the execution material required by an AWP Worker
  -> do not instantiate or reconcile an Agent Runtime in the authoritative server
```

Management never constructs an `AIAgent`, resolves credentials, injects a model client, instantiates tools, or executes an agent. Immutable revisions are the provider-neutral boundary for the direct Agent definition, model profile, and tools; concrete MAF materialization occurs only in `Agentstration.Runtime.Worker.MicrosoftAgentFramework`.

### Runtime Run vertical

```text
Console / API / Work / Flow adapter
  -> POST Runtime Run returns 202 Accepted
  -> create a durable AWP assignment for an exact immutable Agent revision
  -> an independent Runtime Worker claims a fenced renewable lease
  -> the Worker materializes and executes the MAF Agent outside the server process
  -> AWP mutations persist ordered status, trace, response, tool and terminal events
  -> SSE /events with Last-Event-ID resumption
  -> terminal Run remains queryable and retry creates a new Run ID
```

An interactive console Run is owned entirely by the Runtime Plane and does not create a Work Item. Runtime Run storage is independent from Management and Work storage.

The Runtime store owns durable Worker assignments exposed through the authenticated AWP dispatch path. A Worker registers its current process session, bounded capacity, Runtime capability versions and execution-material compatibility, then performs an immediate or bounded long-poll claim. The in-memory wake signal is only an optimization: each request rechecks durable eligibility, and reconnecting Workers register again after an API restart. Claim and capacity enforcement remain atomic in SQLite and PostgreSQL. A claim creates an AssignmentAttempt bound to one Worker process session, a cryptographically random opaque token whose digest alone is stored, a monotonically increasing fencing generation, and a renewable server-time lease. Heartbeat, cancellation, terminal outcome and expiry are conditional durable transitions. Registering a replacement session interrupts former-session assignments as `worker_lost`; ownership is not transferred. The authoritative server independently reaps expired leases with the same no-retry/no-recovery policy. AWP Workers authenticate with a dedicated signed-request scheme and receive no human or general Management authority. Direct Agent Runs, Flow Runs, and direct Workplace Agent work all use this boundary; no in-process Runtime fallback is registered.

### AEP model-provider flow

```text
Local Ollama installation <--native HTTP-- autonomous Agentstration.Extensions.Ollama
Local llama-server     <--native HTTP-- autonomous Agentstration.Extensions.LlamaCpp
LocalAI server         <--native HTTP-- autonomous Agentstration.Extensions.LocalAI
AppHost --configures native endpoints--> provider extensions
   |--injects AEP extension endpoint--> Agentstration hosts
Agent modelProfile.resourceId
   -> persisted Management profile
   -> projected runtime deployment
   -> persisted Management provider (AEP URL + contribution id + options)
   -> generic AEP model provider
   -> AepChatClient : Microsoft.Extensions.AI.IChatClient
   -> Runtime.MicrosoftAgentFramework
   -> MAF AIAgent
   -> AEP HTTP/JSON or SSE
   -> selected AEP extension
      |-> Agentstration.Extensions.Ollama -> OllamaSharp -> Ollama
      |-> Agentstration.Extensions.LlamaCpp -> OpenAI-compatible/native HTTP -> llama-server
      `-> Agentstration.Extensions.LocalAI -> OpenAI-compatible/native HTTP -> LocalAI
```

The normal Web, Aspire, and provider-specific Compose compositions use the managed profile resolver. A persisted `ExtensionRegistration` is authoritative for an AEP endpoint, source, enabled state, expected identity, and transport credential. A Model Provider explicitly references that registration and selects one model-provider contribution; a Model Profile then selects the model and pins contribution-native option contracts. Runtime resolution separately selects the `aep` adapter and the contribution ID. `Deterministic` remains the explicit offline/test mode and is used by `deploy/compose/base.yml`. PairingCode and SharedKeyFile extensions announce their running endpoint and stable installation identity without knowing a Tenant or Workspace. Agentstration records an instance-level candidate, then a platform administrator assigns it to an Instance, Tenant, or Workspace scope. SharedKeyFile proves possession without transmitting its orchestrator-owned key. Aspire starts the Console and bundled development extensions concurrently, without a startup dependency in either direction, and configures each extension to use an existing local inference server. Enrollment retry coordinates authority readiness; those projects are not an enrollment allow-list, and any conforming external extension can announce. Provider-specific `deploy/compose/ollama.yml`, `llama-cpp.yml`, and `localai.yml` topologies start one inference service, its AEP extension, Utilities, and Agentstration; each extension receives an isolated orchestrator-owned SharedKeyFile volume. Model acquisition remains explicit. A shared `deploy/compose/postgresql.yml` overlay produces PostgreSQL-backed variants without duplicating provider definitions. LocalAI filters its heterogeneous catalog through `/v1/models/capabilities` and never forwards provider-owned MCP selection metadata. See ADR-0067, ADR-0091, ADR-0094, and ADR-0099.

AEP contributions declare typed `ValueRequirements` with `standard` or `secured` protection. A standard requirement may constrain bounded invariant `allowedValues`; constrained values must be supplied inline and are revalidated at configuration and invocation time. Existing `SecretBinding` values retain the logical requirement id and an explicit scoped `SecretReference`; no Secret value is part of the resource. Source versions and their published manifests remain portable because their concrete bindings live in `SourceConfiguration`. Configuration validation filters requirements by contribution, rejects unknown or duplicate bindings, and readiness checks require every declared mandatory binding. At invocation, AEP carries a bounded inline value or a one-use Secret grant; secured values still pass through `ISecretResolver` and its scope policy.

For bound AEP model calls, the host discovers the extension's `aep.secret-access` version `1.0` feature, authorizes each binding, and passes one-use requirement grants in the chat request. The extension redeems a grant through the host callback when it needs the value. The callback rechecks the consumer's scoped access, resolves through `ISecretResolver`, and returns bounded Base64 bytes without exposing Secret names. Unused grants are revoked when the invocation ends. A deployment using bindings configures `Agentstration:Aep:SecretAccess:PublicBaseUrl` as a HTTPS host URL reachable by its extensions, or a loopback HTTP URL for a same-host extension. See ADR-0121.

The in-process `ISecretCapabilityService` issues a random, single-use handle for one declared requirement after `ISecretAccessAuthorizer` checks the scoped Secret and Vault without reading the value. The handle is bound to the extension registration and identity, consumer, requirement and execution id; it expires after one minute or when its execution lifetime ends. Runtime stores only a SHA-256 digest of the handle with the binding reference and context, never a Secret value. Redemption consumes the handle atomically and calls `ISecretResolver` at that point, so deletion or revoked access fails closed. Expired handles are pruned periodically and execution cleanup can revoke them explicitly. AEP transport and extension access to this handle remain separate protocol work.

### AEP tool contribution and MCP flow

```text
Agent tool reference: Agentstration.Tools/tools/{name}
  -> persisted Tool resource (enablement, availability, schema, provider reference)
  -> persisted ToolProvider (AEP or MCP; provider enablement and connection)
  -> AEP descriptor mapping OR direct MCP tools/list
  -> MCP tools/list supplies input/output schemas and annotations
  -> official McpClientTool (Microsoft.Extensions.AI AITool)
  -> Runtime.MicrosoftAgentFramework -> MAF agent tool invocation -> MCP tools/call
```

AEP owns extension identity, presentation metadata, server declarations, and the mapping from a lightweight contribution to MCP. It deliberately carries no tool schema, invocation payload, result, or operational MCP error. MCP remains authoritative for `tools/list`, schema/annotations, `tools/call`, results, and protocol failures. Agentstration owns persistent `ToolProviderResource` and `ToolResource` documents, discovery state, assignment by canonical resource ID, enablement, and approval policy. An AEP ToolProvider pins one exact Extension Registration by namespace, name, and ownership scope; both resources and every Tool discovered from that provider are owned by the same Instance, Tenant, or Workspace scope. Disabled, missing, inherited, descendant, or identity-less registrations fail closed. Direct external MCP is a ToolProvider and does not pass through AEP. The catalog is independent of MAF; the Runtime adapter consumes its provider-neutral `IAgentTool` and reuses the official SDK's native `AITool` when available. A governed tool marked `requiresApproval` is exposed as an `ApprovalRequiredAIFunction`; MAF's external request then follows the durable `InputRequest` suspension and resume path.

Successful AEP enrollment now reconciles this governed catalog before the extension becomes available. An authenticated descriptor with Tool contributions creates an exact-scoped AEP ToolProvider bound to the enrolled Extension Registration and materializes its MCP-discovered Tools as disabled-by-default resources. Extensions without Tool contributions do not create an empty provider. Enrollment fails closed on discovery errors or identity collisions, while identical retries preserve resource UIDs and generations.

The reserved `agentstration` MCP provider is materialized in the exact Instance, Tenant or Workspace ownership scope of a `ToolDefinition`. Saving edits a draft; publication creates an immutable `ToolDefinitionVersion` and an ordinary Tool named `agentstration.<definition>.v<version>`. Typed Flow, relay and acquisition definitions retain independent publication versions. Flow-backed definitions may bind inline JSON Schema or an exact published reusable Schema; saving resolves its effective content, while discovered MCP/AEP schemas remain provider-owned and read-only. Relays pin exact source identities and contracts, bind literal/Parameter/Secret inputs, and never update consumers automatically. Flow-backed calls create or recover the root WorkItem/FlowRun through `RootFlowSubmissionService`; trusted scope never comes from Tool arguments. Durable Secret inputs retain scoped, UID-bound references through Work, Flow and step state and child Flows. Each server-side Tool attempt resolves the current value and rechecks authorization and the input contract, including after rotation or recovery; the Worker receives symbolic inputs. Validation-only relay simulation checks the source and live bindings without invoking its implementation. Usages lists exact published consumers in the owner scope and authorized descendants. Active Flow publication remains guarded against incompatible contracts. See ADR-0106, ADR-0202 and [ADR-0203](../../decisions/0203-durable-flow-inputs-retain-live-secret-references.md).

The same internal provider publishes a deliberately bounded atomic `work.notification.create` Tool and projects it as an ordinary governed Tool in each Workspace. It accepts presentation fields while Agentstration generates the unique persisted notification identity; scope and Flow/Tool causality come only from the trusted execution context. A reusable delivery Flow maps its stable contract to that Tool; parents call the delivery Flow, and a contract-compatible active version can instead map to Slack, Teams, email, or another MCP provider without changing them. There is no notification-specific graph step or channel resource. See ADR-0107.

Agentstration-owned internal Tools and Workspace-authored ToolDefinitions expose two complementary Agent-facing contracts. `Tool.Description` concisely explains the concrete capability, when to use it, and major functional restrictions; it must not repeat the property/type/required list. `InputSchema` defines the model-controlled invocation arguments, including representable deterministic validation constraints (`required`, lengths, patterns, and `additionalProperties`) and property descriptions for semantics or restrictions JSON Schema cannot express. Authors must compare both Tool-level and downstream application/domain validation with the exposed schema and keep Flow-backed ToolDefinition and published Flow schemas identical. Tenant, Workspace, Principal, Run, Flow step, correlation, authorization, and credential context remain trusted execution data, never model-controlled arguments. Provider-owned external MCP contracts are outside this responsibility.

Agents may declare reusable input and output Schema bindings as authoring and composition contracts. The effective JSON Schemas and binding provenance are frozen into each immutable Agent revision and contribute to its definition hash. The provider-neutral runtime request and result remain text values; no runtime adapter is required to understand reusable Schema resources.

Discovery is performed on provider create/update and by an explicit refresh operation. It materializes new tools as disabled, updates provider-owned metadata while preserving administrator enablement, marks disappeared tools unavailable without deleting them, and restores availability if they reappear. Runtime usability requires provider enabled, tool enabled, tool available, and an Agent assignment.

Extension endpoints are resolved from `Agentstration:Extensions:{extensionId}:Endpoint`, Aspire connection strings named `*-extension`, and workspace-owned `ExtensionRegistration` Management resources. The Extensions inventory treats enabled registrations as discovery candidates and does not scan the local network. Manual registrations have their own ETag-protected CRUD surface and can be disabled without being deleted. Relative MCP endpoints in AEP discovery are resolved against that extension base URL; absolute endpoints must use HTTP(S). The earlier AEP chat `AepToolDefinition`, `AepToolCall`, and `AepToolResult` contracts describe model-provider function-calling exchange only and are not an operational extension-tool protocol.

Extension source discovery remains a compatibility operation for configuration- or Aspire-backed registrations. `Agentstration:Extensions:DiscoverOnStartup` defaults to `false` and no checked-in endpoint catalog is required: PairingCode and SharedKeyFile registrations originate from extension announcements. When explicitly enabled, compatibility discovery runs once after persistence initialization and once after declarative bootstrap to cover a newly initialized instance.

The compatibility synchronization is internal and has no Console action or public HTTP command. When explicitly enabled, it re-enumerates `Agentstration:Extensions` configuration and Aspire `ConnectionStrings`, validates HTTP(S) endpoints, and synchronizes stable read-only registrations. It neither starts extension processes nor probes arbitrary addresses.

Option migrations remain explicit Management operations. Extensions publish directed migration edges and execute the semantic transformations; the AEP server validates every step, while Agentstration independently validates the returned target envelope. Preview never writes, and apply reruns the migration against current persisted values before an ETag-protected Model Profile update.

Model profiles, providers, and bounded provider observations are persisted as Models-family Control Plane resources. Model Providers and their governed `Model` observations are Instance-owned; a Model inherits its provider namespace and exact ownership scope and is identified for reconciliation by Model Provider UID plus exact external model identifier. Runtime Profiles are also Instance-owned. Model Profiles may be Instance-, Tenant-, or Workspace-owned and require an exact ADR-0172 `use` grant before consuming protected ancestor infrastructure. Agent definitions and immutable revisions use the same three-scope ownership hierarchy. Publication pins the exact Model Profile, Runtime Profile, direct Tool, and ToolSet evidence; Flow publication likewise pins each static Agent scope and revision, and runtime resolution rejects stale pins instead of rebinding through the invocation Workspace. Explicit authorized refresh reconciles observations; GET operations use the retained inventory and do not invoke discovery or write. Missing and failed observations preserve the last valid typed specification. A Model Provider may own bounded, exact-identifier `ModelSpecificationOverride` values; they share the provider revision and ETag rather than becoming independent resources. The observed, override and effective specifications remain separate, and runtime resolution uses the effective model level before intersecting provider, adapter and runtime capabilities. The internal deployment configuration used by the runtime resolver is projected from the stored profile; it is not a separate public resource. Provider writes validate adapter type, endpoint shape, native options and override targets without requiring model inference. Provider deletion queries exact profile references and fails while usages remain; deleting an unused provider also removes its owned Model inventory. Profile deletion applies the equivalent rule to exact agent references. See ADR-0137, ADR-0138, ADR-0177, and ADR-0178.

The Interactive Server console consumes these same HTTP contracts through dedicated model-management clients. `/modelproviders` manages provider declarations and presents connectivity, dynamic discovery, and profile usages. `/modelprofiles` manages canonical inference resources (`generation`, `reasoning`, `output`, and provider-keyed options) with ETags and usage protection. Its provider-options editor is generated from the live extension's exact versioned schema: new values use the preferred contract, persisted values remain pinned, and unavailable or mismatched contracts fall back to explicit raw JSON editing. `/runtimeprofiles` independently manages session, tool invocation, streaming defaults, and runtime-keyed options; deployments must reference an existing canonical runtime-profile resource ID. The reusable agent picker emits only the canonical model-profile resource ID, while agent details query `/api/agents/{name}/model` to keep declared and resolved configuration visually and structurally distinct.

Model behavior and runtime behavior are now separate canonical categories. `ModelProfileResource` carries `generation`, `reasoning`, `output`, and provider-keyed `providerOptions`; each provider-native value pins an immutable AEP option-set version and schema digest. `RuntimeProfileResource` carries session/tool/streaming defaults and runtime-keyed `runtimeOptions`. `AgentDeployment` records the resolved agent and model-profile references alongside the runtime-profile reference. Runtime option layers are merged by category from provider/model defaults through profile, agent, runtime, Work/Flow, and explicit execution override, then validated as one effective configuration.

Runtime adapters expose normalized `AgentExecutionEvent` values rather than MAF updates. Resolution carries dynamically observed provider and selected-model capabilities with the client. Before invocation, effective capability resolution intersects provider, selected model, runtime, and concrete adapter support and preserves `Unsupported`, `Native`, `Emulated`, or `Partial`. The MAF adapter maps canonical options to `ChatOptions`; each AEP extension validates and maps only its own native options. See ADR-0017 and ADR-0061.

Agent CRUD and Agent Runner always use canonical Management and Runtime HTTP clients, independently of simulated dashboard projections. Before enabling Run the console combines `/api/agents/{name}/model` with `/api/runtime/agents/{name}/readiness`. Save-and-apply or explicit preparation calls `/prepare`, which creates or reuses only the current immutable revision. At execution time an external Worker receives the exact material through AWP, resolves the current model profile through the narrow Worker API, merges the supported overrides (`temperature`, `maxOutputTokens`), and records the actual provider, model, effective options, Worker, session, and attempt on the durable Run.

## Observability

Activity sources exist for Work, Flow Runs, Runtime Runs, Microsoft Agent Framework agents, and resolved model chat clients. A Runtime Run span carries the run, agent, generation, deployment, origin, and model-profile correlation identifiers. Its MAF `invoke_agent` span contains the provider-neutral agent execution, and its GenAI child span represents the effective request made through `IChatClient`; the existing `HttpClient` instrumentation remains the network-level child span.

MAF and model-client telemetry follows the OpenTelemetry GenAI conventions and is enabled by `Observability:GenAI:Enabled`, which defaults to `true`. OpenTelemetry sensitive-data capture is explicitly disabled in code: raw documents, prompts, responses, tool arguments, tool results, credentials, and authorization headers are not emitted by the normal telemetry pipeline. Operational logs use scopes carrying the Run and agent identifiers and export through OTLP alongside traces and metrics when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Aspire supplies the local dashboard endpoint.

`Observability:GenAI:HttpPayloadCapture` remains a separate, Development-only diagnostic boundary for the legacy OpenAI-compatible model pipeline and the AEP model-provider client. When explicitly enabled, the AEP capture records the bounded, redacted protocol request immediately before it leaves Agentstration, including the system message derived from agent instructions. The out-of-process extension does not capture its provider-native request by default. Normal AEP `HttpClient` instrumentation records network telemetry without prompts, responses, tool arguments, credentials, or authorization headers.

## Identity, tenancy, and local bootstrap

The Management boundary persists a `Tenant -> Workspace` hierarchy and a global `User -> TenantMembership -> RoleAssignment -> RoleDefinition` authorization model. A separate `ResourceScopes` hierarchy represents instance, tenant, and workspace ownership. Every Management resource row has one immutable `ScopeId` foreign key; tenant and workspace columns are not duplicated on resource rows or in the public resource envelope. Creating a Tenant or Workspace creates its scope in the same transaction. Exact-scope operations are distinct from descendant-visible enumeration: visibility flows only from instance to tenant to that tenant's workspaces, and homonymous resources are never merged, shadowed, or overridden. Request contexts constrain reads and writes to their authorized scope; unrestricted system enumeration remains explicit. Reusable resources can carry a separate exact-resource access-policy overlay with independent ETag concurrency, `discover` and `use` actions, exact or explicitly propagated descendant grants, and default-deny evaluation outside the owner scope. Secret and Vault descendant grants are persisted through this generic overlay while their existing contracts retain a compatibility projection; their functional use evaluates the overlay afresh. Parameter references remain exact and their current embedded policy is resolved afresh for every functional invocation pending the resource-family adoption increment. Visibility or a resource reference alone never grants use. See ADR-0079, [ADR-0119 — descendant-use grants](../../decisions/0119-descendant-use-grants-for-secrets-and-vaults.md), and [ADR-0172 — resource access overlay](../../decisions/0172-resource-access-is-a-local-administrative-overlay.md).

Administrative execution uses protected operational topology rather than an arbitrary business Workspace or a parallel non-Workspace execution store. One reserved system Tenant owns the Instance operations Workspace, and every ordinary Tenant owns exactly one Tenant operations Workspace. Their identities are generated and persisted; semantic `TenantKind` and `WorkspaceKind` values, never hard-coded GUIDs, identify the topology. Startup and Tenant creation reconcile these real Workspaces idempotently. The Console's Instance and Tenant contexts route to their corresponding operational Workspace, while operational Workspaces are excluded from ordinary business Workspace choices and membership administration. Durable execution state remains Workspace-owned; referenced definitions retain their independent Instance or Tenant scope. See ADR-0184 and ADR-0185.

The default Development launch profiles enable the ordered `development` profile from the declarative bootstrap catalog and create the `admin / admin` fixture, Tenant `dev`, Workspace `default`, and the Principal's default navigation context. Initial bootstrap activation is independent from catalog availability. A PlatformAdmin-only Bootstrap profiles view composes compatible catalog profiles, previews their state-aware effects, explicitly targets a Tenant or Workspace when required, resolves typed profile bindings, and applies them with durable per-resource history. Instance profiles create shared Model Providers and Runtime Profiles; Model Profiles follow their Instance, Tenant, or Workspace profile target; narrower profiles create their consumers only after explicit ancestor-access grants exist. Workspace profiles may install a local Pack archive, whose resources remain Pack-managed and immutable through ordinary editing, or directly create editable Workspace resources such as Model Profiles, Agents, Flows, and Entries. Direct manifests can use profile bindings to select existing or earlier-planned resources without embedding environment-specific names. In Local mode, a fresh instance can instead expose a one-time Web bootstrap that asks for the first account and initial topology. The Platform administrator grant is global: it creates no Tenant or Workspace membership and authorizes every active current or future Workspace. The default context selects navigation only; ordinary Principals still require memberships and scoped roles. No non-Development credential or topology is implicit. The request pipeline resolves the authenticated identity, validates the exact Instance, Tenant, or Workspace selection stored in an HTTP-only cookie, resolves the protected operational Workspace when required, and installs both the logical and physical coordinates as the ambient request context. A global fallback policy requires authentication; only health, bootstrap, authentication entry points, the corresponding Razor Pages, and their static assets are explicitly anonymous. HTTP APIs declare contextual RBAC policies, while MCP tool calls require `runs/execute` and both Workplace and Flow Run SignalR hubs require `runs/read`. Principal-scoped presentation preferences are stored separately from credentials and Workspace authorization; Console and Workplace share the persisted theme and initial context preferences. The Console exposes one hierarchical context selector plus General, Workspaces, Members, Access Control, PlatformAdmin-only Bootstrap profiles, and Security audit views. Platform administration can be transferred explicitly to another active Principal; self-revocation, self-disable, and removal of the last active administrator are rejected. Platform administrators can also link exact OIDC `(Issuer, Subject)` pairs to existing human Principals without email matching or provider-specific types. Authentication and authorization mutations append structured identifier-only events to the Management Control Plane. Management HTTP routes use `/api/...`; scope comes from the authorized context. See ADR-0042, ADR-0045, ADR-0046, ADR-0047, ADR-0049, ADR-0074, ADR-0075, ADR-0076, ADR-0077, ADR-0177, ADR-0184, and ADR-0185.

SQLite schema evolution remains reset-only before the first release: existing generated databases are not altered or backfilled and must be deleted and reseeded, including databases created before the resource-access-policy overlay table. See ADR-0050 and ADR-0172.

## Implementation plan

1. **Delivered foundation:** solution conventions, explicit module boundaries, API/UI/MCP infrastructure, OTel, Aspire, and tests.
2. **Delivered management vertical:** direct agent definitions, deterministic compilation, immutable revisions, SQLite control-plane storage, deployments, ETags, concise REST API, and pagination.
3. **Delivered runtime vertical:** isolated Microsoft Agent Framework adapter hosted only by independent Runtime Workers, durable AWP placement and fencing, single-agent routing, execution, and standalone sample data.
4. **Retired legacy vertical:** the historical content ingestion, memory search and Mission monitoring stack was removed after the Management, Work, Flow, Runtime and Trigger modules superseded its responsibilities. See ADR-0071.
5. **Delivered Work vertical:** domain-controlled lifecycle, typed identifiers, interactions, idempotent Runtime events, independent SQLite persistence, local execution gateway, canonical REST API, metrics, traces, and tests.
6. **Delivered Flow authoring vertical:** independent projects, a finite typed graph vocabulary including the generic Flow-call authoring primitive, draft revisions and ETags, structural/resource/expression/schema/dependency validation, YAML/JSON source, immutable publication, visual authoring, Work references, OpenAPI, and SQLite.
7. **Delivered Flow Runtime vertical:** durable FlowRun contracts and event history, immutable draft/published snapshots, bounded sequential typed-graph execution, input validation, cancellation, SignalR replay, telemetry, and the Flow-centered console.
8. **Next Work increment:** durable execution dispatch/recovery, requester authorization, external artifact storage, cancel propagation, and retry/relaunch operations.
9. **Delivered Runtime Run increment:** durable Run resources and AWP assignments, exact agent-generation resolution, SQLite history, SSE observation, cancellation, retry, Worker placement, and Agent Runner console.
10. **Next management increment:** durable long-running operations, manifest importer, model/tool/connection/identity providers, and management authentication.
11. **Next runtime increment:** richer provider-native tool telemetry, session storage, tool catalog policies, revision traffic splitting, dedicated process/container and remote endpoint adapters.
12. **Delivered local model-provider increment:** provider-neutral resolver, the former in-process OllamaSharp adapter, Aspire-provisioned Ollama/model volume, Runner integration, development diagnostic, and offline tests; its adapter placement is superseded by AEP V1.
13. **Delivered declared model resolution increment:** agent profile reference to profile/deployment/provider resolution, async `IChatClient` resolution, MAF materialization, resolved model Run metadata, and boundary tests.
14. **Delivered model management API increment:** provider and profile CRUD with ETags, dynamic discovery/status/models, filters, usages, resolution, agent model expansion, Problem Details, and deletion protection.
15. **Delivered model management UI increment:** provider and profile CRUD, connection testing, dynamic model inspection, ETag conflict recovery, usage-aware deletion, reusable agent profile picker, and declared-versus-resolved agent model details.
16. **Delivered real Agent Runner invocation increment:** canonical Runner clients, exact-generation readiness/preparation, per-run profile resolution, dynamic Ollama model selection, effective generation options, and durable resolved-model metadata.
17. **Delivered AEP V1 increment:** technology-neutral protocol contracts, reusable client/server framework, Microsoft.Extensions.AI adapter, out-of-process Ollama extension, Aspire orchestration, SSE streaming, discovery/version checks, and offline boundary tests.
18. **Delivered AEP Tool Contributions increment:** schema-free AEP mappings to one or more MCP servers, persisted ToolProvider/Tool resources, an official-SDK Tool Catalog, direct external MCP support, and native MAF tool adaptation.
19. **Delivered Tool Provider governance increment:** persistent AEP/MCP providers, STDIO and Streamable HTTP, manual discovery with durable diffs, secure-default Tool materialization, Console governance, Agent selection, and deterministic AEP utilities.
20. **Delivered Pack distribution increment:** Packs are versioned Management/distribution artifacts above ordinary resources, never execution primitives; local ZIP validation, namespace-scoped coordinated installation, provenance, inventory, compensation, and safe uninstall are executable offline.
21. **Delivered Pack authoring increment:** newly installed sources are content-addressed, installed Packs can be forked into workspace-owned Pack Projects, source and fork coexist in identity-derived namespaces, unchanged revisions build identical immutable archives, and stored builds can be previewed, downloaded, installed, or explicitly reinstalled in the current Workspace without a download/upload loop. Pack Flows preserve editable graph definitions.
22. **Delivered Pack bindings increment:** Pack manifests declare logical Model Profile, Model Provider, Runtime Profile, and Secret requirements; installation resolves them to namespaced workspace resources without copying Secret values, and selections persist by Pack identity across uninstall and reinstall. The immutable execution revision pins the Runtime Profile selected for a Pack Agent. See ADR-0066 and ADR-0168.
23. **Delivered Pack composition increment:** the Console catalogs current workspace resources, previews the complete Entry/Flow/Agent dependency closure, converts environment-specific Model Profile references into logical bindings, and creates a validated immutable Pack Project source snapshot without mutating the selected resources.
24. **Delivered durable interactive execution increment:** Flow Runs persist exact participant revision/deployment bindings and opaque runtime checkpoints, expose durable input requests through REST and Workplace pending actions, recover through at-least-once leases, expire unanswered requests, and protect live revisions with impact-aware normal and forced purge operations. See ADR-0054.
25. **Delivered governed Tool lifecycle projection:** the provider-neutral Tool execution pipeline emits started/completed/failed-or-cancelled facts. Runtime Runs project one `RuntimeToolCall` per logical call with physical attempt identity and count; Flow Runs append the same lifecycle to their durable journal. Arguments and results remain excluded from durable projections by default. See ADR-0055.
26. **Delivered local Tool execution hook chain:** locally registered provider-neutral guards execute in stable order before invocation, may allow or deny without mutating payloads, unwind terminal notifications in reverse order, and classify denial/hook/provider/cancellation outcomes. Every physical at-least-once attempt re-executes the chain. See ADR-0056.
27. **Delivered workspace-configurable Tool guard increment:** canonical `ToolExecutionHook` resources expose namespaced ETag CRUD and select built-in Runtime handlers by Tool, Tool Provider and Agent within the current Tenant/Workspace. The first bounded handler is `deny`; arbitrary code, scripts and remote hooks are not accepted. See ADR-0057.
28. **Delivered durable Tool governance trace:** every physical Tool attempt records the ordered hook identities, Management resource generations and allow/deny/failure decisions before provider invocation. Runtime and Flow journals retain per-attempt facts without arguments or results; failure to project the decision prevents the provider call. See ADR-0058.
29. **Delivered Tool governance audit read API:** `GET /api/tool-governance/{runtime|flow}/{runId}` reads the current Workspace's existing durable journal with an `afterSequence` cursor, bounded `limit`, and exact Tool call, physical invocation, Tool, Hook, HookResource generation and decision filters. The safe default response exposes invocation and policy identities without provider results or denial messages.
30. **Delivered Tool governance Console view:** Runtime and Flow Run details link to a Run-scoped audit page. Runtime links preserve the logical `ToolCallId` and physical `InvocationId`; operators can filter and paginate the evaluated Hook chain, resource generation, order, decision and stable code.
31. **Delivered opt-in Tool argument retention:** `Agentstration:ToolExecution:PersistArguments` defaults to `false`. Manual Runtime Runs expose an immutable tri-state override (`inherit`, `retain`, `do not retain`); retries preserve it. When effective, provider-neutral arguments are copied into the durable lifecycle projection, bounded by the host `MaximumArgumentsLength`, and shown on the Tool Governance view. Provider results remain excluded. See ADR-0059.
32. **Delivered Entry-driven Workplace presentation increment:** Entry configures participant, progress, Task, and Result presentation while Workplace composes existing durable Work primitives into one conversation timeline. Flow and Runtime remain presentation-neutral. See ADR-0060.
33. **Delivered Source Provider binding increment:** immutable Source Versions declare logical provider roles while same-scope mutable Source configuration selects exact Source Providers visible from its instance, tenant, or workspace scope. ETag-protected APIs expose explicit unresolved, unavailable, incompatible, ready, and stale-selection states for a requested Source Version without automatic provider selection. See ADR-0084 and ADR-0102.
34. **Delivered Source Channel snapshot increment:** a manual refresh resolves a ready AEP binding, materializes the exact bounded revision into content-addressed storage, and publishes immutable same-scope snapshot metadata with exact provider provenance. Unchanged revisions reuse their pin, failed refreshes retain the last usable snapshot, and locale selection remains downstream of pinning. See ADR-0085.
35. **Delivered Source catalog discovery increment:** explicitly declared Bootstrap and Pack catalogs are read only from a pinned snapshot through descendant-only paths and without archive extraction. Bootstrap variants use canonical locales, exact-or-explicit-default selection, autonomous profile descriptors, and invariant profile names, scopes, and bindings. Query results retain exact Source, version, Channel, snapshot, digest, catalog, locale, and path provenance. See ADR-0086.
36. **Delivered Source Channel compatibility increment:** every Channel declares an inclusive minimum and optional exclusive maximum Agentstration Semantic Version. Status is recalculated from the running product version as compatible, incompatible, or unknown; refresh and catalog consumption fail closed without deleting retained snapshots. Compatibility applies uniformly to every catalog and locale variant. See ADR-0087.
37. **Delivered optional Source verification increment:** a bounded lazily loaded static index can match an immutable Source Version by exact identity, opaque version, and canonical manifest digest. Channel evidence independently matches an exact revision and complete snapshot digest; URLs, domains, publisher declarations, and locales never establish trust. Missing or failed index access leaves Agentstration usable offline and never invalidates retained local state. See ADR-0088.
38. **Delivered Source Bootstrap application increment:** a compatible pinned Source catalog entry and exact locale variant are adapted into the existing administrative Bootstrap preview and application pipeline. Confirmation pins version, Channel Snapshot, catalog, entry, locale, path, target, and bindings in one digest; successful history retains complete Source and provider provenance while local Bootstrap remains unchanged. See ADR-0089.
39. **Delivered Source Provider administration increment:** Platform administrators explicitly configure instance-, tenant-, or workspace-owned Source Providers from visible AEP contributions through ETag-protected APIs and the Console. Observed status and Source-binding usages remain visible, referenced providers cannot be deleted, and Source binding edits never select a provider implicitly. See ADR-0081, ADR-0084, and ADR-0102.
40. **Delivered Source Pack installation increment:** the Pack family resolves compatible Pack catalog entries from an exact pinned Source snapshot through provider-neutral Source content ports, then previews and installs them through the existing Pack lifecycle. Confirmation supplies a digest over the complete pin, Pack identity, bindings, target, options, and conflict state; the server rebuilds the preview and rejects stale confirmation. `PackCatalog` schemas and handlers belong to Packs, Sources never reference Pack assemblies, complete Source and Pack provenance is retained independently, and local archive installation remains unchanged. See ADR-0095.
41. **Delivered independent Source and Channel refresh increment:** mutable local policies schedule Source-definition HTTP fetch and per-Channel materialization independently, with disabled offline defaults, exact Channel overrides, conditional requests, deterministic jitter, bounded timeout and retry/backoff, persisted observed outcomes, and keyed concurrency. Compatibility-unknown or incompatible Channels are skipped without losing their last snapshot; Registry refresh remains a separate concern. See ADR-0097.
42. **Delivered Source registry lifecycle increment:** Platform administrators manage independent official, community, and private Registry endpoints as instance-owned, ETag-protected registrations with explicit trust, network, authentication, refresh, and cache policies. Opt-in periodic refresh reuses the Source scheduling worker with persisted timeout/backoff/jitter, last-known-good, staleness, recovery, and bounded cache-retention state. Credentials remain instance-scoped Secret references resolved only for same-origin requests, while deletion preserves retained observations for provenance. See ADR-0098 and ADR-0101.
43. **Delivered Source registry trust increment:** Registry origin, publisher assertion, exact SourceVersion verification, and Snapshot verification remain independent decisions. Current trust is recalculated from local registration policy and immutable cached observations; revocation and conflicting accepted digests fail closed, while every contributing observation remains exposed as provenance. Agentstration-owned HTTPS host classification is informational, and only the stable built-in official registration receives official-origin classification. See ADR-0103.
44. **Delivered Source registry discovery/import increment:** Platform administrators can search and page a deterministic merge of current compatible Registry shards, inspect every equal or conflicting observation, and import one exact retained observation. The selected manifest alone is fetched and revalidated for origin, identity, opaque version, and canonical digest before the normal immutable Source import runs. SourceVersion and downstream Pack provenance retain the Registry registration, observation, index/shard evidence, validators, publisher assertion, and trust snapshot; no Channel is materialized and `latest` remains shard-local. See ADR-0104.
45. **Delivered Flow-backed ToolDefinition increment:** namespaced Workspace ETag CRUD, Console authoring, published-Flow contract guards, reserved internal MCP provider projection, dynamic MCP publication, governed Agent assignment, bounded root Flow invocation, deterministic replay, and operation receipts. See ADR-0106.
46. **Delivered reusable notification Flow increment:** bounded internal `work.notification.create` MCP Tool, ordinary Tool projection and governance, Workspace-scoped deterministic delivery, causal receipts, and samples composing parent → delivery Flow → terminal Tool. See ADR-0107.
47. **Delivered composable Flow Run diagnostics increment:** bounded Workspace-scoped causal projection from invocation origin through nested Flow Runs, Agent steps, logical Tool calls, physical attempts and governance deep links, without duplicating execution state or exposing sensitive payloads. See ADR-0108.
48. **Delivered shared Entry exposure increment:** Workspace-owned Entries declare a versioned Workplace/Console exposure policy and optional owning-space or Tenant-home Workplace placement. Discovery rechecks per-Workspace authorization and invocation remains inside the Entry owner's Workspace execution boundary. See ADR-0113.
49. **Delivered Console Entry discovery increment:** the canonical Work API and typed Console client discover Console-targeted Entries with owner-Workspace isolation, presentation metadata, pinned Flow binding, and deterministic executable, disabled, or unavailable readiness. Submission rechecks the same readiness without introducing a Console-only resolver or bypassing the incomplete BFF delegation boundary. See ADR-0114.
50. **Delivered Console BFF local-session increment:** the independent Console terminates local login, stores authentication tickets and selected context behind opaque secure cookies, enforces idle and absolute expiry, and revalidates current Principal and Workspace access through workload-authenticated private identity operations. The default in-memory store preserves the offline single-replica profile behind an explicit scalable-store boundary. External login awaits #204. See ADR-0115.
51. **Delivered local Console API delegation increment:** the BFF obtains short-lived RS256 tokens from private identity operations after revalidating an active local session, attaches them only to configured API origins, and selects separate Management, Work, Flow, and Runtime audiences. API requests verify current Principal, scope and permissions. The signing key can rotate with previous public keys retained through the token lifetime. External OIDC delegation awaits #204 and #211. See ADR-0116.
52. **Delivered Model inspection increment:** the Console reads the canonical retained `Model` resource and its provider-owned effective projection through typed clients, presents a localized friendly overview with property provenance, and serializes only the persisted observation in a copyable read-only YAML tab. Opening the detail route performs no discovery or mutation.
53. **Delivered Console Model discovery lifecycle increment:** creating a Model Provider in the Console persists the declaration before attempting initial discovery, reports failure without rolling back the resource, and exposes an explicit refresh action with reconciliation counts. Read paths remain side-effect free.
54. **Delivered Console Entry fallback increment:** Entry exposure may designate the fallback Console presentation role. The command palette keeps authorized page, command, and resource matches ahead of explicit Entry fallbacks, preserves the exact query, and offers every discovered executable fallback Entry for explicit selection. See ADR-0140.
55. **Delivered generic Console Entry interaction increment:** the owner-Workspace route reuses canonical discovery, the shared Entry renderer, durable Interaction/Task state, continuation and pending-action contracts, cancellation, artifacts, realtime refresh, and replay. An initial palette query is submitted only when the Entry contract is unambiguous and otherwise remains a prefilled value. See ADR-0141.
56. **Delivered Console conversation browsing increment:** a permission-aware navigation destination projects the current Principal's bounded durable Interaction list in the selected Workspace, filters it through canonical executable Console Entry discovery, and resumes the owner-scoped generic interaction route without copying conversation state. See ADR-0142.
57. **Delivered durable instance initialization increment:** startup mutations are coordinated by a versioned instance-scoped lease with expiry and fencing, readiness follows durable completion, built-in Workspace resources are provisioned before activation, and catalog reads remain side-effect free. See ADR-0143.
58. **Delivered optional Crawl4AI acquisition increment:** an autonomous AEP extension contributes governed page-fetch, bounded-crawl, extraction, chunked temporary-content read, and deletion Tools. Explicit network and payload policies protect acquisition, while Flow composition transfers opaque temporary references into governed StagedArtifacts without coupling Knowledge to Crawl4AI. When explicitly enabled, Aspire can provision a pinned, authenticated, least-privilege Crawl4AI container or connect the extension to an operator-managed external service. See ADR-0157.
59. **Delivered bounded Flow repetition increment:** a provider-neutral `repeat` step composes one published child Flow per iteration, persists restart-safe progress and deterministic child identities, enforces an explicit iteration limit, and includes every iteration in causal diagnostics without allowing arbitrary graph cycles. See ADR-0158.
60. **Delivered durable Runtime Worker assignment increment:** SQLite and PostgreSQL persist atomic compatible claims, AssignmentAttempts, opaque-token digests, Worker/session ownership, renewable server-time leases, fencing generations, cancellation intent and idempotent terminal Event IDs. A control-plane reaper interrupts expired attempts and terminally fails their Runs as `worker_lost` without retry or recovery. See ADR-0168.
61. **Delivered pull-based AWP dispatch increment:** authenticated Worker sessions register independent capacity and compatibility, discover pre-existing durable work through immediate or bounded long-poll claims, renew ownership through AWP heartbeat, and interrupt former-session assignments without transferring ownership. Process-local wake signals are best-effort only; durable assignment state remains authoritative. See ADR-0168.
62. **Delivered governed AWP streaming increment:** independent Workers consume actual `IChatClient` streaming updates through authenticated assignment-scoped `POST` plus `text/event-stream`. Provider-neutral typed events carry ordered text deltas, Tool-call argument deltas, Tool results, usage and explicit completion/failure under one stream identity. The full stream remains protected by Workspace scope, Worker session, AssignmentAttempt ownership, lease cancellation and fencing; bounded framing and strict client validation reject truncated, oversized or reordered streams. The technical mechanics align with OpenAI Responses streaming conventions without exposing an OpenAI-compatible facade or moving model selection into the Worker.

## ADR catalog

- ADR-0001: modular monolith first
- ADR-0002: local JSON default and PostgreSQL target
- ADR-0003: Microsoft.Extensions.AI boundary and Agent Framework adapter
- ADR-0004: standalone scheduler before Quartz
- ADR-0005: one application service layer for REST, UI, and MCP
- ADR-0009: independent Work Plane with local Runtime dispatch
- ADR-0010: independent Flow definition module
- ADR-0011: dedicated Management module
- ADR-0012: durable Runtime Run resource and observable execution
- ADR-0013: model-provider boundary and local Ollama adapter
- ADR-0014: configuration-backed model resolution into MAF
- ADR-0015: persisted model profiles and read-only provider APIs
- ADR-0016: real model invocation from Agent Runner
- ADR-0017: canonical runtime, model options, and effective capabilities
- ADR-0018: persisted model-provider declarations and dynamic clients
- ADR-0019: Flow-owned Run resource and execution console
- ADR-0020: Workplace Entry, Interaction, and Task vertical
- ADR-0021: standalone Workplace and Work API hosts
- ADR-0022: Interaction as durable conversation and FlowRun continuation
- ADR-0023: Console supervision of WorkTasks through Work API
- ADR-0049: Workplace Dashboards own Entry composition
- ADR-0024: Entries always target executable Flows
- ADR-0026: out-of-process model-provider extensions through AEP
- ADR-0027: AEP tool contributions resolve to MCP
- ADR-0028: Tool Providers materialize a governed catalog
- ADR-0029: Aspire consumes an existing local Ollama installation
- ADR-0030: AEP is an autonomous SDK and Inspector repository
- ADR-0031: Agentstration-native declarative resource envelope
- ADR-0032: one authoritative standalone server
- ADR-0033: canonical names and explicit execution identities
- ADR-0034: MAF Flow orchestration behind the runtime adapter
- ADR-0035: explicit resource namespaces
- ADR-0036: runtime resolution and control-plane hardening
- ADR-0037: Packs are Management and distribution artifacts
- ADR-0038: Pack Projects retain sources and produce local immutable builds
- ADR-0042: authentication and authorization boundaries
- ADR-0043: trusted Console API session propagation
- ADR-0044: durable Identity schema and Data Protection key material
- ADR-0051: Pack Projects can originate from reviewed workspace snapshots
- ADR-0045: append-only Management security audit
- ADR-0046: transferable Platform administration
- ADR-0047: explicit external identity links
- ADR-0048: durable Flow Run execution scope
- ADR-0050: explicit background Control Plane access
- ADR-0052: Pack composition distinguishes contained model configuration from bindings
- ADR-0053: Workspace scope is part of durable identity
- ADR-0054: durable interactive Flow execution and exact runtime identity
- ADR-0055: Agentstration-owned Tool execution boundary
- ADR-0056: ordered Runtime guards for Tool execution
- ADR-0057: workspace-scoped Tool Hook resources select built-in Runtime handlers
- ADR-0058: Tool governance decisions are traced per physical attempt
- ADR-0059: Tool arguments require explicit bounded retention
- ADR-0060: Entry owns Workplace execution presentation
- ADR-0113: Entry exposure separates ownership from presentation
- ADR-0114: Console Entry discovery projects canonical execution readiness
- ADR-0140: Console command fallback is a presentation role
- ADR-0141: Console Entry interactions reuse durable Work
- ADR-0142: Console conversation browsing projects durable Interactions
- ADR-0143: instance initialization uses a durable fenced lease
- ADR-0061: llama.cpp AEP provider and effective capability resolution
- ADR-0062: immutable versioned extension option contracts
- ADR-0081: Source Providers are bounded AEP contributions
- ADR-0082: Sources have immutable versioned definitions
- ADR-0083: Git Source Provider pins and archives exact commits
- ADR-0084: Source Provider bindings are local version-aware configuration
- ADR-0085: Source Channel snapshots pin provider provenance
- ADR-0095: Source Pack installation reuses the Pack lifecycle
- ADR-0097: Source and Channel refresh are scheduled independently
- ADR-0098: Source registry registrations are instance-owned policies
- ADR-0101: Source registry refresh joins the shared local scheduling lifecycle
- ADR-0103: Source registry trust evaluates independent evidence dimensions
- ADR-0104: Source registry discovery imports retained observations exactly
- ADR-0086: Source catalogs resolve inside pinned snapshots
- ADR-0087: Source Channel compatibility uses Semantic Version intervals
- ADR-0088: Source verification binds exact definitions and snapshots
- ADR-0089: Source Bootstrap profiles reuse administrative applications
- ADR-0102: Source Providers follow hierarchical resource visibility
- ADR-0105: Flows compose reusable Flows and governed Tools
- ADR-0106: ToolDefinitions publish Flow-backed MCP Tools
- [ADR-0202 — independent governed ToolDefinition relay versions](../../decisions/0202-tool-definitions-publish-independent-governed-relay-versions.md), extending ADR-0106 with typed variants, immutable publications and explicit adoption; see the [relay contract and acquisition boundary](../../reference/tool-relays.md)
- ADR-0107: notification channels are delivery Flows
- ADR-0108: Flow Run causality is a bounded read model
- [ADR-0117 — product-owned reusable browser journeys](../../decisions/0117-product-owned-browser-journeys.md)
- [ADR-0118 — dedicated Workspaces for browser campaign data isolation](../../decisions/0118-browser-campaigns-use-dedicated-workspaces.md)
- [ADR-0157 — Crawl4AI web acquisition is an AEP Tool Provider](../../decisions/0157-crawl4ai-web-acquisition-is-an-aep-tool-provider.md)
- [ADR-0161 — Web crawlers produce bounded aggregate content](../../decisions/0161-web-crawlers-produce-bounded-aggregate-content.md)

## Retained Knowledge output

Knowledge composition accepts native Data Source datasets when an exact output
Storage and narrowing rule are selected. The existing transformation/projection
Flows execute through Runtime/AWP; Storage preparation and sealing precede
immutable Snapshot creation and separate activation. The first retained-output
adapter supports builtin local Storages using a namespace distinct from mutable
ASC objects. Existing Artifact-only Snapshots remain readable through their
receipts. Projection request identities and pending evidence support restart
recovery through the existing worker; current authorization is checked again.
See [ADR-0207](../../decisions/0207-knowledge-publishes-retained-storage-content.md).
The [implementation validation report](knowledge-snapshots-validation-2026-11-09.md)
records the executed chain, required suite results and remaining UX gates.

Knowledge Source consultation, Snapshot history/details and native status now
read persisted metadata without probing Artifact content or opening provider
sessions. Lifecycle selection is separate from content availability, reported as
unknown/not checked or metadata-known retirement. Reads validate the selected
Artifact; structured queries validate their pinned publication without pre-reading
unrelated documents. See [ADR-0234](../../decisions/0234-knowledge-consultation-reads-only-metadata.md).


## Produced Artifacts and their Storage materializations

Native acquisitions and retained Knowledge publications register immutable Artifact
metadata for their physically stored content. Artifacts retain producer revision,
execution/Flow Run and exact Storage location/integrity evidence. The existing
catalogue and content materialization Flow serve previews/downloads. The recovery
worker reconciles missing metadata from earlier native histories under the original
caller's current permissions, without rewriting immutable Snapshots or origin data.
See [ADR-0208](../../decisions/0208-produced-content-remains-an-artifact-materialized-in-storage.md).

## Resource-bound Flow composition

Published Flows can declare typed composition points. Data Sources and Knowledge
Sources bind ordered published child Flows and literal parameters to those points.
Admission expands them into ordinary governed child calls with exact versions,
resource UIDs and hashes; Flow Run receipts distinguish the immutable template
from the compiled executable graph. Standard orchestrations preserve source-owned
acquisition and publication boundaries, per-binding Knowledge preparation and a
global post-aggregation sequence. See
[ADR-0211](../../decisions/0211-resource-bound-flow-composition-points.md) and
[the source composition inventory](data-source-composition.md#configurable-flow-sequences).

## Source freshness and retained history

Native acquisition and Knowledge Snapshot lifecycles are independent opt-in
policies. Direct read-only acquisitions use bounded ephemeral Flow/runtime payloads;
retained inputs refresh according to their source TTL. Explicit binding fallback
records failed refresh evidence and an exact compatible previous input. Snapshot
access uses its own publication TTL and explicit expired-serving option. Bounded
history reconciliation preserves active work, read leases and immutable provenance;
provider-qualified retirement can remain pending. See
[ADR-0212](../../decisions/0212-source-content-lifecycle-and-ephemeral-handoff.md).

Standalone startup always opens the listener after storage initialization and before
phased Bootstrap. Readiness and execution remain fenced until initialization
completes; `InitialBootstrapEnabled` controls only initial profile application.
See [ADR-0243](../../decisions/0243-standalone-startup-always-runs-in-phases.md).

During pending or failed startup, global Platform administrators alone can sign in
or use retained Console/API sessions. Browser entry opens the dedicated
`/startup/progress` view through the shared StepProgress component. A process-local
Bootstrap observation port projects four actual coordinator stages and safe
resource/dependency activity; authenticated admission and PlatformAdmin progress
reads are non-cacheable and do not call providers or provision defaults. The same
typed Console client supports embedded and independently hosted Console routing.
A successful startup restores ordinary admission and redirects to the validated
local destination. A terminal failure retains correction/restart guidance. This
increment does not add a durable startup journal or change readiness's worker
barrier. See [ADR-0244](../../decisions/0244-authenticated-startup-progress-and-admission.md).

## Project tracking and forge connections

Explicit Tracking and Forge selections negotiate independent ATC/AFC contracts through
AEP-backed Describe Tools and the governed Tool pipeline. Resource identities and grants,
canonical declarations, effective operations and logical targets are checked before
capture. The MCP adapter rechecks opaque registration/manifest/route fingerprints and
all native Tool schemas before invocation. Work retains neutral contribution references
and digests in the existing immutable per-attempt Project context; consumers reauthorize
captured evidence without retargeting it. The offline fixtures cover separate authorities,
tracking without a repository, SQLite restart and negative mapping/schema cases.
Task/provider and delivery adoption retain their owning increments. See
[Projects](../../reference/projects.md#named-tracking-and-forge-connections) and
[ADR-0289](../../decisions/0289-project-connections-pin-tracking-and-forge-contract-evidence.md).

## Coding repository boundary

Coding resolves private Project/task repository selections and native pull requests
through an authorized published Tool relay. Generic Work retains provider-neutral task
operation intents and receipts. The optional GitHub AEP/MCP executable has no host
business references; per-consumer credentials use existing Secret relay bindings. Its
persistent provider journal recovers uncertain native creates without blind resubmission.
Git acquisition, issue coordination and local harness execution remain separate increments.
See [Coding GitHub](../../reference/coding-github.md) and
[ADR-0314](../../decisions/0314-coding-github-operations-use-protected-relays-and-native-recovery.md).

## Generic Git operations

The existing autonomous Git extension retains its public Source acquisition contract
and adds an optional authenticated AEP/MCP Tool for exact reads, bounded diffs and
expected-ref publication. Protected published relays bind credentials and allowed
repository/ref/path policies; provider-owned prepared/sent journals recover the
original native commit without blind resubmission. It has no Work, Coding, Bootstrap
or usage semantics and introduces no host storage dependency. See
[Git operations](../../reference/git-operations.md) and
[ADR-0315](../../decisions/0315-generic-git-publication-uses-protected-connections-and-native-cas.md).

## Project sharing

Private Projects optionally connect to portable versioned spaces through a provider-neutral capability
contract. The Git adapter uses the existing protected published Tool, Secret binding and normal
authorization pipeline. Work stores projections, plan mappings and durable publication attempts;
CAS merges disjoint additions and surfaces stale plan/allocation conflicts. Explicit import creates
local draft Work. Fresh shared allocation evidence gates new attempts; synchronization never applies
Bootstrap configuration or replaces local execution state. See [Project sharing](../../reference/project-sharing.md)
and [ADR-0316](../../decisions/0316-project-sharing-preserves-portable-plans-and-local-execution-authority.md).

## Repository issue authority

Coding intake associates one qualified issue with one shared realization plan through shared CAS,
then publishes native plan/participant labels with canonical durable receipts. The Work mapping
retains the confirmed operation reference. Fresh native hierarchy and blocked-by observations gate
new attempts; only confirmed completed upstream issues satisfy cross-plan waits. Native parentage
does not create a sequencing edge, and active local attempts retain captured authority. See
[Repository issue coordination](../../reference/repository-issue-coordination.md) and
[ADR-0317](../../decisions/0317-repository-issue-authority-gates-shared-plan-intake-and-dispatch.md).

## Native harness publication

Coding owns Workspace HarnessProfile drafts, immutable versions and immutable native configuration.
The first Codex materializer validates bounded string bindings and emits deterministic standalone
AGENTS/config/provenance files without resolving Secrets or writing Git. Existing generic resource
stores/governance retain exact source/native pins; owning Workspace Bootstrap handlers resolve
semantic version references. See [HarnessProfiles](../../reference/harness-profiles.md) and
[ADR-0318](../../decisions/0318-harness-profiles-publish-pinned-standalone-native-configuration.md).

The standalone native fixture is verified against a real API ZIP, committed and freshly cloned in
the offline integration scenario. A separate dependency-free process verifies native inventory with
the authority stopped; publishing v2 leaves v1 unchanged, and native edits retain normal Git merge
conflicts. This fixture does not emulate vendor inference or install an automatic update mechanism.

## Task execution evidence

WorkPlan attempts retain terminal result/error snapshots and immutable explicitly attached evidence.
The Work stores transactionally project attempts into an owned task index for paginated retrieval,
with SQLite/PostgreSQL backfill. Existing result/artifact tables provide exact task-filtered pages.
Evidence validates admission pins, current task/plan versions and same-run output references without
changing functional acceptance. See [Task execution evidence](../../reference/task-execution-evidence.md)
and [ADR-0319](../../decisions/0319-task-execution-evidence-projects-canonical-plan-attempts.md).

## Native Coding execution

The optional Linux Coding worker executes one admitted atomic WorkPlan task through the same AWP
Core lifecycle as MAF, advertising `coding-cli` capability/material `1.0`. A provider-neutral Runtime
Flow pins installed/granted RuntimeProfile and HarnessProfile configuration. Admission captures the
Project repository identity; material resolution reauthorizes the captured connection. A curated
Bubblewrap helper checks out an exact commit from an operator-approved bare cache and isolates
Codex, checks and post-execution Git inspection from worker credentials and server storage. Fenced
Diagnostics retain bounded patch/test/result and stable known/partial/unavailable usage observations,
including failures and cancellation. No implicit code publication, acceptance, worker recovery or
remote fetch is added. See [worker prerequisites and contracts](../../reference/coding-worker.md) and
[ADR-0320](../../decisions/0320-coding-cli-runs-use-awp-and-an-isolated-native-helper.md).

### Workspace seed initialization

A bounded ZIP or raw HTTPS YAML pointer is ingested into private Workspace/actor-pinned Source artifact
receipts. Existing Bootstrap parsing, materialization, preview/digests, configured inputs, family handlers
and the durable manual worker perform Workspace-only initialization. Installed extension/model/runtime
capabilities and current grants are prerequisites. Protected relay publications and Project sharing
bindings are created through their owning services; explicit first-sync/draft-import receipts remain in
application history. Restart still interrupts manual applications; explicit new reviewed applications
retry create-only configuration without replacing operator edits. Sharing never auto-applies Bootstrap.

Workspace seed named-connection review (#1347) reuses Bootstrap ConnectedService bindings and Work
compatibility proofs. Application pins local assignments; first sharing handover publishes or verifies
portable requirements with retained recovery receipts. Local services, scopes and credentials remain
private. See [ADR-0332](../../decisions/0332-workspace-seeds-review-local-service-assignments.md).

See [Workspace seeds](../../reference/workspace-seeds.md) and ADR-0281.

### Reviewed YAML Work data

The tracking repository represents one project. Configuration/Flow definitions remain in Bootstrap;
Work catalog, plan and task-tree YAML lives under `data/`. The same Application service previews and
imports uploaded local files or protected exact-revision Git content, reusing Work validation and
canonical draft creation. Private Work operation documents retain frozen intent, local observations,
per-plan progress and explicit partial/resume state in SQLite/PostgreSQL. Import never activates,
allocates, dispatches or acknowledges repository issues. See [Work data](../../reference/work-data.md)
and ADR-0286.

Optional Work epics are logical plan membership with independent organization revisions and command
receipts in the Work tracking store. YAML import explicitly preserves/replaces organization, and
sharing uses a separate Organization record. Group edits do not save functional Projects/plans/tasks,
retarget active Work, write GitHub hierarchy or recount usage. See ADR-0287.


### Optional Work tracking operations over ATC (#955)

Explicit Tracking connections now drive deterministic Work read, publication, update,
comment, relation and native-transition operations through a typed Infrastructure ATC
adapter and the existing governed Tool pipeline. Work retains neutral capability,
connection and observation records plus the separate wire intent digest in its existing
SQLite/PostgreSQL JSON receipts. Current access, route/schema pins and immutable
operation coordinates are revalidated before dispatch. Process-local missing receipts
and expired recovery windows cannot authorize a new effect; invalid or incomplete
observations remain uncertain. Local plans remain provider-optional. Offline real-MCP
and SQLite restart tests exercise this service path without agents or LLMs. Existing
Coding native consumers await #958/#1346/#1349; this is not vendor adoption.
See [ADR-0327](../../decisions/0327-work-task-operations-adopt-atc-with-explicit-recovery-guarantees.md).

### Named Project connection needs and local services (#951)

Projects separate portable named ATC/AFC requirements from explicit local
ConnectedService assignments and Describe adapter/export mappings. Multiple needs
may share a contract or service; selection never uses a first-match fallback. Existing
service/type inspection and descendant governance provide exact revision checks without
reading Secret values. Typed target-specific Describe adds route/schema/capability
proof. Per-task selections capture immutable evidence in existing Work JSON payloads;
late MCP guards detect Parameter/configuration changes and revoked access before effects.
Unconfigured unrelated needs leave local work executable. Independent SQLite fixtures
exercise different UIDs/scopes with the same portable requirement through real MCP.
Vendor secured-configuration exchange remains #958/#959. See
[ADR-0328](../../decisions/0328-projects-separate-portable-connection-needs-from-local-services.md).

### GitHub service-backed tracking and forge contracts (#958)

The optional GitHub extension contributes a governed service type and independent
canonical ATC/AFC Tools. Named Project assignments configure per-service origin, native
subject, repository restrictions and protected credentials. Invocation reuses existing
service resolution, AEP protected headers and secret-output protection; no credentials
enter contract arguments, Work snapshots or journals. Native subject/repository checks
and connection-scoped write-ahead receipts fence recovery. Process recovery never
authorizes blind replay after missing state. Existing native issue/delivery consumers
await their typed adoption in #1346/#1349. See
[ADR-0329](../../decisions/0329-github-contracts-consume-protected-connected-services.md).

### Shared named connection declarations (#1345)

Canonical Project metadata carries portable requirements; immutable functional WorkPlan revisions
carry per-atomic-task logical connection names. Strict YAML reads and CAS merges validate their
cross-record references and require an external target for consumed shared needs. Explicit
version/digest-pinned application reuses Project validation while retaining local assignments,
membership and execution. Shared admission compares consumed local declarations, pins metadata
evidence and lets existing service-backed ATC/AFC resolution validate actual targets and grants.
Independent resource UIDs/scopes remain local; pull does not configure or provision them.
See [ADR-0330](../../decisions/0330-sharing-carries-connection-needs-without-local-assignments.md)
and [Project sharing](../../reference/project-sharing.md).

### Named ATC issue authority (#1346)

Issue intake and fresh native dependency reads select an explicit named Tracking requirement
and local ConnectedService through canonical ATC Work operations. Shared references retain only
the logical name and external target/item identity; metadata validation and native identity
uniqueness remain independent of local resource UIDs and repository display names. GitHub label
and completion interpretation belongs to Infrastructure. A verified route precondition fences
configuration changes before operation admission; readiness requires a confirmed current local
receipt and retains opaque route evidence. New explicit acknowledgment can replace a stale local
assignment receipt while preserving history and active attempts. No new store or migration is
introduced. See [ADR-0331](../../decisions/0331-issue-coordination-consumes-named-tracking-authority.md).

### Historical Work usage recovery (#1348)

Work retains terminal attempt accounting and immutable corrections before YAML sharing, with
portable Project/participant/plan/task/observation identities (ADR-0282). Usage-only publications
can recover their original native attempt and replay ancestor receipts after unrelated local
ATC/AFC assignments or Project membership change. The original sharing connection and protected
binding remain mandatory; other-domain and mixed batches retain their reviewed Project version.
Independent participants reconstruct the same counters without copying local service configuration
or counting an observation again. See [ADR-0333](../../decisions/0333-historical-usage-recovery-retains-its-sharing-authority.md).

### Named Forge delivery (#1349)

Coding delivery consumes explicit captured Tracking and Forge selections plus named protected Git
publication and sharing bindings backed by independent Git ConnectedServices. Bootstrap resolves
portable native service selections; attempts and sharing operations retain exact service/type/configuration
and live AEP route proofs, revalidated before effect invocation. Git account and repository settings live
on services, with host-level repository policy on the extension. Its Infrastructure AFC adapter verifies repository/base evidence
and uses the governed Tool pipeline and protected local service configuration. A durable wire digest
and single-winner first-submit reservation retain the original review effect through response loss,
restart and concurrent recovery. Process-scoped or expired Missing cannot authorize another create.
Shared YAML contains portable results and qualified review/Tracking identities; local service pins
remain private. Reviewed YAML draft import and the existing native worker remain the execution path.
See [ADR-0334](../../decisions/0334-coding-delivery-captures-named-forge-authority.md).

### Native function analysis boundary

The existing Functions.Builtins module owns compiled function algorithms, dynamic
content-contract analysis, XML declaration semantics and standard catalog metadata.
Its idempotent DI extension registers implementations against Functions.Contracts;
the generic Functions registry and Flow composition do not reference concrete
builtin identities or implementations. Artifact-aware functions retain their
existing governed reader and consume the Artifact public use-case boundary.
The host accepts exact SchemaBinding proposals and validates content independently
of pure analysis. Preview eligibility is explicit and defaults to unsupported for
new implementations. No runtime, publication or deployment boundary changes;
see ADR-0284.
