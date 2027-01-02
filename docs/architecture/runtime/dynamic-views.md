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

A direct request creates a Runtime Run. An Agent step in a Flow runs as a
participant of the root Flow assignment. Work retains the functional lifecycle.
Both paths use the [independent Worker](../c4/containers.md) for transient
Agent Framework execution. Core owns the assignment and all governed effects.

```mermaid
sequenceDiagram
    participant Caller as API or Flow engine
    participant Resources as Resource services
    participant Core as Runtime execution
    participant Data as Runtime data
    participant Worker as Runtime Worker
    rect rgb(233, 239, 248)
        Note over Caller,Data: Before execution, for a profile-backed Store
        Caller->>Resources: Configure Storage using a StorageType schema
        Caller->>Resources: Pin that Storage and compatible StoreType operations in a profile
        Caller->>Resources: Save the Agent revision with bindings and selected operations
    end
    Note over Caller,Worker: Run admission
    alt Direct Agent request
        Caller->>Core: Enqueue the direct Run in its execution Workspace
        Core->>Data: Record the Run assignment and pinned Agent
    else Flow participant
        Caller->>Core: Enqueue the root Flow Run
        Core->>Data: Record the Flow assignment and participant revisions
    end
    Worker->>Core: Claim the assignment and request material
    Core->>Resources: Verify pinned revisions and current rights
    Core->>Core: Check origin and resolve participant aliases
    Core->>Data: Protect the participant admission and exact targets
    Core-->>Worker: AWP material with callable schemas and verified origin
    Worker->>Worker: Materialize the Agent for the current participant
    Worker->>Core: Open the invocation and request governed operations
    Core->>Data: Record progress under the current assignment lease
```

AWP 1.1 carries the verified initiator identity and occurrence. Authorized
children inherit this pair. Core retains delegated credentials, private
targets and provider locators. A direct administrative Run uses the
operational Workspace and keeps the Agent's definition scope. Resolving a
pinned revision checks current Use of directly selected inherited Tools
against the Agent owner. A Tool selected only through a published ToolSet
uses that selection's contract.

See [ADR-0168](../../decisions/0168-runtime-execution-is-placed-on-independent-awp-workers.md),
[ADR-0178](../../decisions/0178-agent-definitions-use-hierarchical-resource-ownership.md),
[ADR-0185](../../decisions/0185-administrative-execution-uses-governed-operational-workspaces.md)
and [ADR-0320](../../decisions/0320-initiators-isolate-knowledge-and-store-instances.md).

### Continue a paginated Agent Tool

Core resolves the declared input cursor at the governed Agent Tool boundary,
then invokes the Tool through its usual authorization and execution pipeline.
For a result cursor, Core commits the protected mapping before returning the
short handle. If the Tool is Deferred, the returned result enters the
authority's protected result batch and the resumed Worker puts it in the
model's Tool messages. The durable assignment, participant and physical step
preserve the scope of the mapping across Worker reassignment and Turn
reopening. See [ADR-0366](../../decisions/0366-governed-tools-declare-opaque-continuations.md).

### Prepare Knowledge and private Store access

During admission, Core resolves the participant's selected Knowledge release,
units and private Store bindings. It validates requirements before allocation.
A borrowed Store requires an authorized exact reference. A ready managed
Store retains its identity. Core uses lifecycle authority to ensure an initial
allocation or recover an uncertain provisioning result. A missing previously
ready target blocks use. Core protects the selected
targets in the admission receipt. One source Tool can supply several aliases
with different targets.

Required Context Providers come from selected shared units. Private Stores
supply callable Tools. The following path shows a required contribution
before the first model call, including a wait for a protected refresh.

```mermaid
sequenceDiagram
    participant W as Runtime Worker
    participant Core as Runtime execution
    participant Data as Runtime data
    participant Info as Stores and Knowledge
    participant Model as Governed model client
    W->>Core: Open the participant invocation
    Core->>Data: Persist preparation checkpoint and ordered work
    Core-->>W: Suspend before inference and release capacity
    loop Each required provider in order
        opt Protected effect requires approval
            Core->>Data: Await a decision for this operation
        end
        Core->>Info: Recheck authority and evaluate freshness
        Info->>Info: Refresh only if the producer policy requires it
        Info-->>Core: Return the bounded contribution
        Core->>Data: Protect completed work for this invocation
    end
    W->>Core: Reclaim the same assignment on a compatible Worker
    Core->>Data: Verify receipt, participant and applicable checkpoint
    Core->>Core: Recheck rights and assemble contributions on turn reopen
    Core->>Model: Include prepared context in the governed request
    Model-->>Core: Return the model response
    Core-->>W: Return the normalized response
```

A missing contribution, denial or expired authorization prevents inference.
Core reuses completed contributions during the invocation's Tool loop. A new
invocation reevaluates freshness. For a direct Data Source, its acquisition
policy controls refresh. In a supported Flow graph the checkpoint restores
the completed path. Graphless orchestration cannot host this preparation.

