using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed partial class RuntimeWorkerExecutionService
{
    private IRuntimeDeferredPayloadProtector DeferredPayloads => deferredPayloads
        ?? throw new RuntimeExecutionMaterialException("deferred_tool_unavailable", "Deferred Tool execution is unavailable.");

    public async Task<RuntimeAssignmentCheckpoint> SuspendForToolAsync(RuntimeAssignmentOwnershipProof proof,
        string checkpointId, string schemaVersion, string compatibilityKey, JsonElement payload,
        RuntimeDeferredToolCall call, CancellationToken cancellationToken)
    {
        if (call.Arguments.ValueKind != JsonValueKind.Object || call.Arguments.GetRawText().Length > 65_536
            || payload.ValueKind != JsonValueKind.Object || payload.GetRawText().Length > 1_048_576)
            throw new RuntimeExecutionMaterialException("deferred_tool_payload_invalid",
                "Deferred Tool execution requires bounded checkpoint and argument payloads.");
        var receipt = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { proof, checkpointId, schemaVersion, compatibilityKey, payload, call }));
        var acknowledged = new RuntimeAssignmentCheckpoint(checkpointId, schemaVersion, compatibilityKey,
            JsonSerializer.SerializeToElement<object?>(null), (clock ?? TimeProvider.System).GetUtcNow());
        if (await assignments.IsToolSuspensionReplayAsync(proof, checkpointId, receipt, cancellationToken))
            return acknowledged;

        try
        {
            return await SuspendNewToolAsync(proof, checkpointId, schemaVersion, compatibilityKey, payload, call,
                receipt, cancellationToken);
        }
        catch (RuntimeAssignmentException)
        {
            if (await assignments.IsToolSuspensionReplayAsync(proof, checkpointId, receipt, cancellationToken))
                return acknowledged;
            throw;
        }
    }

    private async Task<RuntimeAssignmentCheckpoint> SuspendNewToolAsync(RuntimeAssignmentOwnershipProof proof,
        string checkpointId, string schemaVersion, string compatibilityKey, JsonElement payload,
        RuntimeDeferredToolCall call, byte[] receipt, CancellationToken cancellationToken)
    {
        var ownership = await assignments.AuthorizeAsync(proof, cancellationToken);
        var assigned = ownership.Assignment;
        if (assigned.TargetKind != RuntimeAssignmentTargetKind.RuntimeRun || assigned.TransientPayloads
            || assigned.ExecutionMaterialVersion != RuntimeDeferredToolProtocol.MaterialVersion
            || assigned.DeferredTool is not null || ownership.CancellationRequested
            || schemaVersion != RuntimeDeferredToolProtocol.CheckpointSchema
            || compatibilityKey != assigned.ExecutionMaterialDigest || !Guid.TryParseExact(checkpointId, "N", out var requestId))
            throw new RuntimeExecutionMaterialException("deferred_tool_suspension_invalid", "The assignment cannot suspend for this Tool.");
        var material = (RuntimeDirectAgentExecutionMaterial)await GetMaterialAsync(proof, cancellationToken);
        var tool = material.Agent.Tools.SingleOrDefault(value => value.Id == material.DeferredToolId && value.Id == call.ToolId);
        var turn = assigned.Turns.LastOrDefault();
        if (tool is not { Uid: { } uid, Generation: { } generation, RequiresApproval: false, Execution: { } policy }
            || turn is null || turn.Id != call.TurnId || turn.AttemptId != call.TurnAttemptId
            || turn.ParticipantId != material.Agent.ParticipantId || turn.RunId != material.RunId
            || string.IsNullOrWhiteSpace(call.CallId) || call.CallId.Length > 256)
            throw new RuntimeExecutionMaterialException("deferred_tool_not_authorized", "The Tool or Turn is not authorized for this suspension.");
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var checkpoint = new RuntimeAssignmentCheckpoint(checkpointId, schemaVersion, compatibilityKey,
            JsonSerializer.SerializeToElement(DeferredPayloads.Protect(proof.ExecutionScopeRef, proof.AssignmentId, checkpointId, payload)), now);
        var work = new RuntimeDeferredToolWork(requestId, checkpointId, tool.Id, uid, generation, call.CallId, call.TurnId,
            call.TurnAttemptId, DeferredPayloads.Protect(proof.ExecutionScopeRef, proof.AssignmentId, checkpointId + "/arguments", call.Arguments),
            now, AvailableAt: now + (deferredOptions?.InitialDispatchDelay ?? TimeSpan.Zero))
        {
            AttemptTimeout = policy.AttemptTimeout,
            DeadlineAt = now + policy.TotalTimeout,
            SuspensionProof = Convert.ToHexString(receipt)
        };
        await assignments.SuspendForToolAsync(proof, checkpoint, work, cancellationToken);
        // The worker already has the session and only needs the durable acknowledgement.
        return checkpoint with { Payload = JsonSerializer.SerializeToElement<object?>(null) };
    }
}
