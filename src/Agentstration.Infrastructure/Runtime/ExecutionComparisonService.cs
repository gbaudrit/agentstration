using Agentstration.Api.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

public sealed class ExecutionComparisonService(ExecutionMetricsQueryService reader)
{
    private const int MaxEvidenceItems = 50;

    public async Task<ExecutionComparisonResult> CompareAsync(ExecutionComparisonRequest request, CancellationToken token)
    {
        if (request.Runs is not { Count: >= 2 and <= ExecutionComparisonRequest.MaxRuns } selection
            || request.BaselineIndex is not { } baseline || baseline < 0 || baseline >= selection.Count)
            return new(null, ExecutionComparisonError.InvalidSelection);

        var references = new ExecutionRunReference[selection.Count];
        for (var index = 0; index < selection.Count; index++)
        {
            if (!TryReference(selection[index], out references[index])) return new(null, ExecutionComparisonError.InvalidSelection);
        }
        if (references.Distinct().Count() != references.Length) return new(null, ExecutionComparisonError.DuplicateReference);

        // Keep the response in request order and check access before returning any run status.
        var cache = new Dictionary<ExecutionRunReference, ExecutionUsageNode?>();
        var roots = new List<ExecutionUsageNode>(selection.Count);
        foreach (var reference in references)
        {
            var node = await ReadVisibleAsync(reference, token);
            if (node is null) return new(null, ExecutionComparisonError.RunNotFound);
            cache.TryAdd(node.Direct.Reference, node);
            roots.Add(node);
        }

        if (cache.Count != roots.Count) return new(null, ExecutionComparisonError.DuplicateReference);
        if (roots.Any(root => root.Direct.State != ExecutionMetricsState.Final)) return new(null, ExecutionComparisonError.RunNotTerminal);

        var remainingDependencyReads = ExecutionUsageRollup.MaxDependencyReads;
        var measurements = new List<Measurement>(roots.Count);
        foreach (var root in roots)
        {
            var limitReached = false;
            var metrics = await ExecutionUsageRollup.ReadAsync(root, LoadAsync, token);
            var all = metrics.Dependencies.Select(edge => edge.Child).Append(root.Direct.Reference).ToHashSet();
            var preparation = ExecutionUsageRollup.PreparationDescendants(metrics.Dependencies,
                metrics.Dependencies.ToLookup(edge => edge.Parent), root.Direct.Reference);
            measurements.Add(new(metrics, limitReached, all, Models([root.Direct.Reference]), Models(all), Models(preparation),
                all.SelectMany(reference => cache[reference]!.Direct.ModelCalls.Select(call => call.Id)).ToHashSet()));

            async Task<ExecutionUsageNode?> LoadAsync(ExecutionRunReference reference, CancellationToken cancellationToken)
            {
                if (cache.TryGetValue(reference, out var node)) return node;
                if (remainingDependencyReads == 0)
                {
                    limitReached = true;
                    return null;
                }
                remainingDependencyReads--;
                node = await ReadVisibleAsync(reference, cancellationToken);
                cache.Add(reference, node);
                return node;
            }
        }

        var rows = measurements.Select((measurement, index) => Project(measurement,
            index == baseline ? null : measurements[baseline])).ToArray();
        return new(new(ResourceApiVersions.CoreV1, baseline, rows, Overlaps(measurements)));

        HashSet<ModelIdentity> Models(IEnumerable<ExecutionRunReference> runs) => runs
            .SelectMany(reference => cache[reference]!.Direct.Models)
            .Select(model => new ModelIdentity(model.Model, model.ProviderContribution, model.ModelProfile)).ToHashSet();
    }

    private async Task<ExecutionUsageNode?> ReadVisibleAsync(ExecutionRunReference reference, CancellationToken token)
    {
        try { return await reader.ReadAsync(reference, includeCausality: true, token); }
        catch (Exception exception) when (exception is UnauthorizedAccessException or RuntimeRunValidationException
            or RuntimeRunNotFoundException or FlowValidationException or FlowRunNotFoundException)
        { return null; }
    }

    private static bool TryReference(ExecutionComparisonReference? item, out ExecutionRunReference reference)
    {
        reference = default;
        if (item is not { Kind: "AgentRun" or "FlowRun", RunId.Length: >= 1 and <= 64, ScopeRef.Length: <= 48 }
            || string.IsNullOrWhiteSpace(item.RunId) || !ResourceScopeRef.TryParse(item.ScopeRef, out var scope)) return false;
        reference = new(item.Kind == "AgentRun" ? ExecutionRunKind.AgentRun : ExecutionRunKind.FlowRun, scope, item.RunId);
        return true;
    }

