using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

internal static class ExecutionToolEvidence
{
    internal static ExecutionToolMetrics Project(IReadOnlyList<ExecutionToolAttempt> events,
        IReadOnlyList<ExecutionModelObservation> models, RuntimeAssignmentMetrics? assignment, string runId,
        bool finalJournal, FlowRun? flow, IEnumerable<ExecutionCausalEvidence> dependencies)
    {
        var turns = assignment?.Turns.Where(turn => turn.RunId == runId).Select(turn => turn.Id).ToHashSet() ?? [];
        var deferred = DeferredCalls(assignment, runId, turns);
        var deferredCallIds = deferred.Where(call => call.PreparationRunId is null && turns.Contains(call.TurnId))
            .ToLookup(call => (call.Id.ToString("D"), $"awp-deferred:{call.ExecutionId:D}"));
        // Retain the original sequence for replayed results. A replay after the
        // consuming model call must not move its result past that call.
        var groups = events.DistinctBy(entry => entry with { Sequence = 0 })
            .GroupBy(entry => (entry.StepName, entry.CallId, entry.InvocationId)).ToArray();
        // Keep historical result estimates independent of whether the identity
        // is usable for call counting.
        var results = groups
            .Select(group =>
            {
                var latest = group.MaxBy(entry => (entry.Terminal, entry.Sequence, entry.ObservedAt))!;
                return latest.EstimatedResultTokens is >= 0 ? latest : latest with
                { EstimatedResultTokens = group.LastOrDefault(entry => entry.EstimatedResultTokens is >= 0)?.EstimatedResultTokens };
            }).ToArray();
        var attempts = results.Where(entry => !string.IsNullOrWhiteSpace(entry.CallId)
                && !string.IsNullOrWhiteSpace(entry.InvocationId))
            .Select(attempt => attempt with
            {
                ModelToolCallId = attempt.ModelToolCallId
                    ?? deferredCallIds[(attempt.CallId, attempt.InvocationId)].FirstOrDefault()?.ModelToolCallId
                    ?? RuntimeToolCallIdentity.FromModelCallId(attempt.CallId)
            }).ToArray();
        var completed = attempts.Where(attempt => attempt.Terminal).ToLookup(attempt => attempt.ModelToolCallId);
        var following = new Dictionary<ExecutionToolAttempt, ExecutionModelObservation>();
        foreach (var model in models.OrderBy(call => call.StartedAt).ThenBy(call => call.Sequence).ThenBy(call => call.Id))
        {
            foreach (var callId in model.ReceivedToolCallIds)
            {
                // A provider can reuse a call ID. Use the latest completed attempt in the same step
                // and keep only the first model call that received that attempt's result.
                var attempt = completed[callId]
                    .Where(attempt => SameStep(attempt, model) && attempt.ObservedAt <= model.StartedAt
                        && (attempt.Sequence == 0 || model.Sequence == 0 || attempt.Sequence < model.Sequence))
                    .MaxBy(attempt => (attempt.ObservedAt, attempt.Sequence));
                if (attempt is not null) following.TryAdd(attempt, model);
            }
        }

        var estimates = results.Select(attempt => attempt.EstimatedResultTokens).OfType<int>().Where(estimate => estimate >= 0).ToArray();
        var calls = attempts.ToLookup(attempt => attempt.LogicalCall);
        // Validate dispatches against recorded identities before display fallbacks.
        var invocations = results.ToLookup(attempt => attempt.InvocationId, StringComparer.Ordinal);
        var complete = finalJournal && attempts.Length == groups.Length && groups.All(Reconciled)
            && calls.All(call => call.Select(entry => (entry.ToolId, entry.ToolNamespace)).Distinct().Count() == 1)
            && attempts.DistinctBy(attempt => (attempt.StepName, attempt.InvocationId)).Count() == attempts.Length
            && dependencies.All(fact => invocations[fact.OperationId].Count() == 1)
            && DispatchesAccountedFor(assignment, runId, deferred, invocations, flow is not null)
            && (flow is null ? MatchesStatus(events, calls) : RelaysHaveParents(attempts) && MatchesFlow(flow, attempts, models));
        var coverage = complete ? ExecutionMetricCoverage.Complete
            : attempts.Length > 0 ? ExecutionMetricCoverage.Partial : ExecutionMetricCoverage.Unavailable;
        var measured = coverage != ExecutionMetricCoverage.Unavailable;
        return new(measured ? calls.Count : null, measured ? attempts.Length : null, coverage,
            estimates.Length == 0 ? null : estimates.Sum(value => (long)value), estimates.Length)
        {
            Attempts = attempts.Select(attempt => attempt with
            { FollowingModelCall = following.GetValueOrDefault(attempt) }).ToArray()
        };
    }

