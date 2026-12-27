using Agentstration.Reconciliation.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Reconciliation;

public sealed record ReconciliationFirstCohort(SystemGraphNode PreviousProfile, SystemGraphNode CurrentProfile,
    SystemGraphNode Agent, SystemGraphNode AgentRevision, SystemGraphNode Flow, SystemGraphNode FlowVersion, string TargetFlowVersion);

public sealed record ReviewedReconciliationCohort(ResourceScopeRef Owner, ReconciliationFirstCohort Selection,
    string AgentEvidence, string FlowEvidence);

public sealed record ReconciliationToolSetSelection(SystemGraphNode FromRelay, SystemGraphNode ToRelay,
    SystemGraphNode ToolSet, SystemGraphNode ToolSetVersion, string TargetVersion, string SourceField);

public sealed record ReviewedToolSetReconciliation(ResourceScopeRef Owner, ReconciliationToolSetSelection Selection, string Evidence);

public sealed record ReconciliationToolRelaySelection(SystemGraphNode PreviousUpstream, SystemGraphNode CurrentUpstream,
    SystemGraphNode RelayDraft, SystemGraphNode PreviousPublication, string TargetVersion);

public sealed record ReviewedToolRelayPublication(ResourceScopeRef Owner, ReconciliationToolRelaySelection Selection, string Evidence);

public sealed record ReconciliationDownstreamFlow(SystemGraphNode Definition, SystemGraphNode Publication, string TargetVersion);

public sealed record ReconciliationAgentToolSetSelection(SystemGraphNode PreviousToolSet, SystemGraphNode TargetToolSet,
    SystemGraphNode PreparedAgent, SystemGraphNode SourceRevision, ReconciliationDownstreamFlow? Flow = null);

public sealed record ReviewedAgentToolSetAdoption(ResourceScopeRef Owner, ReconciliationAgentToolSetSelection Selection,
    string Evidence, string? FlowEvidence = null);

public sealed record ReconciliationFamilyOutcome(string Status, string? Reason = null, string? Publication = null,
    string? ContinuationEvidence = null);

public interface IReconciliationExecutionFamilies
{
    Task<ReconciliationExecutionKey> GetOperationKeyAsync(Guid operationId, CancellationToken cancellationToken);
    Task<bool> HasCurrentWritePermissionAsync(ReconciliationExecutionKey key, CancellationToken cancellationToken);
    Task<ReviewedReconciliationCohort?> ReviewAsync(ReconciliationFirstCohort selection, CancellationToken cancellationToken);
    Task<bool> IsVisibleAsync(ReviewedReconciliationCohort cohort, CancellationToken cancellationToken);
    Task<ReconciliationFamilyOutcome> AdoptAsync(ReviewedReconciliationCohort cohort, Guid actionId, CancellationToken cancellationToken);
    Task<ReconciliationFamilyOutcome> PublishAsync(ReviewedReconciliationCohort cohort, Guid actionId, string adoptionReceipt,
        CancellationToken cancellationToken);

    Task<ReviewedToolSetReconciliation?> ReviewToolSetAsync(ReconciliationToolSetSelection selection, CancellationToken cancellationToken);
    Task<bool> IsToolSetVisibleAsync(ReviewedToolSetReconciliation review, CancellationToken cancellationToken);
    Task<ReconciliationFamilyOutcome> PublishToolSetAsync(ReviewedToolSetReconciliation review, Guid actionId, CancellationToken cancellationToken);

    Task<ReviewedToolRelayPublication?> ReviewToolRelayAsync(ReconciliationToolRelaySelection selection, CancellationToken cancellationToken);
    Task<bool> IsToolRelayVisibleAsync(ReviewedToolRelayPublication review, CancellationToken cancellationToken);
    Task<ReconciliationFamilyOutcome> PublishToolRelayAsync(ReviewedToolRelayPublication review, Guid actionId, CancellationToken cancellationToken);

    Task<ReviewedAgentToolSetAdoption?> ReviewAgentToolSetAsync(ReconciliationAgentToolSetSelection selection, CancellationToken cancellationToken);
    Task<bool> IsAgentToolSetVisibleAsync(ReviewedAgentToolSetAdoption review, CancellationToken cancellationToken);
    Task<ReconciliationFamilyOutcome> AdoptAgentToolSetAsync(ReviewedAgentToolSetAdoption review, Guid actionId, CancellationToken cancellationToken);
    Task<ReconciliationFamilyOutcome> PublishAgentToolSetFlowAsync(ReviewedAgentToolSetAdoption review, Guid agentActionId,
        Guid flowActionId, string adoptionReceipt, CancellationToken cancellationToken);
}
