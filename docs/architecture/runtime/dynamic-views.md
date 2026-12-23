# Dynamic architecture views

These Mermaid sequence diagrams describe the principal implemented execution paths. They use names from the [interactive structural model](../interactive.mdx), but do not redefine system, container, component, or data ownership. The diagrams intentionally stop at architectural boundaries rather than tracing methods or every event.

## Submit Work

Entry, Trigger, REST, Console, and Flow-backed Tool callers converge on the same root submission boundary. The authenticated context supplies both the logical authorization scope and the governed execution Workspace. In an Instance or Tenant Console context, the latter is the protected operational Workspace; clients never supply it as an arbitrary argument.

```mermaid
sequenceDiagram
    participant Caller
    participant API as API transport
    participant Submit as Root Flow submission
    participant Identity as Identity and authorization
    participant Work as Work application
    participant Flow as Flow engine
    Caller->>API: Submit executable Entry or Flow target
    API->>Identity: Resolve logical scope and operational Workspace
    Identity-->>API: Authorized immutable execution context
    API->>Submit: Authorized context and idempotency evidence
    Submit->>Submit: Resolve and authorize exact published definition identity
    Submit->>Work: Create or recover idempotent Work Item
    Submit->>Flow: Create or recover deterministic root Flow Run
    Flow-->>Submit: Durable Flow Run identity
    Work-->>Submit: Durable Work identity
    Submit-->>API: Accepted identities
    API-->>Caller: 202 Accepted and durable references
```

Structural anchors: **API transport**, **Identity and authorization**, **Work and Workplace application**, and **Flow engine** in the L3 view. Decisions: [ADR-0024](../../decisions/0024-entries-always-target-executable-flows.md), [ADR-0053](../../decisions/0053-workspace-scope-is-part-of-durable-identity.md), [ADR-0176](../../decisions/0176-flow-definitions-use-hierarchical-resource-ownership.md), [ADR-0184](../../decisions/0184-console-context-is-a-single-exact-administrative-scope.md), and [ADR-0185](../../decisions/0185-administrative-execution-uses-governed-operational-workspaces.md).

## Execute Flow

A Flow Run owns graph progress and durable Flow events. Work owns the functional lifecycle; the independent Runtime Worker owns transient MAF execution; Agentstration retains durable authority and every governed side effect.

```mermaid
sequenceDiagram
    participant Worker as Independent Runtime Worker
    participant Flow as Authoritative Flow/AWP services
    participant FlowData as Flow data
    participant Runtime as Model invocation
    participant Tools as Tool execution pipeline
    participant Work as Work application
    Worker->>Flow: Claim root Flow assignment
    Flow->>FlowData: Load exact immutable material
    Flow-->>Worker: Pinned AWP 1.1 material and verified origin
    loop Typed graph steps
        alt Flow step
            Worker->>Flow: Create deterministic child Flow Run
            Flow->>FlowData: Persist child identity and causality
            Flow-->>Worker: Pinned child material
            Worker->>Worker: Execute child under root assignment
        else Agent step
            Worker->>Flow: Invoke governed model/Agent operations
            Flow->>Runtime: Resolve credentials and invoke model
            Runtime-->>Worker: Normalized result
        else Tool step
            Worker->>Flow: Invoke direct Tool or ToolRoute
            Flow->>Tools: Resolve, authorize and execute attempt
            Tools-->>Worker: Result and effective identities
        else Deterministic step
            Worker->>Worker: Evaluate mapping, routing, or transform
        end
        Worker->>Flow: Append fenced idempotent events
        Flow->>FlowData: Project step, transition and Artifact facts
    end
    Worker->>Flow: Complete root assignment
    Flow->>Work: Project functional progress or terminal result
```

Structural anchors: **Flow engine**, **Runtime execution**, **Tool execution pipeline**, and **Work and Workplace application**. Decisions: [ADR-0010](../../decisions/0010-independent-flow-module.md), [ADR-0019](../../decisions/0019-flow-run-resource-and-console.md), [ADR-0048](../../decisions/0048-flow-runs-carry-a-durable-execution-scope.md), [ADR-0054](../../decisions/0054-durable-interactive-flow-execution.md), [ADR-0105](../../decisions/0105-flows-compose-flows-and-governed-tools.md), and [ADR-0168](../../decisions/0168-runtime-execution-is-placed-on-independent-awp-workers.md).

## Execute Agent

Direct Console/API execution and Flow Agent steps create Runtime Runs without transferring functional Work ownership to Runtime.

The Core establishes the verified initiator identity and occurrence at admission. Authorized children inherit the pair. Retry, suspension and reassignment preserve it. AWP 1.1 transmits the pair alongside the material, while effective permissions and delegated credentials remain on the Core. See [ADR-0314](../../decisions/0314-core-preserves-instance-identity-and-delegation.md).

### Prepare Knowledge and private Store access

