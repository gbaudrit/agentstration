using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Flows;

public sealed record FlowModelObservation(string? StepName, FlowModelCall Call, DateTimeOffset CompletedAt)
{
    public long Sequence { get; init; }
}

public static class FlowRunUsageMetrics
{
    public static ExecutionMetricRow? Record(ExecutionMetricCursor cursor, FlowRunEvent entry)
    {
        JsonElement? payload = null;
        switch (entry.Type)
        {
            case FlowRunEventType.ModelCallCompleted:
                try
                {
                    if (FlowModelCall.Read(entry) is { } call)
                        payload = JsonSerializer.SerializeToElement(call, JsonSerializerOptions.Web);
                }
                catch (JsonException)
                {
                    // Preserve the occurrence with no payload so the reader flags missing evidence.
                }
                break;
            case FlowRunEventType.ToolCallStarted:
            case FlowRunEventType.ToolCallGovernanceEvaluated:
            case FlowRunEventType.ToolCallAcquisitionStarted:
            case FlowRunEventType.ToolCallCompleted:
            case FlowRunEventType.ToolCallFailed:
                if (entry.Payload is { ValueKind: JsonValueKind.Object } tool)
                {
                    string? Text(string name) => tool.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString() : null;
                    payload = JsonSerializer.SerializeToElement(new
                    {
                        ToolCallId = Text("ToolCallId"),
                        ModelToolCallId = Text("ModelToolCallId"),
                        InvocationId = Text("InvocationId"),
                        ToolId = Text("ToolId"),
                        ToolNamespace = Text("ToolNamespace"),
                        ToolName = Text("ToolName"),
                        FlowStepId = Text("FlowStepId"),
                        Outcome = Text("Outcome"),
                        EstimatedResultTokens = tool.TryGetProperty("EstimatedResultTokens", out var estimate)
                            && estimate.ValueKind == JsonValueKind.Number && estimate.TryGetInt32(out var count) ? count : (int?)null
                    });
                }
                break;
            case FlowRunEventType.StepRunCompleted:
            case FlowRunEventType.StepRunFailed:
                if (FlowStepRunUsage.ReadFromStepPayload(entry.Payload) is { } usage)
                    payload = JsonSerializer.SerializeToElement(new { usage }, JsonSerializerOptions.Web);
                break;
            case FlowRunEventType.StepProgressChanged:
            case FlowRunEventType.StepOutputDelta:
            case FlowRunEventType.ParticipantTurnStarted:
            case FlowRunEventType.ParticipantTurnCompleted:
                // Only the fact that the step was reached matters for Tool-free proofs.
                if (!cursor.ActiveSteps.Add(entry.StepId)) return null;
                break;
            case FlowRunEventType.StepRunStarted:
            case FlowRunEventType.ExecutionDependencyObserved:
                break;
            default:
                return null;
        }

        return cursor.Add(new FlowRunEvent(entry.ScopeRef, entry.RunId, entry.Sequence, entry.Type, entry.StepId, payload, entry.Timestamp)
        {
            StepExecutionId = entry.StepExecutionId,
            CausalEvidence = entry.CausalEvidence
        });
    }

    public static FlowModelObservation[] ReadModelCalls(IEnumerable<FlowRunEvent> events) => ReadModelCalls(events, out _);

    public static FlowModelObservation[] ReadModelCalls(IEnumerable<FlowRunEvent> events, out bool consistent)
    {
        consistent = true;
        var calls = new Dictionary<Guid, FlowModelObservation>();
        foreach (var entry in events.Where(entry => entry.Type == FlowRunEventType.ModelCallCompleted))
        {
            if (FlowModelCall.Read(entry) is not { Usage: not null, ReceivedToolCallIds: not null } call || call.Id == Guid.Empty)
            {
                consistent = false;
                continue;
            }
            if (calls.TryAdd(call.Id, new(entry.StepId, call, entry.Timestamp) { Sequence = entry.Sequence })) continue;
            var first = calls[call.Id];
            consistent &= first.StepName == entry.StepId && first.Call.ReceivedToolCallIds.SequenceEqual(call.ReceivedToolCallIds)
                && first.Call == call with { ReceivedToolCallIds = first.Call.ReceivedToolCallIds };
        }
        return calls.Values.ToArray();
    }

