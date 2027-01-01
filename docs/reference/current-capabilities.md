# Current capabilities and detailed workflows

> Agentstration is a local-first platform for governing, executing, and tracking work delegated to agents.

Agentstration is organized around three explicit planes:

```text
Agentstration
├── Management Plane
├── Runtime Plane
└── Work Plane
```

- **Management Plane**: configures and governs agents and the Agentstration platform.
- **Runtime Plane**: executes and orchestrates agents.
- **Work Plane**: receives, represents and tracks work delegated to agents.

> The Work Plane is where users and systems delegate work to agents, track its lifecycle, interact with ongoing executions, and retrieve results.

```mermaid
flowchart LR
    User[User or external system]
    Work[Work Plane]
    Runtime[Runtime Plane]
    Agent[Agent]
    Management[Management Plane]

    User -->|Submit work| Work
    Work -->|Execution request| Runtime
    Runtime -->|Run| Agent
    Agent -->|Progress and result| Runtime
    Runtime -->|Execution events| Work
    Work -->|Status and result| User

    Management -.->|Configure and govern| Runtime
    Management -.->|Define available agents| Work
```

The management plane is the source of truth for agent definitions and desired state; runtime `AIAgent` instances are reconstructible. The Work Plane owns the functional lifecycle, interactions, history, and result of each `WorkItem`. Its architectural principle is **Microsoft-first, provider-neutral, cloud-optional**.

The official static Source registry is available as an optional instance-owned discovery input, and Platform administrators can add independent community or private enterprise registrations. Registrations have ETag-protected CRUD, explicit trust/network/refresh/cache policies, and optional instance Secret references resolved only for exact same-origin requests. Manual and opt-in scheduled refreshes retrieve only compatible Registry v1 shards, validate canonical digests, retain a bounded last-known-good cache, and persist conditional HTTP, backoff, staleness, failure, and recovery state across restart. Registry trust evaluation preserves every observation, gates remote publisher assertions through local policy, rejects accepted digest conflicts and revocation, and feeds the existing exact SourceVersion verification boundary. Merged discovery remains offline; an explicit retained-observation selection retrieves and imports only one exact manifest with complete Registry provenance and no Channel materialization. It never equates a trusted origin or verified SourceVersion with a verified mutable Channel Snapshot or makes startup depend on the public network. See [Source registry registrations](source-registries.md).

The Console exposes these operations under **System > Source registries**. It supports registration CRUD, enablement, manual refresh, refresh history, Secret-reference selection, merged discovery filters, all observation evidence, and exact import confirmation. The official registration, local origin policy, publisher evidence, SourceVersion verification, and later Snapshot verification are presented separately on responsive desktop and mobile layouts.

## Data Sources and Knowledge projection

New Data Source dataset compositions select an exact existing Storage and a governed read-only Operation with saved schema-validated parameters. Their type-owned acquisition Flow executes through the durable worker and publishes bounded JSON under an isolated dataset partition. The Console owns discovery history, Flow Run links and explicit operation activation on the Connected Service. Data Sources select that service and one of its operations, then expose acquisition history and authorized content reads in English and French. Exact identities and content survive restart. See [Data Source composition](../architecture/implementation/data-source-composition.md) and ADR-0204. Independently versioned Tool relays are provided by #1044; native dataset acquisition does not introduce another relay path.

Existing profile-based Data Sources govern acquisition from an origin independently of Knowledge. Instance-, tenant-, and Workspace-scoped Data Sources resolve an authorized visible active Data Source Profile, then execute its exact `datasource.acquisition/v1` Flow in a consuming Workspace. The core Web, REST, and Artifact-import profiles and their pinned acquisition dependencies are instance-owned and granted through each tenant; execution records and Artifacts remain Workspace-isolated. The accepted acquisition retains source and profile generations, the immutable profile revision, resolved Flow and Tool/provider evidence, effective limits and policies, and a bounded durable Artifact manifest.

Instance-, Tenant-, and Workspace-owned Knowledge Sources pin the exact identities and integrity evidence of one to thirty-two Data Sources, their active profiles, and their projection, retrieval, and optional transformation Flows. Authorized descendant Workspaces materialize isolated acquisitions, projections, Snapshots, indexes, and retrieval runs from one inherited definition. Each successful projection creates and activates a distinct immutable Snapshot; failure retains the previous active Snapshot. The built-in Instance-owned projection preserves heterogeneous Artifacts unchanged, while the built-in `knowledge.retrieval/v1` Flow provides bounded local search, query, and read restricted to the selected Workspace Snapshot. See [Data Sources and Knowledge Sources](../concepts/data-sources-and-knowledge.md) and [Built-in Data Source Profiles](builtin-data-source-profiles.md).

## Schedule Triggers

Agentstration can submit autonomous Work from a declarative Workspace-owned `Trigger`. In a Workspace context it belongs to that Workspace; in an Instance or Tenant administrative context it belongs to the corresponding protected operational Workspace. Trigger owns **when**, Work owns **what**, Flow owns **how**, and Runtime owns execution. Automation is not a second runtime.