```mermaid
sequenceDiagram
    participant Worker as Runtime Worker
    participant Core as Runtime admission and Tool execution
    participant Info as Stores and Knowledge
    participant Extension as AEP Storage extension
    participant Model as Governed model client
    Worker->>Core: Request material for the assigned participant
    Core->>Info: Resolve exact Knowledge binding and private Store requirements
    Info->>Extension: Ensure missing Store with protected lifecycle authority
    Extension-->>Info: Return readiness and optional protected locator
    Info-->>Core: Return shared unit and private Store identities
    Core->>Core: Seal qualified operation aliases and their exact targets
    Worker->>Core: Open the logical invocation
    opt Required context contribution
        Core->>Core: Persist preparation and suspend before inference
        opt Approval required
            Core->>Core: Wait for an authorized decision
        end
        Core->>Info: Apply the Store producer freshness policy
        Core->>Extension: Invoke a governed read with its exact Store grant
        Extension-->>Core: Return bounded content
        Core->>Core: Protect the contribution for reuse by the same invocation
        Worker->>Core: Resume the invocation
    end
    Core->>Core: Revalidate current execution rights
    Core->>Model: Submit the prepared context and model input
    Model-->>Worker: Return governed model output
```

The same source Tool can supply differently qualified aliases. The participant receives a callable schema for each admitted alias, and the Core injects its protected inputs from the admitted selection. The Store and extension receive an exact Store identity independently of how the Agent and Knowledge are related. See [ADR-0312](../../decisions/0312-agents-bind-tool-exposures-at-admission.md) and [ADR-0313](../../decisions/0313-store-producers-govern-context-freshness.md).

```mermaid
sequenceDiagram
    participant Caller as Flow or API caller
    participant Runtime as Runtime execution
    participant Resources as Resource-family services
    participant RuntimeData as Runtime data
    participant Adapter as Agent Framework adapter
    participant Model as Resolved chat client
    Caller->>Runtime: Create Run for exact Agent identity
    Runtime->>Resources: Verify pinned Agent revision, profiles, and Tools
    Runtime->>RuntimeData: Persist in the governed execution Workspace and enqueue Run
    Runtime->>Adapter: Materialize reconstructible agent
    Adapter->>Model: Invoke with effective capabilities and options
    Model-->>Adapter: Response, usage, and Tool activity
    Adapter-->>Runtime: Provider-neutral execution events
    Runtime->>RuntimeData: Persist ordered events and terminal result
    Runtime-->>Caller: Durable status and result
```

The invocation context never re-resolves a dependency by name. Direct administrative runs use the protected operational Workspace while preserving the exact owner scope and immutable identity of the Agent definition. Structural anchors: **Runtime execution**, **Resource-family services**, and **Runtime data**. Decisions: [ADR-0008](../../decisions/0008-reconstructible-maf-runtime.md), [ADR-0012](../../decisions/0012-runtime-run-resource.md), [ADR-0017](../../decisions/0017-canonical-runtime-model-options-and-capabilities.md), [ADR-0178](../../decisions/0178-agent-definitions-use-hierarchical-resource-ownership.md), and [ADR-0185](../../decisions/0185-administrative-execution-uses-governed-operational-workspaces.md).

## Execute Tool

Flow Tool steps and Agent tool calls share one governed execution pipeline. Logical and physical-attempt identities, trusted execution scope, policy decisions, and bounded retention stay under Agentstration control.

```mermaid
sequenceDiagram
    participant Caller as Flow engine or Runtime adapter
    participant Tools as Tool execution pipeline
    participant Resources as Resource-family services
    participant Hooks as Ordered policy hooks
    participant Provider as Internal or MCP provider
    Caller->>Tools: Invoke Tool with trusted execution context
    Tools->>Resources: Resolve Tool, provider, assignment, and policy
    Tools->>Hooks: Evaluate ordered before-invocation hooks
    opt Approval required
        Tools-->>Caller: Durable InputRequest suspension
        Caller->>Tools: Resume with authorized response
    end
    Tools->>Provider: Execute bounded provider call
    Provider-->>Tools: Tool result or normalized failure
    Tools->>Hooks: Evaluate ordered after-invocation hooks
    Tools-->>Caller: Result and governance events
```

Structural anchors: **Tool execution pipeline**, **Resource-family services**, **Flow engine**, and **Runtime execution**. Decisions: [ADR-0055](../../decisions/0055-agentstration-owns-tool-execution-boundary.md), [ADR-0056](../../decisions/0056-tool-execution-hooks-are-ordered-runtime-guards.md), [ADR-0058](../../decisions/0058-tool-governance-decisions-are-traced-per-physical-attempt.md), and [ADR-0059](../../decisions/0059-tool-arguments-require-explicit-bounded-retention.md).

## Acquire, project, and retrieve Knowledge

Data Sources own governed acquisition. A Projection can consume retained acquisitions and publish retained results independently. The following path shows a Flow-backed Projection that publishes an Artifact Snapshot for retrieval.

