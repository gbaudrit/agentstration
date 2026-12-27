using Agentstration.Resources;

namespace Agentstration.Flows;

public sealed record FlowModelObservation(string? StepName, FlowModelCall Call, DateTimeOffset CompletedAt)
{
    public long Sequence { get; init; }
}

public static class FlowRunUsageMetrics
{
    public static FlowModelObservation[] ReadModelCalls(IEnumerable<FlowRunEvent> events) => events
        .Select(entry => (entry.StepId, Call: FlowModelCall.Read(entry), entry.Timestamp, entry.Sequence))
        .Where(entry => entry.Call is not null).DistinctBy(entry => entry.Call!.Id)
        .Select(entry => new FlowModelObservation(entry.StepId, entry.Call!, entry.Timestamp) { Sequence = entry.Sequence }).ToArray();

    public static ExecutionTokenMetrics Project(FlowRun run, IReadOnlyList<FlowRunEvent> events,
        IReadOnlyList<FlowModelObservation> observations, bool journalFullyRead = true) =>
        Project(run, events, observations, journalFullyRead, verifiedNonModelToolSteps: null);

    public static ExecutionTokenMetrics Project(FlowRun run, IReadOnlyList<FlowRunEvent> events,
        IReadOnlyList<FlowModelObservation> observations, bool journalFullyRead, IReadOnlySet<string>? verifiedNonModelToolSteps)
    {
        var callsByStep = observations.ToLookup(item => item.StepName);
        var evidenceByStep = events.Where(entry => entry.StepExecutionId is not null
                && entry.Type is FlowRunEventType.StepRunStarted or FlowRunEventType.StepRunCompleted or FlowRunEventType.StepRunFailed)
            .ToLookup(entry => entry.StepId);
        var reachedAgentSteps = run.Steps.Where(step => string.Equals(step.StepType, "agent", StringComparison.OrdinalIgnoreCase)
                && (step.StartedAt is not null || step.Status is FlowStepRunStatus.Succeeded or FlowStepRunStatus.Failed or FlowStepRunStatus.Cancelled))
            .ToDictionary(step => step.StepName, StringComparer.Ordinal);
        var stepNames = reachedAgentSteps.Keys.Cast<string?>().Concat(callsByStep.Select(group => group.Key)).Distinct();
        var units = new List<ExecutionTokenUnit>();
        foreach (var name in stepNames)
        {
            var step = name is not null && reachedAgentSteps.TryGetValue(name, out var saved) ? saved : null;
            var calls = callsByStep[name].Select(item => item.Call).ToLookup(call => call.StepExecutionId);
            var evidence = evidenceByStep[name].ToLookup(entry => entry.StepExecutionId);
            if (callsByStep.Contains(null) || calls.Contains(null) || step is { Usage: not null, UsageStepExecutionId: null })
            {
                var measured = calls.SelectMany(group => group).Select(call => call.Usage.ToTokenCounts()).ToArray();
                // Without coordinates, the step snapshot and the journal can overlap.
                var fallback = measured.Length == 0 && !callsByStep.Contains(null) ? step?.Usage?.ToTokenCounts() : null;
                units.Add(new(measured, fallback, CallsComplete: false,
                    AggregateComplete: step is { Status: FlowStepRunStatus.Succeeded, Attempt: <= 1 }));
                continue;
            }

            var ids = evidence.Select(group => group.Key).Concat(calls.Select(group => group.Key));
            if (step?.UsageStepExecutionId is { } snapshotId) ids = ids.Append(snapshotId);
            var attempts = ids.Distinct().ToArray();
            foreach (var id in attempts)
            {
                var measured = calls[id].Select(call => call.Usage.ToTokenCounts()).ToArray();
                var completion = evidence[id].LastOrDefault(entry => entry.Type is FlowRunEventType.StepRunCompleted or FlowRunEventType.StepRunFailed);
                var aggregate = completion is null ? null : FlowStepRunUsage.ReadFromStepPayload(completion.Payload);
                if (aggregate is null && id == step?.UsageStepExecutionId) aggregate = step?.Usage;
                var finished = completion?.Type == FlowRunEventType.StepRunCompleted
                    || completion is null && id == step?.UsageStepExecutionId && step?.Status == FlowStepRunStatus.Succeeded;
                units.Add(new(measured, aggregate?.ToTokenCounts(),
                    CallsComplete: journalFullyRead && finished && measured.Length > 0, AggregateComplete: finished));
            }
            if (attempts.Length == 0)
                units.Add(new([], null, CallsComplete: false));
        }

        if (units.Count == 0 && journalFullyRead && (IsDeterministic(run) || IsNonModelCoordinator(run, verifiedNonModelToolSteps)))
            units.Add(new([], null, CallsComplete: true));
        else if (units.All(unit => unit.Calls.Count == 0 && unit.Aggregate is null) && run.TokenUsage.State == FlowRunTokenUsageState.Final)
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
            || run.TokenUsage.Direct is not { InvocationCount: 0, InputTokens: null, OutputTokens: null, TotalTokens: null })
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