See [ADR-0312](../../decisions/0312-agents-bind-tool-exposures-at-admission.md),
[ADR-0313](../../decisions/0313-store-producers-govern-context-freshness.md),
[ADR-0314](../../decisions/0314-core-preserves-instance-identity-and-delegation.md)
and [ADR-0317](../../decisions/0317-asc-store-governs-automatic-store-instance-provisioning.md).

### Resume an approved Store call

This path begins after the model selects an alias. Two participants can use
the same authorized Knowledge instance while each keeps a distinct private
Store. The admitted exposure selects a shared unit's Store or an Agent's
private Store. Core supplies the protected target to the [Tool pipeline](#execute-tool).

```mermaid
sequenceDiagram
    participant W as First Worker
    participant Core as Runtime execution
    participant Data as Runtime data
    participant Tools as Tool execution pipeline
    participant Store as Core reader or AEP Storage
    participant Next as Replacement Worker
    W->>Core: Suspend the participant with ordered calls and checkpoint
    Core->>Data: Store the batch under the original assignment
    Core-->>W: Release capacity
    Core->>Data: Record approval for the exact call
    Core->>Core: Verify participant, Tool, decision and current rights
    Core->>Tools: Dispatch with the admitted alias and Store
    Tools->>Store: Apply the exact business operation under a use lease
    Store-->>Tools: Return the bounded result
    Tools-->>Core: Complete the attempt
    Core->>Data: Protect results until the batch settles
    Next->>Core: Reclaim the assignment and request material
    Core->>Data: Load original pins, checkpoint and results
    alt Current authority still permits delivery
        Core-->>Next: Release compatible checkpoint and ordered results
        Next->>Next: Restore the suspended participant
    else Decision no longer permits delivery
        Core-->>Next: Refuse delivery and preserve completed effects
    end
```

Rebinding a unit or editing the Agent cannot redirect a pending call. Refusal
before dispatch prevents the effect. A completed child retains its owner
and outcome even when delivery is refused. Retrying an uncertain write
requires replay evidence. Reusing the private Store in a later Run is a
separate operation with a new admission.

See [ADR-0303](../../decisions/0303-suspended-tool-batches-resume-in-call-order.md),
[ADR-0322](../../decisions/0322-disabled-knowledge-withholds-admitted-results.md)
and the [sequential approval scope](../implementation/current-state.md#sequential-tool-approvals).

## Execute Tool

Flow Tool steps and Agent tool calls share one governed execution pipeline. Logical and physical-attempt identities, trusted execution scope, policy decisions, and bounded retention stay under Agentstration control.

```mermaid
sequenceDiagram
    participant Caller as Flow engine or Runtime adapter
    participant Tools as Tool execution pipeline
    participant Resources as Resource-family services
    participant Hooks as Ordered policy hooks
    participant Provider as Internal, AEP Storage or MCP provider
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

AEP owns extension identity, contribution discovery, model invocation and the protected Storage operations shown in [Store call resumption](#resume-an-approved-store-call). MCP remains authoritative for external Tool schema discovery and Tool calls; a direct MCP provider bypasses AEP.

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

## Query a versioned Snapshot

A published Query uses the Knowledge release selected at admission.
The release constrains the Projection, source contribution and field rights.
Discovery and reading require separate published operations. This path
only uses retained publications. The [native access path](#native-projection-snapshot-access)
above has its own preparation policy.

```mermaid
sequenceDiagram
    participant W as Runtime Worker
    participant Core as Governed Tool pipeline
    participant Query as Data Source Query service
    participant Pub as Published Snapshot gateway
    participant State as Runtime data
    participant Reader as Governed document reader
    W->>Core: Invoke the selected operation
    Core->>Query: Supply exact release, operation and allowed selectors
    alt ListSnapshots
        Query->>Pub: Authorize retained metadata for the publication window
        Pub-->>Query: Stable page of references without records
    else Read a contribution
        Query->>Pub: Resolve the permitted contribution
        alt Current
            Pub->>State: Reuse or conditionally pin Snapshot name and UID
            State-->>Pub: Winning reference for the invocation, release and Projection
        else Exact or fixed
            Pub->>Pub: Resolve permitted ID or published selection
        end
        Pub-->>Query: Authorized publication and read model
        Query->>Reader: Query the exact contribution
        Reader-->>Query: Bounded rows
        Query->>Pub: Recheck the selection and current authority
    end
    Query-->>Core: Page and continuation evidence
    Core-->>W: Return the permitted result
```

A replacement Worker retains the winning Current reference. Discovery,
exact reads and fixed reads leave it unchanged. Each page rechecks
authorization. Unavailable evidence stops the read without falling forward
to another publication. See [ADR-0323](../../decisions/0323-knowledge-versions-govern-snapshot-queries-and-tools.md),
[ADR-0324](../../decisions/0324-snapshot-discovery-and-current-reads.md) and
the [Snapshot Query guide](../../guides/knowledge-snapshot-queries.md).
