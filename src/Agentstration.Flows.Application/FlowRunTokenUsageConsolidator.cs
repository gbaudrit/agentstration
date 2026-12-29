using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public interface IFlowRunModelEvidence
{
    Task<bool> ProvesNoCallsAsync(FlowRun run, IReadOnlyList<FlowRunEvent> events, CancellationToken cancellationToken);
}

public sealed class FlowRunTokenUsageConsolidator(IFlowRepository repository, IFlowRunModelEvidence? evidence = null)
{
    public async Task<FlowRunTokenUsage> FinalizeAsync(FlowRun run, CancellationToken cancellationToken)
    {
        var (events, complete) = await repository.ReadMetricsExactAsync(run.ExecutionScopeRef, run.Id, cancellationToken);
        events = FlowRunUsageMetrics.ResolveRelaySteps(events);
        var observations = FlowRunUsageMetrics.ReadModelCalls(events, out var consistent);
        var callsByStep = observations.GroupBy(item => item.StepName ?? string.Empty, StringComparer.Ordinal).ToArray();
        var recordedSteps = callsByStep.Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        // Preserve the logical step counters even when only the journal retained usage.
        // Project below accounts for distinct physical executions and conflicting replays.
        var completions = events.Where(entry => entry.Type is FlowRunEventType.StepRunCompleted or FlowRunEventType.StepRunFailed)
            .ToLookup(entry => entry.StepId, entry => FlowStepRunUsage.ReadFromStepPayload(entry.Payload));
        var legacy = Combine([
            AggregateSteps(run.Steps.Where(step => !recordedSteps.Contains(step.StepName))
                .Select(step => step.Usage is null && completions[step.StepName].FirstOrDefault(usage => usage is not null) is { } reported
                    ? step with { Usage = reported } : step).ToArray()),
            .. callsByStep.Select(group => AggregateCalls(group.Select(item => item.Call.Usage).ToArray()))]);
        var normalized = FlowRunUsageMetrics.Project(run, events, observations, complete && consistent);
        var provenZero = legacy.InvocationCount == 0 && observations.Length == 0 && complete && consistent
            && run.Status.IsTerminal() && (evidence is null
                ? normalized.ModelCallCoverage == ExecutionMetricCoverage.Complete
                : await evidence.ProvesNoCallsAsync(run, events, cancellationToken));
        // An inactive step can still have a reported aggregate. Preserve that
        // evidence even when the logical invocation counter is zero.
        var direct = normalized.ModelCallCoverage == ExecutionMetricCoverage.Complete
            && normalized.ObservedModelCalls == 0 ? legacy : legacy with
            {
                InputTokens = normalized.Input.Value,
                OutputTokens = normalized.Output.Value,
                TotalTokens = normalized.Total.Value
            };
        if (provenZero) direct = FlowRunTokenUsageTotal.NoModelCalls;
        else if (normalized.Input.Coverage == ExecutionMetricCoverage.Partial
            || normalized.Output.Coverage == ExecutionMetricCoverage.Partial
            || normalized.Total.Coverage == ExecutionMetricCoverage.Partial)
            direct = direct with { Coverage = FlowRunTokenUsageCoverage.Partial };
        var childTotals = new List<FlowRunTokenUsageTotal>();
        var state = FlowRunTokenUsageState.Final;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in run.Steps)
            foreach (var childRunId in FlowRunRelationships.AttachedChildren(step))
            {
                if (visited.Contains(childRunId)) continue;
                var child = await repository.GetRunAsync(run.Scope, childRunId, cancellationToken);
                if (run.AuthorityCoordinated && (child is null || child.Value.TokenUsage.State != FlowRunTokenUsageState.Final
                    || !child.Value.Status.IsTerminal() || !FlowRunRelationships.IsAttachedChild(run, step.StepName, child.Value)))
                {
                    state = FlowRunTokenUsageState.Collecting;
                    continue;
                }
                if (child is null || !FlowRunRelationships.IsAttachedChild(run, step.StepName, child.Value))
                    throw new FlowValidationException("flow_token_usage_child_invalid",
                        $"Child Flow Run '{childRunId}' does not match the execution hierarchy.");
                if (!child.Value.Status.IsTerminal() || child.Value.TokenUsage.State != FlowRunTokenUsageState.Final)
                    throw new FlowValidationException("flow_token_usage_child_not_final",
                        $"Child Flow Run '{childRunId}' must have final token usage before its parent can become terminal.");
                visited.Add(childRunId);
                childTotals.Add(child.Value.TokenUsage.Inclusive);
            }

