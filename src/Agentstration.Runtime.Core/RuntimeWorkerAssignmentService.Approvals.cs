using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed partial class RuntimeWorkerAssignmentService
{
    public async Task<IReadOnlyList<RuntimeToolApprovalInput>> ListToolInputsAsync(ResourceScopeRef scopeRef, string runId,
        CancellationToken cancellationToken, RuntimeAssignmentTargetKind target = RuntimeAssignmentTargetKind.RuntimeRun)
    {
        var stored = await assignments.GetByTargetExactAsync(scopeRef, target, runId, cancellationToken);
        if (stored?.Value.DeferredBatch is not { } batch) return [];
        return AvailableApprovals(batch).Select(ToApprovalInput).ToArray();
    }

    public async Task<RuntimeToolApprovalInput> RespondToToolInputAsync(ResourceScopeRef scopeRef, string runId, Guid inputId,
        Guid principalId, bool approved, CancellationToken cancellationToken, RuntimeAssignmentTargetKind target = RuntimeAssignmentTargetKind.RuntimeRun)
    {
        for (var attempt = 0; attempt <= RuntimeDeferredToolProtocol.MaximumCalls; attempt++)
        {
            var stored = await assignments.GetByTargetExactAsync(scopeRef, target, runId, cancellationToken);
            var work = stored?.Value.DeferredBatch is { } batch
                ? AvailableApprovals(batch).SingleOrDefault(candidate => candidate.Id == inputId) : null;
            if (stored is null || work?.Approval is not { } approval)
                throw new RuntimeRunValidationException("tool_approval_not_found", "The Tool approval is unavailable for this Run.");
            if (approval.Decision is { } existing)
            {
                if (existing.Approved == approved && existing.PrincipalId == principalId) return ToApprovalInput(work);
                throw new InvalidOperationException("The Tool approval already has a decision.");
            }
            var now = timeProvider.GetUtcNow();
            if (!approval.CanAnswer(now) || stored.Value.State != RuntimeAssignmentState.WaitingForTool
                || stored.Value.GetRunDeadline(now) <= now || stored.Value.CancellationRequestedAt is not null || work.ProtectedResult is not null)
                throw new InvalidOperationException("The Tool approval can no longer be answered.");
            var decision = new RuntimeDeferredToolDecision(approved, principalId, now);
            if (await assignments.TryResolveDeferredApprovalAsync(stored, inputId, decision, cancellationToken))
            {
                availability.Pulse();
                return ToApprovalInput(work with { Approval = approval with { Decision = decision } });
            }
        }
        throw new RuntimeRunConcurrencyException(runId);
    }

    private static IEnumerable<RuntimeDeferredToolWork> AvailableApprovals(RuntimeDeferredToolBatch batch)
    {
        // Every context contribution is required. Ask for the next one only after its predecessors succeed.
        var current = batch.Next;
        return batch.Calls.Where(work => work.Approval is not null
            && (batch.PreparationKey is null || work.Approval.Decision is not null || work.Id == current?.Id));
    }

    private static RuntimeToolApprovalInput ToApprovalInput(RuntimeDeferredToolWork work) =>
        new(work.Id, work.ToolId, work.Approval!.ExpiresAt, work.Approval.Decision);
}
