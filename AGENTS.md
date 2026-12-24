# AGENTS.md

## Purpose

This repository contains **Agentstration**, an open-source, self-hosted agent platform built with the Microsoft .NET AI stack. Its guiding principles are:

- Microsoft-first, provider-neutral, cloud-optional.
- A standalone, executable product before a distributed architecture.
- A modular monolith with explicit boundaries.
- Workspace isolation, durable execution, and safe local defaults.

These instructions apply to the entire repository.

## Start Here

Before making a non-trivial change, read:

- `README.md` for supported workflows and launch instructions.
- `docs/architecture.md` for boundaries, current flows, and planned increments.
- Relevant records in `docs/decisions/` for established architectural decisions.
- For persisted Console resource screens, follow `docs/ux/resource-screen-authoring.md` for the shared template, composition order and required component mapping.
- For Console resource list screens, follow `docs/ux/list-screen-authoring.md` for the shared page template, column/filter declarations and explicit pagination/count semantics.

Console resource presentation must not expose internal Instance/Tenant operational Workspaces in normal headers, Identity, creation/review summaries, pickers or collection badges. For resources backed by such a Workspace, present their logical administrative scope; in Workspace mode, show the actual user Workspace. Ordinary and inherited resources continue to show their actual resource owner. Preserve physical ownership internally for authorization, persistence, commands and faithful technical exports. Follow the operational Workspace rules in the UX guides.

Inspect the existing implementation before adding a new abstraction. This is an intentionally small MVP; extend the current verticals instead of creating parallel frameworks.

## Repository Map

```text
src/
  Agentstration.Application/     Work and Workplace use cases
  Agentstration.Flow/            Flow definitions, discriminated specs, references
  Agentstration.Flow.Application/
  Agentstration.Flow.Contracts/
  Agentstration.Flow.Storage.Abstractions/
  Agentstration.Flow.Storage.Sqlite/
  Agentstration.Infrastructure/  Composition adapters for current modules
  Agentstration.Bootstrap.Contracts/ Composed Bootstrap application and transport contracts
  Agentstration.Api.Contracts/   Family-neutral HTTP collection contracts
  Agentstration.*.Api/           Family-owned endpoint modules composed by Agentstration.Api
  Agentstration.*.Contracts/     Public contracts owned by each resource family
  Agentstration.ResourceManagement.Contracts/ Generic resource and Bootstrap handler contracts
  Agentstration.Extensions/      Extension registration and inventory use cases
  Agentstration.Extensions.Aep/  AEP enrollment use cases
  extensions/                   Autonomous AEP extension executables (Foundry, OpenAPI, OpenDAL, Crawl4AI, PostgreSQL, Ollama, llama.cpp, LocalAI, Git and Utilities)
  Agentstration.Identity.Contracts/ Identity, authorization and PAT contracts
  Agentstration.Identity/        Identity, authorization, scope and audit use cases
  Agentstration.Security.Contracts/ Provider-neutral security audit contracts
  Agentstration.Models.Application/ Model administration use cases
  Agentstration.Packs.Contracts/   Pack installation, authoring and composition contracts
  Agentstration.Packs/           Pack authoring, installation and composition
  Agentstration.Sources.Contracts/ Source and Source Registry resources, policies and provider contracts
  Agentstration.Sources/         Source and source-registry use cases
  Agentstration.Management.Storage.Sqlite/
  Agentstration.Runtime.Abstractions/
  Agentstration.Runtime.MicrosoftAgentFramework/
  Agentstration.Runtime.Local/
  Agentstration.Runtime.Profiles/  Runtime-profile administration
  Agentstration.Work/             WorkItem aggregate and Runtime-facing port
  Agentstration.Work.Contracts/   Public Work Plane transport contracts
  Agentstration.Work.Storage.Abstractions/
  Agentstration.Work.Storage.Sqlite/
  Agentstration.Web/             REST, Razor Components, MCP, hosted workers
  Agentstration.AppHost/         Aspire orchestration and dashboard
awp/
  src/Agentstration.Awp.Abstractions/ Provider-neutral AWP wire contracts
tests/
  Agentstration.ResourceManagement.Tests/ Fast resource-policy and scope rules
  Agentstration.Schemas.Tests/    Fast schema-format registry behavior
  Agentstration.Secrets.Tests/    Fast secret-capability behavior
  Agentstration.Infrastructure.Tests/ Fast internal-tool and adapter behavior
  Agentstration.Awp.Tests/
  Agentstration.Application.Tests/
  Agentstration.ArchitectureTests/
  Agentstration.Tools.Tests/
  Agentstration.Management.Storage.Tests/
  Agentstration.Management.Sources.Tests/
  Agentstration.Management.Api.Tests/
  Agentstration.Management.Bootstrap.Tests/
  Agentstration.Management.Security.Tests/
  Agentstration.Management.Aep.Tests/
  Agentstration.Performance.Tests/
docs/
  architecture.md
  decisions/
```

## Architectural Rules

Preserve this dependency direction:

```text
Web -> Infrastructure -> Application -> Work
Web -> Management / Flow / Runtime public boundaries
```

- `Application` owns Work and Workplace use cases and provider-neutral ports. It must not depend on provider implementations.
- `Infrastructure` composes the current Management, Runtime, Flow, Work, identity, Pack, Trigger, Tool and provider adapters.
- `Web` is the composition and transport layer. REST endpoints, Razor components, hosted workers, and MCP tools must delegate to the same application services.
- Agentstration is the source of truth for agent definitions, immutable revisions, deployments, and desired state. Never persist a concrete `AIAgent`.
- Management abstractions are owned by their resource families. Identity, authorization and PAT contracts belong to `Agentstration.Identity.Contracts`; provider-neutral audit contracts belong to `Agentstration.Security.Contracts`; Extension and AEP contracts belong to `Agentstration.Extensions.Contracts`; Pack installation, Pack catalog schemas and authoring contracts belong to `Agentstration.Packs.Contracts`; Source and Source Registry contracts, policies, provenance and provider ports belong to `Agentstration.Sources.Contracts`. Packs may consume the narrow Source catalog/content contracts, but Sources must never reference Pack assemblies or own Pack lifecycle orchestration. Generic Bootstrap documents, planning and handler ports belong to `Agentstration.ResourceManagement.Contracts`; composed application/API contracts belong to the narrow `Agentstration.Bootstrap.Contracts` façade. Do not recreate a catch-all Management business module or kind catalogue.
- Concrete Microsoft Agent Framework types belong only in `Agentstration.Runtime.MicrosoftAgentFramework`.
- EF Core and SQLite control-plane implementation details belong only in `Agentstration.Management.Storage.Sqlite`.
- Work Plane EF Core and SQLite details belong only in `Agentstration.Work.Storage.Sqlite`; Work data must not use management or runtime storage.
- Flow domain types must remain provider-neutral. EF Core belongs only in `Agentstration.Flow.Storage.Sqlite`; Flow Core and Application must not reference Runtime, Web, MAF, or concrete storage.
- Published Flow versions are immutable. A WorkItem stores only a FlowReference, never an embedded FlowDefinition.
- `Agentstration.Work` owns functional work state and must delegate technical execution through `IWorkExecutionGateway`.
- Foundry must remain an optional runtime adapter and must not be referenced by Application, storage abstractions, or runtime abstractions.
- Do not put business logic in endpoints, Razor components, MCP tools, hosted workers, or `Program.cs`.
- Do not duplicate use cases for REST, UI, and MCP.
- Keep one deployable ASP.NET Core process. Do not introduce a microservice or external broker unless the task explicitly changes the architecture and an ADR records the decision.
- Add abstractions only when they provide a real testability or interchangeability boundary.

