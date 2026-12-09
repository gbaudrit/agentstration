using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed class RuntimeWorkerExecutionService(
    RuntimeWorkerAssignmentService assignments,
    IRuntimeExecutionMaterialResolver materials,
    IRuntimeWorkerOperationGateway operations,
    RuntimeWorkerLeaseOptions leaseOptions,
    RuntimeAssignmentLeaseGuardRegistry leaseGuards)
{
    private const int MaximumToolArgumentsLength = 2 * 1024 * 1024;

    public async Task<RuntimeExecutionMaterial> GetMaterialAsync(
        RuntimeAssignmentOwnershipProof proof,
        CancellationToken cancellationToken)
    {
        var authorization = await assignments.AuthorizeAsync(proof, cancellationToken);
        var material = await materials.ResolveAsync(authorization.Assignment, cancellationToken);
        if (material.WorkspaceId != proof.WorkspaceId
            || authorization.Assignment.TenantId != Guid.Empty && material.TenantId != authorization.Assignment.TenantId
            || material.TargetKind != authorization.Assignment.TargetKind
            || !string.Equals(material.RunId, authorization.Assignment.TargetRunId, StringComparison.Ordinal)
            || !string.Equals(material.MaterialId, authorization.Assignment.ExecutionMaterialId, StringComparison.Ordinal)
            || !string.Equals(material.SchemaVersion, authorization.Assignment.ExecutionMaterialVersion, StringComparison.Ordinal)
            || !string.Equals(material.Digest, authorization.Assignment.ExecutionMaterialDigest, StringComparison.Ordinal))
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
        var authorization = await assignments.AuthorizeAsync(proof, cancellationToken);
        IReadOnlyList<string> participants;
        if (authorization.Assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
            participants = ["agent"];
        else if (stepExecutionId is { } flowStepId)
        {
            var flowMaterial = await materials.ResolveFlowRunAsync(authorization.Assignment,
                authorization.Assignment.StepExecutions.Single(value => value.Id == flowStepId).FlowRunId,
                cancellationToken);
            participants = flowMaterial.Agents.Select(value => value.ParticipantId).ToArray();
        }
        else
        {
            participants = (await GetMaterialAsync(proof, cancellationToken) as RuntimeRootFlowExecutionMaterial)?.Agents
                .Select(value => value.ParticipantId).ToArray() ?? [];
        }
        if (participantId is not null && !participants.Contains(participantId, StringComparer.Ordinal))
            throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The participant is not present in the assigned execution material.");
        if (authorization.Assignment.TargetKind == RuntimeAssignmentTargetKind.FlowRun && stepExecutionId is null)
            throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "A Flow Turn must belong to a server-authorized StepExecution.");
        return await assignments.OpenTurnAsync(proof, commandId, runId, stepExecutionId, participantId, cancellationToken);
    }

    public async Task<RuntimeAssignmentEventAppendResult> AppendEventsAsync(
        RuntimeAssignmentOwnershipProof proof,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> events,
        CancellationToken cancellationToken)
    {
        if (events.Any(value => value.Kind is "StepCompleted" or "TurnCompleted"))
        {
            var authorization = await assignments.AuthorizeAsync(proof, cancellationToken);
            foreach (var completion in events)
                await ValidateRequiredToolCallsAsync(authorization.Assignment, completion, cancellationToken);
        }
        return await assignments.AppendEventsAsync(proof, events, cancellationToken);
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
            var required = RequiredToolCalls(direct, direct.Agent, null);
            if (required.Length > 0)
                await operations.ValidateRequiredToolCallsAsync(direct.ScopeRef, direct.RunId, null,
                    null, direct.Agent.RevisionId, [completion.TurnAttemptId!.Value], required, cancellationToken);
            return;
        }

        if (completion.Kind != "StepCompleted" || completion.StepExecutionId is not { } stepId) return;
        var step = assignment.StepExecutions.SingleOrDefault(value => value.Id == stepId && value.FlowRunId == completion.RunId);
        if (step?.StepType != "agent") return;
        var turns = assignment.Turns.Where(turn => turn.StepExecutionId == stepId && turn.RunId == step.FlowRunId).ToArray();
        var participantId = turns.LastOrDefault()?.ParticipantId ?? step.StepDefinitionId;
        var flow = await materials.ResolveFlowRunAsync(assignment, step.FlowRunId, cancellationToken);
        var agent = flow.Agents.SingleOrDefault(value => value.ParticipantId == step.StepDefinitionId)
            ?? flow.Agents.SingleOrDefault(value => value.ParticipantId == participantId);
        if (agent is null) return;
        var flowRequired = RequiredToolCalls(flow, agent, step.StepDefinitionId);
        if (flowRequired.Length > 0)
            await operations.ValidateRequiredToolCallsAsync(flow.ScopeRef, flow.RunId, stepId,
                step.StepDefinitionId, agent.RevisionId, turns.Where(turn => turn.ParticipantId == agent.ParticipantId).Select(turn => turn.AttemptId).ToArray(),
                flowRequired, cancellationToken);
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
        var authorization = await assignments.AuthorizeAsync(proof, cancellationToken);
        if (!string.Equals(compatibilityKey, authorization.Assignment.ExecutionMaterialDigest, StringComparison.Ordinal))
            throw new RuntimeExecutionMaterialException("checkpoint_incompatible", "The checkpoint compatibility key does not match the assigned execution material.");
        await assignments.StoreCheckpointAsync(proof, checkpointId, schemaVersion, compatibilityKey, payload, cancellationToken);
        return await assignments.GetCheckpointAsync(proof, checkpointId, cancellationToken)
            ?? throw new InvalidOperationException("The persisted checkpoint could not be read back.");
    }

    public Task<RuntimeAssignmentCheckpoint?> GetCheckpointAsync(
        RuntimeAssignmentOwnershipProof proof,
        string checkpointId,
        CancellationToken cancellationToken) => assignments.GetCheckpointAsync(proof, checkpointId, cancellationToken);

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
            : new RuntimeExecutionOptions { PersistToolResponses = (material as RuntimeRootFlowExecutionMaterial)?.PersistToolResponses };
        return await operations.InvokeModelAsync(new RuntimeGovernedModelRequest(
            WithToolInstructions(material, agent, StepName(authorization.Assignment, turn.StepExecutionId)),
            messages, tools, options, material.TenantId, material.WorkspaceId, material.PrincipalId)
        {
            ExecutionScopeRef = material.ScopeRef,
            RunId = material.RunId,
            TurnId = turn.Id,
            StepName = StepName(authorization.Assignment, turn.StepExecutionId),
            UpstreamAgentInstructions = UpstreamInstructions(material, StepName(authorization.Assignment, turn.StepExecutionId)),
            AllowToolInputCapture = AllowToolInputCapture(material, authorization.Assignment)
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
        var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        try
        {
            var options = material is RuntimeDirectAgentExecutionMaterial direct
                ? direct.Execution
                : new RuntimeExecutionOptions { PersistToolResponses = (material as RuntimeRootFlowExecutionMaterial)?.PersistToolResponses };
            var stream = operations.StreamModelAsync(new RuntimeGovernedModelRequest(
                WithToolInstructions(material, agent, StepName(authorization.Assignment, turn.StepExecutionId)),
                messages, tools, options, material.TenantId, material.WorkspaceId, material.PrincipalId)
            {
                ExecutionScopeRef = material.ScopeRef,
                RunId = material.RunId,
                TurnId = turn.Id,
                StepName = StepName(authorization.Assignment, turn.StepExecutionId),
                UpstreamAgentInstructions = UpstreamInstructions(material, StepName(authorization.Assignment, turn.StepExecutionId)),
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
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        return await operations.InvokeToolAsync(new RuntimeGovernedToolRequest(
            agent, tool, toolCallId, turnId, turnAttemptId, turn.StepExecutionId,
            material.TenantId, material.WorkspaceId, material.PrincipalId, material.RunId,
            arguments, authorization.Assignment.TransientPayloads ? false : material switch
            {
                RuntimeDirectAgentExecutionMaterial direct => direct.Execution.PersistToolArguments,
                RuntimeRootFlowExecutionMaterial flow => flow.HasSecretInputs ? false : flow.PersistToolArguments,
                _ => null
            })
        {
            TransientPayloads = authorization.Assignment.TransientPayloads,
            PersistResponse = material switch
            {
                RuntimeDirectAgentExecutionMaterial directRun => directRun.Execution.PersistToolResponses,
                RuntimeRootFlowExecutionMaterial flow => flow.PersistToolResponses,
                _ => null
            },
            HasSecretInputs = material is RuntimeRootFlowExecutionMaterial { HasSecretInputs: true },
            StepName = StepName(authorization.Assignment, turn.StepExecutionId),
            ExecutionScopeRef = material.ScopeRef,
            LogicalScopeRef = material.LogicalScopeRef
        }, lease.Token);
    }

    private static bool AllowToolInputCapture(RuntimeExecutionMaterial material, RuntimeWorkerAssignment assignment) =>
        !assignment.TransientPayloads && material is not RuntimeRootFlowExecutionMaterial { HasSecretInputs: true };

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
        return await operations.StoreArtifactAsync(proof.WorkspaceId, proof.AssignmentId, name, contentType, content, lease.Token);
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
        return await operations.InvokeFlowToolAsync(proof.ExecutionScopeRef, proof.WorkspaceId, step.FlowRunId,
            step.StepDefinitionId, arguments, lease.Token);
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
        _ = await assignments.AuthorizeAsync(proof, cancellationToken);
        return await operations.GetArtifactAsync(proof.WorkspaceId, proof.AssignmentId, artifactId, cancellationToken);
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
        using var lease = await CreateLeaseGuardAsync(proof, authorization, cancellationToken);
        var child = await operations.AdmitProcessUnitAsync(proof.ExecutionScopeRef, proof.WorkspaceId, step.FlowRunId,
            step.StepDefinitionId, step.Id, input, purpose, iteration, processUnit, lease.Token);
        await assignments.RegisterChildFlowAsync(proof, child.RunId, lease.Token);
        var terminal = child.Status is "Succeeded" or "Failed" or "Cancelled" or "TimedOut";
        var material = terminal && authorization.Assignment.ExecutionMaterialVersion != RuntimeExecutionMaterialVersions.V1
            ? null : await materials.ResolveFlowRunAsync(authorization.Assignment, child.RunId, lease.Token);
        return child with { Material = material };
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
        var material = authorization.Assignment.TargetKind == RuntimeAssignmentTargetKind.FlowRun
            && turn.StepExecutionId is { } stepId
            ? await materials.ResolveFlowRunAsync(authorization.Assignment,
                authorization.Assignment.StepExecutions.Single(value => value.Id == stepId).FlowRunId, cancellationToken)
            : await materials.ResolveAsync(authorization.Assignment, cancellationToken);
        authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        var agent = material switch
        {
            RuntimeDirectAgentExecutionMaterial direct when string.Equals(direct.Agent.ParticipantId, participantId, StringComparison.Ordinal) => direct.Agent,
            RuntimeRootFlowExecutionMaterial flow => flow.Agents.SingleOrDefault(value => string.Equals(value.ParticipantId, participantId, StringComparison.Ordinal)),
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
        if (authorization.CancellationRequested || authorization.LeaseRemaining <= leaseOptions.MinimumSideEffectLeaseRemaining)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LeaseTooShort,
                "The assignment lease is too close to expiry to start a governed side effect.");
        return authorization;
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
        var guard = leaseGuards.Register(proof, attempt.LeaseExpiresAt, cancellationToken);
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

    private static long ModelPayloadLength(IEnumerable<RuntimeGovernedModelMessage> messages) => messages
        .SelectMany(value => value.Contents)
        .Sum(value => value switch
        {
            RuntimeGovernedModelText text => (long)text.Text.Length,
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
