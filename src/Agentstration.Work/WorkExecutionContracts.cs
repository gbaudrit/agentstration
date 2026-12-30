using Agentstration.Flows;
using Agentstration.Resources;

namespace Agentstration.Work;

public sealed record WorkExecutionRequest(
    WorkItemId WorkItemId,
    WorkspaceId WorkspaceId,
    WorkCorrelationId CorrelationId,
    string Type,
    string Instruction,
    string? RequestedAgentId,
    IReadOnlyList<WorkInput> Inputs,
    IReadOnlyList<WorkAttachment> Attachments,
    IReadOnlyDictionary<string, string> Metadata,
    FlowReference? Flow = null,
    FlowRunScope? ExecutionScope = null)
{
    public ToolInvocationOwner? RootToolInvocationOwner { get; init; }
    public DateTimeOffset? RootToolExecutionDeadline { get; init; }
    public ModelInputOverrides? ModelInputOverrides { get; init; }
    public string? AdmittedRootFlowRunId { get; init; }
    public bool PersistModelInputBeforeReplacement { get; init; }
    public ExecutionOriginEvidence? VerifiedOrigin { get; init; }
}

public interface IWorkExecutionScopeAccessor
{
    FlowRunScope? Current { get; }
}

public sealed record WorkExecutionAccepted(WorkExecutionId ExecutionId, string? SelectedAgentId, DateTimeOffset AcceptedAt, Guid EventId);

public abstract record WorkExecutionEvent(Guid EventId, WorkspaceId WorkspaceId, WorkItemId WorkItemId, WorkExecutionId ExecutionId, DateTimeOffset OccurredAt)
{
    public ResourceScopeRef ExecutionScopeRef { get; init; } = WorkspaceId.Value == Guid.Empty
        ? ResourceScopeRef.Instance
        : ResourceScopeRef.Workspace(WorkspaceId.Value);
}
public sealed record WorkExecutionStarted(Guid EventId, WorkspaceId WorkspaceId, WorkItemId WorkItemId, WorkExecutionId ExecutionId, DateTimeOffset OccurredAt, string SelectedAgentId) : WorkExecutionEvent(EventId, WorkspaceId, WorkItemId, ExecutionId, OccurredAt);
public sealed record WorkExecutionProgressed(Guid EventId, WorkspaceId WorkspaceId, WorkItemId WorkItemId, WorkExecutionId ExecutionId, DateTimeOffset OccurredAt, double Progress, string? Message) : WorkExecutionEvent(EventId, WorkspaceId, WorkItemId, ExecutionId, OccurredAt);
public sealed record WorkExecutionInputRequested(Guid EventId, WorkspaceId WorkspaceId, WorkItemId WorkItemId, WorkExecutionId ExecutionId, DateTimeOffset OccurredAt, string Message) : WorkExecutionEvent(EventId, WorkspaceId, WorkItemId, ExecutionId, OccurredAt);
public sealed record WorkExecutionApprovalRequested(Guid EventId, WorkspaceId WorkspaceId, WorkItemId WorkItemId, WorkExecutionId ExecutionId, DateTimeOffset OccurredAt, string Message) : WorkExecutionEvent(EventId, WorkspaceId, WorkItemId, ExecutionId, OccurredAt);
public sealed record WorkExecutionCompleted(Guid EventId, WorkspaceId WorkspaceId, WorkItemId WorkItemId, WorkExecutionId ExecutionId, DateTimeOffset OccurredAt, WorkResult Result) : WorkExecutionEvent(EventId, WorkspaceId, WorkItemId, ExecutionId, OccurredAt);
public sealed record WorkExecutionFailed(Guid EventId, WorkspaceId WorkspaceId, WorkItemId WorkItemId, WorkExecutionId ExecutionId, DateTimeOffset OccurredAt, WorkError Error) : WorkExecutionEvent(EventId, WorkspaceId, WorkItemId, ExecutionId, OccurredAt);

public interface IWorkExecutionGateway
{
    Task<WorkExecutionAccepted> RequestExecutionAsync(WorkExecutionRequest request, CancellationToken cancellationToken);
    Task ConfirmQueuedAsync(WorkExecutionAccepted accepted, CancellationToken cancellationToken);
}

public interface IWorkTaskEventSink
{
    Task PublishAsync(WorkItemSnapshot snapshot, CancellationToken cancellationToken);
}
