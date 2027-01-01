using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Agents.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Triggers;
using Agentstration.Web.Components.Models;
using Agentstration.Work;
using Agentstration.Work.Contracts;

namespace Agentstration.Web.Console;

public interface IManagementApiClient
{
    Task<IReadOnlyList<AgentSummary>> GetAgentsAsync(CancellationToken cancellationToken);
    Task<AgentSummaryPage> GetAgentsPageAsync(int skip, int take, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Agent collection paging.");
    Task<IReadOnlyList<AgentSummary>> GetAgentsAsync(ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        GetAgentsAsync(cancellationToken);
    Task<IReadOnlyList<DeploymentSummary>> GetDeploymentsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<TriggerResource>> GetTriggersAsync(CancellationToken cancellationToken);
    Task<ResourceSnapshot<AgentResource>> GetAgentAsync(string name, CancellationToken cancellationToken);
    Task<ResourceSnapshot<AgentResource>> GetAgentAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetAgentAsync(name, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Agents.");
    Task<ResourceSnapshot<AgentResource>> GetAgentAsync(ResourceNamespace @namespace, string name, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        GetAgentAsync(@namespace, name, cancellationToken);
    Task<ResourceSnapshot<AgentRevision>> GetAgentRevisionAsync(ResourceNamespace @namespace, string agentName, string revisionName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Agent revision inspection.");
    Task<ResourceSnapshot<AgentResource>> PutAgentAsync(AgentResourceRequest request, string? etag, bool createOnly, CancellationToken cancellationToken);
    Task DeleteAgentAsync(string name, string etag, CancellationToken cancellationToken);
    Task DeleteAgentAsync(ResourceNamespace @namespace, string name, ResourceScopeRef scopeRef, string etag, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? DeleteAgentAsync(name, etag, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Agents.");
    Task<ManagementSummary> GetSummaryAsync(CancellationToken cancellationToken);
}

public interface IAgentRunnerManagementClient
{
    Task<ResourceSnapshot<AgentResource>> GetAgentAsync(string name, CancellationToken cancellationToken);
    Task<ResourceSnapshot<AgentResource>> GetAgentAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetAgentAsync(name, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Agents.");
    Task<ResourceSnapshot<AgentResource>> GetAgentAsync(ResourceNamespace @namespace, string name, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetAgentAsync(name, cancellationToken) : throw new NotSupportedException("This client does not support exact scoped Agent lookup.");
}

public interface IRuntimeApiClient
{
    Task<ExecutionSummaryPage> GetExecutionsPageAsync(ResourceScopeRef scope, int skip, int take, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<ExecutionSummary>> GetExecutionsAsync(CancellationToken cancellationToken);
    Task<RuntimeRun> CreateRunAsync(CreateRuntimeRunRequest request, CancellationToken cancellationToken);
    Task<RuntimeRun> GetRunAsync(string runId, CancellationToken cancellationToken);
    Task<RuntimeRun> GetRunAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetRunAsync(runId, cancellationToken);
    Task<IReadOnlyList<RuntimeRun>> GetRunsAsync(string? agentResourceId, CancellationToken cancellationToken);
    Task<IReadOnlyList<RuntimeRun>> GetRunsAsync(string? agentResourceId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetRunsAsync(agentResourceId, cancellationToken);
    Task<IReadOnlyList<RuntimeRunEvent>> GetRunEventsAsync(string runId, long afterSequence, CancellationToken cancellationToken);
    Task<IReadOnlyList<RuntimeRunEvent>> GetRunEventsAsync(string runId, ResourceScopeRef scopeRef, long afterSequence, CancellationToken cancellationToken) => GetRunEventsAsync(runId, afterSequence, cancellationToken);
    IAsyncEnumerable<RuntimeRunEvent> ObserveRunAsync(string runId, long afterSequence, CancellationToken cancellationToken);
    IAsyncEnumerable<RuntimeRunEvent> ObserveRunAsync(string runId, ResourceScopeRef scopeRef, long afterSequence, CancellationToken cancellationToken) => ObserveRunAsync(runId, afterSequence, cancellationToken);
    Task<RuntimeRun> CancelRunAsync(string runId, CancellationToken cancellationToken);
    Task<RuntimeRun> CancelRunAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => CancelRunAsync(runId, cancellationToken);
    Task<RuntimeRun> RetryRunAsync(string runId, CancellationToken cancellationToken);
    Task<RuntimeRun> RetryRunAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => RetryRunAsync(runId, cancellationToken);
    Task<IReadOnlyList<AgentInstanceResponse>> GetAgentInstancesAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Agent instance observability.");
    Task<IReadOnlyList<AgentInstanceResponse>> GetAgentInstancesAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        GetAgentInstancesAsync(cancellationToken);
    Task<IReadOnlyList<RuntimeWorkerSummaryResponse>> GetRuntimeWorkersAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Runtime Worker inventory.");
    Task<RuntimeWorkerSummaryResponse> GetRuntimeWorkerSummaryAsync(Guid workerId, CancellationToken token) =>
        throw new NotSupportedException("This client does not support exact Worker summaries.");
    Task<RuntimeWorkerDetailsResponse> GetRuntimeWorkerAsync(Guid workerId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Runtime Worker details.");
    Task<RuntimeAssignmentPlacementResponse?> GetPlacementAsync(RuntimeAssignmentTargetKind targetKind, string runId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Runtime placement.");
    Task<RuntimeAssignmentPlacementResponse?> GetPlacementAsync(RuntimeAssignmentTargetKind targetKind, string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        GetPlacementAsync(targetKind, runId, cancellationToken);
}

public interface IAgentRunnerRuntimeClient : IRuntimeApiClient
{
    Task<AgentRuntimeReadinessResponse> GetAgentReadinessAsync(string agentName, long generation, CancellationToken cancellationToken);
    Task<AgentRuntimeReadinessResponse> GetAgentReadinessAsync(ResourceNamespace @namespace, string agentName, long generation, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetAgentReadinessAsync(agentName, generation, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Agent runtime readiness.");
    Task<AgentRuntimeReadinessResponse> GetAgentReadinessAsync(ResourceNamespace @namespace, string agentName, ResourceScopeRef scopeRef, long generation, CancellationToken cancellationToken) =>
        GetAgentReadinessAsync(@namespace, agentName, generation, cancellationToken);
    Task<PrepareAgentRuntimeResponse> PrepareAgentAsync(string agentName, long generation, CancellationToken cancellationToken);
    Task<PrepareAgentRuntimeResponse> PrepareAgentAsync(ResourceNamespace @namespace, string agentName, long generation, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? PrepareAgentAsync(agentName, generation, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Agent runtime preparation.");
    Task<PrepareAgentRuntimeResponse> PrepareAgentAsync(ResourceNamespace @namespace, string agentName, ResourceScopeRef scopeRef, long generation, CancellationToken cancellationToken) =>
        PrepareAgentAsync(@namespace, agentName, generation, cancellationToken);
}

public sealed record ToolGovernanceAuditFilters
{
    public string? ToolCallId { get; init; }
    public string? InvocationId { get; init; }
    public string? ToolId { get; init; }
    public string? HookId { get; init; }
    public long? ResourceGeneration { get; init; }
    public ToolExecutionHookEvaluationKind? Decision { get; init; }
}

public interface IToolGovernanceAuditClient
{
    Task<ToolResponseCapture> GetModelInputAsync(ToolExecutionOwnerKind ownerKind, string runId, ResourceScopeRef scopeRef,
        Guid modelCallId, CancellationToken cancellationToken);
    Task<ToolResponseCapture> GetModelPromptAsync(ToolExecutionOwnerKind ownerKind, string runId, ResourceScopeRef scopeRef,
        Guid modelCallId, CancellationToken cancellationToken);
    Task<ToolResponseCapture> GetResponseAsync(ToolExecutionOwnerKind ownerKind, string runId,
        ResourceScopeRef scopeRef, string toolCallId, string invocationId, CancellationToken cancellationToken);

    Task<ToolGovernanceAuditPage> GetAsync(
        ToolExecutionOwnerKind ownerKind,
        string runId,
        ResourceScopeRef? scopeRef,
        long afterSequence,
        int limit,
        ToolGovernanceAuditFilters filters,
        CancellationToken cancellationToken);
}

public interface IWorkApiClient
{
    Task<IReadOnlyList<WorkSummary>> GetWorkItemsAsync(CancellationToken cancellationToken);
    Task<WorkTaskOperationsPageResponse> GetTasksAsync(string? workspaceId, WorkTaskStatus? status, string? search, bool? hasPendingAction, int page, int pageSize, string sort, string direction, CancellationToken cancellationToken);
    Task<WorkTaskOperationsCountersResponse> GetTaskSummaryAsync(string? workspaceId, CancellationToken cancellationToken);
    Task<WorkTaskOperationsDetailResponse> GetTaskAsync(Guid taskId, CancellationToken cancellationToken);
    Task<FlowRun> GetTaskFlowRunAsync(Guid taskId, string runId, CancellationToken cancellationToken);
    Task<PendingActionContract> RespondTaskPendingActionAsync(Guid taskId, Guid actionId, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken);
    Task<IReadOnlyList<WorkplaceWorkspaceResponse>> GetWorkspacesAsync(CancellationToken cancellationToken);
    Task PauseTaskAsync(Guid taskId, CancellationToken cancellationToken);
    Task ResumeTaskAsync(Guid taskId, CancellationToken cancellationToken);
    Task CancelTaskAsync(Guid taskId, CancellationToken cancellationToken);
}

public interface IEntryAdministrationApiClient
{
    Task<IReadOnlyList<EntryDraftResponse>> GetEntriesAsync(CancellationToken cancellationToken);
    Task<EntrySavedSummaryResponse> GetEntrySummaryAsync(ScopedResourceAddress address, CancellationToken token) =>
        throw new NotSupportedException("This client does not support exact Entry summaries.");
    Task<EntryDraftResponse> GetEntryAtAddressAsync(ScopedResourceAddress address, CancellationToken token) =>
        throw new NotSupportedException("This client does not support exact Entry editor reads.");
    Task<EntryDraftResponse> GetEntryAsync(string name, CancellationToken cancellationToken);
    Task<EntryDraftResponse> GetEntryAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetEntryAsync(name, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Entries.");
    Task<EntryDraft> SaveEntryAsync(EntryDraft draft, CancellationToken cancellationToken);
    Task<EntryDraft> SaveEntryAsync(ResourceNamespace @namespace, EntryDraft draft, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? SaveEntryAsync(draft, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Entries.");
    Task<EntryValidationResponse> ValidateEntryAsync(string name, CancellationToken cancellationToken);
    Task<EntryValidationResponse> ValidateEntryAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? ValidateEntryAsync(name, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Entries.");
    Task<EntryResource> PublishEntryAsync(string name, CancellationToken cancellationToken);
    Task<EntryResource> PublishEntryAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? PublishEntryAsync(name, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Entries.");
    Task<IReadOnlyList<EntryDependencyResponse>> GetDependenciesAsync(string name, CancellationToken cancellationToken);
    Task<IReadOnlyList<EntryDependencyResponse>> GetDependenciesAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetDependenciesAsync(name, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Entries.");
    Task<IReadOnlyList<ResourcePickerItem>> GetResourcesAsync(EntryBindingKind kind, CancellationToken cancellationToken);
    Task<IReadOnlyList<EntryResponse>> GetPublishedEntriesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<EntryResponse>> GetExposedEntriesAsync(EntryExposureSurface surface, EntryWorkplacePlacement? placement, CancellationToken cancellationToken);
    Task<IReadOnlyList<EntryResponse>> GetConsoleEntriesAsync(CancellationToken cancellationToken) =>
        GetExposedEntriesAsync(EntryExposureSurface.Console, null, cancellationToken);
    Task<EntrySubmissionResponse> SubmitConsoleEntryAsync(Guid workspaceId, ResourceNamespace @namespace, string name, CreateInteractionRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Console Entry submission.");
    Task<IReadOnlyList<WorkplaceWorkspaceResponse>> GetWorkspacesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<WorkplaceDashboardDraftResponse>> GetDashboardsAsync(string workspaceName, CancellationToken cancellationToken);
    Task<WorkplaceDashboardDraftResponse> GetDashboardAsync(string workspaceName, string dashboardName, CancellationToken cancellationToken);
    Task<WorkplaceDashboardDraft> SaveDashboardAsync(WorkplaceDashboardDraft draft, CancellationToken cancellationToken);
    Task<WorkplaceDashboard> PublishDashboardAsync(string workspaceName, string dashboardName, CancellationToken cancellationToken);
    Task DeleteDashboardAsync(string workspaceName, string dashboardName, CancellationToken cancellationToken);
}

public interface IFlowApiClient
{
    Task<FlowResponse> UpdateFlowMetadataAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef,
        FlowMetadataPatch patch, string metadataETag, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<FlowAgentConstraintTool>> GetAgentConstraintToolsAsync(FlowResourceReference agent, ResourceNamespace ns, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FlowAgentConstraintTool>>([]);

    Task<IReadOnlyList<FlowCollectionSourceChoice>> GetCollectionSourcesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FlowCollectionSourceChoice>>([]);

    Task<FlowContentAnalysis?> AnalyzeContentContractsAsync(FlowContentAnalysisRequest request, CancellationToken ct) => Task.FromResult<FlowContentAnalysis?>(null);

    Task<IReadOnlyList<FlowSummary>> GetFlowsAsync(CancellationToken cancellationToken);
    async Task<FlowSummaryPage> GetFlowsPageAsync(int skip, int take, CancellationToken cancellationToken)
    {
        var items = await GetFlowsAsync(cancellationToken);
        return new(items.Skip(skip).Take(take).ToArray(), items.Count > skip + take);
    }
    Task<IReadOnlyList<FlowSummary>> GetFlowsAsync(ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        GetFlowsAsync(cancellationToken);
    Task<FlowResponse> GetFlowAsync(string flowId, CancellationToken cancellationToken);
    Task<FlowResponse> GetFlowAsync(ResourceNamespace @namespace, string flowId, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetFlowAsync(flowId, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flows.");
    Task<FlowResponse> GetFlowAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef? scopeRef, CancellationToken cancellationToken) =>
        GetFlowAsync(@namespace, flowId, cancellationToken);
    Task<FlowResourceSnapshot> GetFlowSnapshotAsync(string flowId, CancellationToken cancellationToken);
    Task<FlowResourceSnapshot> GetFlowSnapshotAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetFlowSnapshotAsync(flowId, cancellationToken);
    Task<FlowResourceSnapshot> CreateFlowAsync(CreateFlowRequest request, CancellationToken cancellationToken);
    Task<FlowResourceSnapshot> UpdateFlowAsync(string flowId, UpdateFlowRequest request, string etag, CancellationToken cancellationToken);
    Task<FlowResourceSnapshot> UpdateFlowAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, UpdateFlowRequest request, string etag, CancellationToken cancellationToken) => UpdateFlowAsync(flowId, request, etag, cancellationToken);
    Task<FlowVersionResponse> CreateFlowVersionAsync(string flowId, CreateFlowVersionRequest request, CancellationToken cancellationToken);
    Task<FlowVersionResponse> CreateFlowVersionAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, CreateFlowVersionRequest request, CancellationToken cancellationToken) => CreateFlowVersionAsync(flowId, request, cancellationToken);
    Task<IReadOnlyList<FlowVersionResponse>> GetFlowVersionsAsync(string flowId, CancellationToken cancellationToken);
    Task<IReadOnlyList<FlowVersionResponse>> GetFlowVersionsAsync(ResourceNamespace @namespace, string flowId, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetFlowVersionsAsync(flowId, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flows.");
    Task<IReadOnlyList<FlowVersionResponse>> GetFlowVersionsAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef? scopeRef, CancellationToken cancellationToken) =>
        GetFlowVersionsAsync(@namespace, flowId, cancellationToken);
    Task<IReadOnlyList<FlowVersionResponse>> GetFlowVersionsAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef? scopeRef, ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        GetFlowVersionsAsync(@namespace, flowId, scopeRef, cancellationToken);
    Task<IReadOnlyList<FlowVersionResponse>> GetSelectableFlowVersionsAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef? scopeRef,
        CancellationToken cancellationToken, ResourceScopeRef? contextScope = null) =>
        contextScope is { } actor ? GetFlowVersionsAsync(@namespace, flowId, scopeRef, actor, cancellationToken)
            : GetFlowVersionsAsync(@namespace, flowId, scopeRef, cancellationToken);
    Task<IReadOnlyList<FlowVersionResponse>> GetFlowVersionHistoryAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef? scopeRef,
        CancellationToken cancellationToken) => GetFlowVersionsAsync(@namespace, flowId, scopeRef, cancellationToken);
    Task<FlowVersionResponse> GetFlowVersionAsync(ResourceNamespace @namespace, string flowId, string version, ResourceScopeRef? scopeRef, ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        GetFlowVersionAsync(@namespace, flowId, version, scopeRef, cancellationToken);
    async Task<FlowVersionResponse> GetFlowVersionAsync(ResourceNamespace @namespace, string flowId, string version, CancellationToken cancellationToken) =>
        (await GetFlowVersionsAsync(@namespace, flowId, cancellationToken)).Single(value => string.Equals(value.Version, version, StringComparison.Ordinal));
    async Task<FlowVersionResponse> GetFlowVersionAsync(ResourceNamespace @namespace, string flowId, string version, ResourceScopeRef? scopeRef, CancellationToken cancellationToken) =>
        (await GetFlowVersionsAsync(@namespace, flowId, scopeRef, cancellationToken)).Single(value => string.Equals(value.Version, version, StringComparison.Ordinal));
    Task<FlowRunPageResponse> GetFlowRunsPageAsync(ResourceScopeRef scope, int skip, int take, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    Task<IReadOnlyList<FlowRun>> GetFlowRunsAsync(string? flowId, CancellationToken cancellationToken);
    Task<IReadOnlyList<FlowRun>> GetFlowRunsAsync(string? flowId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        GetFlowRunsAsync(flowId, cancellationToken);
    Task<IReadOnlyList<FlowRun>> GetFlowRunsAsync(ResourceNamespace @namespace, string flowId, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetFlowRunsAsync(flowId, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flows.");
    Task<IReadOnlyList<FlowRun>> GetFlowRunsAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef? definitionScopeRef, CancellationToken cancellationToken) =>
        GetFlowRunsAsync(@namespace, flowId, cancellationToken);
    Task<IReadOnlyList<FlowRun>> GetFlowRunsAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef? definitionScopeRef, ResourceScopeRef executionScopeRef, CancellationToken cancellationToken) =>
        GetFlowRunsAsync(@namespace, flowId, definitionScopeRef, cancellationToken);
    Task<FlowRun> GetFlowRunAsync(string runId, CancellationToken cancellationToken);
    Task<FlowRun> GetFlowRunAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetFlowRunAsync(runId, cancellationToken);
    Task<FlowRunCausalityPageResponse> GetFlowRunCausalityAsync(string runId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Flow Run causality diagnostics.");
    Task<FlowRunCausalityPageResponse> GetFlowRunCausalityAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetFlowRunCausalityAsync(runId, cancellationToken);
    Task<IReadOnlyList<FlowRunEvent>> GetFlowRunEventsAsync(string runId, long afterSequence, CancellationToken cancellationToken);
    Task<IReadOnlyList<FlowRunEvent>> GetFlowRunEventsAsync(string runId, ResourceScopeRef scopeRef, long afterSequence, CancellationToken cancellationToken) => GetFlowRunEventsAsync(runId, afterSequence, cancellationToken);
    Task<IReadOnlyList<InputRequest>> GetFlowRunInputsAsync(string runId, CancellationToken cancellationToken);
    Task<IReadOnlyList<InputRequest>> GetFlowRunInputsAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetFlowRunInputsAsync(runId, cancellationToken);
    Task<InputRequest> RespondToFlowRunInputAsync(string runId, string inputId, JsonElement value, CancellationToken cancellationToken);
    Task<InputRequest> RespondToFlowRunInputAsync(string runId, string inputId, ResourceScopeRef scopeRef, JsonElement value, CancellationToken cancellationToken) => RespondToFlowRunInputAsync(runId, inputId, value, cancellationToken);
    Task<FlowRun> CreateFlowRunAsync(string flowId, CreateFlowRunRequest request, CancellationToken cancellationToken);
    Task<FlowRun> CreateFlowRunAsync(ResourceNamespace @namespace, string flowId, CreateFlowRunRequest request, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? CreateFlowRunAsync(flowId, request, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flows.");
    Task<FlowRun> CancelFlowRunAsync(string runId, CancellationToken cancellationToken);
    Task<FlowRun> CancelFlowRunAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => CancelFlowRunAsync(runId, cancellationToken);
    IAsyncEnumerable<FlowRun> ObserveFlowRunAsync(string runId, CancellationToken cancellationToken);
    IAsyncEnumerable<FlowRun> ObserveFlowRunAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => ObserveFlowRunAsync(runId, cancellationToken);
    Task<FlowDraftResponse> CreateDraftAsync(CreateFlowDraftRequest request, CancellationToken cancellationToken);
    Task<FlowDraftResponse> GetDraftAsync(string flowId, CancellationToken cancellationToken);
    Task<FlowDraftResponse> GetDraftAsync(ResourceNamespace @namespace, string flowId, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetDraftAsync(flowId, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flow drafts.");
    Task<FlowDraftResponse> GetDraftAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetDraftAsync(@namespace, flowId, cancellationToken);
    Task<FlowDraftResponse> SaveDraftAsync(string flowId, UpdateFlowDraftRequest request, string etag, CancellationToken cancellationToken);
    Task<FlowDraftResponse> SaveDraftAsync(ResourceNamespace @namespace, string flowId, UpdateFlowDraftRequest request, string etag, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? SaveDraftAsync(flowId, request, etag, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flow drafts.");
    Task<FlowDraftResponse> SaveDraftAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, UpdateFlowDraftRequest request, string etag, CancellationToken cancellationToken) => SaveDraftAsync(@namespace, flowId, request, etag, cancellationToken);
    Task<FlowValidationResponse> ValidateDraftAsync(string flowId, CancellationToken cancellationToken);
    Task<FlowValidationResponse> ValidateDraftAsync(ResourceNamespace @namespace, string flowId, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? ValidateDraftAsync(flowId, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flow drafts.");
    Task<FlowValidationResponse> ValidateDraftAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => ValidateDraftAsync(@namespace, flowId, cancellationToken);
    Task<FlowSourceResponse> GetDraftSourceAsync(string flowId, string format, CancellationToken cancellationToken);
    Task<FlowSourceResponse> GetDraftSourceAsync(ResourceNamespace @namespace, string flowId, string format, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetDraftSourceAsync(flowId, format, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flow drafts.");
    Task<FlowSourceResponse> GetDraftSourceAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, string format, CancellationToken cancellationToken) => GetDraftSourceAsync(@namespace, flowId, format, cancellationToken);
    Task<FlowDraftResponse> ReplaceDraftSourceAsync(string flowId, ReplaceFlowSourceRequest request, string etag, CancellationToken cancellationToken);
    Task<FlowDraftResponse> ReplaceDraftSourceAsync(ResourceNamespace @namespace, string flowId, ReplaceFlowSourceRequest request, string etag, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? ReplaceDraftSourceAsync(flowId, request, etag, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flow drafts.");
    Task<FlowDraftResponse> ReplaceDraftSourceAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, ReplaceFlowSourceRequest request, string etag, CancellationToken cancellationToken) => ReplaceDraftSourceAsync(@namespace, flowId, request, etag, cancellationToken);
    Task<FlowVersionResponse> PublishDraftAsync(string flowId, PublishFlowDraftRequest request, CancellationToken cancellationToken);
    Task<FlowVersionResponse> PublishDraftAsync(ResourceNamespace @namespace, string flowId, PublishFlowDraftRequest request, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? PublishDraftAsync(flowId, request, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flow drafts.");
    Task<FlowVersionResponse> PublishDraftAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, PublishFlowDraftRequest request, CancellationToken cancellationToken) => PublishDraftAsync(@namespace, flowId, request, cancellationToken);
    Task<FlowRun> CreateDraftRunAsync(string flowId, CreateFlowRunRequest request, CancellationToken cancellationToken);
    Task<FlowRun> CreateDraftRunAsync(ResourceNamespace @namespace, string flowId, CreateFlowRunRequest request, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? CreateDraftRunAsync(flowId, request, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flow drafts.");
    Task<FlowRun> CreateDraftRunAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, CreateFlowRunRequest request, CancellationToken cancellationToken) => CreateDraftRunAsync(@namespace, flowId, request, cancellationToken);
    Task<FlowDraftResponse> CreateDraftFromVersionAsync(string flowId, string version, CancellationToken cancellationToken);
    Task<FlowDraftResponse> CreateDraftFromVersionAsync(ResourceNamespace @namespace, string flowId, string version, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? CreateDraftFromVersionAsync(flowId, version, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Flow drafts.");
    Task<FlowDraftResponse> CreateDraftFromVersionAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef scopeRef, string version, CancellationToken cancellationToken) => CreateDraftFromVersionAsync(@namespace, flowId, version, cancellationToken);
}

public sealed record FlowResourceSnapshot(FlowResponse Value, string ETag);

public interface IAgentstrationEventStream
{
    Task<IReadOnlyList<EventListItem>> GetRecentEventsAsync(CancellationToken cancellationToken);
}