```yaml
apiVersion: agentstration.io/v1
kind: Trigger
metadata:
  name: morning-summary
definition:
  displayName: Morning summary
  enabled: false
  source:
    kind: schedule
    schedule:
      type: cron
      expression: "0 0 8 ? * MON-FRI"
      timeZone: Europe/Paris
  target:
    kind: flow
    flow:
      name: daily-report
  input: {}
  misfirePolicy: fireOnce
  concurrencyPolicy: skip
```

V1 supports once, interval and Quartz cron schedules, strict IANA time zones, ETag CRUD, enable/disable, `Run now`, next/last observed status and durable occurrence history. A Trigger selects only published Flows discoverable from its logical context. Saving pins the exact Flow scope, namespace, UID, version and definition hash; enabling and every firing re-evaluate `Use` and fail closed after revocation or identity drift. Quartz registrations live in the scheduler schema or database of the selected relational storage profile, carry the exact operational Workspace identity, and are reconciled from Trigger resources after restart. A deterministic occurrence/Work identity prevents duplicate local submission for the same scheduled instant.

The Console exposes a searchable `/triggers` list, a guided schedule editor with Flow selection, IANA time zones and occurrence preview, plus a detail view for desired state, observed status, occurrence history, enable/disable and `Run now`. The Management API exposes `/api/triggers` and namespaced equivalents. A scheduled Work becomes an autonomous Task without a fabricated Entry or Interaction. Human input uses the existing task-scoped PendingAction panel and notification path directly from Task details.

See [ADR-0068](../decisions/0068-triggers-submit-work-through-quartz-projection.md) for scheduling guarantees and V1 limits, and [ADR-0186](../decisions/0186-triggers-use-operational-workspaces-for-administrative-contexts.md) for administrative placement and target authorization.

Packs are a Management/distribution concept above these planes: they install ordinary resources into deterministic `publisher.name` namespaces and retain provenance, but they are never run. Local ZIP installation, source/fork coexistence, installed-Pack inventory, compensating failure handling, modification-safe uninstall, and six resource handlers are implemented through the Management API. See [Pack format and lifecycle](packs.md).

## Declarative agent resources

Agent declaration belongs to the Management Plane. It owns the desired state, generation, provisioning status, resource version, canonical resource identifiers, reference validation, and lifecycle events. The Runtime Plane owns dependency resolution, materialization, lifecycle, and execution. Microsoft Agent Framework is an execution implementation detail confined to the runtime adapter and does not appear in Management resources or events.

The module is physically isolated: agent resources, kind constants, validation and lifecycle use cases live in `Agentstration.Agents`. Other managed kinds follow the same plural resource-family ownership model; there is no shared Management abstractions assembly. No resource-family service remains in the general Domain or Application projects.

Agents use the Agentstration-native resource envelope in both JSON and YAML:

```yaml
apiVersion: agentstration.io/v1
kind: Agent
metadata:
  name: sql-expert
  tags:
    domain: database
  annotations: {}
definition:
  displayName: SQL Expert
  description: Specialized agent for database questions.
  handler: prompt-agent
  instructions: |
    Focus on SQL Server.
  modelProfile:
    name: reasoning-default
  tools:
    - name: sql-readonly
```

The server generates an immutable UID; logical identity is `(Workspace, Agent, metadata.name)`. `PUT` is idempotent and conditional writes use ETags.

## Tool Providers and discovery

The Management Plane persists `Agentstration.Tools/toolProviders` and the `Agentstration.Tools/tools` resources materialized by discovery. Tool Providers support AEP and MCP; MCP connections support STDIO and Streamable HTTP using the official SDK. Creation/configuration performs an initial discovery attempt and the Console exposes manual test and refresh operations. Refresh reports new, changed, unchanged, and unavailable counts without deleting disappeared tools or overwriting enablement.

AEP itself is staged as an autonomous repository under `aep/`, with protocol `agentstration.io/v1`, canonical discovery at `/.well-known/aep`, contribution-scoped Value Requirements with optional typed allowed values, bounded inline/Secret-grant invocation values, versioned capability descriptors, a reusable validator and tracing client, a headless CLI, a generic sample, and a standalone Blazor Inspector. Agentstration uses local project references during extraction and can switch to versioned packages with `UseLocalAepProjects=false` after publication. Registered AEP extensions can use request-scoped Static Bearer authentication backed by a scope-visible Secret; the value is resolved for every request and expected extension identity is checked centrally before functional calls.

The Tools Console separates Providers and Catalog, displays provider status, schemas, and whether approval is required, and defaults every newly discovered tool to disabled. The Agent editor assigns canonical Tool resource IDs and warns when an existing assignment is unavailable. Runtime resolution requires provider enabled, tool enabled, tool available, and assignment before creating an Agentstration-owned MAF function adapter. MAF never receives the native invocable MCP Tool: every effective call crosses the provider-neutral Agentstration Tool Execution Pipeline, then the MCP invoker performs `tools/call`. Tools governed with `requiresApproval` wrap the Agentstration adapter in MAF `ApprovalRequiredAIFunction`, so approval pauses remain ordinary durable Flow input requests and the resumed invocation still crosses the pipeline.

