# Execution origins and instance isolation

[Analysis #1570](https://github.com/gbaudrit/agentstration/issues/1570) ·
[Implementation plan](knowledge-memory-architecture.md) ·
[ADR-0320](../decisions/0320-initiators-isolate-knowledge-and-store-instances.md) ·
[Store profiles](../decisions/0311-store-profiles-select-storage-and-store-type.md) ·
[Tool exposures](../decisions/0312-agents-bind-tool-exposures-at-admission.md) ·
[Context preparation](../decisions/0313-store-producers-govern-context-freshness.md) ·
[Instance identity and delegation](../decisions/0314-core-preserves-instance-identity-and-delegation.md)

**Can every execution prove its origin today? No.** The code survey used
[53354eca](https://github.com/gbaudrit/agentstration/tree/53354eca815b6dfd04cc4877c379fabd7b03c2c5),
the integration baseline for [PR #1555](https://github.com/gbaudrit/agentstration/pull/1555).
A human admission or scheduled occurrence supplies enough
information to establish the pair. Current Run records do not preserve it across
all paths. A retry can change the recorded initiator. An independent follow-up
can have a parent. A real child can acquire its own root assignment.

ADR-0320 assigns Core responsibility for a stable `InitiatorIdentity` and one
`InitiatorRun` per independent launch. The instantiating binding owns the policy.
A Work case keeps the verified Task anchor across independent submissions.
Run Now keeps the Trigger as the initiator. ADR-0314 requires both values
on the versioned AWP boundary from V1. Review the encoding, internal contract
locations and admission changes **before Runtime work**. All code
references describe the baseline. The scenarios specify future checks.

## Evidence at admission

| Path | Available evidence | Limit and proposed resolution |
|---|---|---|
| Human API, Console, Workplace | [Principal resolution](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity.Api/Hosting/PrincipalResolutionMiddleware.cs#L25-L57) maps local accounts, external links, internal sessions and PATs to a Principal. [RequestContext](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity.Contracts/IdentityResources.cs#L154-L161) aliases UserId to PrincipalId. | At a genuine human root, verify an active Human Principal and take its platform UID. Display name, external subject string, token, delegated session and transport identity are unsuitable keys. Use the actual root occurrence below. |
| Direct Agent or routed execution | [Direct](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Api/Api/Runtime/CreateRuntimeRunEndpoint.cs#L10-L20) and [routed](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Api/Api/Runtime/RouteAndExecuteEndpoint.cs#L20-L25) endpoints use the server principal. The [request](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Contracts/RuntimeRunContracts.cs#L6-L13) accepts Origin. [Run properties](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Abstractions/RuntimeRuns.cs#L86-L96) contain a text Initiator with a default. [Create and retry](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Core/RuntimeRunService.cs#L44-L120) allocate a Run ID, persist and enqueue. | A human launch uses User UID and the first RuntimeRun ID. Today retry calls Create with a new ID, the requesting principal and RetryOfRunId. Load the authorized source and copy its original pair and selected context across every retry. A fresh launch deliberately gets a new occurrence. |
| Manual published Flow | [HTTP](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows.Api/Api/FlowEndpoints.Runs.cs#L21-L49) accepts trigger, origin hints, causation, correlation and idempotency input. [Root submission](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Application/Work/RootFlowSubmissionService.cs#L153-L182) authorizes exact scope and derives a root Run ID from a WorkItem. [FlowRun](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows/FlowRuns.cs#L210-L240) keeps the definition snapshot, scope and optional links. | Capture User UID and the admitted root FlowRun ID. Neither display caller nor an API claim of Schedule proves a Trigger. The [idempotency hash](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Application/Work/RootFlowSubmissionService.cs#L331-L364) uses scope, origin and key. Partition deduplication by verified initiator too, validate request equivalence and recover the same occurrence. Reject conflicting evidence. |
| Direct Flow creation and drafts | [Lifecycle](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows.Application/FlowRunService.Lifecycle.cs#L87-L190) allocates IDs directly with scope, snapshot and a StartedBy string. [Draft endpoint](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows.Api/Api/FlowEndpoints.Drafts.cs#L85-L97) takes a request scope. | Cover paths without Work submission. A manually started draft gets its own FlowRun occurrence. Definition state never grants access to a published instance. |
| Interaction and conversation | [Interaction](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Work/WorkplaceInteractions.cs#L73-L92) carries Workspace, owner, Entry snapshot and optional Task. [Initial submission](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Application/Work/WorkplaceService.Interactions.cs#L273-L302) uses the Interaction. [Follow-up](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Application/Work/WorkplaceService.Interactions.cs#L219-L254) reuses the visible Task and Interaction while creating another WorkItem and root Flow, possibly with ParentFlowRunId. | Check the initiating user against the owner. Use a typed submission ID backed by the new root WorkItem for each independent dispatch. Initial dispatch need not have a message ID. [Responding to pending external input](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Application/Work/WorkplaceService.Interactions.cs#L90-L124) resumes existing work and preserves the pair. A [message without dispatch](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Application/Work/WorkplaceService.Interactions.cs#L189-L211) needs no new execution occurrence. |
| Work without an Interaction | [WorkItem](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Work/WorkItem.cs#L16-L67) has an owner, ID, execution scope and history. [Queued reconstruction](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Application/Work/RootFlowSubmissionService.cs#L248-L284) can use metadata or caller defaults. [Local Agent dispatch](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Web/Hosting/LocalWorkExecutionWorker.cs#L29-L55) forwards the principal and instruction without the Work identity. | For an independent Work command use its verified source and scoped submission ID. Retain the WorkItem, logical access scope and origin through both queue paths. No general WorkItem ancestry follows from correlation or Task metadata. |
| Scheduled Trigger | [Activation](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Triggers/TriggerManagementService.cs#L115-L129) captures execution authority. [Firing](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Triggers/TriggerManagementService.cs#L190-L279) records Trigger UID, generation, Workspace, kind and occurrence ID. [Scheduled identity](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Triggers/TriggerManagementService.cs#L319-L325) is deterministic per Workspace, UID and UTC instant. [Submission](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Triggers/TriggerAdapters.cs#L245-L286) reuses the occurrence as WorkItemId and writes metadata. | Take the Trigger UID and recorded occurrence, independent of creator, owner, activating principal and generation. Pass these facts on the trusted command. Verify a scheduled job still targets the same UID when [Quartz reloads by name](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Triggers/QuartzTriggerScheduler.cs#L76-L88). Keep generation as evidence. |
| Run Now and event sources | [Run Now](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Triggers/TriggerManagementService.cs#L190-L204) creates a fresh manual occurrence on each call and uses the Trigger Flow path. [FlowRunTrigger](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows/FlowModel.cs#L31-L39) has Event. The [Trigger validator](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Triggers/TriggerManagementService.cs#L115-L129) requires a schedule and a Flow target. | Use Trigger UID plus manual occurrence for Run Now, with the operator audited separately. No independent event Trigger admission was found. A future event needs trusted deduplication to one recorded occurrence before dispatch. A payload event ID alone cannot establish either identity. |
| Service API | [Principal kinds](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity.Contracts/IdentityResources.cs#L7-L11) include Workload. [Internal delegation](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity.Api/Security/InternalDelegationAuthenticationHandler.cs#L71-L84) and [personal tokens](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity.Api/Security/PersonalAccessTokenAuthentication.cs#L49-L67) represent humans. [BFF trust](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity.Api/Security/BffWorkloadAuthenticationHandler.cs#L21-L48) authenticates a transport workload. | The enum and transport proof alone establish no general service Run admission. Use a scoped Service identity only if a verified stable workload principal is actually bound to that operation, with its own authority and root execution ID. Otherwise decline autonomous service admission. |
| System and internal producers | [System mode](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity/IdentityServices.cs#L20-L51) has no Workspace user. [DataSource](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Flows/DataSourceFlowAdapters.cs#L311-L336), [Knowledge retrieval](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Flows/KnowledgeFlowAdapters.cs#L92-L114), [Projection](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Flows/KnowledgeProjectionAdapters.cs#L488-L526) and [discovery](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Flows/ConnectedServiceOperationDiscoveryFlowGateway.cs#L44-L67) can create roots directly, with synthetic WorkItemResourceId strings. [Artifact materialization](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Artifacts/ArtifactContentMaterializationGateway.cs#L48-L73) can submit through Work. | Retain the upstream pair on the admitted operation across delay, retry and fan-out. For a genuinely autonomous job require a verified persistent technical owner and a recorded job occurrence or root Run, plus a valid execution authority. Neither PushSystem, CreatedBy nor a synthetic Work ID supplies that proof. Refuse an unidentifiable execution. |

### What survives each hand-off

| Boundary | Code today | Required change |
|---|---|---|
| Work → Flow | [EnsureRootAsync](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows.Application/FlowRunService.Roots.cs#L52-L119) creates a snapshot or [compares a replay](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows.Application/FlowRunService.Roots.cs#L158-L181). The immediate and queued paths can reconstruct different descriptive fields. | Persist the pair alongside the original Work admission, carry it through both paths and compare it with the stored Run on replay. A crash between stores must leave a recoverable, unambiguous submission. |
| Trigger recovery | A duplicate Pending occurrence is looked up in the latest 200 and can call [GetExistingAsync](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Triggers/TriggerAdapters.cs#L229-L237) before entering the configured execution scope. Absence of Work can leave it Pending. | Look up the exact Workspace, Trigger UID and occurrence. Restore and validate the admitted authority before the owner-scoped Work lookup. Check the original target and generation evidence. Recover the exact Work or retry the same intent when safe. Never bind a same-name replacement. |
| Flow → child or participant | [Engine children](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows.Application/FlowRunService.Children.cs#L215-L250) inherit scope, root, parent and conversation links. [Coordinated children](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows.Application/FlowRunService.Authority.cs#L8-L31) can have independent assignments. [Causality](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows.Application/FlowRunService.Causality.cs#L63-L79) distinguishes both using step membership. | Validate the actual parent, scope, step, participant and delegated operation at admission. Pass the original pair to both paths. Propagate authorized context links separately. A sequential participant need not have an individual RuntimeRun. |
| Agent → Tool → Flow → Agent | [Operation dispatch](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Runtime/RuntimeWorkerOperationGateway.cs#L319-L363), [relay](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Flows/ToolRelayExecutor.cs#L93-L125) and [Flow adapter](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Flows/ToolDefinitionFlowAdapters.cs#L220-L258) rebuild context and can submit another root. [ToolInvocationOwner](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Resources/ToolInvocationOwner.cs#L4-L5) pins an assignment, call, attempt and expiry. | Recover the chain from the authenticated operation at each hop. Pass protected evidence to the next root. A public Tool invocation without a verified parent must follow independent root admission. A claimed but invalid child link fails. |
| Execution material → AWP | [Server material](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Abstractions/RuntimeExecutionMaterial.cs#L65-L125) has PrincipalId and scopes. [AWP material](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/awp/src/Agentstration.Awp.Abstractions/AwpExecutionOperations.cs#L52-L106) includes PrincipalId for Flow only. [Mapping](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Api/Api/AwpRuntimeWorkerEndpoints.cs#L780-L831) carries no typed origin pair. [Assignment proof](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/awp/src/Agentstration.Awp.Abstractions/AwpAssignments.cs#L35-L60) concerns a lease. | Freeze both identities and authorized binding receipts on the authority. Send the two verified values and bound operation view in the new AWP version for both Agent and Flow assignments. Verify assignment, target, step, caller and evidence on every request. Never accept a Worker-selected partition. |
| Suspension and restart | [Queue digests](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Runtime/AwpRunQueues.cs#L18-L109) cover selected Run and definition coordinates. The [resolver](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Runtime/RuntimeExecutionMaterialResolver.cs#L97-L128) reuses the assignment digest. [Material checks](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Core/RuntimeWorkerExecutionService.cs#L19-L33) compare references. [Checkpoint compatibility](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Core/RuntimeWorkerExecutionService.cs#L89-L114) and [deferred suspension](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Core/RuntimeWorkerExecutionService.DeferredTools.cs#L50-L76) already bind execution state. | A copied digest cannot prove origin integrity. Recompute the immutable admission digest on reload and bind checkpoints to it. Verify the same pair on restart, deferred dispatch, approval and Worker replacement. Reissue only live grants, never new origin facts. |

[Flow material](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Runtime/RuntimeExecutionMaterialResolver.cs#L225-L272) carries the
input responder and root information separately. The [deferred executor](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Core/RuntimeDeferredToolExecutor.cs#L109-L146)
already rechecks both the execution principal and approver when required.
Preserve those distinctions across [direct suspension](../decisions/0302-deferred-tools-suspend-direct-runtime-runs.md)
and [sequential Flow resume](../decisions/0306-sequential-workflows-resume-a-whole-assignment.md).
Neither the last responder nor the last approver can replace the origin.

A descriptive link is insufficient in both directions. Two successive submissions
can have a parent link and distinct occurrences. A Tool-created Flow can have a
new root ID and the same occurrence. The authorized operation that caused the
transition distinguishes the two.

## Proposed admission and propagation

### Establish the installation namespace

Two installations using the same provider need durable, independent namespaces.
The installed system, its administrative topology and the process hosting it
have different lifetimes. None of the reviewed identifiers establishes all
the required properties.

| Candidate | Why it is insufficient |
|---|---|
| [Development InstanceId](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.AppHost/DevelopmentInstanceIdentity.cs#L10-L23) or [Compose configuration](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/deploy/compose/base.yml#L91-L98) | A new worktree can change it. Independent Compose deployments can use the same value. |
| [System Tenant UID](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity/OperationalTopologyProvisioner.cs#L62-L88) | Reconstructing missing administrative topology can produce another Tenant UID. |
| [Initialization owner and record](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/InstanceInitializationCoordinator.cs#L29-L118) | The owner changes across lease holders. [ADR-0143](../decisions/0143-instance-initialization-uses-a-durable-fenced-lease.md) coordinates startup. The document UID depends on the continued existence of that record. |
| [Instance scope](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Resources/ResourceAddresses.cs#L95) | The same `/instance` reference is valid across installations. Its database key is local. |

**Decision.** Persist a dedicated immutable `InstallationUid` in Management
metadata. One implementation option is the root row created during storage preparation in
[SQLite](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.ResourceManagement.Storage.Sqlite/SqliteResourceStore.cs#L98-L130)
and [PostgreSQL](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.ResourceManagement.Storage.PostgreSql/PostgreSqlResourceStore.cs#L96-L129).
Concurrent starters must read the one committed value before dependent
admissions and recovery. Preserve it when restoring the same installation.
Block dependent operations on missing or conflicting evidence in existing
state. An independent clone needs a fresh namespace and isolated provider
bindings. A database copy alone cannot distinguish a clone from a restore.
Reseed independent test installations from empty state. External provider
cleanup remains a separate authorized operation.

### Keep the change within existing boundaries

1. **Represent the pair.** A candidate location for two immutable typed values is beside
   [ExactExecutionScope](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Resources/ResourceAddresses.cs#L15-L62) in
   `Agentstration.Resources`, which [Work](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Work/Agentstration.Work.csproj),
   [Flows](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Flows/Agentstration.Flows.csproj) and
   [Runtime.Abstractions](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Runtime.Abstractions/Agentstration.Runtime.Abstractions.csproj)
   already reference. Keep scope equality and authorization semantics intact.
   A candidate identity is `(kind, issuerScope, stableUid)`. An occurrence is
   `(rootKind, sourceScope, sourceNamespace, admittedRootId)`. Namespace IDs
   by the issuing authority and initiator where uniqueness is local. Preserve
   native Run strings and typed UIDs. Keep these records free of services,
   credentials, domain objects and dependencies on Runtime or Identity.
2. **Admit once.** Identity verifies the caller. The owning application service
   classifies an independent launch, a verified child or continuation, or an
   idempotent retry. Derive a fresh pair only for the first case. Compare the
   persisted pair on duplicate submission. A new request without a supported
   idempotency key is independent. A failed claim to inherit must never turn
   into a new root. Bind the pair to the exact source scope and store it with
   the first durable Work, producer operation or Run before enqueue. Capture
   required logical context references separately.
3. **Resolve targets.** Use the binding's policy and authorized relationships
   to compute the key below. Preflight all required units, effective grants,
   publication constraints and disposal guarantees before provisioning. Record
   the resolved UIDs, scopes, contract versions and digests, including resolved
   [Agent pins](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Agents/ResourceRuntimeAgentResolver.cs#L34-L76). For a required
   target reject unresolved or incompatible admission. An optional omission
   must be explicit and cannot redirect the request. Hold execution pending
   until required targets are ready. Retry partial provisioning under the same
   reservations per [ADR-0317](../decisions/0317-asc-store-governs-automatic-store-instance-provisioning.md).
4. **Propagate through the authority.** Use existing internal Work commands,
   Flow and Runtime records and operation adapters. For a child, reload the
   authorized source in its exact scope, verify the parent operation and
   participant and copy the pair. Propagate only permitted context links.
   Resolve the child's own rights and private bindings. Assigning a new Agent
   or starting another technical root does not authorize a new target.
5. **Seal and resume.** Bind the original pair, selected context, authorized
   targets, per-participant Tool exposures and exact publication evidence into
   a versioned digest of immutable material. Keep mutable grants and checkpoint
   progress separate.
   A child can have its own digest with the same pair. Cover independently
   admitted child steps with their own evidence linked to the parent. Recover
   it through the authenticated assignment and scoped Run. Recompute and
   compare on reload, including after process restart. Refuse stale leases,
   altered targets and cross-scope references. Recheck access before using
   stored context, dispatching a Tool or returning retained data. Use the
   [separate version declarations](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/awp/src/Agentstration.Awp.Abstractions/AwpWorkers.cs#L8-L26)
   to require the new AWP version and compatible execution material before
   assignment or reassignment. Never downgrade by omitting the pair.

```mermaid
sequenceDiagram
    participant E as Verified entry or parent
    participant C as Core admission
    participant R as Work and Run stores
    participant B as Instance resolver
    participant W as AWP Worker
    E->>C: Submit a launch or authorized continuation
    C->>R: Persist or compare origin and selected links
    C->>B: Validate scope, policy and current access
    B-->>C: Exact targets and publication evidence
    C->>R: Seal admission before dispatch
    C-->>W: Versioned AWP material with both verified origin values
    W->>C: Request governed operation or resume
    C->>R: Reload origin, target and checkpoint proof
    alt Valid proof and live authority
        C->>B: Use exact target or admit authorized child
    else Missing evidence or revoked authority
        C-->>W: Refuse before access
    end
```

This sequence orders durable decisions across existing stores. It assumes no
distributed transaction. Persist a recoverable intent before the first remote
effect, including when a required instance cannot yet be used.

The [Tool catalog](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Tools.Mcp/McpToolCatalog.cs#L270-L280)
deduplicates source UIDs. The [deferred resolver](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Runtime/RuntimeExecutionMaterialResolver.DeferredTools.cs#L9-L56)
expects a published ToolDefinition and a unique matching source revision.
Two units using the same `recall` operation for different Stores require
distinct exposure identities. Bind each exposure to its unit, operation,
source and exact target in the protected Run material. Link the call,
approval and result to that evidence. On resume, a changed binding can never
redirect an admitted call. Validate support for each execution mode before
admission. No per-target Tool resource is required.

### Authority, delegation and observability

The [middleware](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity.Api/Hosting/PrincipalResolutionMiddleware.cs#L126-L135) attaches PAT
restrictions to RequestContext. [Flow](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Flows/LocalFlowExecution.cs#L30-L69)
and [Runtime scope validation](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Infrastructure/Runtime/WorkspaceRuntimeRunExecutionScope.cs#L19-L55)
check current principal and scope permissions and reconstruct a context.
That reconstruction alone does not demonstrate preservation of the original
token ceiling. [ADR-0070](../decisions/0070-personal-access-tokens-are-revocable-workspace-delegations.md)
applies PAT revocation at the next request. It does not promise cancellation of
an operation already accepted. Under ADR-0314, every new protected read,
effect or release of retained results requires a valid delegation, including
on resume. Expiry or revocation blocks those actions under that delegation.
Preserve the outcome of an effect that already ran.
Retain the minimum protected restriction reference and permitted operations
where needed. Intersect the admitted limit with live authority, resource Use,
agent grants, operation and target. Decline a path that cannot prove these
limits. Never persist bearer secrets. A retry requester must also have explicit
access to the source and selected partition. Retrying Alice's Run cannot let
another operator read Alice's preferences.

Reuse [security audit](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Identity/SecurityAuditService.cs#L13-L31) for the actor and
outcome and the [bounded causality view](../decisions/0108-flow-run-causality-is-a-read-model.md)
for Run links. Where already authorized, correlate them by scoped Run ID
and show origin kind and an opaque occurrence reference separately from the
actor, approver, Worker and trace ID. Limit any lookup of stable identity to
authorized readers. Avoid identity values in metrics, ordinary logs, prompts,
extension arguments and exported manifests. No new audit service or dashboard
is needed for this milestone.

## Which binding selects the policy?

The `StoreProfileDefinition` selects a configured Storage and compatible
StoreType. Its immutable `StoreProfileVersion` records their selection,
provider options and contract requirements. Each Store adopts a precise
version. The approved binding determines which space to resolve and under
which policy. Changing the admitted origin never creates a new definition or
publication. Apply the same separation to Knowledge, KnowledgeVersion and
KnowledgeInstance.

| Consumer | Decision at configuration | Check at admission |
|---|---|---|
| Agents sharing Knowledge | The common local binding selects a KnowledgeVersion and policy. Each Agent maps a stable requirement to this binding and selects operations per unit. | Resolve the same key for authorized participants in the same partition. The consumer Agent UID cannot split that shared key. |
| Unit provisioning a Store | The `KnowledgeUnitBinding` selects an exact StoreProfileVersion, owner, instantiation policy and permitted operations. | Validate capabilities and isolation before using the common Store resolver. |
| Unit using a managed Store or a direct DataSource | Select an existing permitted target and specify the required partition and operations. | Check readiness and the target's own policy. Borrowing never transfers ownership. A direct DataSource needs no intermediate Store. |
| Private Agent memory | A separate binding identifies the stable Agent and memory requirement. It can be associated with the Agent's use of a Knowledge. | Resolve its own Store independently. Other Agents sharing the Knowledge cannot obtain that memory through a common unit. |
| Explicit standalone provisioning | The local provisioning request carries a stable binding identity and policy. | Apply the same scope, origin and ownership checks. Bootstrap may prepare a future binding without fabricating a user, occurrence or context. |

Select the lifetime and isolation explicitly. Only contextual bindings name
a logical context scope. Enforce visibility allowed by the binding's role.
Reject missing isolation and incompatible policies before provisioning.
Keep the binding revision as evidence separately from its stable identity.

## Complete instantiation matrix

The three axes yield twelve mathematical combinations. Expanding contextual
lifetime into four possible scopes gives **30 cells**. Each cell represents
a candidate resolution key. Only the rows supported by the consuming
binding apply. A key requires a real owner and all selected evidence.

| Family | Rows in use | Applicability |
|---|---|---|
| Store | Private and Shared, 15 cells each | Require a compatible binding and provider for each use. |
| KnowledgeInstance | Shared, 15 cells, including isolation by entity or occurrence | Reject Private in V1 before reservation. Never convert it to Shared. Use a private Store for Agent-only memory. |

- `P` and `S` include installation, owning scope, normalized resource
  namespace, family, typed functional owner and stable binding or requirement. `P` uses the private owner (the
  stable Agent UID for its memory). `S` uses a shared local owner and binding
  selected by all participants. A consuming Agent's requirement maps to that
  common binding. A separate local project binding gives a different key.
- `I`, `W`, `F` and `R` are tagged, scoped Interaction, Work, FlowRun and
  RuntimeRun anchors. `E` is the typed InitiatorIdentity. `O` is the typed
  InitiatorRun. Each plus sign denotes a tuple component. Never concatenate
  untyped strings. A single physical index must distinguish family, visibility,
  scope kind and mode. Use tagged absence for unused dimensions so database
  null semantics cannot create duplicates. Required coordinates cannot be absent.
- Equal keys permit reuse only after authorization, readiness and compatibility
  checks. Different managed keys never resolve the same allocation. Borrowing
  an existing target explicitly references its own verified key.

| Visibility | Lifetime | Logical scope | None | PerInitiatorIdentity | PerInitiatorRun |
|---|---|---|---|---|---|
| Private | Durable | — | P | P+E | P+O |
| Private | Contextual | Interaction | P+I | P+I+E | P+I+O |
| Private | Contextual | Work | P+W | P+W+E | P+W+O |
| Private | Contextual | FlowRun | P+F | P+F+E | P+F+O |
| Private | Contextual | RuntimeRun | P+R | P+R+E | P+R+O |
| Shared | Durable | — | S | S+E | S+O |
| Shared | Contextual | Interaction | S+I | S+I+E | S+I+O |
| Shared | Contextual | Work | S+W | S+W+E | S+W+O |
| Shared | Contextual | FlowRun | S+F | S+F+E | S+F+O |
| Shared | Contextual | RuntimeRun | S+R | S+R+E | S+R+O |

For example, general Agent experience uses P. Personal preferences and the
memory of a scheduled watch use P+E. Separate durable watch histories use P+O.
Project documentation uses S, a personal multi-Agent assistant S+E and a joint
analysis for one launch S+F+O. Private case notes use P+W and personal
conversation notes P+I+E. P+O remains durable after completion. A later
independent launch obtains another key. Reading retained history requires an
explicitly authorized operation.

### Example across two occurrences

Assume one installation, one authorized Workspace and Trigger T. Two Agents
use the same shared analysis binding. Agent A also keeps a durable watch.
Labels below stand for typed IDs. The two scheduled instants admit O1 and O2.

| Observation | Origin pair | Watch under P+E | History under P+O | Shared analysis under S+F+O |
|---|---|---|---|---|
| A starts in F1 | T, O1 | Watch A/T | History A/O1 | Analysis F1/O1 |
| A resumes on another Worker | T, O1 | Watch A/T | History A/O1 | Analysis F1/O1 |
| B joins as authorized child of F1 | T, O1 | No access to A's watch | No access to A's history | Analysis F1/O1 |
| A starts in F2 | T, O2 | Watch A/T | History A/O2 | Analysis F2/O2 |

The first history still exists after F1 ends. A new launch has no implicit
right to reopen it. The analysis can be retired under its contextual policy.
If Alice uses Run Now on T, the new pair is T, O3. Agent A still resolves
Watch A/T, and its history key is now A/O3. Audit Alice's action separately
and recheck the effective execution authority.

### Select the requested anchor

Every Workspace lookup includes the owning WorkspaceId. Preserve the physical
Workspace and logical access scope separately for administrative operations.
Sharing a Storage, an inherited definition or an operational Workspace never
implies sharing an instance. Resolve an explicit shared owner in its actual
scope and authorize the consuming scope separately.

Use the verified Interaction with its owner and Workspace for I. For W, use
the WorkItem that anchors the public Task. [Workplace task projection](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Application/Work/WorkplaceService.Tasks.cs#L13-L20)
loads that original WorkItem and the latest continuation separately.
[SQLite](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Work.Storage.Sqlite/SqliteWorkItemRepository.cs#L169-L177) scopes continuations by
Workspace and owner. Its [anchor index value](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/src/Agentstration.Work.Storage.Sqlite/SqliteWorkItemRepository.cs#L272-L281)
comes from metadata. Verify the trusted submission relationship and the actual
anchor under the same owner and scope. A caller-supplied task ID cannot prove
that relationship. A standalone WorkItem admitted outside Workplace anchors
its own case. A missing or invalid required anchor is an error. Never
reclassify a failed continuation as independent Work.

A [follow-up to a completed task](../decisions/0022-interaction-durable-conversation-flow-continuation.md)
keeps I and W while starting another WorkItem, FlowRun and O. A pending
response within the same execution keeps all four coordinates. For the same
Agent, P+W consequently retrieves the case notes across independent requests,
while P+W+O separates their notes. No permitted Work link means no W, even
when a producer sets WorkItemResourceId on its Flow.

For F or R select the explicitly designated logical Run in the
authorized lineage and preserve its admitted coordinate on retry, even if a
new technical Run is created. Do not invent R for a Flow participant. Multiple
eligible ancestors require an explicit choice. Absent or forbidden links fail.
No universal ordering among these four kinds is implied.

### Check each binding against its destination

| Request | Result |
|---|---|
| Two Agents use one approved shared binding with the same allowed context and occurrence | Resolve one KnowledgeInstance. Resolve their two private Stores under different Agent UIDs. |
| Alice and Bob each use S+E Knowledge with a common documentation unit | Both may borrow the same ready S Store if the unit explicitly allows common access. Verify each reader, scope and operation. Never provision a copy or transfer ownership. |
| Both also use a personal preferences unit | Require the selected partition for each user. Resolve two distinct Stores. Refuse an S Store, Bob's existing Store for Alice, or an alias that removes isolation. |
| Two independently scoped KnowledgeInstances reference one managed Store | Evaluate the Store's own owner and binding. A common target needs an explicit common owner. Do not mechanically prefix every Store key with the consuming KnowledgeInstance UID. |
| A unit requires isolation and its direct DataSource, shared acquisition, cached context or Tool cannot enforce it | Refuse that route before disclosure. Validate provenance, target, partition, authorization and allowed sharing on every reuse. A broader source needs a separately declared common unit. |
| A result combines common documentation and personal preferences | Enforce both inputs' restrictions. Reject writing that result to the common Store or exposing it through a broader cache. Recheck permissions after waiting on a shared acquisition. |
| Required identity, scope, capability or grant missing | Reject selection before allocation, provider call or model injection. Never substitute another initiator mode, context, owner or target. |

A managed unit can deliberately belong to a specific KnowledgeInstance. Record
that ownership explicitly. Check the full effective policy for both reuse and
creation. Keep a stable owner and binding across compatible version adoption.
Changing visibility, the selected mode or the owner requires explicit review.

## Milestone 22 impact

The following are proposed implementation responsibilities for the
[26 issues](https://github.com/gbaudrit/agentstration/milestone/22). The
review belongs to #1570. No Runtime work is authorized by this analysis.

| Issue | Change to plan or verify |
|---|---|
| #1570 | Review the decisions below, the matrix and the failure cases before dependent changes. |
| #1571–#1572 | Keep ASC Store and AEP independent of initiator selection. The StoreType maps the operation. The provider receives the scoped Store identity and protected operation binding. |
| #1573–#1574 | Keep the stable Store key separate from the adopted StoreProfileVersion and exact Storage and StoreType evidence. Define scoped uniqueness in fresh schemas. Preserve direct Storage uses. |
| [#1575](https://github.com/gbaudrit/agentstration/issues/1575) | Use the same typed key for preview, explicit reuse and creation. Verify policy, context and origin before effects. Confirm that a borrowed target satisfies its unit. One reservation per key under concurrency. |
| [#1576](https://github.com/gbaudrit/agentstration/issues/1576) | Separate lifecycle from isolation. A durable occurrence survives closure. Protect referenced Stores and suspended uses. Retiring Alice's Knowledge must leave borrowed documentation available to Bob. |
| #1577–#1579 | Carry the admitted producer origin through Projection and refresh. Respect sharing boundaries in acquisition joins, caches and receipts. A refresh cannot retarget another partition. |
| #1580 | Keep portable constraints separate from local identities. Give units stable keys across compatible versions. |
| [#1581](https://github.com/gbaudrit/agentstration/issues/1581) | Declare and validate each unit's allowed sharing, including intentional common references. Check direct sources, existing Stores and provisioned Stores. Reject attempts to bind personal data to a common target. |
| [#1582](https://github.com/gbaudrit/agentstration/issues/1582) | Reserve the Knowledge key separately. Resolve each unit under its own policy through #1575. Recover partial completion without duplicating or deleting borrowed resources. Manual setup may prepare a policy, but cannot invent the future initiator. |
| #1583–#1585 | Publish allowed operations and constraints. Bind selected unit operations to exact targets at admission. Preserve exposure identities across Worker changes without generating a resource per target or a ToolSet per KnowledgeInstance. Forbid public target and origin overrides. |
| [#1586](https://github.com/gbaudrit/agentstration/issues/1586) | Map Agent requirements to a common local Knowledge binding and select operations per unit. Validate static eligibility at publication and the actual target at admission. Record the exact binding without widening authority. |
| [#1587](https://github.com/gbaudrit/agentstration/issues/1587) | Resolve private Store requirements by stable Agent UID and requirement, plus the selected context and isolation. Keep private memory separate even when associated with an Agent's use of shared Knowledge. Prove revision stability and separation of two Agents. |
| [#1588](https://github.com/gbaudrit/agentstration/issues/1588) | Own propagation and retry across Work, Trigger, Flow, Runtime and authorized Tool-created roots. Version AWP for both origin values. Prove delegation limits survive restart and reject unverifiable edges. |
| [#1589](https://github.com/gbaudrit/agentstration/issues/1589) | Prepare all selected contributions once per logical invocation under each producer's policy. Suspend for approval before protected effects. Verify rights before reuse. Block inference on incomplete context. Keep MAF-specific handling in its adapter. |
| #1590–#1591 | Bind the local Storage and validate the StoreType before publishing the profile. Resolve local ownership and policies without exporting observed users, occurrences, physical references or grants. No placeholder partition at install. |
| #1592 | Demonstrate two isolated allocations and one authorized common reference with the offline Hindsight adapter. The extension maps the scoped Store to a bank. |
| #1593–#1595 | Reseed empty installations, run the scenarios below and reconcile actual behavior with the DAT, LikeC4 and decision records. Preserve history and recovery created under the new contracts. |

**Sequence.** Review the typed coordinates and compatibility rules here before
#1575 and #1581. Those increments can exercise real resolution rules using
controlled evidence. Keep #1588 responsible for production of that evidence
across the execution graph. This avoids making #1575 depend on a later issue
that already depends on it. Do not enable a route until its admission and
recovery can prove the pair. #1589 then consumes the protected material.

## Validation plan

Follow [the test levels on the integration branch](testing.md#choosing-a-test-level)
and [Knowledge coverage](knowledge-test-migration.md). Use MSTest in the owning
family. In Fast use real production rules and cooperating services, deterministic
inputs and TimeProvider. Mock external effects only at existing ports. Verify
absence of provider reads or mutations when admission fails validation.
Exercise the 30 Store and 15 shared Knowledge cells with controlled
evidence. Unsupported binding requests must fail without substitution.
Check type collisions, incompatible bindings, stable UIDs across version
adoption, ambiguous context and conflicting replay.
For a follow-up, assert preserved Task ownership and Work context, distinct
occurrences and rejection of an invented or cross-owner anchor. Keep existing
witnesses. These scenarios are specifications for future changes.

| Case | Observable Fast check | Integration boundary when needed |
|---|---|---|
| 1. One user, two independent launches | Different occurrences, same durable identity key under PerInitiatorIdentity. | Resolve the same stored UID across restart. A second Workspace cannot retrieve it. |
| 2. One Trigger, two scheduled instants | Same entity, distinct occurrences, same durable PerInitiatorIdentity key. | Use the real occurrence store and submitter. Race admissions and recover one allocation after restart. |
| 3. Same Trigger, PerInitiatorRun | Two distinct keys. Duplicate delivery of one instant keeps its key. | Concurrent transactions yield two UIDs. Recover a crash between Work creation and occurrence confirmation without a third. |
| 4. Two Agents in one orchestration | With the same explicit binding, context and occurrence, both select one authorized KnowledgeInstance. | A real child and a Tool-created Flow preserve the pair through AWP. |
| 5. Private Stores of those Agents | Different owner UIDs yield distinct keys. Cross-binding and a substituted target fail. | Verify actual scoped Store access and isolation with a shared provider. |
| 6. Suspension and resume | Retry and approval actors cannot replace either fact or the selected context. | Suspend before inference and after a Tool call in separate cases. Restart and compare the pair and targets on another Worker over AWP. Reject incompatible or stale Workers. Check PAT expiry and revocation before result delivery. |
| 7. Alice mentions Bob | Change prompt, payload, Tool input and extension output. The pair stays Alice's. | Use an existing transport test for forged origin fields if exposed at that boundary. |
| 8. Required evidence absent | Reject either missing fact, an invalid discriminator, forged lineage or missing context with zero provider, target and model calls. No mode substitution. | Exercise actual deserialization and denial of a conflicting persisted receipt. |
| 9. Inheritance grants no authority | Reject a child lacking Use and a relay exceeding delegated limits. | Revoke access while suspended. Refuse use of cached material and dispatch on resume. Include a constrained PAT and cross-Workspace lookup. |
| 10. Durable occurrence retention | End the Run, advance controlled time, observe no deletion until policy and ownership permit it. | Restart after completion. Confirm retained history, eligible cleanup and protection of a borrowed Store. |
| 11. Run Now between scheduled firings | Three occurrences, one Trigger UID, one identity-scoped watch, three occurrence-scoped histories. Record the operator separately. | Verify actual Trigger records and Work submissions. Redeliver one occurrence without duplicating it. |
| 12. Independent installations | Reject missing or conflicting installation evidence on existing state. | Concurrent startup converges on one identity. Restart and restore preserve it. Independent fresh installations use different provider namespaces. |
| 13. One Tool source, two targets | Two unit exposures admit distinct Stores for the same query. Changing the Agent's binding cannot retarget an existing Run. | Verify Worker reassignment preserves both selections. Revoke one before returning retained data and deny disclosure for that target. |

Baseline witnesses include [Runtime admission](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/tests/Agentstration.Runtime.Tests/RuntimeRunAdmissionTests.cs#L13-L32),
[scheduled identity](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/tests/Agentstration.Infrastructure.Tests/TriggerScheduleRuleTests.cs#L32-L45),
[Trigger persistence](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/tests/Agentstration.Management.Storage.Tests/TriggerTests.cs#L106-L150),
[Runtime retry](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/tests/Agentstration.Api.Execution.Tests/RuntimeRunTests.cs#L171-L192),
[conversation continuation](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/tests/Agentstration.Api.Execution.Tests/WorkplaceApiTests.cs#L602-L665),
[child inheritance](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/tests/Agentstration.Api.Flows.Tests/FlowNestedRunTests.cs#L23-L60),
[material authorization](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/tests/Agentstration.Api.Flows.Tests/FlowTests.SecurityAndApi.cs#L300-L337),
[AWP serialization](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/tests/Agentstration.Awp.Tests/AwpContractTests.cs#L190-L215) and
[deferred recovery](https://github.com/gbaudrit/agentstration/blob/53354eca815b6dfd04cc4877c379fabd7b03c2c5/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.DeferredKnowledge.cs#L30-L46).
A fake submitter cannot prove Pending recovery. Serialization alone cannot
prove cross-Worker continuity. Keep the required lanes offline with SQLite and
deterministic models. Live providers remain optional.

## Trigger recovery and manual dispatch

For a scheduled occurrence that is still Pending after a restart, Core checks
the configured execution identity again. It enters the Trigger's Work scope
before looking up the occurrence's WorkItem in the original Workspace.
Finding that WorkItem confirms the original submission. A missing WorkItem or
a denied lookup does not submit another one. Confirming an older occurrence
preserves the latest schedule observation. Replaying a terminal occurrence
returns the existing record without another lookup.

Each Run Now dispatch uses the Trigger as the initiator and a fresh occurrence.
The security audit records the authenticated operator separately under
`trigger.run-now`. A submitted dispatch records success. A skipped, failed,
rejected or interrupted dispatch records failure. The reason code contains
the bounded outcome and opaque occurrence ID. A rejection before creation
can have a command ID without a persisted occurrence. The audit describes
dispatch only. Read the Work and Flow history for completion. An interruption
can leave a committed WorkItem, so check the existing history before issuing
another manual command.

The HTTP, AWP, Store and Knowledge contracts are unchanged. Hosts composing
`TriggerFiringService` directly must supply the existing `ISecurityAuditWriter`
port. The standard Core host already registers it.

## Implementation coverage for #1594

The table names repeatable regression tests and the observations required
at each boundary. The [qualification record](https://github.com/gbaudrit/agentstration/issues/1594)
also covers disposable, cross-project traces. Use the record for results
and revisions.

For case 9, correlate the child's owner with the parent assignment, call
and attempt. Keep the Worker available during dispatch. A temporary queue
state or timeout cannot prove refusal. Check the terminal decision, child
inventory and delivered results together.

| Decision point | Child executions | Matching results consumed by the model |
|---|---|---|
| Use remains granted through a restart and Worker replacement | One | One |
| Use withdrawn before dispatch | Zero | Zero |
| Use withdrawn after completion and before resume | One, unchanged after resume | Zero |

The Agent owner needs current Use for each directly selected inherited
Tool. Selecting a published ToolSet member alone does not add a direct
Tool grant requirement. Selecting it both ways retains the direct check.

| Case | Named witness | Boundary observation |
|---|---|---|
| 1 | `SharedKnowledgeAndItsStoreResolveOnlyTheSelectedPartition`, `StoresFromTheSameProfileKeepIndependentContentAfterCoreRestart` | A second Workspace attempting to access the exact Store selected by the first user after restart. |
| 2 | `RepeatedTriggerSharesOnlyTheRequestedIsolationDimensions`, `OccurrenceStoreIsIdempotentWorkspaceScopedAndSurvivesRestartAsync` | Observe both scheduled launches reuse one durable Store UID. |
| 3 | `RepeatedTriggerSharesOnlyTheRequestedIsolationDimensions`, `ScheduledFiringSubmitsAtMostOneWorkForTheOccurrenceAsync`, `PendingReplayRecoversExistingWorkInTheAuthorizedTriggerWorkspaceAsync`, `PendingReplayRejectsRevokedIdentityBeforeWorkLookupAsync` | Restart between Work creation and occurrence confirmation and observe the two Store UIDs. |
| 4 | `AgentsSelectingDifferentOperationsFromTheSameKnowledgeSeeOnlyTheirOwnSelection`, `AssignedFlowCallCreatesOneDurableChildWithInheritedContextAndIdempotentIdentity` | Observe two live participants use the same Knowledge UID and preserve origin through a Tool-created child over AWP. |
| 5 | `AgentsInTheSameInvocationRetainSeparatePrivateStores`, `BootstrapPinsNamedAgentOperationsAndDefersContextualStoresUntilAdmission` | Write private memory as two Agents on a shared provider, then resume after an Agent revision changes. |
| 6 | `DeferredKnowledgeApprovalSurvivesAuthorityRestart`, `SequentialWorkflowRestoresItsParticipantCheckpointAfterAuthorityRestart`, `RequiredDataSourceContextWaitsForApprovalAndResumesOnAnotherWorker`, `RequiredContextSurvivesRestartOnlyWhileThePreparedQueryRemainsAuthorized`, `RetainedQueryContributionRevalidatesItsRights` | The replacement Worker cannot dispatch a suspended Query relay after revocation of its original PAT or removal of the Query's `Use` grant. Case 13 covers both Store pins after reassignment. |
| 7 | `MissingOriginOrAmbiguousContextFailsClosed`, `HttpEnvelopeAndWorkerAgreeOnInitiatorKind` | Observe that prompt and Tool content naming a different user cannot modify the verified pair at ingress. |
| 8 | `MissingOriginOrAmbiguousContextFailsClosed`, `StoreResolutionKeysCoverAllLifetimeContextAndIsolationCombinations`, `SharedKnowledgeAndItsStoreResolveOnlyTheSelectedPartition` | Reject a conflicting persisted receipt without dispatching to the provider. |
| 9 | `WorkspaceUsesTheApprovedInstanceToolAndCannotFallBackToItsLocalCopyAfterRevocation`, `RetainedKnowledgeUsesTheAdmittedStoreAndRequiresCurrentAuthority`, `RetainedQueryContributionRevalidatesItsRights` | The inherited Query is independently authorized even when the relay remains usable. A constrained PAT is rechecked at resume. Correlate the three child outcomes above with the direct Tool checks in `ResourceRuntimeAgentResolverTests`. |
| 10 | `RetainedBorrowersLeaveUseSlotsAvailableAndProtectTheStoreAlongsideSuspendedRuns`, `StoreRetirementRecoversALostDeleteReplyWithoutAllowingLateWrites` | Observe a completed durable per-occurrence Store after restart through the full retention interval. |
| 11 | `ScheduledOccurrenceIdentityIsStablePerTriggerAndInstant`, `TriggerCanPreserveItsOccurrenceWorkItemIdentity`, `RunNowAuditsTheOperatorIndependentlyOfTheTriggerExecutionIdentity`, `RunNowRecordsAnInterruptionWithoutConvertingItToASuccess` | Replay Run Now between scheduled firings and compare the resulting Stores and recorded operator. |
| 12 | `RestoredInstallationReusesItsAllocationOnTheSharedBackend`, `HindsightStoreReusesItsPersistedBankLocatorAfterCoreRestart` | The SQLite backup restore preserves the Core's protected locator and the existing Hindsight bank. |
| 13 | `PublishedAliasesOfTheSameStoreToolReadTheirOwnTargetWithIdenticalArguments`, `HindsightRecallApprovalsKeepBothTargetsAfterRebindingAndCoreRestart` | Direct and sequential Flow runs verify two aliases, separate approval decisions, and the original banks after rebinding and Worker replacement. |

## Technical choices for maintainer review

| Area | Remaining question | Required outcome |
|---|---|---|
| Installation and shared value types | Which Management row holds InstallationUid in both stores? Should the typed pair live beside ExactExecutionScope in `Agentstration.Resources`? | Preserve the dedicated namespace across concurrent startup, restart and restore. Independent installations need distinct namespaces. |
| Submission lineage and key encoding | Which authenticated receipt ties a continuation to its public Task and records a duplicate dispatch? How are typed absences represented in persistent uniqueness checks? | Preserve the Work anchor across new requests and deduplicate only equivalent submissions. Keep both origin values on retries. |
| Service and System | Which concrete autonomous paths can supply verified identities today? | Admit a technical root only with a stable issuer, occurrence and independently authorized execution. Generic machine API admission and event Triggers remain outside the required work. |
| Delegation and material | Which protected reference and digest prove the delegation ceiling? Which AWP and material version identifiers and fields encode the pair, exposures and preparation progress? | Require the new AWP contract in V1. Core verifies exact targets, origin, parent operation and live rights before use or result delivery. Reject incompatible routes. |
| Binding contracts | Which manifest fields carry the policy and stable binding keys? | Keep policy on the instantiating binding. Only Shared Knowledge is valid. Agent-private Stores work independently. |

These choices do not reopen origin semantics, the Work anchor, Run Now,
the three isolation modes, absence of fallback or independent retention.
The plan requires no migration of past executions.