    // AWP relays can carry a physical ID instead of the step name. Finalization
    // has only this Run's projected events. The live reader can also verify
    // the assignment. Never guess when the two sources disagree.
    public static IReadOnlyList<FlowRunEvent> ResolveRelaySteps(IReadOnlyList<FlowRunEvent> events,
        IEnumerable<(Guid Id, string Name)>? assignedSteps = null)
    {
        ILookup<Guid, string>? steps = null;
        FlowRunEvent[]? resolved = null;
        for (var index = 0; index < events.Count; index++)
        {
            var entry = events[index];
            if (!IsToolActivity(entry.Type) || !Guid.TryParse(entry.StepId, out var id) || id == Guid.Empty) continue;
            var physical = entry.StepExecutionId;
            if (entry.Payload is { ValueKind: JsonValueKind.Object } payload
                && payload.TryGetProperty("FlowStepId", out var value) && value.ValueKind == JsonValueKind.String)
            {
                if (!Guid.TryParse(value.GetString(), out var reported) || reported != id) continue;
                physical ??= reported;
            }
            if (physical != id) continue;

            steps ??= events.Where(item => item.StepExecutionId is not null && item.StepId is not null
                    && item.Type is FlowRunEventType.StepRunStarted or FlowRunEventType.StepRunCompleted or FlowRunEventType.StepRunFailed)
                .Select(item => (Id: item.StepExecutionId!.Value, Name: item.StepId!))
                .Concat(assignedSteps ?? []).Distinct().ToLookup(step => step.Id, step => step.Name);
            if (steps[id].Count() != 1) continue;
            resolved ??= events.ToArray();
            resolved[index] = entry with { StepId = steps[id].Single() };
        }
        return resolved ?? events;
    }

    public static bool ConsistentStepJournal(FlowRun run, IReadOnlyList<FlowRunEvent> events)
    {
        if (run.Steps.Any(step => step.Status is FlowStepRunStatus.NotStarted or FlowStepRunStatus.Skipped
            && (step.StartedAt is not null || step.Attempt > 0 || step.Usage is not null))) return false;
        var reached = run.Steps.Where(step => step.Status is not (FlowStepRunStatus.NotStarted or FlowStepRunStatus.Skipped))
            .Select(step => step.StepName).ToHashSet(StringComparer.Ordinal);
        return events.Where(entry => IsToolActivity(entry.Type) || entry.Type is FlowRunEventType.StepRunStarted or FlowRunEventType.StepRunCompleted
            or FlowRunEventType.StepRunFailed or FlowRunEventType.StepProgressChanged or FlowRunEventType.StepOutputDelta
            or FlowRunEventType.ParticipantTurnStarted or FlowRunEventType.ParticipantTurnCompleted
            or FlowRunEventType.ModelCallCompleted).All(entry => entry.StepId is not null && reached.Contains(entry.StepId));
    }

    public static bool IsToolActivity(FlowRunEventType type) => type is FlowRunEventType.ToolCallStarted
        or FlowRunEventType.ToolCallGovernanceEvaluated or FlowRunEventType.ToolCallAcquisitionStarted
        or FlowRunEventType.ToolCallCompleted or FlowRunEventType.ToolCallFailed;

    public static ExecutionTokenMetrics Project(FlowRun run, IReadOnlyList<FlowRunEvent> events,
        IReadOnlyList<FlowModelObservation> observations, bool journalFullyRead = true) =>
        Project(run, events, observations, journalFullyRead, verifiedNonModelToolSteps: null);