When the AppHost Utilities extension is available, standalone sample data includes `demo-interactive-input` version 1.3.0. The Flow console initializes its Run dialog from the resource's `agentstration.io/sample-input` metadata, so this sample starts with a reproducible `payload` value. Its first agent calls the real `hash_compute` MCP tool through AEP, waits for explicit approval, then resumes from the persisted MAF checkpoint and continues to the next agent. No demonstration orchestration engine is involved.

## Work, Flow, Run, and Agent

Published Workplace Entries always target an immutable Flow version. The Console may present Agent or Flow as an authoring convenience; an Agent selection is normalized at publication through a hidden system-managed Direct Agent Flow. Consequently every submitted Entry follows `Entry -> FlowReference -> FlowRun -> Runtime`.

Every Entry remains owned and executed by exactly one Workspace. Its versioned exposure policy independently selects Workplace and Console presentation; Workplace further distinguishes the owning space from explicit Tenant-home promotion. Existing Entries default to Workplace in their owning space. `GET /api/entries` accepts `surface` and `placement` filters, searches only Workspaces the caller may read, and returns the owning Workspace ID with every result. Exposure never makes sibling Workspace resources visible, and invocation still selects the Entry owner's Workspace before resolving its pinned Flow.

Console-targeted discovery additionally projects whether the exact pinned Flow is executable, disabled, or unavailable, with stable reason codes for localization. Draft-only and unauthorized Entries are omitted. The typed Console client invokes an eligible Entry through its owner-Workspace route with `surface=Console`, and submission rechecks the same readiness decision. The independent Console host now owns its opaque interactive session and will use this contract once downstream delegation is available; discovery does not weaken or bypass the BFF trust boundary.

Console-exposed Entries may declare the `Fallback` Console role. When search has no authorized page, command, or resource match, Console offers every executable fallback Entry as an explicit choice carrying its owner Workspace and the exact typed query. No execution starts until the user selects an action; an absent, non-executable, or unauthorized fallback retains the ordinary empty result.

```text
Work  = what needs to be accomplished
Flow  = how the work is routed and processed
Run   = a concrete execution
Agent = a participant in the execution
```

```text
WorkItem
    │ handled by
    ▼
FlowDefinition
    │ instantiated as
    ▼
FlowRun
    │ executed by
    ▼
Runtime
    │ mobilizes
    ▼
Agents
```

The Flow module manages editable graph drafts, immutable published versions, and durable Flow Runs. A generic `Flow` call selects a namespaced published Flow by active or exact version, maps its input schema, exposes its output schema, and blocks missing targets, incompatible mappings, and dependency cycles at publication. Flow calls execute as deterministic durable child FlowRuns with bounded nesting and descendant counts. The provider-neutral `repeat` step composes the same child boundary for a finite number of iterations, persists its current mapped input for recovery, and retains every child in causal diagnostics without enabling arbitrary graph cycles. The local sequential executor supports typed `Input`, `Agent`, `Router`, `Condition`, `Transform`, `Flow`, `Repeat`, governed `Tool`, `ToolRoute`, `Output`, and `Failure` steps. The earlier `Direct`, `Routing`, `Workflow`, `Orchestration`, and `Composite` specifications remain compatible with the same Flow resource and storage boundary. Orchestration Runs can suspend durably for text, choice, or confirmation input, survive process reconstruction through opaque SQLite-backed MAF checkpoints, and resume with the exact Flow snapshot and Agent revisions selected at first execution.

The standalone vertical uses SQLite for management resources and runs without Azure, Foundry, a remote model, or an API key. It seeds `dotnet-expert` and `sql-expert`, compiles immutable revisions, routes requests to an exact generation, and assigns every Runtime Run to a separately launched AWP Worker. Microsoft Agent Framework is materialized only in that Worker process; the authoritative server has no in-process execution fallback.

## Prerequisites

- .NET SDK 10.0.300 or later feature band
- Optional: a local Ollama installation for the managed Ollama profile
- Optional: a local `llama-server` and GGUF model for the `llamacpp` provider

No Azure subscription or remote API key is required.

## Run locally

The most direct route is:

```powershell
dotnet run --project src/Agentstration.Web
```

Open the Console at `http://localhost:5100`. The same process hosts the Management, Runtime, Flow, Work, Workplace, generic MCP, and SignalR surfaces. Module-owned SQLite databases and file artifacts live under `src/Agentstration.Web/.agentstration` by default.

The end-user Workplace remains an autonomous UI host. Start the authoritative server and UI in separate terminals:

```powershell
$env:AI__Provider = "Deterministic"
dotnet run --project src/Agentstration.Web
dotnet run --project src/Agentstration.Workplace.Web
```

Open `http://localhost:5180`; its API defaults to `http://localhost:5100`. The responsive UX uses the same design system and visual language as the Console while retaining end-user vocabulary. See [the Workplace guide](../workplace.md).

