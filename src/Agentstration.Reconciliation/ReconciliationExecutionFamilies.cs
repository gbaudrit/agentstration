using Agentstration.Reconciliation.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Reconciliation;

public sealed record ReconciliationFirstCohort(SystemGraphNode PreviousProfile, SystemGraphNode CurrentProfile,
    SystemGraphNode Agent, SystemGraphNode AgentRevision, SystemGraphNode Flow, SystemGraphNode FlowVersion, string TargetFlowVersion);

public sealed record ReviewedReconciliationCohort(ResourceScopeRef Owner, ReconciliationFirstCohort Selection,
    string AgentEvidence, string FlowEvidence);

public sealed record ReconciliationFamilyOutcome(string Status, string? Reason = null, string? Publication = null,
    string? ContinuationEvidence = null);

public interface IReconciliationExecutionFamilies
{
    Task<ReconciliationExecutionKey> GetOperationKeyAsync(Guid operationId, CancellationToken cancellationToken);
    Task<ReviewedReconciliationCohort?> ReviewAsync(ReconciliationFirstCohort selection, CancellationToken cancellationToken);
    Task<bool> IsVisibleAsync(ReviewedReconciliationCohort cohort, CancellationToken cancellationToken);
    Task<ReconciliationFamilyOutcome> AdoptAsync(ReviewedReconciliationCohort cohort, Guid actionId, CancellationToken cancellationToken);
    Task<ReconciliationFamilyOutcome> PublishAsync(ReviewedReconciliationCohort cohort, Guid actionId, string adoptionReceipt,
        CancellationToken cancellationToken);
}