    // The governed pipeline awaits the owning sink before dispatch. A terminal write
    // can still fail, and a snapshot or a governance trace cannot replace either fact.
    private static bool Reconciled(IEnumerable<ExecutionToolAttempt> group)
    {
        var facts = group.Where(entry => entry.Fact != ToolFact.Snapshot).ToArray();
        if (facts.Length < 2 || facts[0].Fact != ToolFact.Started || facts[^1].Fact != ToolFact.Finished
            || !facts[^1].Terminal || facts[^1].ObservedAt < facts[0].ObservedAt
            || facts.Skip(1).SkipLast(1).Any(entry => entry.Fact != ToolFact.Intermediate))
            return false;

        var start = facts[0];
        return !string.IsNullOrWhiteSpace(start.ToolId) && facts.All(entry =>
            entry.ToolId == start.ToolId && entry.ToolNamespace == start.ToolNamespace
            && entry.StepName == start.StepName && entry.StepExecutionId == start.StepExecutionId
            && entry.ModelToolCallId == start.ModelToolCallId
            && entry.AttemptNumber == start.AttemptNumber && entry.StartedAt == start.StartedAt);
    }

    // Runtime updates the latest attempt and its counter before appending each
    // event. Require the complete numbered history, including superseded attempts.
    private static bool MatchesStatus(IReadOnlyList<ExecutionToolAttempt> events,
        ILookup<(string? Step, string CallId), ExecutionToolAttempt> calls)
    {
        var snapshots = events.Where(entry => entry.Fact == ToolFact.Snapshot).ToLookup(entry => entry.LogicalCall);
        if (calls.Count == 0 || snapshots.Count != calls.Count) return false;
        foreach (var call in calls)
        {
            var history = call.OrderBy(entry => entry.AttemptNumber).ToArray();
            if (snapshots[call.Key].Count() != 1 || history.Where((entry, index) => entry.AttemptNumber != index + 1).Any())
                return false;
            var latest = history[^1];
            var snapshot = snapshots[call.Key].Single();
            if (!snapshot.Terminal || snapshot.AttemptNumber != history.Length || snapshot.InvocationId != latest.InvocationId
                || snapshot.ToolId != latest.ToolId || snapshot.Outcome != latest.Outcome
                || snapshot.StartedAt != latest.StartedAt || snapshot.ObservedAt != latest.ObservedAt)
                return false;
        }
        return true;
    }

    // ToolRelayExecutor extends both parent identities with the same suffix.
    // The logical call alone cannot identify which physical retry owned a relay.
    private static bool RelaysHaveParents(ExecutionToolAttempt[] attempts)
    {
        const string marker = ":relay:";
        var keys = attempts.Select(item => (item.StepName, item.StepExecutionId, item.CallId, item.InvocationId)).ToHashSet();
        foreach (var item in attempts)
        {
            var call = item.CallId.LastIndexOf(marker, StringComparison.Ordinal);
            var invocation = item.InvocationId.LastIndexOf(marker, StringComparison.Ordinal);
            if (call < 0 && invocation < 0) continue;
            if (call <= 0 || invocation <= 0 || call + marker.Length == item.CallId.Length
                || !item.CallId.AsSpan(call).SequenceEqual(item.InvocationId.AsSpan(invocation))
                || !keys.Contains((item.StepName, item.StepExecutionId, item.CallId[..call], item.InvocationId[..invocation])))
                return false;
        }
        return true;
    }