The Console Tasks section at `/tasks` supervises the real WorkTasks exposed by Work API. It uses server-side pagination and SignalR updates, remains readable when Workplace is stopped, and never substitutes fictitious Tasks when Work API is unavailable.

The same process now hosts the Blazor operations console in Interactive Server mode. Agent and model management always use the canonical persisted HTTP APIs; unrelated dashboard projections remain simulated by default so every operational section is immediately explorable. See the [Web console guide](https://github.com/gbaudrit/agentstration/blob/main/src/Agentstration.Web/README.md) for API client, authentication, rendering, and UI component configuration.

Workspace administrators with both `resources/delete` and `runs/delete` can use the Console cleanup screen at `/cleanup` to review and select terminal Runtime/Flow Runs, Entries, Flows, and Agents. Cleanup deliberately composes the canonical unitary DELETE APIs in dependency order (Runs, Entries, Flows, then Agents), retains failed selections, and reports partial completion without rolling successful deletions back. Entry cleanup can also remove Dashboard references and close active interactions when those explicit options are selected.

Local ASP.NET Core Identity accounts, OIDC/JWT authentication, stable Principals, Workspace-scoped RBAC, Platform administrator lifecycle, external identity links, durable security audit, and the corresponding administration Console are implemented. See the [identity and authorization reference](identity-and-authorization.md) for exact modes, routes, policies, persistence, tests, and deferred surfaces.

For the Aspire dashboard and orchestration experience:

```powershell
dotnet run --project src/Agentstration.AppHost
```

The AppHost exposes the authoritative server, Workplace, and autonomous extensions as separate resources and wires them through service discovery. It connects the Ollama extension to `Ollama:Endpoint` (default `http://localhost:11434`), the llama.cpp extension to `LlamaCpp:Endpoint` (default `http://localhost:8080`), and the LocalAI extension to `LocalAI:Endpoint` (default `http://localhost:8081`). It provisions no inference server or model. Aspire preserves the server's normal `Managed` mode; deterministic execution remains an explicit offline/test override.

Or with one provider-specific AEP container topology, for example Ollama:

```powershell
docker compose -f deploy/compose/ollama.yml up --build
```

## AI modes

The normal `Managed` mode resolves the provider, extension registration, endpoint, and model from the persisted Model Profile and Model Provider selected on each agent. It is the default for direct Web and Aspire launches; concrete provider names are never host execution modes. The seeded `ollama-local`, `llama-cpp-local`, and `localai-local` providers reference extension registrations whose URLs are AEP endpoints, never native inference-server URLs.

The Model Provider inventory links every retained observation to a responsive Model detail page. Creating a provider from the Console persists the declaration and immediately attempts initial model discovery; failure leaves the declaration available for correction or retry. Provider details expose an explicit refresh action with created, updated, unchanged, missing, reappeared, and total counts. The Model detail overview presents provider identity, reconciliation freshness, modalities, feature support, known limits and explicit observed-versus-effective provenance. The secondary YAML tab copies the deterministic canonical persisted `Model` resource; computed effective values are deliberately not written into that document. Missing and failed observations remain readable, and these GET-driven views never trigger provider discovery.

Use the deterministic offline mode explicitly for tests or fallback diagnostics:

```powershell
$env:AI__Provider = "Deterministic"
dotnet run --project src/Agentstration.Web
```

Before using the managed Ollama profile, ensure the local server and selected model are available:

```powershell
ollama pull qwen3:1.7b
$env:Ollama__Endpoint = "http://localhost:11434"
dotnet run --project src/Agentstration.AppHost
```

The seeded `reasoning-default` profile resolves to the persisted `ollama-local` AEP contribution and its `qwen3:1.7b` model. Aspire injects the autonomous Ollama extension endpoint and passes `Ollama:Endpoint` to that extension. To target a non-default local address, set `Ollama__Endpoint` before starting the AppHost. Direct startup of the extension defaults to `http://localhost:11434`, while Agentstration’s persisted AEP endpoint defaults to `http://localhost:5260`. The persisted AEP endpoint can be edited without restarting the host and is authoritative for subsequent runtime resolution.

For llama.cpp, start `llama-server` with a stable alias and point Aspire at it before creating a Model Profile that references `llama-cpp-local`:

```powershell
llama-server -m C:\models\model.gguf --alias local-gguf --port 8080 --jinja
$env:LlamaCpp__Endpoint = "http://localhost:8080"
dotnet run --project src/Agentstration.AppHost
```

For LocalAI, expose an existing server on host port 8081 and create a Model Profile that references one of the chat models returned by its capability endpoint:

```powershell
$env:LocalAI__Endpoint = "http://localhost:8081"
# Optional: $env:LocalAI__ApiKey = "..."
dotnet run --project src/Agentstration.AppHost
```

See [Model providers](../concepts/model-providers.md) for declarations, capabilities, native options, and limitations.

The Agent Runner uses this resolver through Microsoft Agent Framework, so no Ollama-specific execution path exists in the Runtime Plane. Create a normal durable Runtime Run to exercise the entire declared-agent path:

```powershell
$agentId = "sql-expert"
$body = @{
  agent = @{ resourceId = $agentId; version = 1 }
  input = @{ messages = @(@{ role = "User"; content = "Quelle est la différence entre WHERE et HAVING ?" }) }
  execution = @{ mode = "Interactive"; timeoutSeconds = 120 }
  origin = "Api"
} | ConvertTo-Json -Depth 8
Invoke-RestMethod -Method Post -ContentType application/json -Body $body http://localhost:5100/api/runtime/runs
```

The returned Run is processed asynchronously and exposes `status.modelProvider`, `status.resolvedModel`, and the final response when complete. In Development, the smaller connectivity diagnostic remains available:

```powershell
$body = @{ prompt = "Reply with one short sentence." } | ConvertTo-Json
Invoke-RestMethod -Method Post -ContentType application/json -Body $body http://localhost:5100/api/diagnostics/models/ollama/chat
```

`Agentstration.Models.Application` owns persisted profile definitions and projects them into the provider-neutral resolver. `Agentstration.ModelProviders` reaches provider contributions only through AEP. Autonomous Ollama, llama.cpp, and LocalAI extensions own their native transports, while `Agentstration.AppHost` owns orchestration. `Runtime.MicrosoftAgentFramework` consumes `IChatClient`; it has no dependency on a concrete provider.

Current limitations are deliberate: credentials are not stored on provider resources, llama.cpp reasoning output is not represented as a distinct AEP content kind, and image input is not yet effective through the AEP-to-`IChatClient` adapter. Separate Flow Runs are not dispatched in parallel and there is no conversation persistence. Other legacy OpenAI-compatible endpoints still use host-level `AI__Endpoint`, `AI__Model`, and optional `AI__ApiKey` settings.

### Model provider and profile APIs

Model providers are durable Management Plane resources with CRUD, ETag concurrency, usage visibility, deletion protection, connectivity testing, and background model discovery. Creation/update queue discovery; refresh and connection-test commands return `202 Accepted`, and clients poll the stored discovery state. Discovery reconciles governed provider-owned `Model` resources; GET requests read the retained inventory without contacting the provider. A provider can retain bounded per-model `specificationOverrides` keyed by exact external model identifier. Provider inventory and Model Profile resolution expose observed, override, and effective model specifications separately. The effective model capability level is intersected with provider, adapter, and runtime support, so an override cannot elevate explicit unsupported support or bypass Tool governance. Model Profile resolution exposes those capability levels and profile-option incompatibilities before execution. Runtime and agent-tool compatibility remains an execution-resolution concern. Aspire starts the AEP extensions and supplies their initial seed URLs, but relies on configured local inference servers and remains outside the provider source of truth:

```powershell
Invoke-RestMethod http://localhost:5100/api/modelproviders
Invoke-RestMethod http://localhost:5100/api/modelproviders/ollama-local/status
Invoke-RestMethod http://localhost:5100/api/modelproviders/ollama-local/models
Invoke-RestMethod -Method Post http://localhost:5100/api/modelproviders/ollama-local/models/refresh
# The command returns 202. Wait for its stored observation before using the inventory.
do {
    Start-Sleep -Seconds 1
    $status = Invoke-RestMethod http://localhost:5100/api/modelproviders/ollama-local/status
} while ($status.discovery.state -in @('queued', 'running'))
if ($status.discovery.state -ne 'succeeded') { throw $status.discovery.errorCode }
Invoke-RestMethod http://localhost:5100/api/models
Invoke-RestMethod -Method Post http://localhost:5100/api/modelproviders/ollama-local/test
Invoke-RestMethod http://localhost:5100/api/modelproviders/ollama-local/usages
Invoke-RestMethod http://localhost:5100/api/modelproviders/llama-cpp-local/status
Invoke-RestMethod http://localhost:5100/api/modelproviders/llama-cpp-local/models
Invoke-RestMethod http://localhost:5100/api/modelproviders/localai-local/status
Invoke-RestMethod http://localhost:5100/api/modelproviders/localai-local/models
```

Create or edit Ollama, llama.cpp, and LocalAI extension registrations from the Blazor console at `/extensions`, then bind their model-provider contributions at `/modelproviders`. Extension URLs must be absolute HTTP(S) AEP endpoints without embedded credentials, query strings, or fragments. Console creation attempts discovery after the provider is durably saved, while the detail page can refresh it later. The native inference server therefore does not have to be online to retain the provider declaration; a failed initial attempt is surfaced as a warning. LocalAI discovery requires `/v1/models/capabilities` and filters non-chat models. Deleting a provider is rejected while a model profile references its exact resource ID.

Model profiles are durable Management Plane resources with ETag concurrency and usage protection:

```powershell
Invoke-RestMethod http://localhost:5100/api/modelprofiles
Invoke-RestMethod http://localhost:5100/api/modelprofiles/reasoning-default/resolution
Invoke-RestMethod http://localhost:5100/api/modelprofiles/reasoning-default/usages
Invoke-RestMethod http://localhost:5100/api/agents/sql-expert/model
```

Model profiles separate portable `generation` and `reasoning` intent from provider-keyed `providerOptions`. The effective Agent output contract determines the requested response format. V1 has no legacy `options` shape: reset/reseed the local control-plane database after upgrading from an earlier development snapshot. Runtime behavior is represented independently by `RuntimeProfileResource`; streaming is an execution/runtime option, not a model-profile property. The MAF adapter maps these canonical values to `ChatOptions` and normalized Agentstration execution events, while the Ollama adapter owns `think`, `keepAlive`, engine options, and the chat-versus-generate compatibility check.

The seeded `reasoning-default` profile references the stable `ollama-local` provider resource and `qwen3:1.7b`. Profiles remain valid when Ollama or a selected model is temporarily unavailable; only structurally invalid profiles are rejected. An in-use profile cannot be deleted. Agent definitions continue to persist only the model-profile resource ID.

The Blazor console exposes this vertical through `/modelproviders`, `/modelprofiles`, `/runtimeprofiles`, the agent editor, and the Agent Runner. Provider pages create and edit declarations, test connectivity, show dynamic models and usages, and enforce ETag/deletion protection. Model profile pages edit all canonical inference categories; runtime profile pages manage session, tool invocation, streaming, and runtime-specific options with ETag conflict and usage protection. Each active Workspace receives the `maf-builtin` Microsoft Agent Framework Runtime Profile automatically. Resources shipped with Agentstration use the `-builtin` suffix and the `agentstration.io/builtin: "true"` provenance annotation; this identifies their origin without making them implicit defaults. The runner shows the resolved runtime profile and lets an advanced run choose its streaming mode. The reusable agent picker saves only `modelProfile.resourceId`; agent details render the declared profile separately from the resolved provider and model.

## REST quickstart

### Management plane

After startup, inspect a seeded deployment:

```powershell
$base = "http://localhost:5100/api"
Invoke-RestMethod "$base/deployments/sql-expert"
```

Route a request to exactly one ready agent and execute it:

```powershell
$body = @{ input = "How can I optimize this SQL query?" } | ConvertTo-Json
Invoke-RestMethod -Method Post -ContentType application/json -Body $body "$base/routing/invoke"
```

Management endpoints support ETag, `If-Match`, `If-None-Match`, Problem Details, pagination, and `202 Accepted` for deployment actions. SQLite data is stored in `.agentstration/control-plane.db` by default.

### Runtime runs

The Agent Runner and Runtime API create durable executions without creating Work Items:

```powershell
$runBody = @{
  agent = @{ resourceId = "sql-expert"; version = 1 }
  input = @{ messages = @(@{ role = "User"; content = "Analyze this SQL query." }) }
  execution = @{ mode = "Interactive"; timeoutSeconds = 120 }
  origin = "Api"
} | ConvertTo-Json -Depth 8
$run = Invoke-RestMethod -Method Post -ContentType application/json -Body $runBody http://localhost:5100/api/runtime/runs
Invoke-RestMethod "http://localhost:5100/api/runtime/runs/$($run.id)"
```

Run history and ordered events are stored independently in `.agentstration/runtime-plane.db`. The console exposes Quick Run, advanced context/parameters, SSE progress, cancellation, retry, trace and raw inspection from each agent page.

When a direct Agent's final response is invalid JSON or violates its output schema, the Run fails and `GET /api/runtime/runs/{runId}` returns the stable `status.errorCode`. For newly completed durable Runs, `status.contractFailure` carries the bounded `agent-output` diagnostic with the failure rule and the reported value kind when available. Worker-supplied messages, schema paths, origins and response values are omitted. Transient Runs omit the structured detail.

The effective Agent output contract determines whether a model call uses ordinary text, native JSON Schema, native JSON object mode or portable generation. Output format, schema and strict mode are no longer Model Profile settings. The Run inspection **Tokens** view shows the format selected for each recorded call, fallback reason, contract origin and digest where available. The final Run or Flow step reports validation separately. A successful direct Run whose output was validated reports `status.validatedOutputContract` with the contract's origin, digest and media type.

#### Migrate legacy Model Profile output settings

The historical default text setting is accepted and omitted on the next save. A legacy JSON setting, a profile-only schema, strict mode or an incompatible declaration requires review. For a stored profile, use `GET /api/modelprofiles/{profileName}/output-migration?scopeRef=...` in an authorized write context. The preview returns the previous declaration, the ETag, and review results for visible drafts and published Agent revisions pinned to the exact profile generation. Published entries include the revision name and Agent version. Review matching and conflicting inline schemas, missing declarations, dynamic contracts and versioned bindings on each entry.

Review every consumer, including Flow Model Profile overrides, routed Agents and callers with dynamic contracts. For an equivalent contract, retain the published Agent schema. For a missing or conflicting contract, decide the intended result separately for each Agent and publish the corrected revision. Agent authoring and publication remain available during that review, and model execution with the legacy profile remains blocked until migration. Republish dependent Flows as needed to adopt a changed pin. A shared profile can have text consumers alongside several distinct JSON contracts. After the review, `POST` to the same migration URL with the preview's `If-Match` ETag to remove the obsolete declaration. The cleanup updates the ETag and retains the profile generation, so equivalent published Agent pins remain usable.

For Bootstrap, YAML and Packs, update the affected Agent declarations and remove the Model Profile's `definition.output` before importing. Imports containing non-default legacy output report `model_profile_output_migration_required`. Update the owning Pack source when it manages the profile. Repeat the review before applying the migration if the profile's version changes.

Agent management and Agent Runner always call the canonical Management and Runtime APIs, even when the remaining console dashboard uses simulated projections. Saving an agent activates its current generation; **Reconcile runtime** retries that idempotent activation manually. A successful replacement is made ready before superseded instances are deprovisioned. A Run resolves the current persisted Model Profile, invokes the deployment model through Microsoft Agent Framework and the selected provider, and records the provider, model, temperature, and maximum output tokens actually used. Advanced overrides accept only `temperature` and `maxOutputTokens`; provider, endpoint, and model overrides are rejected.

The Agent Runner execution details and Runtime Run API show the final input, output, and total tokens reported by the model provider. Each counter includes all reported model rounds, including calls that request a Tool and calls that receive the Tool result. Counters are absent when the provider supplies no value for them.

The Agent Runner **Tokens** view details each recorded model round, interleaves Tool attempts, and shows the cumulative provider-reported count. The **Appels d’outils** surface (Tool calls in English) displays each attempt and provides on-demand access to a bounded response capture when enabled in the Runner or through `execution.persistToolResponses`. In Agent Runner **Tool calls** and **Tokens**, opening a relay attempt shows the target invocation under that specific attempt. The execution timing chart places the relay and its targets on one time axis. The Flow Runner exposes the inspection components with per-step totals. Tool argument retention has a separate switch. Response retention also enables bounded captures of the Tool results supplied to a model call, accessible from **Tokens**, **Trace**, or Flow **Activity**.

### Work plane

Submit work through the canonical Work Plane API:

```powershell
$body = @{ type = "question"; title = "SQL review"; instruction = "How can I optimize this SQL query?" } | ConvertTo-Json
$work = Invoke-RestMethod -Method Post -ContentType application/json -Body $body "http://localhost:5100/api/work/workitems"
Invoke-RestMethod "http://localhost:5100/api/work/workitems/$($work.id)"
Invoke-RestMethod "http://localhost:5100/api/work/workitems/$($work.id)/result"
```

The local adapter queues the request, executes it through the existing Runtime Plane, and applies stable execution events to the persisted `WorkItem`. Work data is stored independently in `.agentstration/work-plane.db`.

### Flow definitions

Create and publish a Direct Flow:

```powershell
$flow = @{
  name = "sql-direct"
  description = "Sends SQL work to the SQL expert"
  kind = "Direct"
  version = "1.0.0"
  enabled = $true
  definition = @{ flowKind = "direct"; target = @{ kind = "Agent"; id = "sql-expert" } }
} | ConvertTo-Json -Depth 8
Invoke-RestMethod -Method Post -ContentType application/json -Body $flow "http://localhost:5100/api/flows"
Invoke-RestMethod -Method Post -ContentType application/json -Body (@{ version="1.0.0"; activate=$true } | ConvertTo-Json) "http://localhost:5100/api/flows/sql-direct/versions"
```

Flow definitions are stored in `.agentstration/flow-plane.db`. Published versions are immutable; a `WorkItem` may carry a lightweight exact or active `FlowReference` without embedding the definition.

The Flow console at `/flows` provides creation templates, a four-zone visual designer, Designer/Definition/Split modes, YAML source editing, validation, optimistic draft saving, publication, published versions and per-Flow Runs. The specialized UI lives in the `Agentstration.Web.FlowDesigner` Razor Class Library: Z.Blazor.Diagrams owns canvas interaction and BlazorMonaco provides the locally served Monaco editor, while `Agentstration.Web` supplies backend and resource adapters. A Draft Run validates its JSON input and retains its exact draft revision, hash, and immutable definition snapshot. Run details receive differential SignalR events with replay from persisted history; `/flow-runs` provides the global searchable Run history. Flow data remains in the independent `.agentstration/flow-plane.db` store.

### Reusable Schemas

Standalone XSD 1.0 contracts (`xml-xsd`) and independent XML-to-JSON mapping declarations (`xml-json-transformation`) also work locally. Explicit exposure creates a named function with exact declaration/engine/input/output evidence. Declaration-only Bootstrap creates no named function. See [Transformation Schemas](transformation-schemas.md) and ADR-0238 for rules, processing limits and the synthetic RSS example.

The Schema library at `/schemas` owns scoped format-neutral drafts and immutable published versions. The built-in `json-schema` handler supports the 2020-12 dialect without AEP and exposes governed definition and instance validation through `/api/schemas/formats`. Provider selection uses explicit identities, capabilities, availability and default designation; ambiguous providers are rejected instead of being selected by registration order.

The reusable editor offers visual authoring for the bounded common JSON Schema subset, Monaco source editing and instance preview. Definitions using unsupported composition or reference constructs remain source-only and are preserved without a lossy visual round trip. See [Schemas](../concepts/schemas.md) and [ADR-0170](../decisions/0170-schema-format-resolution-is-explicit.md).

## MCP

The official C# MCP SDK exposes Streamable HTTP at `http://localhost:5100/mcp`. Example VS Code `.vscode/mcp.json`:

```json
{
  "servers": {
    "agentstration": {
      "type": "http",
      "url": "http://localhost:5100/mcp"
    }
  }
}
```

The authenticated server dynamically publishes enabled Workspace Tool Definitions and bounded internal Tools through `tools/list`. Built-in Tools cross the ordinary governance and audit pipeline, while Flow-backed Tool Definitions use the durable root Flow submission boundary and return operation receipts. The endpoint does not expose generic Management CRUD or an unrestricted Flow launcher. Governed external MCP and AEP tool providers continue to be discovered and executed through the Tool catalog rather than being republished automatically.

## Runtime and MAF observability

General incoming and outgoing HTTP diagnostics can also be configured independently of GenAI, including opt-in bounded request/response JSON content and correlated Aspire trace events. See [HTTP diagnostics](http-diagnostics.md) for configuration, supported host boundaries and streaming behavior.

GenAI observability is enabled by default without capturing prompts or responses. A Runtime Run produces correlated OpenTelemetry spans for the Runtime lifecycle, the Microsoft Agent Framework invocation, the effective `IChatClient` request, and the outbound HTTP call. Structured Runtime logs carry the same Run and agent correlation scope.

Run through Aspire to inspect traces, metrics, and logs in the local dashboard:

```powershell
dotnet run --project src/Agentstration.AppHost
```

For a direct Web launch, set `OTEL_EXPORTER_OTLP_ENDPOINT` to any OTLP-compatible collector. Disable GenAI instrumentation, without affecting normal execution, with:

```json
{
  "Observability": {
    "GenAI": {
      "Enabled": false
    }
  }
}
```

Prompt, response, function argument, function result, credential, and authorization-header capture is intentionally unavailable in the default logging pipeline. Runtime inputs and outputs remain inspectable through the Runtime Run API and console rather than being duplicated into operational telemetry.

For local troubleshooting only, Development can capture the final JSON body sent by the legacy OpenAI-compatible transport and by the AEP model-provider client. The AEP request capture shows the exact messages, including the system message produced from agent instructions, immediately before the request leaves Agentstration. The out-of-process extension does not capture its provider-native request by default:

```json
{
  "Observability": {
    "GenAI": {
      "HttpPayloadCapture": {
        "Enabled": true,
        "MaximumBodyLength": 16384,
        "CaptureResponse": false
      }
    }
  }
}
```

The capture creates a correlated `gen_ai.http.payload_capture` span between the GenAI `chat` span and the network `POST`, and also emits structured payload logs. It removes URI query strings, never records HTTP headers, recursively redacts common JSON credential fields, and truncates the captured value. The application refuses to start with this option outside `Development`. Capturing responses is disabled by default because it buffers the complete response and therefore changes streaming behavior. These spans and logs are exported through OTLP when an exporter is configured, so the collector and its retention policy must be treated as containing sensitive data. In an AEP deployment this proves what Agentstration sent to the extension; inspecting the extension-to-model native payload still requires provider-side diagnostics.

## Quality gates

```powershell
dotnet build Agentstration.slnx --configuration Release
dotnet test --solution Agentstration.slnx --configuration Release --minimum-expected-tests 1
```

Warnings are errors, .NET analyzers are enabled, and NuGet audit findings fail restore. The test suite covers Management, Work, Workplace, Flow, Runtime, Triggers, Packs, Agents, workspace isolation, MCP infrastructure, REST startup, and dependency rules.

## Current boundaries

This is a product foundation, not a production multi-tenant release. Pack dependency resolution, updates, signatures and Gallery access, parallel Flow scheduling, loops, arbitrary graph waits, HumanApproval nodes, subflows, semantic/LLM routing, durable distributed Work dispatch, authorization coverage outside the first Management/identity vertical, external-only identity provisioning, external artifact storage, general retry policies, provider-level tool idempotency, revision traffic splitting, dedicated process/container hosting, Foundry bindings, and runtime session storage remain planned. Interactive orchestration recovery is implemented for the standalone SQLite/MAF path; it provides at-least-once execution and does not claim exactly-once external effects.

See [architecture](../architecture.md), [decisions](../decisions/index.md), [security](https://github.com/gbaudrit/microsoft-agent-framework/blob/main/SECURITY.md), and [contributing](https://github.com/gbaudrit/microsoft-agent-framework/blob/main/CONTRIBUTING.md).