```mermaid
sequenceDiagram
    participant Caller as Console or API caller
    participant Data as Data Source services
    participant Flow as Flow engine
    participant Tools as Tool execution pipeline
    participant Artifacts as Artifact services
    participant Knowledge as Projection services
    Caller->>Data: Start acquisition in a Workspace
    Data->>Data: Resolve visible active profile revision
    Data->>Data: Pin Flow, Tool, provider, limits, and policies
    Data->>Flow: Run datasource.acquisition/v1
    Flow->>Tools: Acquire and stage bounded content
    Flow->>Artifacts: Persist through artifact.storage.write/v1
    Flow-->>Data: Durable publishable Artifact manifest
    Caller->>Knowledge: Start projection
    Knowledge->>Data: Resolve selected or latest successful acquisitions
    opt Binding declares artifact.transform/v1
        Knowledge->>Flow: Transform one binding
        Flow-->>Knowledge: Prepared Artifact manifest
    end
    Knowledge->>Flow: Run knowledge.projection/v1 once with all prepared inputs
    Flow-->>Knowledge: Snapshot Artifact manifest
    Knowledge->>Artifacts: Validate receipts, lineage, and integrity
    Knowledge->>Knowledge: Publish and activate a new immutable Snapshot
    Caller->>Knowledge: Search, query, or bounded read
    Knowledge->>Flow: Run knowledge.retrieval/v1 against selected Snapshot
    Flow-->>Knowledge: Bounded items, citations, content, or answer
    Knowledge-->>Caller: Snapshot-bound result and Flow Run evidence
```

A projection failure leaves the previous active Snapshot unchanged. The built-in projection performs identity aggregation and preserves heterogeneous media; normalization requires an explicit transformation or specialized projection. The built-in retrieval implementation is deterministic and local-first rather than model-backed. Structural anchors: **Resource-family services**, **Flow engine**, **Tool execution pipeline**, and **Control-plane data**. Decisions: [ADR-0151](../../decisions/0151-artifacts-use-toolset-backed-staging-and-storage-flows.md), [ADR-0153](../../decisions/0153-knowledge-snapshots-are-immutable-publications.md), [ADR-0154](../../decisions/0154-knowledge-retrieval-is-a-snapshot-bound-flow-invocation.md), [ADR-0164](../../decisions/0164-data-sources-own-governed-acquisition.md), [ADR-0166](../../decisions/0166-flow-contracts-use-one-flow-owned-metadata-key.md), and [ADR-0167](../../decisions/0167-knowledge-sources-project-data-source-artifacts.md).

## Invoke AEP or MCP

AEP owns extension identity and contribution discovery, plus model contribution invocation. MCP remains authoritative for external Tool schema discovery and Tool calls; a direct MCP provider bypasses AEP.

```mermaid
sequenceDiagram
    participant Runtime as Runtime execution
    participant Tools as Tool execution pipeline
    participant Extension as AEP extension
    participant Provider as Provider-specific service
    participant MCP as MCP server
    alt Model contribution
        Runtime->>Extension: AEP chat request with bounded options
        Extension->>Provider: Provider-native inference request
        Provider-->>Extension: Provider-native response or stream
        Extension-->>Runtime: Normalized AEP response or updates
    else AEP-backed Tool contribution
        Tools->>Extension: Discover bounded Tool contribution
        Extension-->>Tools: MCP server declaration
        Tools->>MCP: tools/list or tools/call
        MCP-->>Tools: MCP schemas, result, or protocol error
    else Direct MCP provider
        Tools->>MCP: tools/list or tools/call
        MCP-->>Tools: MCP schemas, result, or protocol error
    end
```

Structural anchors: **Runtime execution**, **Tool execution pipeline**, the external **AEP extensions** system, and optional provider services. Decisions: [ADR-0026](../../decisions/0026-out-of-process-aep-model-provider-extensions.md), [ADR-0027](../../decisions/0027-aep-tool-contributions-resolve-to-mcp.md), [ADR-0028](../../decisions/0028-tool-providers-governed-catalog.md), [ADR-0065](../../decisions/0065-model-providers-bind-extension-contributions.md), and [ADR-0094](../../decisions/0094-aep-extensions-initiate-enrollment.md).

## Native Projection snapshot access

```mermaid
sequenceDiagram
    actor Agent
    participant Tools as Governed Tool pipeline
    participant Knowledge as Knowledge access service
    participant Preparation as Acquisition and projection services
    participant Storage as Storage publication gateway
    Agent->>Tools: read or search_regex (either may be first)
    Tools->>Knowledge: Fixed source identity + public request
    Knowledge->>Knowledge: Authorize and select exact Snapshot
    opt Missing or stale active Snapshot
        Knowledge->>Preparation: Share idempotent preparation using saved parameters
        Preparation-->>Knowledge: Snapshot, pending identity, or failure
    end
    Knowledge->>Storage: Reauthorize and read exact retained content
    Storage-->>Knowledge: Bounded content with verified integrity
    Knowledge-->>Agent: Chunks or matches + exact ranges + pinned cursor
    Agent->>Tools: get_status(snapshotId)
    Tools->>Knowledge: Inspect recorded state only
    Knowledge-->>Agent: Active versus latest published + input freshness evidence
```

Preparation retains real governed Flow Runs. Reading and status inspection do not
create retrieval Runs. Protected cursors and durable expiring read leases preserve
an exact historical selection across later publication. See
[ADR-0210](../../decisions/0210-knowledge-exposes-native-snapshot-access-tools.md).