    private static bool MatchesFlow(FlowRun run, ExecutionToolAttempt[] attempts,
        IReadOnlyList<ExecutionModelObservation> models)
    {
        // Content-access operations execute outside the governed lifecycle sink.
        if (run.ArtifactProcessing is { ContentAccess: true }) return false;
        if (attempts.Length == 0)
            return models.Count == 0 && FlowRunUsageMetrics.IsDeterministic(run)
                && run.Steps.All(step => step.Tools.Count == 0 && step.ToolRoute is null
                    && (step.StepType is "input" or "output" or "condition"
                        || step.Status is FlowStepRunStatus.NotStarted or FlowStepRunStatus.Skipped
                        || run.AuthorityCoordinated && step.StepType is not ("tool" or "toolRoute" or "agent")));

        var byStep = attempts.ToLookup(entry => entry.StepName);
        var pinned = run.DefinitionSnapshot.Graph?.Steps.OfType<ToolFlowStepDefinition>().ToLookup(step => step.Name);
        var reached = run.Steps.Where(step => step.Status is not (FlowStepRunStatus.NotStarted or FlowStepRunStatus.Skipped)).ToArray();
        var names = reached.Where(step => step.StepType is "agent" or "tool" or "toolRoute")
            .Select(step => step.StepName).ToHashSet(StringComparer.Ordinal);
        if (byStep.Any(group => group.Key is null || !names.Contains(group.Key))) return false;
        foreach (var step in reached)
        {
            var observed = byStep[step.StepName];
            if (step.StepType is "tool" or "toolRoute")
            {
                if (!MatchesDirectTool(run, step, pinned?[step.StepName].FirstOrDefault()?.Tool, observed))
                    return false;
            }
            else if (step.Tools.Any(tool => !observed.Any(entry => entry.ToolId == tool || $"{entry.ToolNamespace}/{entry.ToolId}" == tool)))
                return false;
        }
        return true;
    }

    private static bool MatchesDirectTool(FlowRun run, FlowStepRun step, FlowToolReference? pinned,
        IEnumerable<ExecutionToolAttempt> observed)
    {
        // The direct call owns the numbered invocations. Relay successes and
        // retries are separate calls, even if a relay targets the same Tool.
        var id = $"flow:{run.Id}:step:{step.StepName}";
        // GroupBy preserves first appearance. A late replay must not reorder retries.
        var direct = observed.Where(entry => entry.CallId == id).ToArray();
        var relayPrefix = $"{id}:relay:";
        if (direct.Length != Math.Max(1, step.Attempt)
            || direct.Where((entry, index) => entry.InvocationId != $"{id}:attempt:{index + 1}").Any()
            || observed.Any(entry => entry.CallId != id && !entry.CallId.StartsWith(relayPrefix, StringComparison.Ordinal)))
            return false;
        var first = direct[0];
        var ns = first.ToolNamespace ?? ResourceNamespace.DefaultValue;
        return (pinned is null || first.ToolId == pinned.ResourceId && ns == pinned.ResolveNamespace(run.FlowId.Namespace).Value)
            && (step.ToolRoute is not { } route || first.ToolId == route.ToolName && ns == route.ToolNamespace.Value)
            && step.Tools.All(tool => tool == first.ToolId || tool == $"{ns}/{first.ToolId}")
            && (step.Status != FlowStepRunStatus.Succeeded || direct[^1].Outcome == "succeeded");
    }

