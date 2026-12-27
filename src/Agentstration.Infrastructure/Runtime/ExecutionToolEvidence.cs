using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

internal static class ExecutionToolEvidence
{
    internal static ExecutionToolMetrics Project(IReadOnlyList<ExecutionToolAttempt> events,
        IReadOnlyList<ExecutionModelObservation> models, bool noTools, RuntimeWorkerAssignment? assignment, string runId)
    {
        var deferredCallIds = DeferredCallIds(assignment, runId);
        var attempts = events.GroupBy(entry => (entry.CallId, entry.InvocationId))
            .Select(group =>
            {
                var latest = group.MaxBy(entry => (entry.Terminal, entry.Sequence, entry.ObservedAt))!;
                return latest.EstimatedResultTokens is >= 0 ? latest : latest with
                { EstimatedResultTokens = group.LastOrDefault(entry => entry.EstimatedResultTokens is >= 0)?.EstimatedResultTokens };
            })
            .Select(attempt => attempt with
            {
                ModelToolCallId = deferredCallIds.TryGetValue((attempt.CallId, attempt.InvocationId), out var modelCallId)
                    ? modelCallId : RuntimeToolCallIdentity.FromModelCallId(attempt.CallId)
            }).ToArray();
        var completed = attempts.Where(attempt => attempt.Terminal).ToLookup(attempt => attempt.ModelToolCallId);
        var following = new Dictionary<(string CallId, string InvocationId), ExecutionModelObservation>();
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
                if (attempt is not null) following.TryAdd((attempt.CallId, attempt.InvocationId), model);
            }
        }

        var estimates = attempts.Select(attempt => attempt.EstimatedResultTokens).OfType<int>().Where(estimate => estimate >= 0).ToArray();
        return new(attempts.Select(attempt => attempt.CallId).Distinct(StringComparer.Ordinal).Count(), attempts.Length,
            attempts.Length > 0 ? ExecutionMetricCoverage.Partial : noTools ? ExecutionMetricCoverage.Complete : ExecutionMetricCoverage.Unavailable,
            estimates.Length == 0 ? null : estimates.Sum(value => (long)value), estimates.Length)
        {
            Attempts = attempts.Select(attempt => attempt with
            { FollowingModelCall = following.GetValueOrDefault((attempt.CallId, attempt.InvocationId)) }).ToArray()
        };
    }

    private static bool SameStep(ExecutionToolAttempt attempt, ExecutionModelObservation model) =>
        attempt.StepExecutionId is { } toolStep && model.StepExecutionId is { } modelStep
            ? toolStep == modelStep : attempt.StepName == model.StepName;

    private static Dictionary<(string CallId, string InvocationId), Guid> DeferredCallIds(RuntimeWorkerAssignment? assignment, string runId)
    {
        if (assignment?.DeferredBatch is not { } batch) return [];
        var turns = assignment.Turns.Where(turn => turn.RunId == runId).Select(turn => turn.Id).ToHashSet();
        return batch.Calls.Where(call => call.ExecutionId is not null && turns.Contains(call.TurnId))
            .ToDictionary(call => (call.Id.ToString("D"), $"awp-deferred:{call.ExecutionId:D}"),
                call => RuntimeToolCallIdentity.FromModelCallId(call.CallId));
    }

}