    private static ComparedExecution Project(Measurement row, Measurement? baseline)
    {
        var metrics = row.Metrics;
        var direct = metrics.Direct;
        var reference = PublicReference(direct.Reference, direct.LogicalScope);
        var path = direct.Reference.Kind == ExecutionRunKind.AgentRun ? "/api/runtime/runs" : "/api/flowRuns";
        var href = $"{path}/{Uri.EscapeDataString(reference.RunId)}?scopeRef={Uri.EscapeDataString(reference.ScopeRef)}";
        var prep = metrics.Preparation;
        var tools = direct.Tools;
        var definition = direct.Definition;
        return new(reference, href, new(definition.Id, definition.Version, definition.Namespace, definition.RevisionUid,
                definition.DefinitionHash, definition.SnapshotId, definition.DraftRevision, definition.ResourceUid), direct.Status, direct.CreatedAt, direct.StartedAt, direct.CompletedAt,
            Milliseconds(direct.Duration), Tokens(direct.Tokens), Tokens(metrics.Inclusive, row.LimitReached), metrics.State.ToString(),
            new(Tokens(prep.AttributedTokens, row.LimitReached), Coverage(prep.EvidenceCoverage, row.LimitReached).ToString(),
                prep.ObservedReusedPublication, prep.ObservedSharedPreparation, prep.HasUnknownAttribution || row.LimitReached,
                prep.PriorObservations.OrderBy(item => item.Run.RunId, StringComparer.Ordinal).ThenBy(item => item.Kind)
                    .Select(item => new ComparedPriorPreparation(PublicReference(item.Run, direct.LogicalScope),
                        item.Kind.ToString(), Tokens(item.ObservedDirectTokens))).ToArray()),
            ProjectTools(tools),
            metrics.HasIncompleteEvidence || row.LimitReached, metrics.HasUnknownToolConsumption,
            row.LimitReached || metrics.DependencyReadLimitReached,
            Evidence(direct), baseline is null ? null : Deltas(row, baseline));
    }

    private static ComparedTools ProjectTools(ExecutionToolMetrics metrics)
    {
        var tools = metrics.Attempts.Where(attempt => !string.IsNullOrWhiteSpace(attempt.ToolId) || !string.IsNullOrWhiteSpace(attempt.Name))
            .GroupBy(attempt => (Id: string.IsNullOrWhiteSpace(attempt.ToolId) ? attempt.Name : attempt.ToolId,
                Namespace: attempt.ToolNamespace is null or "" or ResourceNamespace.DefaultValue ? null : attempt.ToolNamespace))
            .OrderBy(group => group.Key.Namespace, StringComparer.Ordinal).ThenBy(group => group.Key.Id, StringComparer.Ordinal)
            .Select(group =>
            {
                var totals = group.Select(attempt => attempt.FollowingModelCall).OfType<ExecutionModelObservation>()
                    .DistinctBy(call => call.Id).Select(call => KnownCount(call.Tokens.Total)).OfType<long>().ToArray();
                var attempts = group.OrderBy(attempt => attempt.ObservedAt).ThenBy(attempt => attempt.Sequence)
                    .Select(attempt => new ComparedToolAttempt(attempt.Outcome, attempt.EstimatedResultTokens,
                        attempt.FollowingModelCall is { } call
                            ? new(KnownCount(call.Tokens.Input), KnownCount(call.Tokens.Output), KnownCount(call.Tokens.Total)) : null,
                        attempt.FollowingModelCall?.ReceivedToolCallIds.Distinct().Skip(1).Any() == true));
                return new ComparedTool(group.Key.Id, group.Key.Namespace,
                    group.Select(attempt => attempt.Name).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? group.Key.Id,
                    group.Select(attempt => attempt.CallId).Distinct(StringComparer.Ordinal).Count(),
                    totals.Length == 0 ? null : totals.Sum(), Bounded(attempts))
                { TechnicalId = group.Select(attempt => attempt.ToolId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)) };
            });
        return new(metrics.ObservedCalls, metrics.ObservedAttempts, metrics.Coverage.ToString(),
            metrics.EstimatedResultTokens, metrics.AttemptsWithResultEstimate)
        { Tools = Bounded(tools) };

