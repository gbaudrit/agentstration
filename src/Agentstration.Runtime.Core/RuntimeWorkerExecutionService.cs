using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Core;

public sealed partial class RuntimeWorkerExecutionService(
    RuntimeWorkerAssignmentService assignments,
    IRuntimeExecutionMaterialResolver materials,
    IRuntimeWorkerOperationGateway operations,
    RuntimeWorkerLeaseOptions leaseOptions,
    RuntimeAssignmentLeaseGuardRegistry leaseGuards,
    IRuntimeDeferredPayloadProtector? deferredPayloads = null,
    TimeProvider? clock = null,
    RuntimeDeferredToolOptions? deferredOptions = null,
    IRuntimeExecutionStateStore? executionStates = null,
    ToolRetryDefaults? toolRetries = null)
{
    private const int MaximumToolArgumentsLength = 2 * 1024 * 1024;

    public async Task<RuntimeExecutionMaterial> GetMaterialAsync(
        RuntimeAssignmentOwnershipProof proof,
        CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        return await WithMaterialLeaseAsync(proof, authorization,
            token => ResolveAssignedMaterialAsync(proof, authorization.Assignment, token), cancellationToken);
    }

    private async Task<RuntimeExecutionMaterial> ResolveAssignedMaterialAsync(RuntimeAssignmentOwnershipProof proof,
        RuntimeWorkerAssignment assignment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var material = await materials.ResolveAsync(assignment, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (material.WorkspaceId != proof.WorkspaceId
            || assignment.TenantId != Guid.Empty && material.TenantId != assignment.TenantId
            || material.TargetKind != assignment.TargetKind
            || !string.Equals(material.RunId, assignment.TargetRunId, StringComparison.Ordinal)
            || !string.Equals(material.MaterialId, assignment.ExecutionMaterialId, StringComparison.Ordinal)
            || !string.Equals(material.SchemaVersion, assignment.ExecutionMaterialVersion, StringComparison.Ordinal)
            || !string.Equals(material.Digest, assignment.ExecutionMaterialDigest, StringComparison.Ordinal))
            throw new RuntimeExecutionMaterialException("execution_material_drift", "Resolved execution material does not match the assigned immutable reference.");
        return material;
    }

    public async Task<RuntimeAssignmentStepExecution> OpenStepExecutionAsync(
        RuntimeAssignmentOwnershipProof proof,
        Guid commandId,
        string flowRunId,
        string flowVersion,
        string flowDefinitionHash,
        string stepDefinitionId,
        CancellationToken cancellationToken)
    {
        var authorization = await assignments.AuthorizeAsync(proof, cancellationToken);
        var step = await materials.ResolveStepAsync(authorization.Assignment, flowRunId, flowVersion,
            flowDefinitionHash, stepDefinitionId, cancellationToken);
        // A suspended Graph resumes the logical step. Knowledge cursors are bound to its execution ID.
        if (authorization.Assignment is { GraphAdmission: not null, DeferredBatch: { Next: null } batch } graph
            && graph.StepExecutions.LastOrDefault() is { } previous && previous.FlowRunId == flowRunId
            && previous.StepDefinitionId == stepDefinitionId && batch.Calls.Any(call => call.StepExecutionId == previous.Id))
            commandId = previous.CommandId;
        return await assignments.OpenStepExecutionAsync(proof, commandId, step.FlowRunId, step.FlowVersion,
            step.FlowDefinitionHash, step.StepDefinitionId, step.StepName, step.StepType,
            step.DefinitionPosition, cancellationToken);
    }

    public async Task<RuntimeAssignmentTurn> OpenTurnAsync(
        RuntimeAssignmentOwnershipProof proof,
        Guid commandId,
        string runId,
        Guid? stepExecutionId,
        string? participantId,
        CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        return await WithMaterialLeaseAsync(proof, authorization,
            token => OpenAuthorizedTurnAsync(proof, authorization.Assignment, commandId, runId, stepExecutionId, participantId, token), cancellationToken);
    }

    private async Task<RuntimeAssignmentTurn> OpenAuthorizedTurnAsync(RuntimeAssignmentOwnershipProof proof,
        RuntimeWorkerAssignment assignment, Guid commandId, string runId, Guid? stepExecutionId, string? participantId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RuntimeExecutionMaterial selectedMaterial;
        RuntimeExecutionAgentMaterial selected;
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            selectedMaterial = await ResolveAssignedMaterialAsync(proof, assignment, cancellationToken);
            if (selectedMaterial is not RuntimeDirectAgentExecutionMaterial direct || direct.RunId != runId
                || participantId is not null && participantId != direct.Agent.ParticipantId)
                throw InvalidParticipant();
            selected = direct.Agent;
        }
        else
        {
            var step = assignment.StepExecutions.SingleOrDefault(value => value.Id == stepExecutionId && value.FlowRunId == runId)
                ?? throw InvalidParticipant();
            var flow = await materials.ResolveFlowRunAsync(assignment, step.FlowRunId, cancellationToken);
            selected = RequireFlowParticipant(flow, assignment, step.Id, participantId);
            selectedMaterial = flow;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (selected.ContextPreparations.Count > 0)
            await PrepareContextAsync(proof, assignment, selectedMaterial, selected, stepExecutionId, cancellationToken);
        return await assignments.OpenTurnAsync(proof, commandId, runId, stepExecutionId, participantId, cancellationToken);
    }

    internal static RuntimeExecutionAgentMaterial RequireFlowParticipant(RuntimeRootFlowExecutionMaterial flow,
        RuntimeWorkerAssignment assignment, Guid? stepId, string? participantId)
    {
        var step = assignment.StepExecutions.SingleOrDefault(value => value.Id == stepId && value.FlowRunId == flow.RunId);
        if (participantId is null || step is null || step.FlowVersion != flow.FlowVersion || step.FlowDefinitionHash != flow.FlowDefinitionHash
            || !flow.ContextParticipants.TryGetValue(step.StepDefinitionId, out var allowed)
            || !allowed.Contains(participantId, StringComparer.Ordinal))
            throw InvalidParticipant();
        return flow.Agents.SingleOrDefault(agent => agent.ParticipantId == participantId) ?? throw InvalidParticipant();
    }

    private static RuntimeExecutionMaterialException InvalidParticipant() =>
        new("execution_coordinate_invalid", "The participant is not authorized for this execution step.");

    public async Task<RuntimeAssignmentEventAppendResult> AppendEventsAsync(
        RuntimeAssignmentOwnershipProof proof,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> events,
        CancellationToken cancellationToken)
    {
        if (events.Any(value => value.Kind is "StepCompleted" or "TurnCompleted" or "RunCompleted"))
        {
            var owner = await assignments.AuthorizeAsync(proof, cancellationToken);
            if (owner.Assignment.GraphAdmission is not null && owner.CancellationRequested)
                throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.CancellationRequested, "Graph cancellation was requested.");
            if (RuntimeExecutionMaterialVersions.SupportsAgentConstraints(owner.Assignment.ExecutionMaterialVersion))
                foreach (var value in events.Where(value => value.Kind == "StepCompleted" && value.StepExecutionId is not null))
                {
                    if (value.Payload is { ValueKind: JsonValueKind.Object } payload && payload.TryGetProperty("status", out var status)
                        && status.ValueKind == JsonValueKind.String && string.Equals(status.GetString(), "failed", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var step = AuthorizedFlowStep(owner, value.StepExecutionId!.Value, "Agent completion");
                    if (step.StepType != "agent") continue;
                    if (owner.Assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection)
                    {
                        var output = value.Payload is { ValueKind: JsonValueKind.Object } completed
                            && completed.TryGetProperty("output", out var result) ? result : (JsonElement?)null;
                        if (owner.Assignment.GraphAdmission?.OutputCorrectionSteps.Contains(step.StepDefinitionId, StringComparer.Ordinal) == true)
                            await operations.ValidateAcceptedGraphAgentOutputAsync(proof.ExecutionScopeRef, step.FlowRunId,
                                step.StepDefinitionId, output, cancellationToken);
                    }
                    else
                    {
                        var review = await operations.ReviewAgentConstraintsAsync(proof.ExecutionScopeRef, step.FlowRunId,
                            step.StepDefinitionId, Guid.Empty, null, null, cancellationToken);
                        if (review is { Accepted: false })
                            throw new RuntimeGovernedOperationException(review.ErrorCode ?? "agent_constraint_review_required",
                                "The Agent step cannot complete until its constraints have been accepted.");
                    }
                }
            var pending = new List<RuntimeAssignmentExecutionEvent>();
            foreach (var completion in events)
            {
                if (completion.Kind == "RunCompleted" && owner.Assignment.TargetKind == RuntimeAssignmentTargetKind.FlowRun
                    && !IsFailedRun(owner.Assignment, completion))
                    await ValidateFlowPathAsync(owner.Assignment, completion.RunId, pending, completion, null, cancellationToken);
                else
                    await ValidateRequiredToolCallsAsync(owner.Assignment, completion, cancellationToken);
                if (completion.Kind == "StepCompleted")
                {
                    await RecordSettledGraphToolOperationAsync(proof, owner, completion, cancellationToken);
                    pending.Add(completion);
                }
            }
        }
        return await assignments.AppendEventsAsync(proof, events, cancellationToken);
    }

    public async Task<FlowAgentConstraintReview> ReviewAgentConstraintsAsync(RuntimeAssignmentOwnershipProof proof,
        Guid stepExecutionId, Guid reviewId, string? candidate, JsonElement? session, CancellationToken ct)
    {
        var owner = await AuthorizeSideEffectAsync(proof, ct);
        if (!RuntimeExecutionMaterialVersions.SupportsAgentConstraints(owner.Assignment.ExecutionMaterialVersion))
            throw new RuntimeExecutionMaterialException("agent_constraint_material_unsupported", "The assignment does not support Agent constraints.");
        var step = AuthorizedFlowStep(owner, stepExecutionId, "Agent constraint review");
        using var lease = await CreateLeaseGuardAsync(proof, owner, ct);
        var deferredCorrection = owner.Assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection;
        var checkpointPrefix = RuntimeDeferredToolProtocol.GraphCorrectionCheckpointPrefix(step.Id);
        if (deferredCorrection)
        {
            if (owner.Assignment.GraphAdmission is not { UnsupportedStep: null } graph
                || !graph.OutputCorrectionSteps.Contains(step.StepDefinitionId, StringComparer.Ordinal)
                || owner.Assignment.StepExecutions.LastOrDefault()?.Id != step.Id)
                throw InvalidParticipant();
            await ValidateCorrectionAccessAsync(proof, lease.Token);
            if (candidate is not null && session is { } checkpoint)
            {
                // Bound the protected history retained for this logical step.
                if (checkpoint.ValueKind != JsonValueKind.Object
                    || System.Text.Encoding.UTF8.GetByteCount(checkpoint.GetRawText()) > 256 * 1024)
                    throw new RuntimeExecutionMaterialException("agent_constraint_state_limit", "The correction session exceeds its durable payload limit.");
                var checkpointId = checkpointPrefix + reviewId.ToString("N");
                var requestDigest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { candidate, session = checkpoint })));
                var envelope = DeferredPayloads.Protect(proof.ExecutionScopeRef, proof.AssignmentId, checkpointId,
                    JsonSerializer.SerializeToElement(new { requestDigest, session = checkpoint }));
                await assignments.StoreCheckpointAsync(proof, checkpointId, RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema,
                    owner.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement(envelope), lease.Token);
                var savedRequest = await ReadCorrectionCheckpointAsync(proof, checkpointId, owner.Assignment.ExecutionMaterialDigest, lease.Token);
                if (savedRequest.GetProperty("requestDigest").GetString() != requestDigest)
                    throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.ReplayConflict, "A replayed correction review has different content.");
                session = JsonSerializer.SerializeToElement(new { checkpointId });
            }
        }

        var review = await operations.ReviewAgentConstraintsAsync(proof.ExecutionScopeRef, step.FlowRunId, step.StepDefinitionId,
            reviewId, candidate, session, lease.Token)
            ?? throw new RuntimeExecutionMaterialException("agent_constraint_step_invalid", "The assigned step does not declare Agent constraints.");
        lease.Token.ThrowIfCancellationRequested();
        if (!deferredCorrection) return review;
        if (review.Session is not { } saved)
        {
            await ValidateCorrectionAccessAsync(proof, lease.Token);
            return review;
        }
        if (saved.ValueKind != JsonValueKind.Object || !saved.TryGetProperty("checkpointId", out var reference)
            || reference.ValueKind != JsonValueKind.String || reference.GetString() is not { } id
            || !id.StartsWith(checkpointPrefix, StringComparison.Ordinal))
            throw new RuntimeExecutionMaterialException("flow_checkpoint_invalid", "The protected correction session is missing.");

        var restored = await ReadCorrectionCheckpointAsync(proof, id, owner.Assignment.ExecutionMaterialDigest, lease.Token);
        return review with { Session = restored.GetProperty("session") };
    }

    private async Task<JsonElement> ReadCorrectionCheckpointAsync(RuntimeAssignmentOwnershipProof proof, string id, string compatibilityKey,
        CancellationToken cancellationToken)
    {
        var stored = await assignments.GetCheckpointAsync(proof, id, cancellationToken);
        if (stored is not { SchemaVersion: RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema, Payload.ValueKind: JsonValueKind.String }
            || stored.CompatibilityKey != compatibilityKey)
            throw new RuntimeExecutionMaterialException("flow_checkpoint_invalid", "The protected correction session is missing.");

        await ValidateCorrectionAccessAsync(proof, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return DeferredPayloads.Unprotect(proof.ExecutionScopeRef, proof.AssignmentId, id, stored.Payload.GetString()!);
    }

    private async Task ValidateCorrectionAccessAsync(RuntimeAssignmentOwnershipProof proof, CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        await materials.ValidateAccessAsync(authorization.Assignment, cancellationToken);
    }

    public async Task<RequiredToolCorrection?> ReviewRequiredToolsAsync(RuntimeAssignmentOwnershipProof proof, string participantId,
        Guid turnId, Guid turnAttemptId, Guid reviewId, CancellationToken cancellationToken)
    {
        const string stateType = "awp-required-tool-corrections";
        var (authorization, material, agent) = await AuthorizeParticipantSideEffectAsync(
            proof, participantId, turnId, cancellationToken);
        var assignment = authorization.Assignment;
        var turn = assignment.Turns.SingleOrDefault(value => value.Id == turnId
            && value.AttemptId == turnAttemptId && value.RunId == material.RunId && value.ParticipantId == participantId)
            ?? throw InvalidParticipant();
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        var step = StepName(assignment, turn.StepExecutionId);
        var key = $"{assignment.Id.Value:N}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(step ?? string.Empty)))}";
        // One append-only sequence per logical step survives suspension. The same row
        // identifies the request and consumes one slot of the affected Tool's budget.
        while (true)
        {
            var states = executionStates is null ? [] : await executionStates.ListExactAsync(
                material.ScopeRef, material.RunId, stateType, key, lease.Token);
            var receipts = states.Select(state => state.Payload.Deserialize<RequiredToolCorrectionReceipt>()
                ?? throw new InvalidOperationException("The Tool correction receipt is invalid.")).ToArray();
            var replay = receipts.SingleOrDefault(value => value.ReviewId == reviewId && value.TurnAttemptId == turnAttemptId);
            if (replay is not null) return replay.Correction;

            try
            {
                await ValidateRequiredToolEvidenceAsync(assignment, material, agent, turn.StepExecutionId, lease.Token);
                return null;
            }
            catch (RuntimeGovernedOperationException error) when (executionStates is not null
                && error.RequiredToolId is not null && error.Code is ("required_tool_not_called" or "required_tool_call_failed"))
            {
                var tool = agent.Tools.FirstOrDefault(value => (value.CanonicalToolId ?? value.Id) == error.RequiredToolId);
                var used = receipts.Where(value => value.ToolId == error.RequiredToolId).ToArray();
                var policy = used.FirstOrDefault()?.Policy ?? tool?.Execution?.ModelCorrection ?? toolRetries?.ModelCorrection;
                if (policy is null || used.Length >= policy.MaximumRetries) throw;

                var now = (clock ?? TimeProvider.System).GetUtcNow();
                var delay = policy.DelayForRetry(used.Length + 1);
                var deadline = assignment.GetRunDeadline(now) ?? DateTimeOffset.MaxValue;
                if (delay >= deadline - now) throw;
                var prompt = $"The previous answer could not be accepted ({error.Code}). {error.Message} "
                    + "Use the available Tool to complete the required call successfully, then give your final answer.";
                var correction = new RequiredToolCorrection(prompt, now + delay);
                var receipt = new RequiredToolCorrectionReceipt(reviewId, turnAttemptId, error.RequiredToolId, correction, policy);
                if (await executionStates.TryCreateAsync(new(material.ScopeRef, material.RunId, stateType,
                    $"{key}/{receipts.Length + 1}", JsonSerializer.SerializeToElement(receipt), now, key), lease.Token))
                    return correction;
                // A concurrent request won this slot. Re-read its identity before reconsidering the evidence.
            }
        }
    }

    private sealed record RequiredToolCorrectionReceipt(Guid ReviewId, Guid TurnAttemptId, string ToolId,
        RequiredToolCorrection Correction, RetryPolicy Policy);

    public Task<RuntimeAssignmentTerminalResult> CompleteAsync(RuntimeAssignmentOwnershipProof proof,
        RuntimeAssignmentTerminalCommand command, CancellationToken cancellationToken) =>
        assignments.CompleteAsync(proof, command, (assignment, token) => ValidateSuccessfulCompletionAsync(assignment, command, token), cancellationToken);

    private async Task<RuntimeOutputValidation?> ValidateSuccessfulCompletionAsync(RuntimeWorkerAssignment assignment,
        RuntimeAssignmentTerminalCommand command, CancellationToken cancellationToken)
    {
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            var direct = (RuntimeDirectAgentExecutionMaterial)await materials.ResolveAsync(assignment, cancellationToken);
            await ValidateRequiredToolEvidenceAsync(assignment, direct, direct.Agent, null, cancellationToken);
            if (direct.Agent.ModelOutputContract?.Contract is { } contract)
            {
                try
                {
                    if (command.ModelResult is { } result)
                    {
                        if (!DataContracts.ExpectsJson(contract) && result.ValueKind != JsonValueKind.String)
                            throw DataContracts.Failure("data_contract_violation", "agent-output", contract.Origin, "$", "text_type", "string", result.ValueKind.ToString(), direct.RunId, direct.Agent.ParticipantId);
                        DataContracts.Validate(contract, result, "agent-output", direct.RunId, direct.Agent.ParticipantId);
                    }
                    else if (command.Response is { } text)
                        _ = DataContracts.ReadText(contract, text, "agent-output", direct.RunId, direct.Agent.ParticipantId);
                    else
                        throw DataContracts.Failure("data_contract_violation", "agent-output", contract.Origin, "$", "required", "defined value", "absent", direct.RunId, direct.Agent.ParticipantId);
                }
                catch (DataContractException error)
                {
                    throw new RuntimeGovernedOperationException(error.Code, error.Message, error) { ContractFailure = error.Failure };
                }
                return new(contract.Origin, contract.Digest, contract.MediaType, DataContracts.ExpectsJson(contract));
            }
            return null;
        }

        foreach (var runId in assignment.ChildFlowRunIds.Prepend(assignment.TargetRunId)
            .Concat(assignment.StepExecutions.Select(step => step.FlowRunId)).Distinct(StringComparer.Ordinal))
        {
            var terminal = assignment.ExecutionEvents.LastOrDefault(value => value.RunId == runId && value.Kind == "RunCompleted");
            if (terminal is not null && IsFailedRun(assignment, terminal)) continue;
            // A durable input request releases this assignment before the workflow has a final result.
            if (terminal is null && runId == assignment.TargetRunId
                && assignment.ExecutionEvents.LastOrDefault(value => value.RunId == runId) is
                { Kind: "WaitingForInput", Payload: { ValueKind: JsonValueKind.Object } request }
                && request.TryGetProperty("stateId", out var state) && state.ValueKind == JsonValueKind.String
                && state.GetString() is { Length: > 0 } stateId
                && assignment.Checkpoints.Any(checkpoint => checkpoint.CheckpointId == stateId
                    && checkpoint.CompatibilityKey == assignment.ExecutionMaterialDigest)
                && await operations.IsWaitingForInputAsync(assignment.ExecutionScopeRef, runId, stateId, cancellationToken))
                continue;
            await ValidateFlowPathAsync(assignment, runId, [], terminal, null, cancellationToken);
        }
        return null;
    }

    private static bool IsFailedRun(RuntimeWorkerAssignment assignment, RuntimeAssignmentExecutionEvent completion) =>
        completion.Payload is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
        && (completion.RunId == assignment.TargetRunId
            ? string.Equals(status.GetString(), "failed", StringComparison.OrdinalIgnoreCase)
            : RuntimeAssignmentExecutionEvent.ChildFailure(status.GetString()) is not null);

    private async Task ValidateFlowPathAsync(RuntimeWorkerAssignment assignment, string runId,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> pending, RuntimeAssignmentExecutionEvent? terminal,
        RuntimeFlowChildAdmission? admission, CancellationToken cancellationToken)
    {
        var flow = await materials.ResolveFlowRunAsync(assignment, runId, cancellationToken);
        if (admission is null && assignment.ExecutionMaterialVersion != RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection
            && !flow.RequiresGraphEvidence && flow.StepRequiredToolCalls.Count == 0
            && !flow.Agents.Any(agent => agent.ToolCallPolicies?.Values.Contains(true) == true))
            return;

        foreach (var occurrence in assignment.StepExecutions.Where(step => step.FlowRunId == runId && step.StepType == "agent")
            .GroupBy(step => step.StepDefinitionId))
            await ValidateFlowAgentToolsAsync(assignment, flow, occurrence.Last(), cancellationToken);
        await operations.ValidateFlowCompletionPathAsync(assignment, flow, assignment.CompletedFlowSteps(runId, pending),
            terminal, admission, cancellationToken);
    }

    private async Task ValidateRequiredToolCallsAsync(RuntimeWorkerAssignment assignment,
        RuntimeAssignmentExecutionEvent completion, CancellationToken cancellationToken)
    {
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            if (completion.Kind != "TurnCompleted" || completion.RunId != assignment.TargetRunId
                || !assignment.Turns.Any(turn => turn.Id == completion.TurnId && turn.AttemptId == completion.TurnAttemptId))
                return;
            var direct = (RuntimeDirectAgentExecutionMaterial)await materials.ResolveAsync(assignment, cancellationToken);
            await ValidateRequiredToolEvidenceAsync(assignment, direct, direct.Agent, null, cancellationToken);
            return;
        }

        if (completion.Kind != "StepCompleted" || completion.StepExecutionId is not { } stepId) return;
        var step = assignment.StepExecutions.SingleOrDefault(value => value.Id == stepId && value.FlowRunId == completion.RunId);
        if (step?.StepType != "agent") return;
        var flow = await materials.ResolveFlowRunAsync(assignment, step.FlowRunId, cancellationToken);
        await ValidateFlowAgentToolsAsync(assignment, flow, step, cancellationToken);
    }

    private async Task ValidateFlowAgentToolsAsync(RuntimeWorkerAssignment assignment, RuntimeRootFlowExecutionMaterial flow,
        RuntimeAssignmentStepExecution step, CancellationToken cancellationToken)
    {
        var participantId = assignment.Turns.LastOrDefault(turn => turn.StepExecutionId == step.Id && turn.RunId == step.FlowRunId)?.ParticipantId
            ?? flow.ContextParticipants.GetValueOrDefault(step.StepDefinitionId)?.SingleOrDefault()
            ?? step.StepDefinitionId;
        var agent = flow.Agents.SingleOrDefault(value => value.ParticipantId == participantId);
        if (agent is null)
        {
            if (flow.StepRequiredToolCalls.ContainsKey(step.StepDefinitionId)
                || flow.Agents.Any(value => value.ToolCallPolicies?.Values.Contains(true) == true))
                throw InvalidParticipant();
            return;
        }
        await ValidateRequiredToolEvidenceAsync(assignment, flow, agent, step.Id, cancellationToken);
    }

    private async Task ValidateRequiredToolEvidenceAsync(RuntimeWorkerAssignment assignment, RuntimeExecutionMaterial material,
        RuntimeExecutionAgentMaterial agent, Guid? stepId, CancellationToken cancellationToken)
    {
        var stepName = StepName(assignment, stepId);
        var required = RequiredToolCalls(material, agent, stepName);
        if (required.Length == 0) return;
        var attempts = assignment.Turns.Where(turn => turn.RunId == material.RunId
            && turn.StepExecutionId == stepId && turn.ParticipantId == agent.ParticipantId).Select(turn => turn.AttemptId).ToArray();
        await operations.ValidateRequiredToolCallsAsync(material.ScopeRef, material.RunId, stepId, stepName,
            agent.RevisionId, attempts, required, cancellationToken);
    }

    private static string[] RequiredToolCalls(RuntimeExecutionMaterial material, RuntimeExecutionAgentMaterial agent, string? stepName)
    {
        var flowRequired = material is RuntimeRootFlowExecutionMaterial flow && stepName is not null
            ? flow.StepRequiredToolCalls.GetValueOrDefault(stepName) : null;
        return (agent.ToolCallPolicies?.Where(policy => policy.Value).Select(policy => policy.Key) ?? [])
            .Concat(flowRequired ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static RuntimeExecutionAgentMaterial WithToolInstructions(
        RuntimeExecutionMaterial material, RuntimeExecutionAgentMaterial agent, string? stepName)
    {
        var required = RequiredToolCalls(material, agent, stepName);
        if (required.Length == 0) return agent;
        var names = required.Select(id => agent.Tools.SingleOrDefault(tool => tool.Id == id)?.Name ?? id);
        return agent with
        {
            Instructions = agent.Instructions + "\n\nBefore returning your final answer, successfully call each required Tool: "
                + string.Join(", ", names) + "."
        };
    }

    public async Task<RuntimeAssignmentCheckpoint> StoreCheckpointAsync(
        RuntimeAssignmentOwnershipProof proof,
        string checkpointId,
        string schemaVersion,
        string compatibilityKey,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (RuntimeDeferredToolProtocol.IsDeferredCheckpoint(schemaVersion)
            || schemaVersion == RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema)
            throw new RuntimeExecutionMaterialException("deferred_tool_checkpoint_requires_suspension", "Use the deferred Tool suspension operation.");
        var authorization = await assignments.AuthorizeAsync(proof, cancellationToken);
        if (!string.Equals(compatibilityKey, authorization.Assignment.ExecutionMaterialDigest, StringComparison.Ordinal))
            throw new RuntimeExecutionMaterialException("checkpoint_incompatible", "The checkpoint compatibility key does not match the assigned execution material.");
        await materials.ValidateAccessAsync(authorization.Assignment, cancellationToken);
        await assignments.StoreCheckpointAsync(proof, checkpointId, schemaVersion, compatibilityKey, payload, cancellationToken);
        return await GetCheckpointAsync(proof, checkpointId, cancellationToken)
            ?? throw new InvalidOperationException("The persisted checkpoint could not be read back.");
    }

    public async Task<RuntimeAssignmentCheckpoint?> GetCheckpointAsync(
        RuntimeAssignmentOwnershipProof proof,
        string checkpointId,
        CancellationToken cancellationToken)
    {
        await ValidatePayloadAccessAsync(proof, cancellationToken);
        var checkpoint = await assignments.GetCheckpointAsync(proof, checkpointId, cancellationToken);
        if (checkpoint is null || checkpoint.SchemaVersion == RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema) return null;
        if (RuntimeDeferredToolProtocol.IsDeferredCheckpoint(checkpoint.SchemaVersion))
        {
            checkpoint = checkpoint with
            {
                Payload = DeferredPayloads.Unprotect(proof.ExecutionScopeRef, proof.AssignmentId,
                    checkpointId, checkpoint.Payload.GetString()!)
            };
        }
        await ValidatePayloadAccessAsync(proof, cancellationToken);
        return checkpoint;
    }

    public async Task<RuntimeGovernedModelResponse> InvokeModelAsync(
        RuntimeAssignmentOwnershipProof proof,
        string participantId,
        Guid turnId,
        Guid turnAttemptId,
        IReadOnlyList<RuntimeGovernedModelMessage> messages,
        IReadOnlyList<RuntimeGovernedModelTool> tools,
        CancellationToken cancellationToken)
    {
        ValidateModelRequest(messages, tools);
        var (authorization, material, agent) = await AuthorizeParticipantSideEffectAsync(proof, participantId, turnId, cancellationToken);
        var turn = authorization.Assignment.Turns.SingleOrDefault(value => value.Id == turnId
            && value.AttemptId == turnAttemptId && string.Equals(value.ParticipantId, participantId, StringComparison.Ordinal))
            ?? throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The model call does not reference an authorized Turn and TurnAttempt.");
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        var options = material is RuntimeDirectAgentExecutionMaterial direct
            ? direct.Execution
            : FlowModelOptions(material as RuntimeRootFlowExecutionMaterial);
        return await operations.InvokeModelAsync(new RuntimeGovernedModelRequest(
            WithToolInstructions(material, agent, StepName(authorization.Assignment, turn.StepExecutionId)),
            messages, tools, options, material.TenantId, material.WorkspaceId, material.PrincipalId)
        {
            ExecutionScopeRef = material.ScopeRef,
            Delegation = material.VerifiedOrigin?.Delegation,
            PreparedContext = await ReadPreparedContextAsync(authorization.Assignment, material, agent, turn.StepExecutionId, lease.Token),
            RunId = material.RunId,
            TurnId = turn.Id,
            TurnAttemptId = turn.AttemptId,
            StepExecutionId = turn.StepExecutionId,
            ReferenceTimeUtc = ModelReferenceTime(authorization.Assignment, turn.StepExecutionId),
            AssignmentId = authorization.Assignment.Id,
            StepName = StepName(authorization.Assignment, turn.StepExecutionId),
            UpstreamAgentInstructions = UpstreamInstructions(material, StepName(authorization.Assignment, turn.StepExecutionId)),
            AllowToolInputCapture = AllowToolInputCapture(material, authorization.Assignment),
            SuppressToolsDuringOutputCorrection = authorization.Assignment.ExecutionMaterialVersion
                == RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection
        }, lease.Token);
    }

    public async Task<IAsyncEnumerable<RuntimeGovernedModelUpdate>> StreamModelAsync(
        RuntimeAssignmentOwnershipProof proof,
        string participantId,
        Guid turnId,
        Guid turnAttemptId,
        IReadOnlyList<RuntimeGovernedModelMessage> messages,
        IReadOnlyList<RuntimeGovernedModelTool> tools,
        CancellationToken cancellationToken)
    {
        ValidateModelRequest(messages, tools);
        var (authorization, material, agent) = await AuthorizeParticipantSideEffectAsync(
            proof, participantId, turnId, cancellationToken);
        var turn = authorization.Assignment.Turns.SingleOrDefault(value => value.Id == turnId
            && value.AttemptId == turnAttemptId && string.Equals(value.ParticipantId, participantId, StringComparison.Ordinal))
            ?? throw new RuntimeExecutionMaterialException("execution_coordinate_invalid",
                "The model stream does not reference an authorized Turn and TurnAttempt.");
        var stepName = StepName(authorization.Assignment, turn.StepExecutionId);
        if (authorization.Assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection
            && authorization.Assignment.GraphAdmission is { } graph
            && stepName is not null && graph.OutputCorrectionSteps.Contains(stepName, StringComparer.Ordinal))
            throw new RuntimeExecutionMaterialException("agent_constraint_model_stream_unsupported",
                "The assigned Agent step requires a recorded model response.");
        _ = agent.ResolveModelOutput(stepName);
        var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        try
        {
            var options = material is RuntimeDirectAgentExecutionMaterial direct
                ? direct.Execution
                : FlowModelOptions(material as RuntimeRootFlowExecutionMaterial);
            var stream = operations.StreamModelAsync(new RuntimeGovernedModelRequest(
                WithToolInstructions(material, agent, stepName),
                messages, tools, options, material.TenantId, material.WorkspaceId, material.PrincipalId)
            {
                ExecutionScopeRef = material.ScopeRef,
                Delegation = material.VerifiedOrigin?.Delegation,
                PreparedContext = await ReadPreparedContextAsync(authorization.Assignment, material, agent, turn.StepExecutionId, lease.Token),
                RunId = material.RunId,
                TurnId = turn.Id,
                TurnAttemptId = turn.AttemptId,
                StepExecutionId = turn.StepExecutionId,
                ReferenceTimeUtc = ModelReferenceTime(authorization.Assignment, turn.StepExecutionId),
                StepName = stepName,
                UpstreamAgentInstructions = UpstreamInstructions(material, stepName),
                AllowToolInputCapture = AllowToolInputCapture(material, authorization.Assignment)
            }, lease.Token);
            return GuardStream(stream, lease, cancellationToken);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async Task<JsonElement?> InvokeToolAsync(
        RuntimeAssignmentOwnershipProof proof,
        string participantId,
        Guid turnId,
        Guid turnAttemptId,
        Guid toolCallId,
        string toolId,
        JsonElement? arguments,
        Guid invocationRequestId,
        CancellationToken cancellationToken)
    {
        if (arguments?.GetRawText().Length > MaximumToolArgumentsLength)
            throw new RuntimeExecutionMaterialException("tool_arguments_too_large", "Tool arguments cannot exceed 2 MiB.");
        var (authorization, material, agent) = await AuthorizeParticipantSideEffectAsync(proof, participantId, turnId, cancellationToken);
        var turn = authorization.Assignment.Turns.SingleOrDefault(value => value.Id == turnId
            && value.AttemptId == turnAttemptId && string.Equals(value.ParticipantId, participantId, StringComparison.Ordinal))
            ?? throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The Tool call does not reference an authorized Turn and TurnAttempt.");
        var tool = agent.Tools.SingleOrDefault(value => string.Equals(value.Id, toolId, StringComparison.Ordinal))
            ?? throw new RuntimeExecutionMaterialException("tool_not_authorized", "The Tool is not declared by the assigned Agent revision.");
        if (tool.Execution?.Deferred == true || tool.RequiresBoundApproval
            || (tool.RequiresApproval && (material is RuntimeDirectAgentExecutionMaterial { DeferredToolIds.Count: > 0 }
                || material is RuntimeRootFlowExecutionMaterial flow
                && (flow.SchemaVersion == RuntimeExecutionMaterialVersions.DeferredSequentialFlow
                    || RuntimeExecutionMaterialVersions.IsDeferredGraph(flow.SchemaVersion)))))
            throw new RuntimeExecutionMaterialException("tool_batch_required", "The Tool must be executed through its durable batch.");
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        var capture = RuntimeToolCapturePolicy.Resolve(material, authorization.Assignment.TransientPayloads);
        return await operations.InvokeToolAsync(new RuntimeGovernedToolRequest(
            agent, tool, toolCallId, turnId, turnAttemptId, turn.StepExecutionId,
            material.TenantId, material.WorkspaceId, material.PrincipalId, material.RunId,
            arguments, capture.PersistArguments)
        {
            InvocationRequestId = invocationRequestId,
            TransientPayloads = authorization.Assignment.TransientPayloads,
            RunDeadline = authorization.Assignment.GetRunDeadline((clock ?? TimeProvider.System).GetUtcNow()),
            PersistResponse = capture.PersistResponse,
            HasSecretInputs = capture.HasSecretInputs,
            StepName = StepName(authorization.Assignment, turn.StepExecutionId),
            ExecutionScopeRef = material.ScopeRef,
            Delegation = material.VerifiedOrigin?.Delegation,
            LogicalScopeRef = material.LogicalScopeRef,
            VerifiedOrigin = material.VerifiedOrigin
        }, lease.Token);
    }

    private static bool AllowToolInputCapture(RuntimeExecutionMaterial material, RuntimeWorkerAssignment assignment) =>
        !assignment.TransientPayloads && material is not RuntimeRootFlowExecutionMaterial { HasSecretInputs: true };

    private static RuntimeExecutionOptions FlowModelOptions(RuntimeRootFlowExecutionMaterial? flow) => new()
    {
        PersistToolResponses = flow?.PersistToolResponses,
        PersistModelPrompt = flow?.PersistModelPrompt == true
    };

    private static string? UpstreamInstructions(RuntimeExecutionMaterial material, string? stepName) =>
        material is RuntimeRootFlowExecutionMaterial flow && stepName is not null
            ? flow.UpstreamAgentInstructions.GetValueOrDefault(stepName) : null;

    private static string? StepName(RuntimeWorkerAssignment assignment, Guid? stepId) =>
        stepId is { } id ? assignment.StepExecutions.Single(step => step.Id == id).StepDefinitionId : null;

    public async Task<RuntimeGovernedArtifact> StoreArtifactAsync(
        RuntimeAssignmentOwnershipProof proof,
        string name,
        string contentType,
        byte[] content,
        CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        if (authorization.Assignment.TransientPayloads)
            throw new RuntimeExecutionMaterialException("direct_intermediate_storage_refused", "Direct content cannot be captured into an intermediate Artifact.");
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        await materials.ValidateAccessAsync(authorization.Assignment, lease.Token);
        var artifact = await operations.StoreArtifactAsync(proof.WorkspaceId, proof.AssignmentId, name, contentType, content, lease.Token);
        await ValidatePayloadAccessAsync(proof, lease.Token);
        return artifact;
    }

    public async Task<RuntimeGovernedFlowToolResult> InvokeFlowToolAsync(
        RuntimeAssignmentOwnershipProof proof,
        Guid stepExecutionId,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (arguments.GetRawText().Length > MaximumToolArgumentsLength)
            throw new RuntimeExecutionMaterialException("tool_arguments_too_large", "Tool arguments cannot exceed 2 MiB.");
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        if (authorization.Assignment.TargetKind != RuntimeAssignmentTargetKind.FlowRun)
            throw new RuntimeExecutionMaterialException("flow_tool_not_allowed", "Only a Flow assignment can invoke a Flow Tool.");
        var step = authorization.Assignment.StepExecutions.SingleOrDefault(value => value.Id == stepExecutionId)
            ?? throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The Flow Tool does not reference an authorized StepExecution.");
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        if (authorization.Assignment.GraphAdmission is not null)
            throw new RuntimeExecutionMaterialException("deferred_flow_step_unsupported", "This graph requires durable Tool dispatch.");
        RuntimeGovernedFlowToolResult result;
        try
        {
            result = await operations.InvokeFlowToolAsync(proof.ExecutionScopeRef, proof.WorkspaceId, step.FlowRunId,
                step.StepDefinitionId, arguments, lease.Token);
        }
        catch (RuntimeGovernedOperationException error)
        {
            await RecordOperationAsync(proof, step, "tool", null, arguments,
                JsonSerializer.SerializeToElement(new { error = error.Message }), error.Code, lease.Token);
            throw;
        }
        await RecordOperationAsync(proof, step, "tool", null, arguments, result.Output, null, lease.Token);
        return result;
    }

    private async Task RecordOperationAsync(RuntimeAssignmentOwnershipProof proof, RuntimeAssignmentStepExecution step,
        string purpose, int? iteration, JsonElement input, JsonElement? output, string? errorCode, CancellationToken token)
    {
        if (executionStates is null) return;
        var key = RuntimeFlowOperationReceipt.Key(step.Id, purpose, iteration);
        var receipt = RuntimeFlowOperationReceipt.Create(input, output, errorCode);
        var state = new RuntimeExecutionState(proof.ExecutionScopeRef, step.FlowRunId, RuntimeFlowOperationReceipt.RuntimeType,
            key, JsonSerializer.SerializeToElement(receipt), (clock ?? TimeProvider.System).GetUtcNow());
        if (await executionStates.TryCreateAsync(state, token)) return;
        var existing = await executionStates.GetExactAsync(state.ScopeRef, state.RunId, state.RuntimeType, key, token);
        if (existing?.Payload.Deserialize<RuntimeFlowOperationReceipt>() != receipt)
            throw new RuntimeGovernedOperationException("flow_operation_conflict",
                "The operation outcome differs from the recorded execution.");
    }

    public async Task<JsonElement> ProcessArtifactAsync(RuntimeAssignmentOwnershipProof proof,
        Guid stepExecutionId, int index, string action, JsonElement arguments, CancellationToken cancellationToken)
    {
        if (arguments.GetRawText().Length > 1_048_576 || action is not ("open" or "prepare" or "finish" or "abort"))
            throw new RuntimeExecutionMaterialException("artifact_processing_request_invalid", "The Artifact processing request is invalid or too large.");
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        var step = AuthorizedFlowStep(authorization, stepExecutionId, "Artifact processing");
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        return await operations.ProcessArtifactAsync(proof.ExecutionScopeRef, proof.WorkspaceId, step.FlowRunId,
            step.StepDefinitionId, index, action, arguments, lease.Token);
    }

    public async Task<RuntimeGovernedFlowArtifact> CaptureFlowArtifactAsync(
        RuntimeAssignmentOwnershipProof proof,
        Guid stepExecutionId,
        string? fileName,
        string mediaType,
        JsonElement content,
        IReadOnlyDictionary<string, string> provenance,
        CancellationToken cancellationToken)
    {
        if (content.GetRawText().Length > 1_048_576 || provenance.Count > 64)
            throw new RuntimeExecutionMaterialException("flow_artifact_request_too_large",
                "A Flow Artifact request cannot exceed 1 MiB or 64 provenance entries.");
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        if (authorization.Assignment.TransientPayloads)
            throw new RuntimeExecutionMaterialException("direct_intermediate_storage_refused", "Direct content cannot be captured into an intermediate Artifact.");
        var step = AuthorizedFlowStep(authorization, stepExecutionId, "Flow Artifact capture");
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        return await operations.CaptureFlowArtifactAsync(proof.ExecutionScopeRef, proof.WorkspaceId, step.FlowRunId,
            step.StepDefinitionId, fileName, mediaType, content, provenance, lease.Token);
    }

    public async Task CleanupFlowArtifactAsync(
        RuntimeAssignmentOwnershipProof proof,
        Guid stepExecutionId,
        RuntimeGovernedFlowArtifact artifact,
        CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        var step = AuthorizedFlowStep(authorization, stepExecutionId, "Flow Artifact cleanup");
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        await operations.CleanupFlowArtifactAsync(proof.ExecutionScopeRef, proof.WorkspaceId, step.FlowRunId,
            step.StepDefinitionId, artifact, lease.Token);
    }

    public async Task<RuntimeGovernedArtifact?> GetArtifactAsync(
        RuntimeAssignmentOwnershipProof proof,
        Guid artifactId,
        CancellationToken cancellationToken)
    {
        await ValidatePayloadAccessAsync(proof, cancellationToken);
        var artifact = await operations.GetArtifactAsync(proof.WorkspaceId, proof.AssignmentId, artifactId, cancellationToken);
        await ValidatePayloadAccessAsync(proof, cancellationToken);
        return artifact;
    }

    private async Task ValidatePayloadAccessAsync(RuntimeAssignmentOwnershipProof proof, CancellationToken cancellationToken)
    {
        var authorization = await assignments.AuthorizeAsync(proof, cancellationToken);
        await materials.ValidateAccessAsync(authorization.Assignment, cancellationToken);
    }

    public async Task<RuntimeGovernedChildFlow> CreateOrGetChildFlowAsync(
        RuntimeAssignmentOwnershipProof proof,
        Guid stepExecutionId,
        JsonElement input,
        string purpose,
        int? iteration,
        CancellationToken cancellationToken, RuntimeProcessUnit? processUnit = null)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        if (authorization.Assignment.TargetKind != RuntimeAssignmentTargetKind.FlowRun)
            throw new RuntimeExecutionMaterialException("child_flow_not_allowed", "Only a root Flow assignment can create a child Flow.");
        var step = authorization.Assignment.StepExecutions.SingleOrDefault(value => value.Id == stepExecutionId)
            ?? throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The child Flow does not reference an authorized StepExecution.");
        return await WithMaterialLeaseAsync(proof, authorization, async token =>
        {
            var checkInput = purpose is "flowCall" or "repeat";
            if (checkInput)
                await ValidateFlowPathAsync(authorization.Assignment, step.FlowRunId, [], null,
                    new(step.StepDefinitionId, purpose, iteration, input), token);

            RuntimeGovernedChildFlow child;
            try
            {
                child = await operations.AdmitProcessUnitAsync(proof.ExecutionScopeRef, proof.WorkspaceId, step.FlowRunId,
                    step.StepDefinitionId, step.Id, input, purpose, iteration, processUnit, token);
            }
            catch (RuntimeGovernedOperationException error) when (checkInput)
            {
                var message = RuntimeFlowOperationReceipt.ChildFailureMessage(step.StepDefinitionId, step.FlowRunId, error.Message);
                await RecordOperationAsync(proof, step, purpose, iteration, input,
                    JsonSerializer.SerializeToElement(new { error = message }), error.Code, token);
                throw;
            }
            await assignments.RegisterChildFlowAsync(proof, child.RunId, token);
            var terminal = child.Status is "Succeeded" or "Failed" or "Cancelled" or "TimedOut";
            var material = terminal && authorization.Assignment.ExecutionMaterialVersion != RuntimeExecutionMaterialVersions.V1
                ? null : await materials.ResolveFlowRunAsync(authorization.Assignment, child.RunId, token);
            token.ThrowIfCancellationRequested();
            return child with { Material = material };
        }, cancellationToken);
    }

    public async Task<RuntimeFlowCollectionPage> ReadCollectionPageAsync(RuntimeAssignmentOwnershipProof proof,
        Guid stepExecutionId, int pageIndex, JsonElement arguments, CancellationToken token)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, token);
        var step = AuthorizedFlowStep(authorization, stepExecutionId, "Collection page admission");
        if (!RuntimeExecutionMaterialVersions.SupportsCollections(authorization.Assignment.ExecutionMaterialVersion))
            throw new RuntimeExecutionMaterialException("foreach_source_material_unsupported", "The assignment does not support collection sources.");
        using var lease = await CreateLeaseGuardAsync(proof, authorization, token);
        return await operations.ReadCollectionPageAsync(proof.ExecutionScopeRef, proof.WorkspaceId,
            step.FlowRunId, step.StepDefinitionId, pageIndex, arguments, lease.Token);
    }

    public async Task CloseProcessAsync(RuntimeAssignmentOwnershipProof proof, Guid stepExecutionId, CancellationToken token)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, token);
        var step = AuthorizedFlowStep(authorization, stepExecutionId, "Process admission closure");
        using var lease = await CreateLeaseGuardAsync(proof, authorization, token);
        await operations.CloseProcessAsync(proof.ExecutionScopeRef, step.FlowRunId, step.StepDefinitionId, lease.Token);
    }

    private async Task<(RuntimeAssignmentAuthorization Authorization, RuntimeExecutionMaterial Material, RuntimeExecutionAgentMaterial Agent)>
        AuthorizeParticipantSideEffectAsync(
            RuntimeAssignmentOwnershipProof proof,
            string participantId,
            Guid turnId,
            CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        var turn = authorization.Assignment.Turns.SingleOrDefault(value => value.Id == turnId)
            ?? throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The model or Tool call references an unknown Turn.");
        var assignment = authorization.Assignment;
        var material = await WithMaterialLeaseAsync(proof, authorization, async token =>
            assignment.TargetKind == RuntimeAssignmentTargetKind.FlowRun && turn.StepExecutionId is { } stepId
            ? await materials.ResolveFlowRunAsync(assignment, assignment.StepExecutions.Single(value => value.Id == stepId).FlowRunId, token)
            : await ResolveAssignedMaterialAsync(proof, assignment, token), cancellationToken);
        authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        var agent = material switch
        {
            RuntimeDirectAgentExecutionMaterial direct when string.Equals(direct.Agent.ParticipantId, participantId, StringComparison.Ordinal) => direct.Agent,
            RuntimeRootFlowExecutionMaterial flow => RequireFlowParticipant(flow, authorization.Assignment, turn.StepExecutionId, participantId),
            _ => null
        } ?? throw new RuntimeExecutionMaterialException("participant_not_authorized", "The participant is not present in the assigned execution material.");
        return (authorization, material, agent);
    }

    private async Task<RuntimeAssignmentAuthorization> AuthorizeSideEffectAsync(
        RuntimeAssignmentOwnershipProof proof,
        CancellationToken cancellationToken)
    {
        leaseOptions.Validate();
        var authorization = await assignments.AuthorizeAsync(proof, cancellationToken);
        if (authorization.CancellationRequested)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.CancellationRequested, "The assignment has been cancelled.");
        if (authorization.LeaseRemaining <= leaseOptions.MinimumSideEffectLeaseRemaining)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LeaseTooShort,
                "The assignment lease is too close to expiry to start a governed side effect.");
        return authorization;
    }

    private async Task<T> WithMaterialLeaseAsync<T>(RuntimeAssignmentOwnershipProof proof, RuntimeAssignmentAuthorization authorization,
        Func<CancellationToken, Task<T>> resolve, CancellationToken cancellationToken)
    {
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        try
        {
            lease.Token.ThrowIfCancellationRequested();
            return await resolve(lease.Token);
        }
        catch (OperationCanceledException) when (lease.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _ = await AuthorizeSideEffectAsync(proof, cancellationToken);
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LeaseTooShort,
                "The assignment lease ended during material resolution.");
        }
    }

    private static RuntimeAssignmentStepExecution AuthorizedFlowStep(
        RuntimeAssignmentAuthorization authorization,
        Guid stepExecutionId,
        string operation)
    {
        if (authorization.Assignment.TargetKind != RuntimeAssignmentTargetKind.FlowRun)
            throw new RuntimeExecutionMaterialException("flow_operation_not_allowed",
                $"Only a Flow assignment can perform {operation}.");
        return authorization.Assignment.StepExecutions.SingleOrDefault(value => value.Id == stepExecutionId)
            ?? throw new RuntimeExecutionMaterialException("execution_coordinate_invalid",
                $"{operation} does not reference an authorized StepExecution.");
    }

    private async Task<RuntimeAssignmentLeaseGuard> CreateLeaseGuardAsync(
        RuntimeAssignmentOwnershipProof proof,
        RuntimeAssignmentAuthorization authorization,
        CancellationToken cancellationToken)
    {
        var attempt = authorization.Assignment.CurrentAttempt
            ?? throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.NotOwned,
                "The assignment has no active attempt.");
        var guard = leaseGuards.Register(proof, attempt.LeaseExpiresAt, cancellationToken, authorization.Assignment.GetRunDeadline((clock ?? TimeProvider.System).GetUtcNow()));
        try
        {
            var refreshed = await AuthorizeSideEffectAsync(proof, cancellationToken);
            attempt = refreshed.Assignment.CurrentAttempt
                ?? throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.NotOwned,
                    "The assignment has no active attempt.");
            leaseGuards.Renew(proof, attempt.LeaseExpiresAt, refreshed.CancellationRequested);
            return guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    private static DateTimeOffset ModelReferenceTime(RuntimeWorkerAssignment assignment, Guid? stepExecutionId) =>
        assignment.StepExecutions.FirstOrDefault(step => step.Id == stepExecutionId)?.OpenedAt ?? assignment.CreatedAt;

    private static long ModelPayloadLength(IEnumerable<RuntimeGovernedModelMessage> messages) => messages
        .SelectMany(value => value.Contents)
        .Sum(value => value switch
        {
            RuntimeGovernedModelText text => (long)text.Text.Length,
            RuntimeGovernedModelReasoning reasoning => (long)(reasoning.Text?.Length ?? 0) + (reasoning.ProtectedData?.Length ?? 0),
            RuntimeGovernedModelToolCall call => (long)call.CallId.Length + call.Name.Length + call.Arguments.GetRawText().Length,
            RuntimeGovernedModelToolResult result => (long)result.CallId.Length + result.Result.GetRawText().Length,
            _ => 0L
        });

    private static void ValidateModelRequest(
        IReadOnlyList<RuntimeGovernedModelMessage> messages,
        IReadOnlyList<RuntimeGovernedModelTool> tools)
    {
        if (messages.Count is < 1 or > 256 || tools.Count > 128
            || ModelPayloadLength(messages) + tools.Sum(tool =>
                (long)tool.Name.Length + (tool.Description?.Length ?? 0) + tool.Parameters.GetRawText().Length) > 1_048_576)
            throw new RuntimeExecutionMaterialException("model_request_too_large",
                "A model request must contain between 1 and 256 messages, at most 128 Tools, and cannot exceed 1 MiB.");
        if (messages.Any(message => message.Role != RuntimeMessageRole.Assistant
            && message.Contents.Any(content => content is RuntimeGovernedModelReasoning)))
            throw new RuntimeExecutionMaterialException("model_message_invalid",
                "Model continuation belongs to an assistant message.");
        if (tools.Any(tool => string.IsNullOrWhiteSpace(tool.Name) || tool.Name.Length > 128
            || tool.Description?.Length > 4096 || tool.Parameters.ValueKind != JsonValueKind.Object))
            throw new RuntimeExecutionMaterialException("model_tool_invalid",
                "Model Tool declarations require a bounded name, description, and object parameters schema.");
        if (tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Count() != tools.Count)
            throw new RuntimeExecutionMaterialException("model_tool_duplicate",
                "Model Tool declaration names must be unique.");
    }

    private static async IAsyncEnumerable<RuntimeGovernedModelUpdate> GuardStream(
        IAsyncEnumerable<RuntimeGovernedModelUpdate> stream,
        RuntimeAssignmentLeaseGuard lease,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using (lease)
        {
            await foreach (var update in stream.WithCancellation(cancellationToken))
                yield return update;
        }
    }
}
