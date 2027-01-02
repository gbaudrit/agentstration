using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed partial class RuntimeWorkerExecutionService
{
    private async Task RecordSettledGraphToolOperationAsync(RuntimeAssignmentOwnershipProof proof, RuntimeAssignmentAuthorization authorization,
        RuntimeAssignmentExecutionEvent completion, CancellationToken token)
    {
        if (authorization.Assignment.DeferredBatch?.Calls is not [var work] || work.GraphToolStep is null
            || work.ProtectedArguments is not { } arguments || work.ProtectedResult is not { } result
            || completion.StepExecutionId is not { } id || work.StepExecutionId != id)
            return;

        var step = AuthorizedFlowStep(authorization, id, "Graph Tool completion");
        if (step.FlowRunId != completion.RunId)
            throw new RuntimeExecutionMaterialException("execution_coordinate_invalid",
                "The Graph Tool completion does not reference its assigned Flow Run.");
        var purpose = work.CheckpointId + "/" + work.Id.ToString("N");
        var input = DeferredPayloads.Unprotect(proof.ExecutionScopeRef, proof.AssignmentId, purpose + "/arguments", arguments);
        var settled = DeferredPayloads.Unprotect(proof.ExecutionScopeRef, proof.AssignmentId, purpose + "/result", result);
        var output = work.OutcomeCode is null ? settled.GetProperty("result") : settled;
        // The batch can be replaced at the next suspension. Retain the receipt derived from the settled outcome.
        await RecordOperationAsync(proof, step, "tool", null, input, output, work.OutcomeCode, token);
    }

    private static bool MatchesGraphCheckpoint(JsonElement payload, RuntimeRootFlowExecutionMaterial flow, string step, string? revisionId)
    {
        return payload.ValueKind == JsonValueKind.Object
            && Matches("runId", flow.RunId) && Matches("definitionHash", flow.FlowDefinitionHash)
            && Matches("step", step) && Matches("revisionId", revisionId)
            && payload.TryGetProperty("agentSession", out var session)
            && session.ValueKind == (revisionId is null ? JsonValueKind.Null : JsonValueKind.Object)
            && payload.TryGetProperty("arguments", out var arguments)
            && arguments.ValueKind == (revisionId is null ? JsonValueKind.Object : JsonValueKind.Null);

        bool Matches(string property, string? expected) => payload.TryGetProperty(property, out var value)
            && value.ValueKind is JsonValueKind.String or JsonValueKind.Null && value.GetString() == expected;
    }

    // An explicit step has no Agent turn. Its coordinates and policy come from the authority.
    public async Task<RuntimeAssignmentCheckpoint> SuspendGraphToolAsync(RuntimeAssignmentOwnershipProof proof,
        Guid stepId, string checkpointId, string schemaVersion, string compatibilityKey, JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (schemaVersion != RuntimeDeferredToolProtocol.GraphCheckpointSchema
            || !Guid.TryParseExact(checkpointId, "N", out var batchId)
            || payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("arguments", out var arguments)
            || arguments.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(payload.GetRawText()) > 1_048_576)
            throw InvalidGraphTool();
        var receipt = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { proof, stepId, checkpointId, schemaVersion, compatibilityKey, payload }));
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var ack = new RuntimeAssignmentCheckpoint(checkpointId, schemaVersion, compatibilityKey,
            JsonSerializer.SerializeToElement<object?>(null), now);
        if (await assignments.IsToolSuspensionReplayAsync(proof, checkpointId, receipt, cancellationToken)) return ack;

        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        var assigned = authorization.Assignment;
        if (assigned.GraphAdmission is not { UnsupportedStep: null } graph || assigned.TransientPayloads
            || assigned.DeferredBatch?.Next is not null || assigned.ExecutionMaterialDigest != compatibilityKey
            || !RuntimeExecutionMaterialVersions.IsDeferredGraph(assigned.ExecutionMaterialVersion)
            || assigned.StepExecutions.LastOrDefault() is not { } step || step.Id != stepId
            || step.FlowRunId != assigned.TargetRunId || step.StepType != "tool"
            || assigned.DeferredBatch?.Calls.Any(work => work.GraphToolStep == step.StepDefinitionId) == true
            || graph.Tools.SingleOrDefault(tool => tool.StepName == step.StepDefinitionId) is not { } pin
            || await GetMaterialAsync(proof, cancellationToken) is not RuntimeRootFlowExecutionMaterial flow
            || flow.ActiveGraphStep != step.StepDefinitionId || step.FlowVersion != flow.FlowVersion
            || step.FlowDefinitionHash != flow.FlowDefinitionHash
            || !MatchesGraphCheckpoint(payload, flow, step.StepDefinitionId, null))
            throw InvalidGraphTool();

        if (assigned.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection)
            await operations.ValidateGraphToolInputAsync(assigned, flow, step.StepDefinitionId, arguments, cancellationToken);

        var id = Guid.NewGuid();
        var work = new RuntimeDeferredToolWork(id, checkpointId, pin.ToolName, pin.ToolUid, pin.ToolGeneration,
            step.StepDefinitionId, Guid.Empty, Guid.Empty, DeferredPayloads.Protect(proof.ExecutionScopeRef, proof.AssignmentId,
                checkpointId + "/" + id.ToString("N") + "/arguments", arguments), now)
        {
            GraphToolStep = step.StepDefinitionId,
            StepExecutionId = step.Id,
            Deferred = pin.Policy.Deferred,
            AttemptTimeout = pin.Policy.AttemptTimeout,
            TotalTimeout = pin.Policy.TotalTimeout,
            Approval = pin.RequiresApproval ? new(now + (deferredOptions ?? new RuntimeDeferredToolOptions()).ApprovalTimeout) : null,
            AvailableAt = now + (deferredOptions?.InitialDispatchDelay ?? TimeSpan.Zero)
        };
        var checkpoint = ack with
        {
            Payload = JsonSerializer.SerializeToElement(
            DeferredPayloads.Protect(proof.ExecutionScopeRef, proof.AssignmentId, checkpointId, payload))
        };
        var batch = new RuntimeDeferredToolBatch(batchId, checkpointId, [work]) { SuspensionProof = Convert.ToHexString(receipt) };
        try { await assignments.SuspendForToolAsync(proof, checkpoint, batch, cancellationToken); }
        catch (RuntimeAssignmentException)
        {
            if (!await assignments.IsToolSuspensionReplayAsync(proof, checkpointId, receipt, cancellationToken)) throw;
        }
        return ack;

        static RuntimeExecutionMaterialException InvalidGraphTool() =>
            new("deferred_tool_suspension_invalid", "The graph cannot suspend for this Tool step.");
    }
}