        // A proven empty contribution cannot supply missing provider fields for
        // another Run. Only publish an inclusive zero when every part proves it.
        var parts = childTotals.Prepend(direct).Where(part => part != FlowRunTokenUsageTotal.NoModelCalls).ToArray();
        var inclusive = parts.Length == 0 && state == FlowRunTokenUsageState.Final
            ? FlowRunTokenUsageTotal.NoModelCalls : Combine(parts);
        // Combine counts reported agent invocations. A Run with no known
        // invocations can still leave the inclusive measurement incomplete.
        if (inclusive.Coverage == FlowRunTokenUsageCoverage.Complete && (state == FlowRunTokenUsageState.Collecting
            || parts.Any(part => part.Coverage != FlowRunTokenUsageCoverage.Complete)))
            inclusive = inclusive with { Coverage = FlowRunTokenUsageCoverage.Partial };
        return new(state, direct, inclusive);
    }

    private static FlowRunTokenUsageTotal AggregateCalls(IReadOnlyList<FlowStepRunUsage> calls)
    {
        var input = Sum(calls.Select(call => (long?)call.InputTokens));
        var output = Sum(calls.Select(call => (long?)call.OutputTokens));
        var total = Sum(calls.Select(call => (long?)call.TotalTokens));
        var reported = input is not null || output is not null || total is not null ? 1 : 0;
        var complete = calls.All(call => call is { InputTokens: not null, OutputTokens: not null, TotalTokens: not null });
        return new(input, output, total, Coverage(1, reported, complete), reported, 1);
    }

    private static FlowRunTokenUsageTotal AggregateSteps(IReadOnlyList<FlowStepRun> steps)
    {
        var invocations = steps
            .Where(step => string.Equals(step.StepType, "agent", StringComparison.OrdinalIgnoreCase)
                && step.Status is FlowStepRunStatus.Succeeded or FlowStepRunStatus.Failed or FlowStepRunStatus.Cancelled)
            .ToArray();
        var reported = invocations.Count(step => step.Usage is
        { InputTokens: not null } or { OutputTokens: not null } or { TotalTokens: not null });
        var complete = invocations.Count(step => step.Usage is
        { InputTokens: not null, OutputTokens: not null, TotalTokens: not null });
        return new(
            Sum(invocations.Select(step => (long?)step.Usage?.InputTokens)),
            Sum(invocations.Select(step => (long?)step.Usage?.OutputTokens)),
            Sum(invocations.Select(step => (long?)step.Usage?.TotalTokens)),
            Coverage(invocations.Length, reported, complete == invocations.Length),
            reported,
            invocations.Length);
    }

    private static FlowRunTokenUsageTotal Combine(IReadOnlyList<FlowRunTokenUsageTotal> totals)
    {
        var invocationCount = totals.Sum(total => total.InvocationCount);
        var reported = totals.Sum(total => total.ReportedInvocationCount);
        var complete = totals.Where(total => total.InvocationCount > 0)
            .All(total => total.Coverage == FlowRunTokenUsageCoverage.Complete);
        return new(
            Sum(totals.Select(total => total.InputTokens)),
            Sum(totals.Select(total => total.OutputTokens)),
            Sum(totals.Select(total => total.TotalTokens)),
            totals.Any(total => total.Coverage == FlowRunTokenUsageCoverage.Partial)
                ? FlowRunTokenUsageCoverage.Partial
                : Coverage(invocationCount, reported, complete),
            reported,
            invocationCount);
    }

    private static long? Sum(IEnumerable<long?> values)
    {
        var known = values.Where(value => value is not null).Select(value => value!.Value).ToArray();
        return known.Length == 0 ? null : known.Sum();
    }

    private static FlowRunTokenUsageCoverage Coverage(int invocations, int reported, bool complete) =>
        invocations == 0 || reported == 0
            ? FlowRunTokenUsageCoverage.Unavailable
            : complete
                ? FlowRunTokenUsageCoverage.Complete
                : FlowRunTokenUsageCoverage.Partial;
}
