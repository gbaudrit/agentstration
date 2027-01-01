# Authoritative server components

The canonical [interactive C4 L3 view](../interactive.mdx) opens the **Authoritative server and API** container into stable responsibilities. It deliberately does not mirror every project, namespace, endpoint, worker, or class.

| L3 component | Responsibility | Principal implementation areas |
| --- | --- | --- |
| API transport | Family-owned REST, AWP, MCP, SignalR, OpenAPI, request-context, and HTTP security adapters | `Agentstration.Api`, `Agentstration.*.Api` |
| Identity and authorization | Authentication, Principals, exact Instance/Tenant/Workspace administrative context, governed operational topology, RBAC, PATs, delegation, and security audit | `Agentstration.Identity`, `Agentstration.Identity.Contracts`, `Agentstration.Security.Contracts` |
| Resource-family services | Family-owned exact-scope resource validation, lifecycle, descendant-access evaluation, desired state, and provider-neutral ports | `Agentstration.Agents`, `Agentstration.Models.Application`, `Agentstration.Triggers`, `Agentstration.Extensions.Aep`, `Agentstration.Sources`, `Agentstration.Secrets`, `Agentstration.Artifacts`, `Agentstration.DataSources`, `Agentstration.Storage` |
| Stores and Knowledge | Store profiles, allocation, collections, models, producer freshness, Knowledge releases, unit bindings, shared instances, private Agent Stores and independent Projections | `Agentstration.Stores`, `Agentstration.Knowledge`, `Agentstration.Infrastructure` binding adapters |
| Storage execution adapters | Resolve exact Storage and StoreType versions, perform Store lifecycle operations and dispatch governed reads and writes to local or extension implementations | `Agentstration.Infrastructure/Storage` |
| Distribution and bootstrap | API-driven Bootstrap profiles, Pack and Source distribution, generic manifest planning delegated to owning families, and bounded startup initialization | `Agentstration.Bootstrap.Contracts`, `Agentstration.ResourceManagement.Contracts`, `Agentstration.Packs`, `Agentstration.Sources` |
| Work and Workplace application | Functional Work lifecycle, interactions, notifications, projections, and root execution submission | `Agentstration.Application`, `Agentstration.Work`, `Agentstration.Work.Contracts` |
| Flow engine | Flow definitions, immutable publications, durable Flow Runs, and provider-neutral graph execution | `Agentstration.Flows.*` |
| Runtime execution | Durable Runs, AWP assignments, admission, context preparation, checkpoints, model calls, [Run references and authorized comparisons](../../guides/runtime-references.md), attempts and normalized events | `Agentstration.Runtime.Core`, `Agentstration.Infrastructure` runtime adapters |
| Tool execution pipeline | Governed Tool catalog, hooks, approvals, MCP publication, and invocation | `Agentstration.Tools`, `Agentstration.Tools.Mcp` |
| Scheduling and background processing | API-driven Trigger administration and run-now commands, plus internal Trigger projection, reconciliation, source refresh, recovery, and bounded hosted work | `Agentstration.Triggers`, `Agentstration.Triggers.Api`, `Agentstration.Infrastructure` workers, `Agentstration.Web` hosting composition |

One responsibility may span several projects. A composition project can connect several responsibilities without owning their business behavior.

Work submits a root Flow Run. Runtime assigns the whole Run, including Agent steps, to an [independent Runtime Worker](containers.md). A direct Agent Run has its own assignment. The Worker constructs transient Microsoft Agent Framework objects. The server resolves pinned Agent revisions and profiles, invokes models and governs Tool calls for both paths.

At admission, Runtime resolves [shared Knowledge and private Agent Stores](../data/resource-model.md#information-resources). It retains each participant’s selected operations and exact targets. On resume it checks the original delegation and current access before releasing protected results. The Tool execution pipeline uses Storage execution adapters for Store operations. Data Source acquisition and Projection services can invoke published Flows and validate their returned Artifact manifests. See [ADR-0312](../../decisions/0312-agents-bind-tool-exposures-at-admission.md) and [ADR-0314](../../decisions/0314-core-preserves-instance-identity-and-delegation.md).

Identity supplies the logical administrative context and the protected operational Workspace for Instance or Tenant administration. Work, Flow, Runtime, Trigger, conversation and Artifact state remains physically Workspace-owned. Resource authorization uses the logical scope.

Both Console hosting modes and Workplace use typed HTTP and SignalR clients. The independent Runtime Worker uses authenticated AWP operations. Server background services open explicit scopes and call application services directly for scheduling, reconciliation and recovery.

The focused [API transport composition](api-composition.mdx) view opens the transport component into the authoritative host, lightweight aggregator, and family-owned API modules. The [dynamic architecture views](../runtime/dynamic-views.md) show the principal implemented interactions across the server responsibilities without duplicating their structural ownership.

Relevant decisions include [ADR-0005](../../decisions/0005-shared-application-services.md), [ADR-0008](../../decisions/0008-reconstructible-maf-runtime.md), [ADR-0009](../../decisions/0009-independent-work-plane.md), [ADR-0010](../../decisions/0010-independent-flow-module.md), [ADR-0055](../../decisions/0055-agentstration-owns-tool-execution-boundary.md), [ADR-0109](../../decisions/0109-control-plane-composes-resource-family-modules.md), and [ADR-0110](../../decisions/0110-api-transport-is-composed-from-family-modules.md).
