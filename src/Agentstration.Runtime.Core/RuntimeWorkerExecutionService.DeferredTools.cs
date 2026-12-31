using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed partial class RuntimeWorkerExecutionService
{
    private static Guid? ResolveDeferredQueryStep(RuntimeWorkerAssignment assignment, RuntimeAssignmentTurn turn,
        RuntimeExecutionToolMaterial tool, string callId)
    {
        if (assignment.ExecutionMaterialVersion != RuntimeExecutionMaterialVersions.DeferredSequentialFlow ||
            turn.StepExecutionId is not { } currentId || assignment.DeferredBatch is not { PreparationKey: null, Next: null } batch)
            return null;

        var call = batch.Calls.SingleOrDefault(item => item.CallId == callId && item.ToolId == tool.Id &&
            item.ToolUid == tool.Uid && item.ToolGeneration == tool.Generation && item.ParticipantId == turn.ParticipantId &&
            item.ProtectedResult is not null && item.OutcomeCode is null);
        if (call?.StepExecutionId is not { } originalId || originalId == currentId) return null;

        var original = assignment.StepExecutions.SingleOrDefault(step => step.Id == originalId);
        var current = assignment.StepExecutions.SingleOrDefault(step => step.Id == currentId);
        return original is not null && current is not null && original.FlowRunId == turn.RunId &&
            original.FlowRunId == current.FlowRunId && original.FlowVersion == current.FlowVersion &&
            original.FlowDefinitionHash == current.FlowDefinitionHash && original.StepDefinitionId == current.StepDefinitionId
            ? originalId : null;
    }

    private IRuntimeDeferredPayloadProtector DeferredPayloads => deferredPayloads
        ?? throw new RuntimeExecutionMaterialException("deferred_tool_unavailable", "Deferred Tool execution is unavailable.");

    public async Task<RuntimeAssignmentCheckpoint> SuspendForToolAsync(RuntimeAssignmentOwnershipProof proof,
        string checkpointId, string schemaVersion, string compatibilityKey, JsonElement payload,
        IReadOnlyList<RuntimeDeferredToolCall> calls, CancellationToken cancellationToken)
    {
        if (calls.Count is 0 or > RuntimeDeferredToolProtocol.MaximumCalls
            || calls.Any(call => call.Arguments.ValueKind != JsonValueKind.Object
                || Encoding.UTF8.GetByteCount(call.Arguments.GetRawText()) > 65_536)
            || calls.Sum(call => Encoding.UTF8.GetByteCount(call.Arguments.GetRawText())) > 262_144
            || payload.ValueKind != JsonValueKind.Object
            || Encoding.UTF8.GetByteCount(payload.GetRawText()) > 1_048_576)
            throw new RuntimeExecutionMaterialException("deferred_tool_payload_invalid",
                "Deferred Tool execution requires a bounded checkpoint and batch payload.");

        var receipt = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { proof, checkpointId, schemaVersion, compatibilityKey, payload, calls }));
        var acknowledged = new RuntimeAssignmentCheckpoint(checkpointId, schemaVersion, compatibilityKey,
            JsonSerializer.SerializeToElement<object?>(null), (clock ?? TimeProvider.System).GetUtcNow());
        if (await assignments.IsToolSuspensionReplayAsync(proof, checkpointId, receipt, cancellationToken))
            return acknowledged;

        try
        {
            return await SuspendNewBatchAsync(proof, checkpointId, schemaVersion, compatibilityKey, payload, calls,
                receipt, cancellationToken);
        }
        catch (RuntimeAssignmentException)
        {
            if (await assignments.IsToolSuspensionReplayAsync(proof, checkpointId, receipt, cancellationToken))
                return acknowledged;
            throw;
        }
    }

    private async Task<RuntimeAssignmentCheckpoint> SuspendNewBatchAsync(RuntimeAssignmentOwnershipProof proof,
        string checkpointId, string schemaVersion, string compatibilityKey, JsonElement payload,
        IReadOnlyList<RuntimeDeferredToolCall> calls, byte[] receipt, CancellationToken cancellationToken)
    {
        var ownership = await assignments.AuthorizeAsync(proof, cancellationToken);
        var assigned = ownership.Assignment;
        var workflow = assigned.TargetKind == RuntimeAssignmentTargetKind.FlowRun
            && assigned.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DeferredSequentialFlow;
        var direct = assigned.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun
            && assigned.ExecutionMaterialVersion == RuntimeDeferredToolProtocol.MaterialVersion;
        var expectedSchema = workflow ? RuntimeDeferredToolProtocol.WorkflowCheckpointSchema : RuntimeDeferredToolProtocol.CheckpointSchema;
        if ((!direct && !workflow) || assigned.TransientPayloads || assigned.DeferredBatch?.Next is not null || ownership.CancellationRequested
            || schemaVersion != expectedSchema || compatibilityKey != assigned.ExecutionMaterialDigest
            || !Guid.TryParseExact(checkpointId, "N", out var batchId))
            throw new RuntimeExecutionMaterialException("deferred_tool_suspension_invalid", "The assignment cannot suspend for this Tool batch.");

        var material = await GetMaterialAsync(proof, cancellationToken);
        var turn = assigned.Turns.LastOrDefault();
        var agent = material switch
        {
            RuntimeDirectAgentExecutionMaterial materialRun => materialRun.Agent,
            RuntimeRootFlowExecutionMaterial flow when workflow => RequireFlowParticipant(flow, assigned, turn?.StepExecutionId, turn?.ParticipantId),
            _ => null
        };
        if (turn is null || agent is null || turn.ParticipantId != agent.ParticipantId || turn.RunId != material.RunId
            || (workflow && turn.StepExecutionId is null)
            || !calls.Any(call => agent.Tools.Any(tool => tool.Id == call.ToolId && (tool.RequiresApproval
                || (material is RuntimeDirectAgentExecutionMaterial materialRun ? materialRun.DeferredToolIds.Contains(tool.Id, StringComparer.Ordinal)
                    : tool.Execution?.Deferred == true))))
            || calls.Select(call => call.CallId).Distinct(StringComparer.Ordinal).Count() != calls.Count)
            throw new RuntimeExecutionMaterialException("deferred_tool_not_authorized", "The Tool batch or Turn is not authorized for this suspension.");

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var work = new List<RuntimeDeferredToolWork>(calls.Count);
        var runDeadline = assigned.GetRunDeadline(now)
            ?? throw new RuntimeExecutionMaterialException("deferred_tool_deadline_missing", "The Run has no absolute deadline.");
        if (runDeadline <= now)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.RunDeadlineExpired, "The Run deadline has expired.");
        var approvalDeadline = now + (deferredOptions ?? new RuntimeDeferredToolOptions()).ApprovalTimeout;
        foreach (var call in calls)
        {
            var tool = agent.Tools.SingleOrDefault(value => value.Id == call.ToolId);
            if (tool is not { Uid: { } uid, Generation: { } generation, Execution: { } policy }
                || (policy.Deferred || tool.RequiresBoundApproval) && material is RuntimeDirectAgentExecutionMaterial directAgent
                    && !directAgent.DeferredToolIds.Contains(call.ToolId, StringComparer.Ordinal)
                || turn.Id != call.TurnId || turn.AttemptId != call.TurnAttemptId
                || string.IsNullOrWhiteSpace(call.CallId) || call.CallId.Length > 256)
                throw new RuntimeExecutionMaterialException("deferred_tool_not_authorized", "A Tool or Turn is not authorized for this suspension.");

            operations.ValidateDeferredToolArguments(tool, call.Arguments,
                redactPath: material is RuntimeRootFlowExecutionMaterial { HasSecretInputs: true });
            var id = Guid.NewGuid();
            work.Add(new(id, checkpointId, tool.Id, uid, generation, call.CallId, call.TurnId, call.TurnAttemptId,
                DeferredPayloads.Protect(proof.ExecutionScopeRef, proof.AssignmentId,
                    checkpointId + "/" + id.ToString("N") + "/arguments", call.Arguments),
                now, AvailableAt: now + (deferredOptions?.InitialDispatchDelay ?? TimeSpan.Zero))
            {
                Deferred = policy.Deferred,
                AttemptTimeout = policy.AttemptTimeout,
                ParticipantId = workflow ? agent.ParticipantId : null,
                StepExecutionId = turn.StepExecutionId,
                TotalTimeout = policy.TotalTimeout,
                Approval = tool.RequiresApproval ? new(approvalDeadline) : null,
                TechnicalRetry = policy.TechnicalRetry ?? toolRetries?.TechnicalRetry,
                ReplaySafe = await operations.CanReplayDeferredToolAsync(material, tool, call.Arguments, cancellationToken)
            });
        }

        var checkpoint = new RuntimeAssignmentCheckpoint(checkpointId, schemaVersion, compatibilityKey,
            JsonSerializer.SerializeToElement(DeferredPayloads.Protect(proof.ExecutionScopeRef, proof.AssignmentId, checkpointId, payload)), now);
        var batch = new RuntimeDeferredToolBatch(batchId, checkpointId, work) { SuspensionProof = Convert.ToHexString(receipt) };
        await assignments.SuspendForToolAsync(proof, checkpoint, batch, cancellationToken);
        return checkpoint with { Payload = JsonSerializer.SerializeToElement<object?>(null) };
    }
}
