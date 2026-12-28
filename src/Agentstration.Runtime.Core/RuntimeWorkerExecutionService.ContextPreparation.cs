using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed partial class RuntimeWorkerExecutionService
{
    private const string ContextState = "prepared-context";

    private async Task PrepareContextAsync(RuntimeAssignmentOwnershipProof proof, RuntimeWorkerAssignment assignment,
        RuntimeExecutionMaterial material, RuntimeExecutionAgentMaterial agent, Guid? stepId, CancellationToken ct)
    {
        var state = executionStates ?? throw ContextUnavailable();
        var key = ContextKey(assignment, material, agent, stepId);
        if (await state.GetExactAsync(assignment.ExecutionScopeRef, material.RunId, ContextState, key, ct) is not null) return;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        if (assignment.DeferredBatch is { PreparationKey: var preparedKey, Next: null } completed && preparedKey == key)
        {
            if (completed.Calls.Any(call => call.OutcomeCode is not null || call.ProtectedResult is null))
                throw ContextUnavailable();
            var contributions = completed.Calls.Select(call => DeferredPayloads.Unprotect(assignment.ExecutionScopeRef, assignment.Id,
                completed.CheckpointId + "/" + call.Id.ToString("N") + "/result", call.ProtectedResult!).GetString()).ToArray();
            if (contributions.Length != agent.ContextPreparations.Count || contributions.Any(string.IsNullOrWhiteSpace))
                throw ContextUnavailable();
            var protectedContext = DeferredPayloads.Protect(assignment.ExecutionScopeRef, assignment.Id, key, JsonSerializer.SerializeToElement(contributions));
            _ = await state.TryCreateAsync(new(assignment.ExecutionScopeRef, material.RunId, ContextState, key, JsonSerializer.SerializeToElement(protectedContext), now), ct);
            return;
        }

        if (assignment.TransientPayloads || assignment.DeferredBatch?.Next is not null || agent.ContextPreparations.Count > RuntimeDeferredToolProtocol.MaximumCalls)
            throw ContextUnavailable();
        var batchId = new Guid(Convert.FromHexString(key).AsSpan(0, 16));
        var checkpointId = batchId.ToString("N");
        var limit = assignment.GetRunDeadline(now) ?? now.AddMinutes(2);
        if (limit <= now) throw ContextUnavailable();
        var approvalLimit = now + (deferredOptions ?? new()).ApprovalTimeout;
        var deadline = approvalLimit < limit ? approvalLimit : limit;
        var work = agent.ContextPreparations.Select(provider =>
        {
            if (provider.Tool.Uid is not { } uid || provider.Tool.Generation is not { } generation) throw ContextUnavailable();
            var id = Guid.NewGuid();
            var arguments = DeferredPayloads.Protect(assignment.ExecutionScopeRef, assignment.Id,
                checkpointId + "/" + id.ToString("N") + "/arguments", provider.Arguments);
            return new RuntimeDeferredToolWork(id, checkpointId, provider.Tool.Id, uid, generation, provider.Name, Guid.Empty, Guid.Empty,
                arguments, now, AvailableAt: now)
            {
                Approval = provider.Tool.RequiresApproval ? new(deadline) : null,
                DeadlineAt = provider.Tool.RequiresApproval ? null : limit,
                ApprovalRunDeadlineAt = limit,
                ParticipantId = agent.ParticipantId,
                StepExecutionId = stepId,
                PreparationRunId = material.RunId,
                ContextProviderDigest = provider.Digest
            };
        }).ToArray();
        var checkpoint = new RuntimeAssignmentCheckpoint(checkpointId, RuntimeDeferredToolProtocol.ContextCheckpointSchema,
            assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement(DeferredPayloads.Protect(assignment.ExecutionScopeRef,
                assignment.Id, checkpointId, JsonSerializer.SerializeToElement(new { Pending = true }))), now);
        await assignments.SuspendForToolAsync(proof, checkpoint, new(batchId, checkpointId, work) { PreparationKey = key }, ct);
        throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.ExecutionSuspended, "The original invocation is waiting for its required context.");
    }

    private async Task<IReadOnlyList<string>> ReadPreparedContextAsync(RuntimeWorkerAssignment assignment, RuntimeExecutionMaterial material,
        RuntimeExecutionAgentMaterial agent, Guid? stepId, CancellationToken ct)
    {
        if (agent.ContextPreparations.Count == 0) return [];
        var state = executionStates ?? throw ContextUnavailable();
        var key = ContextKey(assignment, material, agent, stepId);
        var receipt = await state.GetExactAsync(assignment.ExecutionScopeRef, material.RunId, ContextState, key, ct)
            ?? throw ContextUnavailable();
        var messages = DeferredPayloads.Unprotect(receipt.ScopeRef, assignment.Id, key, receipt.Payload.GetString()!).Deserialize<string[]>();
        return messages?.Length == agent.ContextPreparations.Count && messages.All(item => !string.IsNullOrWhiteSpace(item))
            ? messages : throw ContextUnavailable();
    }

    private static string ContextKey(RuntimeWorkerAssignment assignment, RuntimeExecutionMaterial material, RuntimeExecutionAgentMaterial agent,
        Guid? stepId) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                assignment.ExecutionMaterialDigest,
                material.RunId,
                agent.ParticipantId,
                agent.RevisionUid,
                Step = stepId is { } id
                    ? assignment.StepExecutions.Single(step => step.Id == id && step.FlowRunId == material.RunId).StepDefinitionId
                    : null,
                Sources = agent.ContextPreparations.Select(item => new { item.Name, item.Digest })
            })));

    private static RuntimeExecutionMaterialException ContextUnavailable() => new("required_context_unavailable", "A required context contribution is unavailable.");
}
