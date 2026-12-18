using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Runtime;

public sealed class ExecutionCausalEvidenceRecorder(IRuntimeRunStore runtime, IFlowRepository flows, TimeProvider clock)
{
    public Task RecordToolFlowAsync(ToolDefinitionInvocationContext? context, FlowRun child, CancellationToken token)
    {
        if (context?.ExecutionScopeRef is not { } scope || context.InvocationId is not { } operation
            || scope != child.ExecutionScopeRef || (context.RuntimeRunId ?? context.FlowRunId) is not { } runId)
            return Task.CompletedTask;

        var owner = child.ToolInvocationOwner;
        if (context.InvocationOwner is null && owner is not null) return Task.CompletedTask;
        if (context.InvocationOwner is { } current && (owner is null || owner.AssignmentScope != scope
                || owner.AssignmentId != current.AssignmentId || owner.ToolCallId != current.ToolCallId))
            return Task.CompletedTask;
        return RecordAsync(scope, runId, context.FlowRunId is not null,
            new(ExecutionCausalEvidenceKind.ToolFlow, operation, child.Id, owner), token);
    }

    public Task RecordPreparationAsync(ToolExecutionContext context, ExecutionCausalEvidenceKind kind, string? flowRunId,
        CancellationToken token)
    {
        if (context.ScopeRef is not { } scope || context.RunId is not { } runId
            || context.OwnerKind is not (ToolExecutionOwnerKind.RuntimeRun or ToolExecutionOwnerKind.FlowRun))
            return Task.CompletedTask;
        return RecordAsync(scope, runId, context.OwnerKind == ToolExecutionOwnerKind.FlowRun,
            new(kind, context.InvocationId, flowRunId), token);
    }

    public Task RecordPreparationAsync(InternalMcpToolInvocation invocation, ExecutionCausalEvidenceKind kind, string? flowRunId,
        CancellationToken token)
    {
        if (invocation.ExecutionScopeRef is not { } scope || invocation.ExecutionInvocationId is not { } operationId
            || invocation.RunId is not { } runId || invocation.CallerKind is not (ToolDefinitionCallerKind.Agent or ToolDefinitionCallerKind.Flow))
            return Task.CompletedTask;
        return RecordAsync(scope, runId, invocation.CallerKind == ToolDefinitionCallerKind.Flow,
            new(kind, operationId, flowRunId), token);
    }

    private async Task RecordAsync(ResourceScopeRef scope, string runId, bool flow, ExecutionCausalEvidence evidence,
        CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var eventId = Guid.NewGuid();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (flow)
                    await flows.AppendRunEventAsync(new(scope, runId, 0, FlowRunEventType.ExecutionDependencyObserved, null, null, now)
                    { CausalEvidence = evidence }, token);
                else
                    await runtime.AppendEventAsync(new()
                    {
                        ScopeRef = scope,
                        RunId = runId,
                        EventId = eventId,
                        Kind = RuntimeRunEventKind.ExecutionDependencyObserved,
                        Timestamp = now,
                        CausalEvidence = evidence
                    }, token);
                return;
            }
            catch (Exception exception) when (attempt < 5 && exception is FlowConcurrencyException or RuntimeRunConcurrencyException)
            {
                token.ThrowIfCancellationRequested();
            }
            catch (RuntimeRunNotFoundException) { return; }
        }
    }
}
