using System.Text.Json;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.Logging;

namespace Agentstration.Runtime.Core;

/// <summary>Executes admitted Snapshot queries under a lease independent of the worker.</summary>
public sealed class RuntimeDeferredToolExecutor(
    IRuntimeWorkerAssignmentStore store,
    IRuntimeExecutionMaterialResolver materials,
    IRuntimeWorkerOperationGateway operations,
    IRuntimeDeferredPayloadProtector payloads,
    RuntimeAssignmentAvailabilitySignal availability,
    TimeProvider clock,
    ILogger<RuntimeDeferredToolExecutor> logger)
{
    private static readonly IReadOnlySet<RuntimeAssignmentState> Waiting = new HashSet<RuntimeAssignmentState>
        { RuntimeAssignmentState.WaitingForTool };

    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        var candidates = await store.ListAsync(new() { States = Waiting, Take = 50 }, cancellationToken);
        foreach (var candidate in candidates)
            await ExecuteOneAsync(candidate, cancellationToken);
    }

    private async Task ExecuteOneAsync(StoredRuntimeWorkerAssignment candidate, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (candidate.Value.DeferredTool is not { ProtectedResult: null, ProtectedArguments: { } arguments } work
            || work.AvailableAt > now || work.LeaseExpiresAt > now)
            return;
        var claim = work with { ExecutionId = Guid.NewGuid(), LeaseExpiresAt = now.AddSeconds(60) };
        if (!await store.TryUpdateDeferredToolAsync(candidate, claim, RuntimeAssignmentState.WaitingForTool, now, cancellationToken))
            return;

        var assignment = candidate.Value;
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Claimed deferred Knowledge Tool. Run {RunId}, assignment {AssignmentId}, attempt {AttemptId}, worker {WorkerId}, Turn {TurnId}, CallId {CallId}, checkpoint {CheckpointId}, execution {ExecutionId}",
                assignment.TargetRunId, assignment.Id.Value, assignment.CurrentAttempt?.Id.Value, assignment.CurrentAttempt?.WorkerId.Value,
                claim.TurnId, claim.CallId, claim.CheckpointId, claim.ExecutionId);
        var owned = await store.GetExactAsync(assignment.ExecutionScopeRef, assignment.Id, cancellationToken);
        if (owned?.Value is not { State: RuntimeAssignmentState.WaitingForTool, CancellationRequestedAt: null } current
            || current.DeferredTool?.ExecutionId != claim.ExecutionId || claim.LeaseExpiresAt <= clock.GetUtcNow())
            return;

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        var result = await InvokeAsync(current, claim, arguments, execution.Token, cancellationToken);
        if (result.GetRawText().Length > 1_048_576)
            result = Error("deferred_tool_result_too_large");
        var completed = claim with
        {
            ProtectedResult = payloads.Protect(current.ExecutionScopeRef, current.Id, claim.CheckpointId + "/result", result),
            LeaseExpiresAt = null
        };
        now = clock.GetUtcNow();
        if (claim.LeaseExpiresAt > now
            && await store.TryUpdateDeferredToolAsync(owned, completed, RuntimeAssignmentState.Pending, now, cancellationToken))
        {
            availability.Pulse();
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Recorded deferred Knowledge result and readmitted Run {RunId}, assignment {AssignmentId}, Turn {TurnId}, CallId {CallId}, checkpoint {CheckpointId}",
                    current.TargetRunId, current.Id.Value, claim.TurnId, claim.CallId, claim.CheckpointId);
        }
    }

    private async Task<JsonElement> InvokeAsync(RuntimeWorkerAssignment assignment, RuntimeDeferredToolWork claim, string protectedArguments,
        CancellationToken executionToken, CancellationToken stoppingToken)
    {
        try
        {
            var material = (RuntimeDirectAgentExecutionMaterial)await materials.ResolveAsync(assignment, executionToken);
            var tool = material.Agent.Tools.Single(value => value.Id == material.DeferredToolId && value.Id == claim.ToolId
                && value.Uid == claim.ToolUid && value.Generation == claim.ToolGeneration && !value.RequiresApproval);
            var arguments = payloads.Unprotect(assignment.ExecutionScopeRef, assignment.Id, claim.CheckpointId + "/arguments", protectedArguments);
            var result = await operations.InvokeToolAsync(new RuntimeGovernedToolRequest(
                material.Agent, tool, claim.Id, claim.TurnId, claim.TurnAttemptId, null, material.TenantId,
                material.WorkspaceId, material.PrincipalId, material.RunId, arguments, false)
            {
                ExecutionScopeRef = material.ScopeRef,
                LogicalScopeRef = material.LogicalScopeRef,
                PersistResponse = false,
                DeferredInvocationId = claim.ExecutionId
            }, executionToken);
            return result is { ValueKind: JsonValueKind.Object } output
                && output.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String && state.GetString() == "ready"
                    ? output
                    : Error("deferred_knowledge_snapshot_not_ready");
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            var code = exception switch
            {
                OperationCanceledException => "deferred_tool_timed_out",
                RuntimeGovernedOperationException => "deferred_knowledge_query_failed",
                _ => "deferred_tool_execution_denied_or_unavailable"
            };
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Deferred Knowledge execution returned {Code} for Run {RunId}, assignment {AssignmentId}, Turn {TurnId}, CallId {CallId}",
                    code, assignment.TargetRunId, assignment.Id.Value, claim.TurnId, claim.CallId);
            return Error(code);
        }
    }

    private static JsonElement Error(string code) => JsonSerializer.SerializeToElement(new { state = "error", code });
}
