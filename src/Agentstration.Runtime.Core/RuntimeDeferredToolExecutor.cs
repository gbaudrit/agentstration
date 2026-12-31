using System.Text.Json;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.Logging;

namespace Agentstration.Runtime.Core;

/// <summary>Executes admitted governed Tools under a lease independent of the worker.</summary>
public sealed class RuntimeDeferredToolExecutor(
    IRuntimeWorkerAssignmentStore store,
    IRuntimeExecutionMaterialResolver materials,
    IRuntimeWorkerOperationGateway operations,
    IRuntimeDeferredPayloadProtector payloads,
    RuntimeAssignmentAvailabilitySignal availability,
    RuntimeAssignmentLeaseGuardRegistry leases,
    IRuntimeRunExecutionScope executionScopes,
    TimeProvider clock,
    ILogger<RuntimeDeferredToolExecutor> logger,
    IRuntimeAssignmentProjection? projection = null)
{
    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        var candidates = await store.ListDueDeferredToolsAsync(clock.GetUtcNow(), 50, cancellationToken);
        await Parallel.ForEachAsync(candidates, new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = 4
        }, async (candidate, token) => await ExecuteOneAsync(candidate, token));
    }

    private async Task ExecuteOneAsync(StoredRuntimeWorkerAssignment candidate, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (candidate.Value.DeferredBatch?.Next is not { ProtectedResult: null, ProtectedArguments: { } arguments } work
            || work.GetDispatchAt() > now || candidate.Value.GetRunDeadline(now) <= now)
            return;

        if (!work.IsEligibleForAttempt(now))
        {
            if (work.Approval?.CanAnswer(now) == true) return;
            var expiration = work.GetApprovalFailure(now) ?? (work.ExecutionId is null
                ? "deferred_tool_total_timeout" : "deferred_tool_outcome_uncertain");
            await CompleteAsync(candidate, work, Error(expiration), expiration, true, cancellationToken);
            return;
        }

        var deadlineAt = work.GetToolDeadline(now);
        var attemptDeadline = now + work.AttemptTimeout;
        if (deadlineAt < attemptDeadline) attemptDeadline = deadlineAt;
        if (candidate.Value.GetRunDeadline(now) is { } runDeadline && runDeadline < attemptDeadline)
            attemptDeadline = runDeadline;
        var executionId = Guid.NewGuid();
        var leaseExpiresAt = attemptDeadline + TimeSpan.FromSeconds(15);
        var claim = work with
        {
            ExecutionId = executionId,
            DeadlineAt = deadlineAt,
            AttemptNumber = checked(work.AttemptNumber + 1),
            LeaseExpiresAt = leaseExpiresAt
        };
        if (!await store.TryUpdateDeferredToolAsync(candidate, claim, RuntimeAssignmentState.WaitingForTool, now, cancellationToken))
            return;

        var assignment = candidate.Value;
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Claimed deferred Tool. Run {RunId}, assignment {AssignmentId}, Turn {TurnId}, CallId {CallId}, execution {ExecutionId}",
                assignment.TargetRunId, assignment.Id.Value, claim.TurnId, claim.CallId, claim.ExecutionId);
        using var guard = leases.RegisterDeferred(assignment.WorkspaceId, assignment.Id, executionId, leaseExpiresAt, cancellationToken);
        var owned = await store.GetExactAsync(assignment.ExecutionScopeRef, assignment.Id, cancellationToken);
        if (owned?.Value is not { State: RuntimeAssignmentState.WaitingForTool, CancellationRequestedAt: null } current
            || current.DeferredBatch?.Next?.ExecutionId != claim.ExecutionId || current.GetRunDeadline(clock.GetUtcNow()) <= clock.GetUtcNow()
            || claim.LeaseExpiresAt <= clock.GetUtcNow()
            || claim.DeadlineAt <= clock.GetUtcNow())
            return;

        var remaining = attemptDeadline - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return;
        using var limit = new CancellationTokenSource(remaining, clock);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, guard.Token);
        var (result, code, transient) = await InvokeAsync(current, claim, arguments, attemptDeadline, execution.Token, cancellationToken);
        var completedAt = clock.GetUtcNow();
        if (transient && claim.ScheduleRetry(completedAt) is { } retry
            && (current.GetRunDeadline(completedAt) is not { } retryDeadline || retry.AvailableAt < retryDeadline)
            && await store.TryUpdateDeferredToolAsync(owned, retry, RuntimeAssignmentState.WaitingForTool, completedAt, cancellationToken))
        {
            availability.Pulse();
            return;
        }
        if (result.GetRawText().Length > 1_048_576)
        {
            code = "deferred_tool_result_too_large";
            result = Error(code);
        }
        await CompleteAsync(owned, claim, result, code, false, cancellationToken);
    }

    private async Task CompleteAsync(StoredRuntimeWorkerAssignment owned, RuntimeDeferredToolWork work,
        JsonElement result, string? code, bool expired, CancellationToken cancellationToken)
    {
        var assignment = owned.Value;
        var completed = work with
        {
            ProtectedResult = payloads.Protect(assignment.ExecutionScopeRef, assignment.Id, work.CheckpointId + "/" + work.Id.ToString("N") + "/result", result),
            LeaseExpiresAt = null,
            ExpiredWithoutResult = expired,
            OutcomeCode = code
        };
        if (await store.TryUpdateDeferredToolAsync(owned, completed, RuntimeAssignmentState.Pending,
            clock.GetUtcNow(), cancellationToken))
        {
            if (completed.GraphToolStep is not null && code == "deferred_tool_outcome_uncertain" && projection is not null)
            {
                var terminal = await store.GetExactAsync(assignment.ExecutionScopeRef, assignment.Id, cancellationToken);
                if (terminal?.Value is { State: RuntimeAssignmentState.Failed } failed)
                    await projection.ProjectTerminalAsync(new(failed, RuntimeRunState.Failed, false), cancellationToken);
                return;
            }
            availability.Pulse();
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Recorded deferred Tool result and readmitted Run {RunId}, assignment {AssignmentId}, Turn {TurnId}, CallId {CallId}, checkpoint {CheckpointId}",
                    assignment.TargetRunId, assignment.Id.Value, work.TurnId, work.CallId, work.CheckpointId);
        }
    }

    private async Task<(JsonElement Result, string? Code, bool Transient)> InvokeAsync(RuntimeWorkerAssignment assignment, RuntimeDeferredToolWork claim, string protectedArguments,
        DateTimeOffset attemptDeadline, CancellationToken executionToken, CancellationToken stoppingToken)
    {
        var exposeQueryDiagnostic = false;
        var dispatchStarted = false;
        try
        {
            var material = claim.PreparationRunId is { } preparationRun && assignment.TargetKind == RuntimeAssignmentTargetKind.FlowRun
                ? await materials.ResolveFlowRunAsync(assignment, preparationRun, executionToken)
                : await materials.ResolveAsync(assignment, executionToken);
            if (claim.GraphToolStep is { } stepName)
            {
                if (material is not RuntimeRootFlowExecutionMaterial graph || graph.ActiveGraphStep != stepName
                    || assignment.GraphAdmission?.Tools.SingleOrDefault(value => value.StepName == stepName) is not { } pin
                    || pin.ToolUid != claim.ToolUid || pin.ToolGeneration != claim.ToolGeneration
                    || assignment.StepExecutions.LastOrDefault()?.Id != claim.StepExecutionId
                    || pin.RequiresApproval != (claim.Approval is not null))
                    throw new RuntimeExecutionMaterialException("deferred_tool_target_changed", "The graph Tool changed.");
                if (pin.RequiresApproval) await ValidateApprovalAsync(material);
                var input = payloads.Unprotect(assignment.ExecutionScopeRef, assignment.Id,
                    claim.CheckpointId + "/" + claim.Id.ToString("N") + "/arguments", protectedArguments);
                if (assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection)
                    await operations.ValidateGraphToolInputAsync(assignment, graph, stepName, input, executionToken);
                EnsureAttemptActive();
                dispatchStarted = true;
                var response = await operations.DispatchGraphToolAsync(graph, pin,
                    new(assignment.ExecutionScopeRef, assignment.Id.Value, claim.Id, claim.ExecutionId!.Value, attemptDeadline),
                    input, executionToken);
                EnsureAttemptActive();
                return (JsonSerializer.SerializeToElement(new
                {
                    result = response.Output,
                    toolName = response.ToolName,
                    toolNamespace = response.ToolNamespace.ToString(),
                    toolUid = response.ToolUid,
                    toolGeneration = response.ToolGeneration,
                    providerName = response.ProviderName,
                    providerNamespace = response.ProviderNamespace.ToString(),
                    providerType = response.ProviderType,
                    externalToolId = response.ExternalToolId
                }), null, false);
            }
            var agent = material switch
            {
                RuntimeDirectAgentExecutionMaterial direct => direct.Agent,
                RuntimeRootFlowExecutionMaterial flow when claim.ContextProviderDigest is not null
                    || flow.SchemaVersion == RuntimeExecutionMaterialVersions.DeferredSequentialFlow
                    || RuntimeExecutionMaterialVersions.IsDeferredGraph(flow.SchemaVersion) =>
                    RuntimeWorkerExecutionService.RequireFlowParticipant(flow, assignment, claim.StepExecutionId, claim.ParticipantId),
                _ => throw new RuntimeExecutionMaterialException("deferred_tool_target_unsupported", "The deferred execution target is unavailable.")
            };
            var provider = claim.ContextProviderDigest is { } digest
                ? agent.ContextPreparations.Single(value => value.Digest == digest && value.Name == claim.CallId) : null;
            var available = provider is null ? agent.Tools : [provider.Tool];
            var tool = available.Single(value => value.Id == claim.ToolId
                && value.Uid == claim.ToolUid && value.Generation == claim.ToolGeneration);
            if (tool.BoundExposure is { } exposure && exposure.Id != claim.ToolId)
                throw new RuntimeExecutionMaterialException("deferred_tool_target_changed", "The suspended Tool target has changed.");
            if (provider is null && (tool.Execution is not { } policy || policy.Deferred != claim.Deferred
                || policy.AttemptTimeout != claim.AttemptTimeout || policy.TotalTimeout != claim.TotalTimeout
                || tool.RequiresApproval != (claim.Approval is not null)))
                throw new RuntimeExecutionMaterialException("deferred_tool_policy_changed", "The suspended Tool execution policy has changed.");
            if (tool.RequiresApproval) await ValidateApprovalAsync(material);
            var arguments = payloads.Unprotect(assignment.ExecutionScopeRef, assignment.Id, claim.CheckpointId + "/" + claim.Id.ToString("N") + "/arguments", protectedArguments);
            var capture = RuntimeToolCapturePolicy.Resolve(material, assignment.TransientPayloads);
            var toolCallId = tool.KnowledgeDataSource is null ? claim.Id : RuntimeToolCallIdentity.FromModelCallId(claim.CallId);
            exposeQueryDiagnostic = provider is null && (tool.UsesDataSourceQueryCursor || tool.KnowledgeDataSource is not null);
            EnsureAttemptActive();
            var result = await operations.InvokeToolAsync(new RuntimeGovernedToolRequest(
                agent, tool, toolCallId, claim.TurnId, claim.TurnAttemptId, claim.StepExecutionId, material.TenantId,
                material.WorkspaceId, material.PrincipalId, material.RunId, arguments, capture.PersistArguments)
            {
                ExecutionScopeRef = material.ScopeRef,
                Delegation = material.VerifiedOrigin?.Delegation,
                VerifiedOrigin = material.VerifiedOrigin,
                ContextPreparation = provider,
                LogicalScopeRef = material.LogicalScopeRef,
                PersistResponse = capture.PersistResponse,
                HasSecretInputs = capture.HasSecretInputs,
                TransientPayloads = assignment.TransientPayloads,
                StepName = claim.StepExecutionId is { } stepId ? assignment.StepExecutions.Single(step => step.Id == stepId).StepDefinitionId : null,
                DeferredInvocationId = claim.ExecutionId,
                // The durable work ID owns effects and retries. The model may reuse its call ID in a later round.
                ModelToolCallId = RuntimeToolCallIdentity.FromModelCallId(claim.CallId),
                InvocationOwner = new(assignment.ExecutionScopeRef, assignment.Id.Value, claim.Id, claim.ExecutionId!.Value, attemptDeadline)
            }, executionToken);
            EnsureAttemptActive();
            return (result ?? JsonSerializer.SerializeToElement<object?>(null), null, false);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            if (exposeQueryDiagnostic && exception is RuntimeGovernedOperationException { IsPublicDiagnostic: true } diagnostic)
                return (JsonSerializer.SerializeToElement(new { state = "error", code = diagnostic.Code, message = diagnostic.Message }),
                    diagnostic.Code, RuntimeToolExecutionPolicy.IsTransientToolFailure(diagnostic.Code));
            var code = exception switch
            {
                _ when claim.GraphToolStep is not null && !dispatchStarted => "deferred_tool_execution_denied_or_unavailable",
                OperationCanceledException => claim.ReplaySafe ? "deferred_tool_timed_out" : "deferred_tool_outcome_uncertain",
                RuntimeRunValidationException => "deferred_tool_approval_unauthorized",
                RuntimeGovernedOperationException => "deferred_tool_failed",
                _ when claim.GraphToolStep is not null => "deferred_tool_outcome_uncertain",
                _ => "deferred_tool_execution_denied_or_unavailable"
            };
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Deferred Tool execution returned {Code} for Run {RunId}, assignment {AssignmentId}, Turn {TurnId}, CallId {CallId}",
                    code, assignment.TargetRunId, assignment.Id.Value, claim.TurnId, claim.CallId);
            var transient = exception is OperationCanceledException && claim.ReplaySafe
                || exception is RuntimeGovernedOperationException governed && RuntimeToolExecutionPolicy.IsTransientToolFailure(governed.Code);
            return (Error(code), code, transient);
        }

        async Task ValidateApprovalAsync(RuntimeExecutionMaterial material)
        {
            if (claim.Approval?.Decision is not { Approved: true } decision)
                throw new RuntimeRunValidationException("deferred_tool_approval_required", "An approval is required for this Tool.");
            var scope = new RuntimeRunScope(material.TenantId, material.WorkspaceId, material.PrincipalId)
            { LogicalScopeRef = material.LogicalScopeRef, Delegation = material.VerifiedOrigin?.Delegation };
            await executionScopes.ValidateAsync(scope, executionToken);
            await executionScopes.ValidateAsync(scope with { PrincipalId = decision.PrincipalId, Delegation = null }, executionToken);
        }

        void EnsureAttemptActive()
        {
            // Reserve lease grace for publication. The timer may fire after the absolute deadline.
            executionToken.ThrowIfCancellationRequested();
            if (clock.GetUtcNow() >= attemptDeadline) throw new OperationCanceledException(executionToken);
        }
    }


    private static JsonElement Error(string code) => JsonSerializer.SerializeToElement(new { state = "error", code });
}