## Domain and Data Invariants

- Every workspace-owned entity and query must include `WorkspaceId`. Never retrieve an owned record by its entity ID alone.
- Use the strongly typed identifiers owned by each current module rather than passing bare `Guid` values across application boundaries.
- Use `TimeProvider` for testable time-dependent behavior; do not scatter `DateTimeOffset.UtcNow` through business code.
- Use `Result<T>` for expected business failures. Let unexpected infrastructure failures surface as exceptions and translate them at the transport boundary.

## Local-First Behavior

- The default configuration must run without Azure, a remote API key, PostgreSQL, Ollama, or another external service.
- Preserve `DeterministicChatClient` as the default automated-test and local fallback path.
- SQLite is the executable default for Management, Work, Flow, Runtime, identity and Trigger scheduling; neither PostgreSQL nor a remote provider may become mandatory.
- Provider-specific behavior belongs behind the existing Model Provider, Runtime, AEP, MCP and `IChatClient` boundaries.
- Centralize NuGet versions in `Directory.Packages.props`; do not put package versions in individual project files.

## Internationalization

- Every product-owned string visible to a user must be localized through `IStringLocalizer` and the appropriate RESX catalog. Do not hard-code UI labels, headings, descriptions, help text, status text, validation messages, accessibility labels, or action text in Razor, Razor Pages, or C#.
- English (`en-US`) is the neutral source and fallback culture. Every new or changed resource key must include a complete French (`fr-FR`) translation in the same change.
- Reuse a feature catalog or a shared UI catalog when ownership is clear; do not create a new catalog for isolated strings or place product UI translations in resource manifests.
- Keep API property names, resource identities, enum values, error codes, persisted values, protocol formats, and other technical identifiers invariant. Localize their presentation at the UI boundary.
- User-authored resource content is outside product RESX catalogs. Preserve the manifest source locale and use the localization-sidecar model defined for those resources when that vertical is available.
- Update localization rendering tests when observable text changes. Resource catalogs must remain valid, duplicate-free, and key-symmetric between the neutral and `fr-FR` files.

## Local Launch Profiles

The standard Development profiles use `deploy/bootstrap/profiles` as the bootstrap catalog, enable initial bootstrap, and apply its `development` profile to a fresh local instance with the public fixture account `admin / admin`. This credential is disposable local test data, not a secret, and must never be reused outside local Development.

For direct Web startup:

```powershell
# Bootstrap enabled; `http` is the default profile.
dotnet run --project src/Agentstration.Web
dotnet run --project src/Agentstration.Web --launch-profile https

# Bootstrap disabled.
dotnet run --project src/Agentstration.Web --launch-profile http-NoBootstrap
dotnet run --project src/Agentstration.Web --launch-profile https-NoBootstrap
```

For Aspire startup:

```powershell
# Bootstrap enabled; `https` is the default AppHost profile.
dotnet run --project src/Agentstration.AppHost

# Bootstrap disabled for the orchestrated Console.
dotnet run --project src/Agentstration.AppHost --launch-profile https-NoBootstrap
```

In Visual Studio, select the profile on the configured startup project. When `Agentstration.AppHost` is the startup project, its profile resolves and forwards the bootstrap catalog path, activation flag, and ordered initial profiles to the Console; profiles from `Agentstration.Web` do not appear in that selector.

Build configuration and host environment are independent. `--configuration Release` still uses the selected Development launch profile and does not disable bootstrap. Use a `NoBootstrap` profile or `--no-launch-profile` when initial bootstrap must be omitted intentionally. `NoBootstrap` controls `Agentstration:Bootstrap:InitialBootstrapEnabled`; it does not hide the catalog or erase `InitialProfiles`.

Catalog profiles may include a reserved `profile.yaml` with kind `BootstrapProfile` and `targetScope` `instance`, `tenant`, or `workspace`. Legacy flat compositions share one scope and target. Console plans select a target per profile and execute Instance, then Tenant, then Workspace profiles; profiles retain their order within a level. Manual application is available to Platform administrators under **System > Bootstrap profiles** and requires an explicit Tenant or Workspace target for scoped profiles. Workspace profiles may directly create editable `ModelProvider`, `RuntimeProfile`, `ModelProfile`, `Agent`, `Flow`, and `Entry` resources; order dependencies before consumers. Keep Pack archives inside their profile and reference them with a relative `PackInstallation` path when Pack ownership and immutability are required; bootstrap installs a missing Pack but never replaces an installed version.

## C# Conventions

- Target .NET 10 and follow `.editorconfig` and `Directory.Build.props`.
- Nullable reference types, .NET analyzers, and warnings-as-errors are required.
- Prefer file-scoped namespaces, immutable records/value objects where appropriate, and constructor injection.
- Pass `CancellationToken` through every asynchronous I/O or long-running operation.
- Do not use service locators, global mutable state, or static accessors for application services.
- Validate configuration at startup and validate commands at application boundaries.
- Keep public contracts small and explicit. Avoid speculative interfaces, generic repositories, and unnecessary base classes.
- Use `System.Text.Json` for JSON unless a concrete compatibility requirement says otherwise.

## Security and Observability

- Never commit secrets, API keys, personal data, generated data stores, or real document contents used for testing.
- A credential may be committed only when it is explicitly documented as a public, disposable Development fixture, such as the local `admin / admin` bootstrap account. Never promote or reuse fixture credentials in an exposed or non-Development environment.
- Never log full documents, prompts, credentials, or sensitive agent output by default.
- Add structured correlation identifiers for relevant Workspace, WorkItem, FlowRun, Runtime Run and agent IDs.
- Enforce workspace access in every new REST, UI, MCP, persistence, and background-processing path.
- Use Problem Details for HTTP errors and `202 Accepted` for accepted asynchronous execution.
- Bound queues, payloads, file types, network calls, and agent execution where the affected path accepts untrusted input.

## Tests

Use MSTest. Add or update tests in the same change as behavior changes.

When creating or splitting a family's test projects, use `Agentstration.<Family>.Tests` for its unit and in-process component tests. Use `Agentstration.<Family>.Integration.Tests` when the family needs tests against a real boundary. Register each project in its corresponding functional lane. [Family test project naming](docs/contributing/testing.md#family-test-project-naming)

At minimum, cover the relevant combination of:

- Happy path and expected validation failures.
- Cross-workspace isolation.
- Idempotent execution events and background worker behavior.
- Deterministic routing and deterministic AI fallback behavior.
- Agent/tool failures, cancellation, and retry-safe state transitions.
- REST and MCP surfaces reusing application services.
- Project dependency rules when introducing or changing references.

Choose the lowest test level that can detect the specified regression. Test isolated rules directly. Exercise collaborating production components in process, with deterministic inputs and controlled time. For an integration test, identify the contract that requires the real boundary. Keep the required functional suites offline and use deterministic model responses.

