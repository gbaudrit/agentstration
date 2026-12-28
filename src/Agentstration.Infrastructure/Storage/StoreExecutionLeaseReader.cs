using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Storage;

internal sealed class StoreExecutionLeaseReader(IRuntimeWorkerAssignmentStore assignments, IFlowRepository flows) : IStoreExecutionLeaseReader
{
    public async Task<bool> IsActiveAsync(ResourceScopeRef scope, Guid assignmentUid, CancellationToken ct)
    {
        var stored = await assignments.GetExactAsync(scope, new(assignmentUid), ct);
        if (stored is null) return false;
        var assignment = stored.Value;
        if (assignment.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned or RuntimeAssignmentState.WaitingForTool)
            return true;
        if (assignment.TargetKind != RuntimeAssignmentTargetKind.FlowRun) return false;
        var flow = await flows.GetRunExactAsync(scope, assignment.TargetRunId, ct);
        return flow is not null && !flow.Value.Status.IsTerminal();
    }
}
