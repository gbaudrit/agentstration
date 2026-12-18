using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

public static class RuntimeRunUsageMetrics
{
    public static ExecutionTokenMetrics Project(IEnumerable<RuntimeModelCall> observations, RuntimeWorkerAssignment? assignment,
        RuntimeRunStatus? legacyStatus = null, bool journalFullyRead = true)
    {
        var calls = observations.DistinctBy(call => call.Id).ToLookup(call => call.TurnId);
        var diagnostics = assignment?.ExecutionEvents.Where(entry => entry.Kind == "Diagnostic"
                && entry.RunId == assignment.TargetRunId && entry.StepExecutionId is null && entry.TurnId is not null
                && entry.Payload is { ValueKind: JsonValueKind.Object })
            .GroupBy(entry => entry.TurnId).ToDictionary(group => group.Key!.Value, group => group.Last().Payload!.Value) ?? [];
        var turns = assignment?.Turns.Where(turn => turn.RunId == assignment.TargetRunId && turn.StepExecutionId is null)
            .Select(turn => (Guid?)turn.Id) ?? [];
        var turnIds = turns.Concat(calls.Select(group => group.Key)).Concat(diagnostics.Keys.Select(id => (Guid?)id)).Distinct();
        var units = new List<ExecutionTokenUnit>();
        foreach (var turnId in turnIds)
        {
            var turnCalls = calls[turnId].ToArray();
            var measured = turnCalls.Select(call => Counts(call.Usage)).ToArray();
            // An unscoped call may overlap any Turn aggregate in the same Run.
            if (!calls.Contains(null) && turnId is { } id && diagnostics.TryGetValue(id, out var payload))
            {
                units.Add(new(measured, new(Read(payload, "inputTokens"), Read(payload, "outputTokens"), Read(payload, "totalTokens")),
                    journalFullyRead && turnCalls.Length > 0 && turnCalls.All(call => call.TurnAttemptId is not null),
                    AggregateComplete: true));
            }
            else
            {
                units.Add(new(measured, null, CallsComplete: false));
            }
        }

        if (legacyStatus is not null && units.All(unit => unit.Calls.Count == 0
                && unit.Aggregate is null or { Input: null, Output: null, Total: null }))
        {
            units.Clear();
            units.Add(new([], new(legacyStatus.InputTokens, legacyStatus.OutputTokens, legacyStatus.TotalTokens), CallsComplete: false));
        }
        if (!journalFullyRead)
            units.Add(new([], null, CallsComplete: false));
        return ExecutionTokenMetrics.FromUnits(units);
    }

    public static ExecutionTokenCounts Counts(AgentExecutionUsage usage) =>
        new(usage.InputTokens, usage.OutputTokens, usage.TotalTokens);

    private static long? Read(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out var count) && count >= 0 ? count : null;
}
