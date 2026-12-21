# Agentstration

**The open-source, self-hosted control plane for AI agents.**

Agentstration lets you define governed agents, model profiles and tools, compose them into versioned Flows, distribute reusable Packs, and execute and track delegated work from an operations Console or the end-user Workplace.

It is built on the Microsoft .NET AI stack and currently executes agents through Microsoft Agent Framework (MAF), while keeping application contracts provider-neutral and cloud-optional. Real agents can run fully locally through Ollama, llama.cpp or LocalAI; no Azure subscription is required.

- **Website:** [www.agentstration.io/en](https://www.agentstration.io/en/)
- **Documentation:** [docs.agentstration.io](https://docs.agentstration.io/)
- **Project status:** public alpha, under active `0.x` development

## What is implemented

### Governed agent platform

- declarative, scoped Agents, Model Profiles, deployments, Extension registrations and tool catalogs, with Instance-owned model and runtime infrastructure;
- Ollama, llama.cpp and LocalAI integrations through autonomous, versioned AEP contributions;
- governed Tool execution with enablement checks, ordered hooks, workspace guards, human approval and durable audit records;
- local Secrets and Vault management;
- local accounts, external identity links, stable Principals, workspace memberships, scoped RBAC and security auditing.

### Flows and durable execution

- editable Flow drafts, immutable published versions and observable Flow Runs;
- structured Direct, Routing and Workflow Flows with typed steps and transitions;
- explicit [Workspace seed initialization](docs/reference/workspace-seeds.md) with pinned Bootstrap review, installed prerequisites and Project connector handover;
- durable [terminal Work usage](docs/reference/work-usage.md) with canonical token coverage, immutable corrections and recoverable shared accounting;
- recoverable [Coding issue delivery](docs/reference/coding-delivery.md) from retained native checks to one code commit, draft PR and shared progress/accounting;
- optional [local native Coding execution](docs/reference/coding-worker.md) through an isolated, compatible AWP worker with pinned harness/repository inputs and retained result/usage evidence;
- Microsoft Agent Framework orchestration modes, including Sequential, Concurrent, Handoff, Group Chat and Magentic;
- durable interactive execution for text, choice, confirmation and tool-approval requests;
- persisted checkpoints, selected revisions and run traces so supported executions can be reconstructed after a restart.

### Work Plane and Workplace

- durable Work Items, interactions, Tasks, Pending Actions, results, artifacts and notifications;
- atomic creation and bounded retrieval of durable functional task trees through the [Work API](docs/reference/task-trees.md), with retry-safe identities, Workspace/principal isolation and evidence-based consolidation of required children;
- durable [WorkPlan revisions](docs/reference/work-plans.md), validated dependency graphs, explicit activation and task readiness based on functional acceptance;
- reviewed [YAML Work data import](docs/reference/work-data.md) from local files or a protected exact-revision tracking connector, with draft-only preparation, optional logical epics and durable partial/restart receipts;
- Entries as governed user-facing access points to immutable Flow versions;
- workspace Dashboards that organize published Entries without exposing runtime details;
- a responsive, conversation-first Workplace that projects agent turns, progress, human input and outcomes;
- an operations Console for configuration, supervision, run inspection and governance.
- a generic Console Entry interaction surface that reuses durable conversations, tasks, pending actions, results and artifacts for Console-exposed Entries;
- a permission-aware Console Conversations view for returning to durable Entry interactions in the selected Workspace;
- Console Resource Plan review with saved per-agent profile choices, proposed changes, dependency graph, validation, and activity history.

### Packs and automation

- immutable, explicitly scoped Source identities and versioned publisher definitions, per-Channel Agentstration compatibility, optional exact-digest publisher verification, plus a bounded AEP Git provider that pins explicit Channel refs to exact commits before materialization;
- offline ZIP Pack installation with deterministic `publisher.name` namespaces and retained provenance;
- Pack inventory, resource bindings, exact-source forks, local authoring and builds, replacement and modification-safe uninstall;
- Pack Studio and workspace composition for ordinary Agentstration resources—Packs distribute resources but are never executed;
- workspace-scoped schedule Triggers supporting one-time, interval and Quartz cron schedules, IANA time zones, occurrence history, misfire/concurrency policies and `Run now`;
- Triggers submit autonomous Work to a Flow, including namespaced Flows installed by Packs. They do not introduce a second runtime.

## Architecture

Agentstration is a modular monolith with explicit **Management**, **Runtime**, **Work** and **Flow** boundaries:

- the **Management Plane** owns governed definitions and desired state;
- the **Runtime Plane** materializes and executes agents through provider-neutral contracts;
- the **Work Plane** receives, represents and tracks delegated work and its outcomes;
- the **Flow module** owns composition, publication, orchestration and durable Flow Runs.

Packs form a distribution layer above these boundaries. The repository produces multiple local hosts from one codebase: the operations Console and authoritative server, the standalone Workplace, the Work API and an Aspire AppHost. SQLite-backed stores keep the main module boundaries explicit. Resource Planning owns durable reviewed proposals outside executable Management state.

The Agentstration Extension Protocol SDK, conformance validator, CLI, samples and standalone Inspector are staged autonomously in [`aep/`](aep/README.md). AEP gives extensions versioned discovery, capability and option contracts without leaking provider-specific concerns into portable Agentstration resources.

The independent [Tracking Contract (ATC) SDK](atc/README.md) defines versioned tracking semantics over MCP, with typed client/server adapters, optional AEP declarations and deterministic conformance fixtures. It supports repository and non-repository targets without an agent or LLM; product/provider adoption is tracked separately. The optional [GitHub extension](docs/reference/coding-github.md) now implements service-backed ATC/AFC through named Project connections and protected per-service credentials.

The ten autonomous extension executables live in [`src/extensions/`](src/extensions/),
with their existing project names and independent packaging. Product-owned extension
management modules remain directly under `src/`; the MAF AWP Worker is a separate
executable outside the extension directory.

Connected Services, their service types and their protocol-specific operation types are scoped product resources. A type may be bootstrapped by Core, authored by a user or materialized from an AEP contribution with extension governance; a configured service pins one exact type revision, while durable Flow-backed discovery materializes validated read-only operations. The REST surfaces and localized Console journeys are documented in [Connected Services API](docs/reference/connected-services.md); consumer bindings such as Storage/OpenDAL remain explicit and do not couple extensions together.

The standalone Agentstration Storage Contract SDK is staged in [`asc/`](asc/README.md): neutral bounded content and document contracts, MCP client/server adapters, offline samples and conformance tests. Its `ASC.mcp.v1` exposure integrates product Storage resources through explicit AEP mappings; it does not promise durable Snapshot retention.

The independent [Forge Contract (AFC) SDK](afc/README.md) exposes repository resolution, change requests and revision-bound review/check observations over MCP. It supplies typed client/server adapters, optional AEP declarations and an authenticated offline fixture; Git transport, tracking authority and product delivery orchestration retain their separate owners.

Read the [architecture overview](https://docs.agentstration.io/architecture/overview) and [current capabilities reference](https://docs.agentstration.io/reference/current-capabilities) for the detailed boundaries and guarantees.

## Quick start

### Requirements

- the .NET SDK selected by [`global.json`](global.json), currently .NET SDK 10.0.300 with compatible feature-band roll-forward;
- Ollama, llama.cpp or LocalAI to execute real agents locally;
- optionally Docker for container-based local model or Compose workflows.

### Run locally

```powershell
git clone https://github.com/gbaudrit/agentstration.git
cd agentstration

dotnet run --project src/Agentstration.Web
```

Open the operations Console at [http://localhost:5100](http://localhost:5100). In local Development, the default `http` and `https` launch profiles enable the `development` profile from the versioned bootstrap catalog and create the public fixture `admin / admin`, Tenant `dev`, and Workspace `default` on a fresh instance.

The operations Console also has an independently hostable process shell. Keep the authoritative server running and start it from another terminal:

```powershell
dotnet run --project src/Agentstration.Console.Web --launch-profile https
```

Open [https://localhost:7190](https://localhost:7190). Its Management, Work, Flow, and Runtime origins are configured independently under `Agentstration:*Api:BaseAddress`. Private BFF calls use a dedicated instance-bound workload credential. Local login creates an opaque secure cookie backed by server-side BFF state and revalidates the Principal and selected context with the authoritative server on every request. The Console now obtains short-lived internal delegations for server-side API calls to those origins. External OIDC login still depends on #204.

For a manually launched separated Console, provision a credential without displaying it:

```powershell
./scripts/security/provision-bff-workload.ps1 -OutputPath ./.agentstration/bff-workload/console-bff/primary.key
```

Configure `Agentstration:BffWorkload` on `Agentstration.Console.Web` and `Agentstration:BffWorkloadTrust` on the authoritative `Agentstration.Web` with the same workload ID (`console-bff`), credential ID, credential-file path, and target/authoritative instance ID. Add a second credential entry for overlap, move the Console to it, then set `Revoked=true` on the old server entry. Aspire and Compose provision their development credential automatically; committed configuration never contains its value.

The authoritative server generates its RS256 delegation key in `Data:Directory` on first use. For a stable multi-instance deployment, configure `Agentstration:InternalDelegation:SigningKeyFile` to the same protected private-key file on every authoritative API replica. To rotate, switch to a new private-key file and list the old public-key PEM under `Agentstration:InternalDelegation:PreviousPublicKeyFiles`; retain it for at least the configured token lifetime (120 seconds by default), then remove it. The separated Console's in-memory session store is a single-replica default; a shared `IBffServerSessionStore` is required for session continuity across Console replicas. See ADR-0115 and ADR-0116.

Use `--launch-profile http-NoBootstrap` or `--launch-profile https-NoBootstrap` to start Development without applying initial profiles. These launch profiles retain the catalog path and selected profiles but set `InitialBootstrapEnabled` to `false`. Published applications, Production, and runs using `--no-launch-profile` do not activate the Development profile. Without declarative bootstrap, `/bootstrap` remains available to create the first global local administrator plus the initial Tenant and Workspace interactively.

An enabled startup skips a composition that already succeeded for the same target with the same ordered profiles, files, and configured bindings. See the [declarative bootstrap reference](docs/reference/declarative-bootstrap.md).

When `Agentstration.AppHost` is the Visual Studio startup project, select its `https` profile for the default bootstrap or `https-NoBootstrap` to disable it for the orchestrated Console resource.

For occasional access from another machine on your private network, select the AppHost's `https-LAN` profile (`https-LAN-NoBootstrap` without initial bootstrap). It adds HTTPS access to the Console on port `7101` and Workplace on port `7181`. See the [LAN profile setup](docs/getting-started/local-installation.md#optional-aspire-lan-profile) for certificate and firewall configuration.

The AppHost's `appsettings.json` controls Git and GitHub extension startup independently:

```json
{
  "Git": { "Enabled": true },
  "GitHub": { "Enabled": true }
}
```

Git remains enabled by default; GitHub is disabled by default. Enabled extensions join the usual AEP
enrollment and health checks, with journals isolated under the development slot. Set either flag to
`false` to omit its process and enrollment configuration. AppHost forwards technical `GitSourceProvider`,
`GitOperations` and `GitHub` policy settings to the corresponding extension. Git writes still require
`GitOperations:Enabled=true` and explicit `GitOperations:AllowedRepositories`; starting an extension
does not grant repository access. Account credentials and repository-specific configuration belong
to the [Connected Services](docs/reference/coding-github.md), supplied during Bootstrap.

Aspire also starts one independent Microsoft Agent Framework Runtime Worker by default. Set
`Agentstration:RuntimeWorkers:Count` on the AppHost to start between 1 and 16 independently
identified Worker processes. For direct startup, keep the authoritative server running and launch
the Worker from another terminal:

```powershell
./scripts/runtime/start-maf-worker.ps1 -AuthorityUrl http://localhost:5100
```

On first start the Worker announces its stable identity and waits for a pairing code entered through
standard input. Issue that code from the AWP Worker administration API, then enter it in the Worker
terminal. The resulting credential is stored in the ignored `.agentstration` state directory. The
pairing code and credential value are never accepted as ordinary command-line arguments.

After initialization, a Platform administrator can open **System > Bootstrap profiles** to compose profiles in a defined order, preview every create, skip, conflict, or validation error, select an explicit Tenant or Workspace target when required, and confirm the application. Manual applications are retained in durable history. A profile declares its scope in a reserved `profile.yaml`:

```yaml
apiVersion: agentstration.io/v1
kind: BootstrapProfile
metadata:
  name: workspace-tools
definition:
  displayName: Workspace tools
  version: 1.0.0
  description: Reusable tools and agents for one Workspace
  targetScope: workspace
  bindings:
    - name: agent-model
      targetKind: modelProfile
      displayName: Agent model
      description: Model Profile selected for the reusable agents
      required: true
```

Use an explicit `X.Y.Z` version for each profile release. A descriptor without a version uses `1.0.0`. After the first application, changing the profile contents under the same version is rejected. Open **System → Bootstrap profiles → Applied Bootstrap profiles** to see registered versions and the application history for the exact Instance, Tenant, or Workspace. Each application lists the resources it processed. The resource Identity card shows **Applied by** with its Bootstrap profile version. Pack-managed resources keep their Pack origin.

Workspace profiles can declare typed bindings so their ordinary editable resources do not embed environment-specific names. The Console asks for each target before preview; API callers provide the same profile-qualified selections. A binding may define `defaultTarget` for non-interactive use. Only a structured reference object is substituted, never arbitrary YAML text:

```yaml
definition:
  displayName: Support agent
  instructions: Answer support questions concisely.
  modelProfile:
    binding: agent-model
  runtimeProfile:
    name: maf-builtin
    namespace: default
```

Selections are included in the preview digest and retained as resource references in application history. They may target an existing resource or one planned earlier in the same composition. Secret bindings retain only the Secret reference; secret values are never copied into the profile, preview, or history.

A Workspace profile can install an existing local Pack while preserving Pack ownership and immutability. The archive path is relative to the profile directory; HTTP sources and replacement of an installed Pack are intentionally rejected:

```yaml
apiVersion: agentstration.io/v1
kind: PackInstallation
metadata:
  name: standard-tools
definition:
  source:
    path: artifacts/standard-tools.zip
  bindings: []
```

A Bootstrap profile may create ordinary resources directly from their normal YAML manifests. `ModelProvider` and `RuntimeProfile` are Instance-only and must be declared in an Instance profile. `ModelProfile`, `Agent`, and Flow follow the profile target and may be Instance-, Tenant-, or Workspace-owned; `Entry` remains Workspace-owned. Narrower consumers require explicit access grants to protected ancestor resources. Unlike resources installed from a Pack, directly created resources have no Pack provenance and remain editable through their usual Console and API surfaces. Flat profiles evaluate root files in lexical order. A descriptor may select nested manifests explicitly with ordered `definition.resources` paths (for example `flows/coding.yaml`); only those files are applied. An Instance infrastructure profile must be applied before a narrower consumer profile. A published Entry targeting a Flow requires that Flow to already have, or create earlier in the same application, an active published version.

For example, this creates an editable Agent using resources declared earlier in the same profile:

```yaml
apiVersion: agentstration.io/v1
kind: Agent
metadata:
  name: support-agent
definition:
  displayName: Support agent
  instructions: Answer support questions concisely.
  modelProfile:
    name: support-model
  runtimeProfile:
    name: local-runtime
    scopeRef: /instance
  tools: []
```

In the Development environment, the complete interactive HTTP API reference is available at [http://localhost:5100/swagger](http://localhost:5100/swagger), backed by the OpenAPI document at [http://localhost:5100/openapi/v1.json](http://localhost:5100/openapi/v1.json). Swagger supports the current Console session cookie and JWT bearer tokens; SignalR and MCP remain separate transports.

`Managed` is the normal execution mode. Configure an Ollama, llama.cpp or LocalAI provider and bind a Model Profile to run real agents entirely on your machine. The provider endpoint and selected model are resolved from Agentstration's persisted resources.

For a first UI exploration, automated test or diagnostic session without any model, use the deterministic fallback:

```powershell
$env:AI__Provider = "Deterministic"
dotnet run --project src/Agentstration.Web
```

Deterministic mode produces reproducible simulated responses. It is not a substitute for a local model and is not the normal production path.

To run the end-user Workplace, keep the authoritative server running and start a second terminal:

```powershell
dotnet run --project src/Agentstration.Workplace.Web
```

Open [http://localhost:5180](http://localhost:5180). The Workplace API defaults to the server at `http://localhost:5100`.

For Aspire orchestration and its local dashboard:

```powershell
dotnet run --project src/Agentstration.AppHost
```

Or use one of the provider-specific Compose topologies. For Ollama:

```powershell
docker compose -f deploy/compose/ollama.yml up --build
```

This topology includes Ollama, its AEP extension, the Utilities extension, and a persistent model volume. Pull models explicitly with `docker compose -f deploy/compose/ollama.yml exec ollama ollama pull <model>`; Compose never downloads one implicitly. The `deploy/compose/llama-cpp.yml` and `deploy/compose/localai.yml` topologies likewise include their inference server, matching AEP extension, Utilities, and persistent model storage. llama.cpp expects an explicitly supplied GGUF file; LocalAI starts with an empty model catalog. Each extension authenticates through an isolated Compose-owned SharedKeyFile volume. Set `AI_PROVIDER=Deterministic` for the explicit offline fallback. `deploy/compose/base.yml` retains the canonical deterministic extension topology without an inference server.

SQLite remains the standalone default. To start the optional PostgreSQL 17 variant, create the ignored environment file, replace its disposable development password, and combine a topology with the shared PostgreSQL overlay:

```powershell
Copy-Item deploy/compose/.env.postgresql.example deploy/compose/.env.postgresql
docker compose --env-file deploy/compose/.env.postgresql -f deploy/compose/ollama.yml -f deploy/compose/postgresql.yml up --build
```

Replace `ollama.yml` with `base.yml`, `llama-cpp.yml`, or `localai.yml` to select another PostgreSQL-backed variant. PostgreSQL stores relational module data in seven schemas but leaves secrets, Data Protection keys, Pack archives, and Work artifacts on the existing file stores. Changing provider does not migrate SQLite data. Startup bootstrap is coordinated through a durable fenced initialization lease, but this does not by itself make every runtime subsystem safe for horizontally scaled operation. Readiness is exposed at `/health/ready`; `/health` remains liveness.

For Aspire, set `Agentstration:Storage:Provider=PostgreSql`. Its generated password is persisted in user-secrets and relational data is kept in the worktree-isolated Docker volume `agentstration-<slot>-<instance-id>-postgresql`; file-backed state remains under the slot data directory. See [configuration](docs/getting-started/configuration.md#postgresql-storage-profile) for startup behavior, reset, troubleshooting, and backup guidance.

Set `OpenDal__Enabled=true` before starting Aspire to launch the [OpenDAL Storage extension](docs/reference/opendal-extension.md#run-with-aspire-in-development). Aspire supplies its local storage directory and AEP enrollment settings.

Aspire starts Agentstration's local AEP extensions against existing inference servers. The Microsoft Foundry extension is opt-in through `Foundry:Enabled=true` or the optional Compose overlay; each Model Provider supplies its own endpoints and downstream identity through AEP Value Bindings. It supports deployment discovery, text chat, streaming and governed Tool calls. The optional Crawl4AI acquisition extension uses `Crawl4AI:Enabled=true`; Aspire then starts its pinned, authenticated Crawl4AI container by default, while `Crawl4AI:Provisioning=External` preserves connection to an independently operated service. See [Crawl4AI web acquisition](docs/reference/crawl4ai-web-acquisition.md). The independently deployed [governed OpenAPI extension](docs/reference/openapi-extension.md) validates OpenAPI 3.0/3.1 contracts, discovers bounded operations, and invokes only explicitly promoted Data Source targets. Provider-specific Compose files isolate Ollama, llama.cpp, and LocalAI, with each topology owning its inference service and model storage. No topology downloads a model implicitly. Follow the [local installation guide](https://docs.agentstration.io/getting-started/local-installation) and [model provider guide](https://docs.agentstration.io/concepts/model-providers) for provider-specific setup.

## Build and test

```powershell
dotnet build Agentstration.slnx --configuration Release
dotnet test --solution Agentstration.Tests.Fast.slnx --configuration Release --no-build --minimum-expected-tests 1
dotnet test --solution Agentstration.Tests.Integration.slnx --configuration Release --no-build --minimum-expected-tests 1
```

Browser-level UX smoke tests and the reusable capture runner live under `automation/playwright`. They start isolated local Console and Workplace hosts with deterministic AI. See [Browser automation](docs/contributing/browser-automation.md) for setup and commands.

Warnings are treated as errors, .NET analyzers are enabled and NuGet audit findings fail restore. The fast and integration lanes together provide complete required functional validation while remaining offline and cost-free; real-provider and performance workloads are opt-in. See the [test lane guide](docs/contributing/testing.md) for project classification and focused commands.

## Documentation

The published documentation at [docs.agentstration.io](https://docs.agentstration.io/) tracks the current development branch and covers:

- [getting started](https://docs.agentstration.io/getting-started/overview);
- [concepts](https://docs.agentstration.io/concepts/overview);
- [architecture](https://docs.agentstration.io/architecture/overview);
- [reference](https://docs.agentstration.io/reference/overview);
- [Architecture Decision Records](https://docs.agentstration.io/decisions);
- [contributor guidance](https://docs.agentstration.io/contributing/overview).

The Markdown and MDX files under `docs/` are the source of truth; `docs/site/` contains the Docusaurus renderer. To work on the site locally, follow [Working on the documentation](docs/contributing/documentation.md).

## Project status

Agentstration is a **public alpha** under active `0.x` development. Public APIs, resource contracts and package formats may still change. It is a product foundation, not yet a production multi-tenant release; planned capabilities and current limits are identified explicitly in the documentation.

Product versions follow Semantic Versioning and are published as immutable `v<version>` tags with matching technical notes under `docs/releases/`.

## License

Agentstration is licensed under the [Apache License 2.0](LICENSE). The license includes an explicit patent grant; trademarks and product names are not licensed except as required for customary attribution. See [NOTICE](NOTICE) for attribution information.

## Contributing

Contributions are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md), the [Code of Conduct](CODE_OF_CONDUCT.md) and the [Security policy](SECURITY.md) before opening a substantial change.
