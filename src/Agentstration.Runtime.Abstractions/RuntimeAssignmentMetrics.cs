using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

/// <summary>Assignment evidence needed for accounting, without the AWP event stream or execution payloads.</summary>
public sealed record RuntimeAssignmentMetrics(
    RuntimeAssignmentId Id, RuntimeAssignmentTargetKind TargetKind, string TargetRunId, RuntimeAssignmentState State,
    bool ActiveAttempt, int Suspensions,
    IReadOnlyList<RuntimeAssignmentMetrics.Turn> Turns, IReadOnlyList<RuntimeAssignmentMetrics.Step> StepExecutions,
    IReadOnlyDictionary<Guid, ExecutionTokenCounts> Diagnostics, RuntimeAssignmentMetrics.Batch? DeferredBatch)
{
    public sealed record Turn(Guid Id, string RunId, Guid? StepExecutionId);
    public sealed record Step(Guid Id, string FlowRunId, string StepDefinitionId);
    public sealed record Batch(Guid Id, IReadOnlyList<Dispatch> Calls);
    public sealed record Dispatch(Guid Id, Guid TurnId, Guid? ExecutionId, Guid? StepExecutionId, string? PreparationRunId,
        string ToolId, Guid ModelToolCallId, int AttemptNumber, bool ExpiredWithoutResult, string? OutcomeCode);

    public static RuntimeAssignmentMetrics From(RuntimeWorkerAssignment assignment)
    {
        var diagnostics = new Dictionary<Guid, ExecutionTokenCounts>();
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            foreach (var entry in assignment.ExecutionEvents)
            {
                if (entry.Kind == "Diagnostic" && entry.RunId == assignment.TargetRunId && entry.StepExecutionId is null
                    && entry.TurnId is { } id && entry.Payload is { ValueKind: JsonValueKind.Object } payload)
                    diagnostics[id] = new(Read(payload, "inputTokens"), Read(payload, "outputTokens"), Read(payload, "totalTokens"));
            }
        }

        return new(assignment.Id, assignment.TargetKind, assignment.TargetRunId, assignment.State,
            assignment.CurrentAttempt?.State == RuntimeAssignmentAttemptState.Active,
            assignment.Attempts.Count(attempt => attempt.State == RuntimeAssignmentAttemptState.Suspended),
            assignment.Turns.Select(turn => new Turn(turn.Id, turn.RunId, turn.StepExecutionId)).ToArray(),
            assignment.StepExecutions.Select(step => new Step(step.Id, step.FlowRunId, step.StepDefinitionId)).ToArray(),
            diagnostics, assignment.DeferredBatch is { } batch ? new(batch.Id, batch.Calls.Select(call =>
                new Dispatch(call.Id, call.TurnId, call.ExecutionId, call.StepExecutionId, call.PreparationRunId, call.ToolId,
                    RuntimeToolCallIdentity.FromModelCallId(call.CallId), call.AttemptNumber, call.ExpiredWithoutResult,
                    call.OutcomeCode)).ToArray()) : null);
    }

    private static long? Read(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out var count) && count >= 0 ? count : null;
}
