using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

public static class RuntimeRunUsageMetrics
{
    // Whitelist measurement metadata. Never copy messages, Tool arguments,
    // captured responses, errors or governance payloads to the projection.
    public static ExecutionMetricRow? Record(ExecutionMetricCursor cursor, RuntimeRunEvent entry)
    {
        if (entry.ToolCall is null && entry.DeferredTool is null && entry.Kind is not
            (RuntimeRunEventKind.ModelCallCompleted or RuntimeRunEventKind.ExecutionDependencyObserved
            or RuntimeRunEventKind.ToolCallStarted or RuntimeRunEventKind.ToolCallGovernanceEvaluated
            or RuntimeRunEventKind.ToolCallAcquisitionStarted or RuntimeRunEventKind.ToolCallCompleted
            or RuntimeRunEventKind.ToolCallFailed)) return null;

        return cursor.Add(new RuntimeRunEvent
        {
            ScopeRef = entry.ScopeRef,
            RunId = entry.RunId,
            Sequence = entry.Sequence,
            EventId = entry.EventId,
            Timestamp = entry.Timestamp,
            Kind = entry.Kind,
            ModelCall = entry.ModelCall,
            DeferredTool = entry.DeferredTool,
            CausalEvidence = entry.CausalEvidence,
            ToolCall = entry.ToolCall is not { } call ? null : new()
            {
                Id = call.Id,
                InvocationId = call.InvocationId,
                ToolId = call.ToolId,
                Name = call.Name,
                State = call.State,
                Attempt = call.Attempt,
                StartedAt = call.StartedAt,
                CompletedAt = call.CompletedAt,
                EstimatedResultTokens = call.EstimatedResultTokens,
                ModelToolCallId = call.ModelToolCallId
            }
        });
    }

    public static RuntimeRunEvent[] ReadModelCalls(IEnumerable<RuntimeRunEvent> observations, out bool consistent)
    {
        consistent = true;
        var calls = new Dictionary<Guid, RuntimeRunEvent>();
        foreach (var entry in observations.Where(entry => entry.Kind == RuntimeRunEventKind.ModelCallCompleted))
        {
            if (entry.ModelCall is not { Usage: not null, ReceivedToolCallIds: not null, RequestedToolCallIds: not null } call || call.Id == Guid.Empty)
            {
                consistent = false;
                continue;
            }
            if (calls.TryAdd(call.Id, entry)) continue;
            var first = calls[call.Id].ModelCall!;
            consistent &= first.RequestedToolCallIds.SequenceEqual(call.RequestedToolCallIds)
                && first.ReceivedToolCallIds.SequenceEqual(call.ReceivedToolCallIds)
                && first == call with { ReceivedToolCallIds = first.ReceivedToolCallIds, RequestedToolCallIds = first.RequestedToolCallIds };
        }
        return calls.Values.ToArray();
    }

    public static ExecutionTokenMetrics Project(IEnumerable<RuntimeModelCall> observations, RuntimeWorkerAssignment? assignment,
        RuntimeRunStatus? legacyStatus = null, bool journalFullyRead = true) =>
        ProjectMetrics(observations, assignment is null ? null : RuntimeAssignmentMetrics.From(assignment), legacyStatus, journalFullyRead);

    public static ExecutionTokenMetrics ProjectMetrics(IEnumerable<RuntimeModelCall> observations, RuntimeAssignmentMetrics? assignment,
        RuntimeRunStatus? legacyStatus, bool journalFullyRead)
    {
        var calls = observations.DistinctBy(call => call.Id).ToLookup(call => call.TurnId);
        var diagnostics = assignment?.Diagnostics;
        var turns = assignment?.Turns.Where(turn => turn.RunId == assignment.TargetRunId && turn.StepExecutionId is null)
            .Select(turn => (Guid?)turn.Id) ?? [];
        var turnIds = turns.Concat(calls.Select(group => group.Key)).Concat(diagnostics?.Keys.Select(id => (Guid?)id) ?? []).Distinct();
        var units = new List<ExecutionTokenUnit>();
        foreach (var turnId in turnIds)
        {
            var turnCalls = calls[turnId].ToArray();
            var measured = turnCalls.Select(call => Counts(call.Usage)).ToArray();
            // An unscoped call may overlap any Turn aggregate in the same Run.
            if (!calls.Contains(null) && turnId is { } id && diagnostics is not null && diagnostics.TryGetValue(id, out var aggregate))
            {
                units.Add(new(measured, aggregate,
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
}