Prefer Moq on an existing acquisition, storage, publication, or remote-service interface when the test needs a controlled response or must observe an external effect. Keep the system under test and the production code that makes the decision real. For example, exercise the actual mapping and record limit, then verify that a rejected batch never reaches publication. Follow the [test level and boundary guidance](docs/contributing/testing.md#choosing-a-test-level).

Before removing an integration test or data row, map each observable guarantee to a named replacement test and any integration test that still exercises the real boundary. Run them on the relevant profiles and record the results under **Validation** in the PR. Keep the original case while equivalence is unresolved or a required profile was skipped. See [Migrating integration tests](docs/contributing/testing.md#migrating-integration-tests).

### UX test scenario follow-up

- For a feature or issue that adds or materially changes a Console or Workplace user journey, create a separate, independent issue using the Technical task form and both `technical-task` and `test-scenario-task` labels. Create it after the implementation issue exists and before opening the UX implementation pull request. Do not attach this deferred implementation Task as a Sub-issue of the implementation issue. Instead, use GitHub's native issue dependency relationship: the scenario task is `Blocked by` the implementation issue, never the reverse. Verify the relationship in both directions. Link both issues in their bodies for readability; textual references do not replace the native dependency. The scenario task must name the routes, deterministic prerequisites, user actions, and observable success and expected-failure assertions. If an existing Playwright journey already covers the changed behavior, record the evidence and an explicit `Not applicable` decision in the implementation issue and UX pull request instead.
- For every implementation initiative requiring at least one deferred UX scenario, create or reuse a dedicated standalone native `Feature` for UX coverage, even if it has only one scenario. Use the Technical task form (Testing category), retain `technical-task`, and name it `<initiative> UX coverage` (for example, `Durable execution UX coverage`). Reserve `test-scenario-task` for the individual scenario Tasks, not their coverage Feature. The coverage Feature owns the observable, validated browser-coverage outcome; do not create a duplicate scenario for the umbrella itself.
- Attach every corresponding deferred UX Task as a native Sub-issue of that coverage Feature, not of its implementation issue, Feature or Epic. Keep the coverage Feature outside the implementation hierarchy: it has no parent and is associated with its implementation initiative through a non-blocking native `Related to` relationship. Preserve each scenario's separate native `Blocked by` dependency on its own implementation issue; neither the coverage Feature nor its Tasks block implementation closure. Verify native relationships and link the relevant issue numbers in the bodies.
- Assign the scenario Tasks and coverage Feature to the implementation delivery milestone when assigned. Reuse the coverage Feature for the same initiative and delivery milestone; when an initiative spans milestones, keep coverage aligned with the individual scenario delivery milestone and do not move unrelated scenarios. If no milestone is assigned, do not invent one. When reconciling existing work, locate and reuse applicable coverage Features and existing scenario Tasks; migrate only their qualification hierarchy and preserve dependencies, criteria and recorded evidence. If existing coverage makes all deferred follow-ups not applicable, no coverage Feature is required. Create or reuse the coverage Feature and verify its relationships before opening the UX implementation pull request.
- Mark the scenario task as awaiting UX validation and link the UX pull request when it exists. Do not start the new reusable Playwright journey until the implementation issue is closed as Done, the UX review Stage (when present) has completed with explicit maintainer UX acceptance of the relevant revision (otherwise acceptance is recorded in the implementation issue or PR), and the corresponding implementation PR has merged into the relevant delivery branch. Where still waiting for the UX review Stage, keep the scenario in Backlog even if its direct implementation blocker is closed; do not add a dependency from implementation to coverage. Record the acceptance and merged PR in the scenario. A merge alone is not explicit UX acceptance.
- Link the scenario Task and its coverage Feature in the UX pull request. The UX pull request must still add or update tests for behavior changes, repair any existing Playwright tests affected by the change, and run the required browser smoke checks. Deferral applies only to the new reusable UX scenario, not to existing regression checks or the required offline test suites.
- Close the implementation issue independently once its implementation acceptance criteria, required implementation validation and integration into its designated delivery target are satisfied as described under Native issue types and milestone delivery. Explicit maintainer UX acceptance belongs to the staged UX review Stage (or to the implementation issue for unstaged work), not the preceding implementation Task/Stage. Its genuine Sub-issues and other blocking dependencies must be resolved or covered by an explicit maintainer-approved exception. Do not wait for the linked deferred UX scenario. Follow the default-branch auto-closing keyword rule below; otherwise close the issue explicitly after verifying the closure gates. Keep the scenario task open until its reusable journey is merged and the catalog marks its surface `covered`, or a maintainer documents an explicit reasoned waiver. Close the coverage Feature independently once every expected scenario is closed as Done or has a documented maintainer-approved waiver, the complete expected coverage is integrated into `main`, and validation and catalog registration are evidenced. Do not treat the milestone as fully completed while its coverage Feature or required scenario Tasks remain open without a documented waiver.

### Architecture documentation reconciliation

- Create a transverse reconciliation issue when a planned architecture review is due or when accumulated implementation changes make a broad DAT comparison necessary. Do not require every feature issue to perform repository-wide reconciliation.
- Use the Technical task form with native `Task`, `technical-task`, `documentation` and `documentation:architecture` for reconciliation that produces or updates architecture documentation. For evidence-only audit work use native `Review Task` with an applicable dedicated review form and its review labels (plus applicable documentation labels), or request maintainer classification if none fits; do not apply `technical-task`. The latter is a specialization for architecture documentation; it is not an architecture-refactoring type. Use `test-scenario-task` only for the separate deferred UX workflow, not as an alternative documentation label.
- Record the comparison baseline or change range under `Scope`. Inspect implementation and composition changes, the shared LikeC4 model and published L1–L3 views, DAT Markdown, Mermaid dynamic and deployment views, architecture tests, and relevant accepted ADRs.
- Update documentation artifacts that describe already-decided and implemented behavior. Validate LikeC4 and the complete Docusaurus build, and run or cite focused architecture checks when implementation boundaries are involved.
- When implementation, DAT, and an accepted ADR disagree, record the discrepancy and surface it for maintainer review. Never rewrite an accepted ADR or silently normalize one source to hide drift.
- When a significant implemented choice lacks a decision record, report the missing ADR and link the owning feature or technical issue. The reconciliation task may identify or track the gap, but the change that owns the architectural decision must supply the ADR.

## Validation Commands

Run from the repository root:

```powershell
dotnet restore Agentstration.slnx
dotnet build Agentstration.slnx --configuration Release --no-restore
dotnet test --solution Agentstration.Tests.Fast.slnx --configuration Release --no-build --minimum-expected-tests 4144 --max-parallel-test-modules 4
dotnet test --solution Agentstration.Tests.Integration.slnx --configuration Release --no-build --minimum-expected-tests 954 --max-parallel-test-modules 2
```

The two test solutions together form the required deterministic, offline functional suite. Performance and live-provider workloads are explicit opt-ins documented in `docs/contributing/testing.md`. For a focused iteration, run the affected test project first, then run both functional lanes before handoff. Do not suppress warnings or disable analyzers to make a change pass.

When changing coverage collection or its CI workflow, restore the pinned repository tool and reproduce the consolidated report after the Release build:

```powershell
dotnet tool restore
./scripts/ci/run-functional-coverage.ps1 -Configuration Release -NoBuild
```

To smoke-test the executable default with the Development bootstrap when startup behavior changes:

```powershell
$env:AI__Provider = "Deterministic"
dotnet run --project src/Agentstration.Web
```

Use `--launch-profile http-NoBootstrap` instead when the test must preserve or exercise a non-bootstrapped local state. Verify `/health` and the affected REST, Razor, or MCP path. Do not assume Docker, PostgreSQL, Ollama, or Aspire is available unless the task specifically targets that profile.

## Change Workflow

1. Inspect the affected vertical end to end: transport -> application/module service -> storage/runtime adapter -> tests.
2. Make the smallest coherent change that preserves existing boundaries and local defaults.
3. Add migrations when the relational model changes and keep alternative stores behaviorally aligned where applicable.
4. Update OpenAPI-facing contracts, MCP descriptions, UI behavior, and documentation when their observable behavior changes.
5. Add an ADR under `docs/decisions/` for a significant architectural choice; do not rewrite an accepted ADR to hide a new decision.
6. Build and test after meaningful increments, and report any validation that could not be run.

## Issue Creation

When creating or updating a GitHub issue, treat the forms under `.github/ISSUE_TEMPLATE/` as the canonical structure, including when using the GitHub API:

- Use `bug.yml` for behavior that contradicts an existing expectation, `feature.yml` for a new user-facing or product capability, and `technical-task.yml` for architecture, refactoring, performance, testing, security, technical debt, technical documentation, or developer-experience work.
- Use `ux-review-stage.yml` for the UX review Stage and the applicable `ux-review-user-journey.yml`, `ux-review-visual-consistency.yml`, `ux-review-responsive-layout.yml`, `ux-review-accessibility.yml`, or `ux-review-interaction-feedback.yml` for its Review Tasks. Use `remediation-stage.yml` for correction coordination and `feature-delivery-validation.yml` for the direct final validation Review Task. All these forms are the canonical versioned contracts for their respective native issues; do not replace them with a generic technical form. UX review forms do not create or own reusable Playwright scenarios.
- Use `task-group.yml` for optional native Task Groups; preserve `technical-task` on the group and the original form/classification labels on leaf issues. API-created groups reproduce the required sections, criteria, evidence structure and native type and attach beneath the owning Stage. Verify the direct native child links. Reuse existing issues and maintain status, history, scope, milestones, evidence and genuine prerequisites when moving leaves into or out of a group.
- Use `epic-architecture-planning.yml` and `epic-integration-preparation.yml` for mandatory direct Epic Stages, and `epic-delivery-validation.yml` for its direct final Review Task. Use the remediation form for confirmed transverse Epic defects not owned by an individual Feature. Reproduce the dedicated forms' required sections, criteria, evidence structure, types and relationships when creating issues by API.
- Use `security-review-stage.yml` for a security review Stage, and the applicable `security-review-authorization.yml`, `security-review-isolation.yml`, `security-review-data-protection.yml`, `security-review-input-validation.yml`, `security-review-trust-boundary.yml`, `security-review-execution-safety.yml`, `security-review-dependency.yml`, `security-review-secrets.yml`, `security-review-auditability.yml` for its Review Tasks. These dedicated native issue forms define the fixed objectives, required sections and structured result. Use native `Stage` with `technical-task` for stage forms and `Review Task` with the exact family and specialization labels from each dedicated review or final delivery validation form; API-created issues must explicitly reproduce the selected form's required fields, prefilled checklist and result structure in the same order, set the native type and attach the native relationships. Keep the selected form path in the result and preserve mandatory objectives; never invent alternate generic review criteria or mark checks complete at creation. Record justified non-applicability and actual verified evidence at execution.
- Use `technical-task.yml` with native `Feature` and `technical-task` for the standalone UX coverage Feature described above. Use the same form with native `Task`, `technical-task` and `test-scenario-task` for each deferred scenario. Attach each scenario as a Sub-issue of its coverage Feature, record the implementation issue under `Dependencies`, create the native `Blocked by` relationship from the scenario to its implementation issue (not a Sub-issue relationship), align the milestone when assigned, and keep the scenario blocked until implementation closure, explicit maintainer UX acceptance (in the UX review Stage when present) and implementation merge into the relevant delivery branch; record the evidence before starting.
- Use `technical-task.yml` plus `documentation` and `documentation:architecture` for transverse DAT/C4 reconciliation. Keep architectural redesign in the issue that owns the product change and its ADR; a reconciliation task documents evidence and surfaces drift.
- Write issue titles and bodies in English. Use sentence case and keep titles short, explicit, and understandable without opening the issue. Do not add type, milestone, priority, or numbering prefixes such as `[Epic]`, `[Feature]`, `[Bug]`, or `[P1]`.
- Name an Epic after its strategic initiative or common outcome, and a Feature after the capability it delivers. Use concise noun phrases (typically 2–6 words), not implementation instructions or acceptance criteria. Avoid leading action verbs such as "Implement", "Deliver", "Enable", or "Support" for Epics and Features. Use established domain vocabulary, adding only the qualifiers needed to distinguish the capability. Put implementation detail and context in the issue body.
- Name a Stage after its capability and phase, for example `Store management implementation` or `Store management security review`. Never use generic names such as `Implementation` or `Security review` alone.
- Name a Task Group after its shared outcome with a short explicit English noun phrase (e.g. `Context Provider contracts`); do not use generic names such as `Group 1` or repeat the Stage name.
- Name a Task or Review Task after the specific action to perform, preferably starting with an action verb. Name a Bug after the observable incorrect behavior. Avoid repeating the parent title; the native hierarchy already provides context.
- Examples: Epic — `Preview environments`; Features — `OCI packaging`, `Protected preview access`, `Preview automation`; Task — `Trigger previews from issue comments`; Review Task — `Review store accessibility`; Bug — `Preview deployment ignores the selected profile`. Apply these conventions to new issues and when reconciling existing titles, without changing scope or creating replacement issues.
- Preserve the form's section names and order. API-created issues must include the same required sections that the selected form would produce.
- Apply the form's classification explicitly when creating an issue through the API: `bug` for bug reports, `enhancement` for feature requests, and `technical-task` for technical tasks and coordination issues. Use exactly one of these on non-review work as applicable. Review Tasks use their dedicated `review:*` labels instead. Add more specific area or technical labels only when they already exist and are supported by the issue content.
- Assign priority when the maintainer requests triage or when creating issues from an agent-led review. Do not assign priority when merely transcribing a request unless the maintainer provides it. Priority belongs in labels, not the title.
- Search open and closed issues for duplicates before creating a new one. Link prerequisites and related issues with exact issue numbers.
- Make acceptance criteria observable and testable. Include validation expectations for technical tasks and avoid inventing metrics, dependencies, code locations, or architectural constraints.
- Keep implementation guidance proportional to the evidence. Separate required outcomes from optional suggestions and state exclusions under `Out of scope`.

### Native issue types and milestone delivery

- Use GitHub's native issue types when available:
  - `Epic`: the required root of a structured development initiative, grouping one or more Features toward a common outcome, with architecture and planning, coordination and final delivery validation. It may exist without a milestone, span releases and designate a temporary integration branch; it is not synonymous with a milestone or a branch.
  - `Feature`: an independently deliverable and qualifiable capability within its explicit delivery target; standalone or part of an Epic. A deferred UX coverage Feature is always standalone.
  - `Stage`: a coordinated delivery phase within an Epic or Feature, owned by a responsible agent, grouping Tasks, Review Tasks, optional Task Groups or corrective Bugs with explicit prerequisites and completion criteria.
  - `Task Group`: a cohesive group of related Tasks or Review Tasks within a Stage, forming an independently coordinable and delegable unit of work with explicit prerequisites and completion criteria.
  - `Task`: independently executable work producing or changing a deliverable, including functional and technical implementation, documentation, tests, and reusable Playwright scenarios.
  - `Review Task`: independently executable qualification work evaluating a defined deliverable against criteria and recording evidence, findings, dispositions and a review conclusion. This is a leaf type at the same level as Task, not an additional hierarchy level. Use it for security review, UX review and direct Epic or Feature delivery validation; do not use it to implement changes or author reusable test code.
  - `Bug`: an existing defect, including a confirmed finding requiring corrective work.
- Native types express delivery roles independently of issue forms and classification labels. Use the Technical task form with `technical-task` for implementation and general coordination Stages, `task-group.yml` with exact native `Task Group` and `technical-task` for optional groups, dedicated native forms for review, remediation and delivery validation, and the Bug report form with `bug` for defects. A user-facing implementation Task may use the feature form and retain `enhancement`. Review Tasks use their dedicated review labels, not the Technical task form. Set and verify the exact native type `Review Task` when creating issues through an API; never substitute a label. When actively reconciling existing work, retype evidence-only Tasks to Review Task and keep code-producing Playwright scenarios as Task, applying the corresponding classification while preserving other applicable labels, history, scope, status, milestones and relationships; do not infer completion. Report client limitations rather than inventing substitute labels.
- Every structured development initiative must have exactly one native root Epic, even if only one Feature is initially identified or no release milestone has been assigned. Create or reuse the Epic before implementation planning; attach the known implementation Features directly beneath it and create the mandatory Epic Stages and final validation Review Task. Architecture and planning may identify additional independently deliverable Features; add them to the same Epic without creating artificial Features or a new milestone. Search for an existing owning Epic before creating one. Only genuinely isolated small changes, independent Bugs, non-product administration, independent qualification and standalone deferred UX coverage may remain outside an Epic; do not use these exceptions to avoid framing a development initiative.
- Review Tasks are classified by exactly one family label (`review:security`, `review:ux`, `review:readiness`, `review:delivery`, or `review:operational`) and exactly one matching specialization when the family defines one. The dedicated template fixes both labels, as declared in `.github/labels.json`; use only the family for operational qualification until specialized forms are defined. Do not apply `technical-task`, `enhancement`, or `bug` as a Review Task classification label. Stage, Task Group, Task, Feature, Epic and Bug issues do not carry `review:*` labels. Retain the appropriate non-review classification label on those issues, including `technical-task` on review Stages/Task Groups and Playwright coverage Tasks. When creating via API, reproduce and verify the template labels and native type explicitly. On active reconciliation of an existing Review Task, add its evidence-backed family and specialization, remove `technical-task` and any obsolete review classification, and preserve other applicable labels, history, status, scope, relationships and evidence. Do not infer completion or bulk relabel ambiguous work. If no approved template/family matches, request maintainer classification rather than inventing a label or misclassifying the work.
- Security and UX specialized forms map directly to their family and filename suffix. Readiness uses `feature-readiness-review.yml` or `stage-readiness-review.yml` (before execution, not final candidate validation), delivery uses `feature-delivery-validation.yml` or `epic-delivery-validation.yml` (after implementation and required reviews, before final integration if pending), and operational qualification uses `operational-review.yml`. Readiness reviews are optional where an independent entry gate is genuinely needed; relate the review to its target and create a native blocking dependency only if required. Do not add a cycle or create a review for every Feature/Stage mechanically. Neither the family nor specialization changes existing Stage or delivery closure gates. Operational review requires actual evidence for live checks and explicit authorization; do not infer operational success from offline checks.
- Prefer Epic → Feature → Stage → Task for implementation and Epic → Feature → Stage → Review Task for qualification. Implementation Stages group Tasks; security and UX review Stages group Review Tasks. Either may use an optional Stage → Task Group → Task or Stage → Task Group → Review Task hierarchy. A Remediation Stage contains only native Bugs; the final delivery validation Review Task is a direct native Sub-issue of its Feature or Epic, not a Stage. Standalone UX coverage uses direct Feature → Task decomposition. Genuinely unstaged work may use direct Feature → Task or Feature → Review Task according to its deliverable. Use native Sub-issues for genuine decomposition and keep independent Bugs and qualification work independent when appropriate.
- For each new or actively reconciled implementation Feature, create or reuse exactly one contextual implementation Stage and one security review Stage even for one child per Stage; add a UX review Stage when there is Console or Workplace UX impact, and a direct final delivery validation Review Task. Security and UX requirements are considered from design and implementation onwards, not postponed until review. Create Remediation only on the first confirmed defect requiring correction; reuse it for subsequent review findings in the Feature. Pure qualification Features, independent UX coverage and non-product administration do not require these Stages. Select Review Tasks proportionately to the scope and risk; document exclusions instead of generating all templates mechanically. Preserve valid existing relationships and avoid duplicate issues; reconciliation is not evidence of completion.
- A Stage represents a distinct delivery responsibility, not a way to subdivide implementation. Each staged implementation Feature has exactly one contextual implementation Stage (`<capability> implementation`), even when it spans contracts, APIs, persistence, runtime, UI, providers, test authoring, several components, agents or workstreams. Decompose implementation into native Tasks directly under that one Stage or within optional Task Groups under it. Model real sequencing and inter-Feature handoffs with native dependencies on the smallest independently deliverable prerequisite (normally a Task, or a Task Group only when its whole outcome is required); do not create extra implementation Stages or block whole Features or Stages merely to express a dependency between individual Tasks. For example, Context Providers (#1697) keeps the contract (#1585) and Runtime execution (#1589) as Tasks within one implementation Stage, directly or in justified optional groups; two separate implementation Stages are unnecessary. Tasks in Agent information bindings (#1696) can consume the delivered contract and the Runtime Task can depend on the specific delivered binding/origin Tasks it needs. This preserves independent Task closure and parallel work without creating opposing Feature dependencies or bypassing the required Feature review gates. If a distinct scope truly has its own independently qualifiable delivery outcome, consider a separate Feature; do not create artificial Features or Stages. When reconciling duplicate implementation Stages, reuse one Stage and move existing Tasks without losing scope, status, history, evidence or genuine dependencies; verify any formerly Stage-level prerequisite and retain it only where it actually applies. Reconcile superseded coordination issues explicitly without treating structural migration as delivery evidence.
- A Task Group is an optional, non-recursive native Sub-issue of a Stage, not a phase, Feature or substitute for the single implementation Stage. Use it for a cohesive unit of work with a meaningful shared outcome, common prerequisite, cross-Feature handoff or delegated coordination responsibility. Normally group multiple related leaf issues; justify a single-child group only for a real independent handoff or delegation boundary. Leave simple work directly under its Stage, and do not generate groups mechanically per component, agent or Task. A Stage may contain both direct leaves and Task Groups. Each group contains only native Tasks for engineering work or only native Review Tasks for qualification, consistent with the parent Stage; never mix roles or nest Task Groups, Stages, Features, Epics or Bugs. Remediation Stages still contain only direct Bugs; standalone deferred UX coverage still contains direct scenario Tasks. Final Feature and Epic delivery validation remain direct Review Tasks of their parent.
- Task Groups do not imply execution order. Use the smallest genuine native prerequisite: link a Task or Review Task when only its result is needed; link a Task Group when its complete shared outcome is needed by a consumer, or when all its children share the prerequisite. Do not duplicate inherited Stage or Task Group prerequisites on every child, substitute broader groups for true leaf dependencies, block a group on its own children or parent, or introduce circular cross-Feature dependencies. Preserve genuine links when regrouping.
- The Stage owner remains accountable for its full scope, allocation, validation and completion. A Task Group owner may coordinate and delegate its bounded child work to sub-agents; identify the shared outcome, scope, child references, applicable target, genuine prerequisites, owner and handoff evidence. Native type and assignment are routing signals, not authorization or evidence of readiness.
- Every new or actively reconciled Epic requires one contextual `<capability> architecture and planning` Stage, one contextual `<capability> integration preparation` Stage, and one direct `Review Task` titled `Validate <capability> delivery`. Attach these natively directly under the Epic, even if a Stage has only one child. Use the dedicated `epic-architecture-planning.yml`, `epic-integration-preparation.yml` and `epic-delivery-validation.yml` forms. Do not create artificial Features for transverse work. Use native Tasks for architecture framing, test or fixture production, integration and documentation updates, and Review Tasks for evidence-only qualification; preserve existing issues, evidence, status and genuine relationships when reconciling.
- The architecture and planning Stage owns framing, baseline analysis, constraints, ADRs, Feature decomposition and dependencies, delivery strategy and aggregate acceptance/validation criteria. Record explicit maintainer acceptance before closing on verified evidence. Each implementation Feature is natively `Blocked by` this Stage; do not duplicate that prerequisite on every implementation Task. Feature owners retain responsibility for detailed decomposition.
- The integration preparation Stage owns cross-Feature engineering deliverables, including integration tests, fixtures/reseed, architecture and operational documentation, candidate preparation, applicable CI, rebasing on `main` as required and the consolidated delivery PR. Its work can progress as relevant Feature increments become available; record only genuine execution prerequisites, avoiding circular dependencies with Feature work. Completion requires the prepared candidate, required children, applicable checks and recorded exceptions; it is not overall Epic approval.
- The Epic delivery validation Review Task is directly `Blocked by` all required direct Features and Stages (including planning, preparation and dynamically required Epic Remediation), not the Epic itself, its final merge or all lower-level Tasks. The Epic owner maintains the prerequisite set. An independent reviewer consolidates valid Feature evidence, verifies cross-Feature interactions, final candidate revision, current `main`/merge-policy compatibility, aggregate acceptance, CI, documentation and scoped maintainer exceptions. Revalidate materially changed results, reopen affected work as needed, and close the Review Task when readiness is evidenced. The Epic remains open until actual qualified delivery into `main`. Deferred standalone UX coverage is not an implicit blocker.
- Create an Epic-level Remediation Stage only for confirmed transverse defects requiring correction that no single Feature owns; otherwise use the owning Feature's remediation process and revalidate affected Feature delivery. The Epic Remediation Stage is a direct sibling of integration preparation, related non-blockingly to it, and groups only Bugs. Each blocking Bug blocks the affected Review Task(s); final Epic validation also depends on the required Remediation Stage. Use the same noncircular correction and re-review rules as Feature remediation.
- A milestone represents a planned release or delivery increment only, not a development initiative, hierarchy level, execution-readiness signal or branch. Do not create a milestone to organize development work. An Epic may exist without a milestone and may span releases; a release milestone can contain Features from multiple Epics and independently scheduled work. Assign milestones to the explicitly planned delivery scope (including its applicable decomposition and coverage), not mechanically to an entire Epic or every child across different releases. Do not infer release assignment from a parent, branch, issue status or integration into `main`. Record the Feature/Epic delivery targets separately from release assignments. An Epic's closure continues to mean qualified integration into `main`, not publication of a release.
- During the migration of historical development-grouping milestones, create or reuse one root Epic for each coherent initiative, including initiatives with a single initial Feature. Preserve current milestone assignments, issue IDs, native relationships, scope, status and evidence while reconciling; do not move or close historical milestones until the maintainer explicitly authorizes that migration. Once authorized, remove historical grouping assignments and assign the relevant deliverables to actual release milestones without changing their qualification state. A historical milestone is not evidence that a release has been planned.
- `main` is the default Feature delivery target. An Epic may explicitly designate a temporary integration branch for coordinated Feature delivery; Features inherit that target unless a distinct target is explicitly documented. A standalone Feature, including standalone UX coverage, normally delivers to `main`. An Epic always delivers to `main`. Do not create a branch merely because an Epic exists, or use permanent GitFlow-style integration branches. Rebase temporary integration branches on `main` as required before final delivery, following repository merge and validation policy.
- Distinguish the Feature delivery target from its implementation/candidate integration target. Record both in the Feature and related Stages when different. For staged direct-to-main work, explicitly designate a temporary delivery branch for implementation and remediation before final Feature delivery; reuse a designated Epic or Feature integration branch where appropriate. For coordinated Features using the Epic branch as both targets, verified integration of all code into that branch suffices as the code-delivery gate once qualification is complete; no artificial second PR is required. An arbitrary topic branch, an open required PR, or a claim of implementation is not integrated delivery. Never create a prerequisite requiring final merge before the review that must precede it.
- Close an implementation Task or Bug as `Done` only after its own acceptance criteria, code or other deliverable, required tests, implementation review and validation, genuine Sub-issues and blockers (or explicit maintainer exceptions), and incorporation into its designated implementation/remediation target are evidenced. A required PR must have merged into that target. For a staged UX Feature, explicit maintainer acceptance of the overall implemented UX belongs to the UX review Stage, not implementation Task/Stage closure; implementation still requires behavior tests, existing regression coverage and applicable smoke checks. For unstaged UX work, retain explicit maintainer UX acceptance in its implementation issue or PR. Do not retain completed Tasks solely because a consolidated PR into `main` is pending.
- Close the implementation Stage when required implementation Tasks and Task Groups, own acceptance and validation gates, prerequisites and integration into its designated implementation target are satisfied. Close the Remediation Stage only when all required corrective Bugs have verified fixes delivered to the designated target or documented maintainer exceptions; assess whether further findings remain. Close Review Tasks (including final delivery validation) and review Stages only when their evidence, acceptance criteria, applicable prerequisites and dispositions are verified; these evidence deliverables do not require a separate code merge. Do not infer completion from Sub-issue progress alone.
- Close a Feature as `Done` only after its genuine required Sub-issues (including applicable Stages and direct final delivery validation Review Task), acceptance criteria, required validation and blocking prerequisites are satisfied or explicitly waived, and its complete qualified scope is integrated into its own designated Feature delivery target. A Feature delivered and validated on its Epic's designated integration branch may close before the Epic merges into `main`; distinguish integration-ready delivery from release to `main`. Mere Task implementation or an open PR is insufficient. Work delivered independently to `main` may close before its Epic.
- Close an Epic as `Done` only when its required Features, architecture and planning Stage, integration preparation Stage, final Epic delivery validation Review Task, any required Epic Remediation and other genuine Sub-issues are complete or explicitly waived, its aggregate acceptance criteria and validation and blocking prerequisites are satisfied or explicitly waived, and the complete Epic is integrated into `main`. Before final delivery, assess the rebased/current candidate revision for changes affecting completed Features and review evidence; revalidate affected results and reopen only invalidated work as necessary. A Feature dependency closed on an Epic branch is sufficient only for work that can consume that branch; record actual prerequisites if another target must receive it.
- Independent deferred UX coverage Features and their scenario Tasks do not block implementation Feature or Epic closure solely by being linked to implementation. They retain their separate closure and milestone completion rules.
- Link code-producing issues to the delivery PR or commit and validation evidence; Review Tasks identify their reviewed revision and accepted result. Reference issues and close them explicitly after verified delivery to non-default targets. Use auto-closing keywords for PRs into `main` only if that merge satisfies every closure prerequisite, never prematurely for an umbrella. Reference the final validation Review Task, completed review Stages and accepted candidate revision in the final Feature or Epic delivery context. Reconcile from evidence, not from classification or inferred branch contents.

### Stage ownership, review and remediation

- One responsible agent owns each Stage's scope, child issue selection and allocation, prerequisites, progress, evidence and completion. The Stage owner may delegate bounded, authorized Tasks, Review Tasks or Task Groups to sub-agents and remains accountable for verifying results, maintaining statuses and coordinating handoffs. Record responsibility and handoffs; separate GitHub identities are not required. The Feature or Epic owner coordinates its Stages and the direct delivery validation Review Task; prefer independent reviewers and disclose limitations. Assign work by native type: development/engineering for Task, independent qualification for Review Task, correction for Bug and coordination for Stage or Task Group. Native type is a routing signal, not authorization or evidence of readiness.
- Security review and, where applicable, UX review are parallel qualification Stages, each natively `Blocked by` the implementation Stage. Do not make them depend on one another or duplicate the implementation prerequisite on every Review Task. Select one or more pertinent specialized issue forms and record scope, justified exclusions, reviewed commit, evidence, findings, dispositions and limitations. Security review is bounded to authorized repository source, documented design, configuration, approved deterministic local fixtures and existing CI evidence; no intrusive or external testing, credential disclosure or exploit details. Escalate sensitive findings privately through the approved maintainer channel. Scoped assurance is not a guarantee of security.
- UX review qualifies actual user journeys, visual consistency, responsive layouts, accessibility and interaction feedback as applicable, with sanitized visual/manual evidence and explicit maintainer acceptance of the reviewed UX revision before closure. It does not own authoring or maintenance of reusable Playwright scenarios, Playwright-specific Tasks or the independent UX coverage Feature. Implementation retains its required local smoke checks, behavior tests and existing regression repairs. Deferred Playwright coverage remains a separate Feature even if there is only one scenario. Existing browser coverage can be cited as evidence, not used as a substitute for UX acceptance.
- For the first confirmed, in-scope review defect requiring a fix for Feature delivery, create or reuse one contextual `<capability> remediation` Stage as a native Sub-issue of the Feature using the dedicated form; link it non-blockingly (`Relates to`) to the implementation Stage. Put all such Bugs discovered by any review Stage under Remediation as native Sub-issues; retain `bug` as the classification label and align the milestone. Add a native `Blocking` relationship from each blocking Bug to the affected Review Task(s) and a non-blocking `Relates to` reference to the originating implementation Task when known. Do not attach follow-up Bugs to closed implementation Tasks, link the whole Remediation Stage as a blocker of review, or require review Stage closure before remediation starts. Reuse duplicates; record the discovering Review Task, requirements, evidence, impact and fix delivery target without publishing sensitive details. For findings explicitly deferred or accepted by the maintainer, record the disposition and risk rather than manufacture a blocking delivery obligation. Track genuinely out-of-scope/post-delivery Bugs independently unless specifically reconciling required delivery work.
- The remediation owner coordinates fixes and verified delivery; the discovering reviewer verifies the correction and updates its review evidence. Close a Bug when its own correction and validation are delivered to the designated implementation/remediation target, without depending on closure of the Review Task it blocks. Re-evaluate the blocked Review Tasks on Bug closure. Review Tasks not affected by a Bug may continue independently. A started review Stage stays `In progress` across review, correction and re-review, including while its affected Review Tasks are waiting; use `In review` for final consolidated acceptance only. Do not mark the Stage Done on its first pass if required findings or validation remain.
- Reopening is reserved for incomplete original scope or invalidated evidence, not every new review Bug. A re-opened required child does not re-open parents or propagate native blockers automatically. Explicitly reopen any affected closed ancestor or successor Stage/Task Group/Task/Review Task/Feature whose completion is no longer valid, record the reason, suspend affected Review Tasks with unmet prerequisites in `Backlog` when no actionable work remains, and keep unaffected work and its evidence. Reassess accepted evidence against the new candidate revision after corrections, rebases or other material changes; re-review affected scope and record why unaffected results remain applicable. If review is invalidated, reopen its Review Task, Task Group if applicable, and Stage and the final validation Review Task as needed before delivery. Record explicit scoped maintainer exceptions, rationale and remaining risk.
- Create or reuse one native direct `Review Task` titled `Validate <capability> delivery` with `feature-delivery-validation.yml`, `review:delivery`, `review:delivery:feature` and the Feature's milestone when assigned. It is natively `Blocked by` every required Stage (including Remediation when created or reopened, and any other required phase); never depend on the Feature itself or every lower-level issue. The Feature owner keeps this dependency set current as Stages are added or reopened, consolidates review baselines, evidence, delivered Bugs, acceptance criteria, required CI and explicit exceptions, and verifies readiness on the final candidate revision. Close it before actual final Feature integration if that remains pending; if code is already on the designated Feature delivery branch, the result records the accepted integrated revision. It is a qualification gate, not authority to bypass maintainer/PR checks or auto-merge. The Feature closes only after its complete qualified scope has reached its own target. Re-evaluate this gate on material changes and again before any Epic delivery into `main`.

### Native issue status

- Use GitHub's native issue status when available as the source of truth; do not duplicate it with status labels or require GitHub Projects. Projects may provide an optional planning and reporting view of native issue types, hierarchy, status, linked PRs and Sub-issue progress, but must not introduce a second manually maintained execution status. `Draft` is for incomplete framing, `Backlog` for identified work that is not yet ready (including work awaiting confirmation, prioritization, or prerequisites), `Todo` for a framed, validated and actionable issue whose prerequisites are satisfied, `In progress` for active implementation or qualification, and `In review` for work awaiting review or required validation. Close completed issues as `Done`; use `Not planned` or `Duplicate` only when their meanings apply.
- For an agent-initiated issue, record the proposed classification, impact and priority with supporting evidence in the issue itself. Keep incompletely framed proposals in `Draft` and framed proposals awaiting maintainer confirmation in `Backlog`. Move the issue to `Todo` only once the maintainer has confirmed the need or authorized execution and all prerequisites are satisfied. If the maintainer already supplied that decision, do not introduce a redundant review gate. Record material review decisions and changes in the issue; do not use separate triage or provenance labels to track readiness. Maintain existing implementation or review statuses based on actual progress.
- Milestones represent planned releases, not execution readiness. An issue may be in `Backlog` with or without a milestone. A missing status is unclassified, not evidence that an issue is ready. Agents working on issues must actively maintain their native statuses as evidence changes, not merely report proposed updates. Review the applicable closure and validation gates and check native blocking dependencies when preparing work, when taking ownership, and after each closure. Move a `Backlog` issue to `Todo` as soon as its scope is validated and all prerequisites are satisfied; no additional maintainer action is needed if the need or execution was already approved. On closing an issue, check its native dependent issues and promote each newly eligible dependent from `Backlog` to `Todo`; keep genuinely blocked or unvalidated dependents in `Backlog`. Set `In progress` when implementation or qualification actually begins, `In review` when it awaits review or required validation, and close as `Done` only after all applicable closure gates are satisfied. Retain the appropriate open status for work already in progress or awaiting review. Derive status from observable implementation and validation evidence, not from its milestone, native type or presumed branch contents. If a client cannot set the native status, report that limitation rather than inventing a substitute label.
- Native blocked indicators and Sub-issue progress are tracking signals, not enforcement. GitHub does not automatically close or reopen parents, propagate prerequisites to children, promote unblocked statuses or prevent a blocked issue from being closed via the API. Validate current prerequisites, ancestors, descendants and evidence before starting or closing work; on a reopened prerequisite, explicitly reevaluate and update invalidated work and dependent readiness. See the controlled lifecycle experiment #1705.
- Apply native statuses and evidence gates at each level: a Stage prerequisite governs its Groups and all descendants; a Group prerequisite governs only that Group and its children. Keep unstarted blocked children in Backlog, promote eligible work to Todo and maintain In progress / In review from actual execution and acceptance. Close a Task Group as Done only when all required child Tasks or Review Tasks, the shared outcome, applicable delivery/evidence, prerequisites and dispositions are verified or explicitly waived; no separate PR is required solely for the group. A Stage closes only after its required direct leaves and Groups and its own gates are satisfied. On reopening or material invalidation, explicitly reevaluate and reopen affected groups, ancestors and dependent issues; native signals do not enforce cascading state changes. Independent unaffected groups and leaves continue. A started review Stage stays `In progress` across the review-correction-re-review cycle; `In review` is for its final consolidated acceptance. Apply the same rule to an affected started review Task Group, while suspending blocked leaf review work when no actionable work remains. Reevaluate successors on each relevant change.
- Keep a deferred UX scenario in `Backlog` while its implementation or validation gate is unmet, then move it to `Todo` when eligible. Track its implementation and review independently. Do not move an already completed implementation issue back to `In progress` solely because its linked scenario is still open.
- Maintain the coverage Feature's native status separately and reevaluate it whenever a scenario or relevant dependency changes: use `Backlog` when no remaining scenario can start and no qualification work is active or awaiting review; use `Todo` when at least one scenario is eligible and no qualification work is active or awaiting final review; use `In progress` during active qualification; use `In review` when the complete coverage awaits final review, required validation or final integration into `main`. Close as `Done` only after all coverage Feature closure gates are satisfied. Do not infer completion from Sub-issue progress alone.

### Issue hierarchy and relationships

- When an agent creates a `child issue`, `daughter FR`, `FR fille`, decomposition, or follow-up required to complete a parent issue, create the issue and then attach it to that parent using GitHub's native Sub-issue relationship. Verify that the relationship appears on the parent and child before treating the issue creation as complete.
- A textual `Parent: #123` or `Child of #123` reference, a link in either issue body, or a checklist entry never replaces the native Sub-issue relationship. Keep textual references when they help readers navigate the work.
- Use native `Blocked by` / `Blocking` relationships for established execution prerequisites, and `Related to` for non-hierarchical associations. Verify dependencies in both directions. An issue can be both a Sub-issue of one parent and dependent on another issue; record each relationship according to its purpose. Do not turn a delivery umbrella into an execution blocker for its own child issues, use Sub-issues to represent execution order, or create circular dependencies. Textual prerequisite references alone do not establish native dependencies.
- Deferred UX scenario Tasks labeled `test-scenario-task` decompose their standalone UX coverage Feature, not their implementation Feature or Epic. Attach them as native Sub-issues of the coverage Feature and use the one-way native dependency on each corresponding implementation issue described in UX test scenario follow-up. Neither the coverage Feature nor its Tasks block closure of the implementation issue. All genuine Sub-issues of the coverage Feature remain subject to its own closure rule.
- For an existing deferred UX Task, reuse or create the coverage Feature for its initiative and delivery milestone and move the Task from an incorrect implementation parent (or from standalone tracking) to that coverage Feature. Verify its native Sub-issue and independent dependency relationships before applying the closure rules. Preserve other genuine implementation Sub-issues and do not infer implementation completion from migration itself.
- Before closing a parent issue, verify that every required Sub-issue is closed as Done or that an explicit maintainer-approved exception is documented on the parent. Do not attach new review Bugs under a closed implementation Task; put them in the Feature's Remediation Stage and record the blocking review relationships as above.

### Priority triage

Use exactly one priority label when the available evidence supports a decision:

- `priority:P1`: critical or blocking impact with no safe workaround, such as a confirmed high-impact security vulnerability, data loss or corruption, broken workspace isolation, or an essential path that cannot be used.
- `priority:P2`: important impact on correctness, reliability, performance, maintainability, or the committed roadmap, with a viable workaround and no immediate critical risk.
- `priority:P3`: non-urgent improvement, localized technical debt, documentation work, cleanup, or low-impact optimization.
- No priority label: the impact or urgency is not sufficiently evidenced. State what information is missing instead of guessing.

For feature requests, interpret the levels as follows:

- `priority:P1`: the missing capability blocks a committed release or essential product use and has no safe workaround. Exploratory or merely desirable features are never P1.
- `priority:P2`: the capability is an important part of the committed roadmap or a core product outcome, but its absence is not immediately blocking.
- `priority:P3`: the capability is optional, exploratory, incremental, or not committed to the current roadmap.

The issue's `Impact` section must justify the selected priority. Effort, implementation size, or being a dependency does not increase priority by itself. Use the lower priority when evidence does not support the higher one, and never invent impact or urgency.

### AI defect remediation

The `ai-defect` label identifies structural, architectural, behavioral, or code-quality drift introduced by an AI-generated or AI-assisted change. It is a provenance and learning label, not an issue type or priority.

When an agent works on an issue labeled `ai-defect`:

- Read `docs/ai-defects/index.md` before changing code.
- Create or update exactly one AI Defect CAR under `docs/ai-defects/`, using the labeled issue number and the repository template.
- Base the causal analysis on observable evidence. Record faulty assumptions, missed repository context, safeguard gaps, the correction, and a durable prevention measure. Do not include private chain-of-thought, full prompts, or speculation about a model.
- Link the issue, the introducing change when it can be established, the corrective pull request, and any affected ADR. State `Unknown` rather than inventing provenance.
- Apply `ai-defect` to the corrective pull request and link the CAR from its `Changes` section.
- Do not mark the CAR `Resolved` or `Prevented` until the stated validation has actually completed. If no durable safeguard is added, explain why in the CAR.

## Pull Request Description

When creating, updating, or handing off a pull request, use `.github/pull_request_template.md` and keep these top-level sections in this order:

1. `Summary`: one short outcome-focused paragraph, with related issue or pull request links where useful.
2. `Changes`: concise bullets describing the delivered behavior, including relevant tests and documentation.
3. `Validation`: concise bullets stating the checks actually completed and their results. Include test totals and skipped optional integrations when known. For UI changes, report desktop and mobile smoke testing against the local executable.
4. `Breaking changes`: write `None.` when there are none; otherwise describe the impact and required migration.

Use Conventional Commit form for the pull request title: `type(scope): description`, with an optional scope and optional `!` before the colon for a breaking change. Allowed types are `feat`, `fix`, `refactor`, `docs`, `test`, `build`, `ci`, `chore`, and `perf`.

Do not claim that a build, test suite, documentation update, or smoke test succeeded unless it was completed. State any omitted or failed validation explicitly. Do not add unrelated top-level sections or leave template instructions in the final pull request description.

## Scope Discipline

The current repository is a foundation, not a production multi-tenant release. Durable management operations, manifest import, connection providers, traffic splitting, non-local hosting, Foundry bindings, runtime session storage, workload identities, and model-backed evaluation remain planned unless a task explicitly implements them. The SQLite/in-process/deterministic standalone path and default test suite must remain offline.

Do not convert planned capabilities into empty interfaces or placeholder projects. When implementing one, deliver a small executable vertical with storage, validation, tests, observability, and documentation appropriate to its risk.