    public static ExecutionTokenMetrics Project(FlowRun run, IReadOnlyList<FlowRunEvent> events,
        IReadOnlyList<FlowModelObservation> observations, bool journalFullyRead, IReadOnlySet<string>? verifiedNonModelToolSteps)
    {
        // An inactive snapshot cannot prove zero when execution evidence contradicts it.
        journalFullyRead &= ConsistentStepJournal(run, events);
        var callsByStep = observations.ToLookup(item => item.StepName);
        var evidenceByStep = events.Where(entry => entry.Type is FlowRunEventType.StepRunStarted
                or FlowRunEventType.StepRunCompleted or FlowRunEventType.StepRunFailed)
            .ToLookup(entry => entry.StepId, entry => (entry.StepExecutionId, entry.Type, Usage:
                entry.Type == FlowRunEventType.StepRunStarted ? null : FlowStepRunUsage.ReadFromStepPayload(entry.Payload)));
        var reachedAgentSteps = run.Steps.Where(step => string.Equals(step.StepType, "agent", StringComparison.OrdinalIgnoreCase)
                && (step.StartedAt is not null || step.Usage is not null || evidenceByStep.Contains(step.StepName)
                    || step.Status is FlowStepRunStatus.Succeeded or FlowStepRunStatus.Failed or FlowStepRunStatus.Cancelled))
            .ToDictionary(step => step.StepName, StringComparer.Ordinal);
        var stepNames = reachedAgentSteps.Keys.Cast<string?>().Concat(callsByStep.Select(group => group.Key)).Distinct();
        var units = new List<ExecutionTokenUnit>();
        foreach (var name in stepNames)
        {
            var step = name is not null && reachedAgentSteps.TryGetValue(name, out var saved) ? saved : null;
            var calls = callsByStep[name].Select(item => item.Call).ToLookup(call => call.StepExecutionId);
            var evidence = evidenceByStep[name].ToLookup(entry => entry.StepExecutionId);
            if (callsByStep.Contains(null) || calls.Contains(null))
            {
                // A model observation without coordinates can overlap any aggregate.
                var measured = calls.SelectMany(group => group).Select(call => call.Usage.ToTokenCounts()).ToArray();
                units.Add(new(measured, null, CallsComplete: false));
                continue;
            }

            var firstUnit = units.Count;
            var ids = evidence.Select(group => group.Key).Where(id => id is not null).Concat(calls.Select(group => group.Key));
            if (step?.UsageStepExecutionId is { } snapshotId) ids = ids.Append(snapshotId);
            var attempts = ids.Distinct().ToArray();
            foreach (var id in attempts)
            {
                var measured = calls[id].Select(call => call.Usage.ToTokenCounts()).ToArray();
                // Keep the first reported counters once. A replay must agree on both usage and outcome.
                var completions = evidence[id].Where(entry => entry.Type != FlowRunEventType.StepRunStarted).Distinct().ToArray();
                var aggregate = completions.Select(entry => entry.Usage).FirstOrDefault(usage => usage is not null);
                var consistent = completions.Length <= 1;
                if (id == step?.UsageStepExecutionId && step?.Usage is { } snapshot)
                {
                    consistent &= aggregate is null || aggregate == snapshot;
                    aggregate ??= snapshot;
                }
                var finished = completions is [{ Type: FlowRunEventType.StepRunCompleted }, ..]
                    || completions.Length == 0 && id == step?.UsageStepExecutionId && step?.Status == FlowStepRunStatus.Succeeded;
                units.Add(new(measured, aggregate?.ToTokenCounts(),
                    CallsComplete: journalFullyRead && finished && consistent && measured.Length > 0, AggregateComplete: finished && consistent));
            }
            // Unidentified snapshots and events may describe the same work as
            // any of the physical executions. Fill only completely absent fields.
            var reported = evidence[null].Select(entry => entry.Usage).FirstOrDefault(usage => usage is not null);
            var fallback = step?.UsageStepExecutionId is null ? step?.Usage : null;
            if (reported is not null || fallback is not null)
            {
                var known = ExecutionTokenMetrics.FromUnits(units.GetRange(firstUnit, units.Count - firstUnit));
                var additional = new ExecutionTokenCounts(
                    known.Input.Value is null ? reported?.InputTokens ?? fallback?.InputTokens : null,
                    known.Output.Value is null ? reported?.OutputTokens ?? fallback?.OutputTokens : null,
                    known.Total.Value is null ? reported?.TotalTokens ?? fallback?.TotalTokens : null);
                units.Add(new([], additional, CallsComplete: false, AggregateComplete: reported is null && attempts.Length == 0
                    && step is { Status: FlowStepRunStatus.Succeeded, Attempt: <= 1 }));
            }
            else if (attempts.Length == 0)
                units.Add(new([], null, CallsComplete: false));
        }

        if (units.Count == 0 && journalFullyRead && (IsDeterministic(run) || IsNonModelCoordinator(run, verifiedNonModelToolSteps)))
            units.Add(new([], null, CallsComplete: true));
        else if (units.All(unit => unit.Calls.Count == 0 && unit.Aggregate is null) && run.TokenUsage.State == FlowRunTokenUsageState.Final
            // A saved zero is a previous conclusion and cannot replace missing evidence.
            && run.TokenUsage.Direct != FlowRunTokenUsageTotal.NoModelCalls)
        {
            var recorded = run.TokenUsage.Direct;
            units.Clear();
            units.Add(new([], new(recorded.InputTokens, recorded.OutputTokens, recorded.TotalTokens), CallsComplete: false,
                AggregateComplete: recorded.Coverage == FlowRunTokenUsageCoverage.Complete));
        }

        if (!journalFullyRead)
            units.Add(new([], null, CallsComplete: false));
        return ExecutionTokenMetrics.FromUnits(units);
    }

    // A coordinator can have zero direct model work while its Tools and children
    // have real, separately observed activity. Never use this as a no-Tools proof.
    private static bool IsNonModelCoordinator(FlowRun run, IReadOnlySet<string>? verifiedNonModelToolSteps)
    {
        if (!run.Status.IsTerminal() || run.Steps.Count == 0 || run.DefinitionSnapshot.Graph is not { } graph
            || run.TokenUsage.Direct is not { InvocationCount: 0, InputTokens: null, OutputTokens: null, TotalTokens: null }
                && run.TokenUsage.Direct != FlowRunTokenUsageTotal.NoModelCalls)
            return false;
        var mappings = graph.Steps.OfType<TransformFlowStepDefinition>().Where(step => step.Function is null)
            .Select(step => step.Name).ToHashSet(StringComparer.Ordinal);
        return run.Steps.All(step => step.Usage is null && (step.Status is FlowStepRunStatus.NotStarted or FlowStepRunStatus.Skipped
            || step.StepType is "input" or "output" or "condition"
            || step.StepType == "flow" && FlowRunRelationships.AttachedChildren(step).Any()
            || step.StepType == "transform" && mappings.Contains(step.StepName)
            || step.StepType == "tool" && verifiedNonModelToolSteps?.Contains(step.StepName) == true));
    }

    public static bool IsDeterministic(FlowRun run) => run.Status.IsTerminal() && (run.AuthorityCoordinated
        || run.Steps.Count > 0 && run.Steps.All(step => step.Status is FlowStepRunStatus.NotStarted or FlowStepRunStatus.Skipped
            || step.StepType is "input" or "output" or "condition"));
}