        static long? KnownCount(long? count) => count is >= 0 ? count : null;
    }

    private static ComparedDirectEvidence Evidence(ExecutionDirectMetrics direct)
    {
        var calls = direct.ModelCalls.OrderBy(call => call.StartedAt).ThenBy(call => call.CompletedAt).ThenBy(call => call.Id).ToArray();
        var models = direct.Models.OrderBy(model => model.Model, StringComparer.Ordinal)
            .ThenBy(model => model.ProviderContribution, StringComparer.Ordinal).ThenBy(model => model.ModelProfile, StringComparer.Ordinal)
            .Select(model => new ComparedModel(model.Model, model.ProviderContribution, model.ModelProfile, Tokens(model.Tokens)));
        var agents = calls.GroupBy(call => (call.AgentName, call.AgentRevisionUid))
            .OrderBy(group => group.Key.AgentName, StringComparer.Ordinal).ThenBy(group => group.Key.AgentRevisionUid)
            .Select(group => new ComparedAgent(group.Key.AgentName, group.Key.AgentRevisionUid, GroupTokens(group)));
        var steps = calls.Where(call => call.StepName is not null || call.StepExecutionId is not null)
            .GroupBy(call => (call.StepName, call.StepExecutionId))
            .OrderBy(group => group.Key.StepName, StringComparer.Ordinal).ThenBy(group => group.Key.StepExecutionId)
            .Select(group => new ComparedStep(group.Key.StepName, group.Key.StepExecutionId, GroupTokens(group)));
        return new(direct.JournalFullyRead, Bounded(models), Bounded(agents), Bounded(steps), new(calls.Length, calls.Take(MaxEvidenceItems).Select(ProjectCall).ToArray()));

        ExecutionComparisonTokens GroupTokens(IEnumerable<ExecutionModelObservation> group) => Tokens(ExecutionTokenMetrics.FromUnits(
            [new(group.Select(call => call.Tokens).ToArray(), null, direct.Tokens.ModelCallCoverage == ExecutionMetricCoverage.Complete)]));
    }

    private static ComparedModelCall ProjectCall(ExecutionModelObservation call) => new(call.Id, call.Model,
        call.ProviderContribution, call.ModelProfile, call.AgentName, call.AgentRevisionUid, call.ParticipantId, call.StepName,
        call.StepExecutionId, call.TurnId, call.TurnAttemptId, call.StartedAt, call.CompletedAt, call.Succeeded,
        new(call.Tokens.Input, call.Tokens.Output, call.Tokens.Total));

    private static ExecutionEvidencePage<T> Bounded<T>(IEnumerable<T> values)
    {
        var all = values.ToArray();
        return new(all.Length, all[..Math.Min(all.Length, MaxEvidenceItems)]);
    }

    private static ExecutionComparisonDeltas Deltas(Measurement row, Measurement baseline)
    {
        var direct = row.Metrics.Direct;
        var baselineDirect = baseline.Metrics.Direct;
        var incomplete = row.LimitReached || baseline.LimitReached;
        return new(
            UsageDeltas(direct.Tokens, baselineDirect.Tokens, row.DirectModels, baseline.DirectModels),
            UsageDeltas(row.Metrics.Inclusive, baseline.Metrics.Inclusive, row.InclusiveModels, baseline.InclusiveModels, incomplete),
            UsageDeltas(row.Metrics.Preparation.AttributedTokens, baseline.Metrics.Preparation.AttributedTokens,
                row.PreparationModels, baseline.PreparationModels, incomplete),
            Delta(direct.Tools.ObservedCalls, baselineDirect.Tools.ObservedCalls,
                Complete(direct.Tools.Coverage, baselineDirect.Tools.Coverage)),
            Delta(direct.Tools.ObservedAttempts, baselineDirect.Tools.ObservedAttempts,
                Complete(direct.Tools.Coverage, baselineDirect.Tools.Coverage)),
            Delta(Milliseconds(direct.Duration), Milliseconds(baselineDirect.Duration), complete: true));
    }

    private static ComparedUsageDeltas UsageDeltas(ExecutionTokenMetrics row, ExecutionTokenMetrics baseline,
        HashSet<ModelIdentity> models, HashSet<ModelIdentity> baselineModels, bool incomplete = false)
    {
        var callsComplete = !incomplete && Complete(row.ModelCallCoverage, baseline.ModelCallCoverage);
        var modelBasis = ModelBasis(models, baselineModels, callsComplete);
        var percentage = modelBasis == "same_observed" || modelBasis == "no_model_calls";
        return new(Field(row.Input, baseline.Input), Field(row.Output, baseline.Output), Field(row.Total, baseline.Total),
            Delta(row.ObservedModelCalls, baseline.ObservedModelCalls, callsComplete), modelBasis,
            modelBasis == "no_model_calls" ? "not_applicable" : "unverified");

        ExecutionMetricDelta Field(ExecutionTokenMetric value, ExecutionTokenMetric reference) => Delta(value.Value, reference.Value,
            !incomplete && Complete(value.Coverage, reference.Coverage), percentage);
    }

    private static string ModelBasis(HashSet<ModelIdentity> models, HashSet<ModelIdentity> baseline, bool callsComplete)
    {
        var known = models.Where(HasProviderAndModel).ToHashSet();
        var knownBaseline = baseline.Where(HasProviderAndModel).ToHashSet();
        if (callsComplete && known.Count == models.Count && knownBaseline.Count == baseline.Count)
        {
            if (models.Count == 0 && baseline.Count == 0) return "no_model_calls";
            return models.SetEquals(baseline) ? "same_observed" : "different";
        }
        return known.Count > 0 && knownBaseline.Count > 0 && !known.SetEquals(knownBaseline)
            ? "different_observed" : "unverified";

        static bool HasProviderAndModel(ModelIdentity model) =>
            !string.IsNullOrWhiteSpace(model.Provider) && !string.IsNullOrWhiteSpace(model.Model);
    }

    private static ExecutionMetricDelta Delta(decimal? value, decimal? baseline, bool complete, bool percentage = true)
    {
        if (value is null || baseline is null) return new(null, null, "unavailable");
        if (!complete) return new(null, null, "partial_coverage");
        var absolute = value.Value - baseline.Value;
        if (baseline == 0) return new(absolute, null, "zero_baseline");
        if (!percentage) return new(absolute, null, "model_basis_differs_or_unverified");
        return new(absolute, absolute * 100m / baseline.Value, null);
    }

    private static bool Complete(ExecutionMetricCoverage coverage, ExecutionMetricCoverage baseline) =>
        coverage == ExecutionMetricCoverage.Complete && baseline == ExecutionMetricCoverage.Complete;

    private static decimal? Milliseconds(TimeSpan? duration) => duration?.Ticks / (decimal)TimeSpan.TicksPerMillisecond;

    private static ExecutionComparisonTokens Tokens(ExecutionTokenMetrics value, bool incomplete = false) =>
        new(Metric(value.Input, incomplete), Metric(value.Output, incomplete), Metric(value.Total, incomplete), value.ObservedModelCalls,
            Coverage(value.ModelCallCoverage, incomplete).ToString());

    private static ComparedTokenMetric Metric(ExecutionTokenMetric value, bool incomplete) => new(value.Value,
        Coverage(value.Coverage, incomplete).ToString(),
        value.Evidence == ExecutionTokenEvidence.None ? [] : value.Evidence.ToString().Split(", ", StringSplitOptions.None),
        value.ReportingModelCalls);

    private static ExecutionMetricCoverage Coverage(ExecutionMetricCoverage coverage, bool incomplete) =>
        incomplete && coverage == ExecutionMetricCoverage.Complete ? ExecutionMetricCoverage.Partial : coverage;

    private static ExecutionComparisonReference PublicReference(ExecutionRunReference reference, ResourceScopeRef logicalScope) =>
        new(reference.Kind.ToString(), logicalScope.Value, reference.RunId);

    private static IReadOnlyList<ExecutionOverlap> Overlaps(IReadOnlyList<Measurement> runs)
    {
        var result = new List<ExecutionOverlap>();
        for (var first = 0; first < runs.Count; first++)
            for (var second = first + 1; second < runs.Count; second++)
            {
                var sharedRuns = runs[first].Runs.Count(runs[second].Runs.Contains);
                var sharedCalls = runs[first].Calls.Count(runs[second].Calls.Contains);
                if (sharedRuns > 0 || sharedCalls > 0) result.Add(new(first, second, sharedRuns, sharedCalls));
            }
        return result;
    }

    private sealed record ModelIdentity(string? Model, string? Provider, string? Profile);

    private sealed record Measurement(ExecutionInclusiveMetrics Metrics, bool LimitReached, HashSet<ExecutionRunReference> Runs,
        HashSet<ModelIdentity> DirectModels, HashSet<ModelIdentity> InclusiveModels, HashSet<ModelIdentity> PreparationModels, HashSet<Guid> Calls);
}