    private static bool DispatchesAccountedFor(RuntimeAssignmentMetrics? assignment, string runId,
        RuntimeAssignmentMetrics.Dispatch[] deferred, ILookup<string, ExecutionToolAttempt> invocations, bool isFlow)
    {
        if (assignment?.TargetRunId == runId && (assignment.ActiveAttempt
            || assignment.State is RuntimeAssignmentState.Assigned or RuntimeAssignmentState.Pending or RuntimeAssignmentState.WaitingForTool))
            return false;
        // A Flow has no batch result journal. Each suspension replaces the
        // previous batch, so only one suspension can be reconciled here.
        if (isFlow)
        {
            if (assignment is not null && assignment.Suspensions > (assignment.DeferredBatch is null ? 0 : 1))
                return false;

            // Check the reverse direction too. A denied or undispatched work item
            // has no ExecutionId and cannot account for an observed invocation.
            // Relay children inherit the invocation prefix but are not dispatches.
            var dispatched = deferred.ToLookup(call => $"awp-deferred:{call.ExecutionId:D}", StringComparer.Ordinal);
            foreach (var group in invocations)
            {
                if (!group.Key.StartsWith("awp-deferred:", StringComparison.Ordinal)
                    || group.Key.Contains(":relay:", StringComparison.Ordinal)) continue;
                if (group.Count() != 1) return false;
                var entry = group.Single();
                if (dispatched[group.Key].Count() != 1 && deferred.Count(call =>
                        call.AttemptNumber > 1 && MatchesDispatch(call, entry)) != 1)
                    return false;
            }
        }

        // An approval without a dispatch is not an attempt. A lost lease or an
        // unrecorded dispatch leaves the history uncertain even on a final Run.
        return deferred.All(call => !call.ExpiredWithoutResult && call.OutcomeCode != "deferred_tool_outcome_uncertain"
            && !PrecludesDispatch(call.OutcomeCode) && call.AttemptNumber > 0
            && invocations[$"awp-deferred:{call.ExecutionId:D}"].Any(entry => MatchesDispatch(call, entry))
            && (call.AttemptNumber == 1 || invocations.Where(group => group.Key.StartsWith("awp-deferred:", StringComparison.Ordinal)
                    && !group.Key.Contains(":relay:", StringComparison.Ordinal))
                .SelectMany(group => group).Count(entry => MatchesDispatch(call, entry)) == call.AttemptNumber));
    }

    internal static bool PrecludesDispatch(string? outcome) =>
        outcome is "deferred_tool_approval_denied" or "deferred_tool_approval_expired"
            or "deferred_tool_run_timeout" or "deferred_tool_total_timeout";

    private static bool MatchesDispatch(RuntimeAssignmentMetrics.Dispatch work, ExecutionToolAttempt entry)
    {
        if (work.StepExecutionId is { } step && step != entry.StepExecutionId) return false;
        return MatchesIdentity(work.Id, work.ToolId, work.ModelToolCallId, entry);
    }

    internal static bool MatchesIdentity(Guid workId, string toolId, Guid? modelToolCallId, ExecutionToolAttempt entry)
    {
        if (entry.ModelToolCallId is { } recorded && recorded != modelToolCallId) return false;
        // Bound exposures carry the admission ID on the work and the canonical Tool on the event.
        const string prefix = "exposure-";
        var exposure = toolId.Length == prefix.Length + 64 && toolId.StartsWith(prefix, StringComparison.Ordinal)
            && toolId.Skip(prefix.Length).All(char.IsAsciiHexDigitLower);
        return (exposure || toolId == entry.ToolId)
            && (entry.CallId == workId.ToString("D")
                || modelToolCallId is { } id && (exposure || entry.ModelToolCallId == id) && entry.CallId == id.ToString("D"));
    }

    private static bool SameStep(ExecutionToolAttempt attempt, ExecutionModelObservation model) =>
        attempt.StepExecutionId is { } toolStep && model.StepExecutionId is { } modelStep
            ? toolStep == modelStep : attempt.StepName == model.StepName;

    private static RuntimeAssignmentMetrics.Dispatch[] DeferredCalls(RuntimeAssignmentMetrics? assignment, string runId, HashSet<Guid> turns)
    {
        if (assignment?.DeferredBatch is not { } batch) return [];
        var directAgent = assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun && assignment.TargetRunId == runId;
        return batch.Calls.Where(call => call.ExecutionId is not null
            && (call.PreparationRunId is { } owner ? owner == runId : directAgent || turns.Contains(call.TurnId))).ToArray();
    }
}
