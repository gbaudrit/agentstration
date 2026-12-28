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
            measurements.Add(new(metrics, limitReached, all.ToDictionary(reference => reference, reference => cache[reference]!.Direct),
                preparation, Models([root.Direct.Reference]), Models(all), Models(preparation),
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

    public async Task<ExecutionLinkResult> QueryLinksAsync(ExecutionLinkQuery query, CancellationToken token)
    {
        if (!TryReference(query.Run, out var reference) || query.Page is < 1 or > 256 || query.PageSize is < 1 or > MaxEvidenceItems
            || query.Kind is not (null or "ChildFlow" or "ToolFlow" or "KnowledgePreparation")
            || !ValidFilter(query.Identifier, 64) || !ValidFilter(query.ParentStep, 256))
            return new(null, ExecutionComparisonError.InvalidSelection);

        var root = await ReadVisibleAsync(reference, token);
        if (root is null) return new(null, ExecutionComparisonError.RunNotFound);
        if (root.Direct.State != ExecutionMetricsState.Final) return new(null, ExecutionComparisonError.RunNotTerminal);

        var scan = new ExecutionUsageRollup.DependencyScan(root);
        while (await scan.ReadWindowAsync(ReadLinkAsync, allowContinuation: true, token))
            token.ThrowIfCancellationRequested();

        var scope = root.Direct.LogicalScope;
        var steps = scan.Steps.Values.OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var matches = scan.Steps.Keys.Where(edge =>
                (query.Kind is null || query.Kind == edge.Kind.ToString())
                && (query.ParentStep is null || query.ParentStep == scan.Steps[edge])
                && (query.Identifier is null || edge.Parent.RunId.Contains(query.Identifier, StringComparison.OrdinalIgnoreCase)
                    || edge.Child.RunId.Contains(query.Identifier, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(edge => edge.Parent != root.Direct.Reference)
            .ThenBy(edge => edge.Parent.RunId, StringComparer.Ordinal).ThenBy(edge => edge.Parent.Kind)
            .ThenBy(edge => edge.Child.RunId, StringComparer.Ordinal).ThenBy(edge => edge.Kind).ToArray();
        var skip = (query.Page - 1) * query.PageSize;
        var items = matches.Skip(skip).Take(query.PageSize)
            .Select(edge => new ComparedDependency(PublicReference(edge.Parent, scope), PublicReference(edge.Child, scope),
                edge.Kind.ToString(), Tokens(scan.Included[edge.Child].Direct.Tokens)) { ParentStep = scan.Steps[edge] }).ToArray();
        return new(new(ResourceApiVersions.CoreV1, query.Page, query.PageSize, skip + items.Length < matches.Length,
            scan.HasIncompleteLinks(root.Direct.Reference), scan.Steps.Count, matches.Length, steps, items));

        static bool ValidFilter(string? value, int limit) =>
            value is null || value.Length <= limit && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

        async Task<ExecutionUsageNode?> ReadLinkAsync(ExecutionRunReference child, CancellationToken cancellationToken)
        {
            var node = await ReadVisibleAsync(child, cancellationToken);
            // Link pages need the measured counters, never full model or Tool timelines.
            return node is null ? null : node with
            {
                Direct = node.Direct with { Models = [], ModelCalls = [], Tools = node.Direct.Tools with { Attempts = [] } }
            };
        }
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
        var definition = direct.Definition;
        var directEvidence = Evidence(direct);
        var dependencies = metrics.Dependencies.OrderBy(edge => edge.Parent != direct.Reference)
            .ThenBy(edge => edge.Parent.RunId, StringComparer.Ordinal).ThenBy(edge => edge.Child.RunId, StringComparer.Ordinal)
            .ThenBy(edge => edge.Kind)
            .Select(edge => new ComparedDependency(PublicReference(edge.Parent, direct.LogicalScope),
                PublicReference(edge.Child, direct.LogicalScope), edge.Kind.ToString(), Tokens(row.Runs[edge.Child].Tokens)));
        return new(reference, href, new(definition.Id, definition.Version, definition.Namespace, definition.RevisionUid,
                definition.DefinitionHash, definition.SnapshotId, definition.DraftRevision, definition.ResourceUid), direct.Status, direct.CreatedAt, direct.StartedAt, direct.CompletedAt,
            Milliseconds(direct.Duration), Tokens(direct.Tokens), Tokens(metrics.Inclusive, row.LimitReached), metrics.State.ToString(),
            new(Tokens(prep.AttributedTokens, row.LimitReached), Coverage(prep.EvidenceCoverage, row.LimitReached).ToString(),
                prep.ObservedReusedPublication, prep.ObservedSharedPreparation, prep.HasUnknownAttribution || row.LimitReached,
                prep.PriorObservations.OrderBy(item => item.Run.RunId, StringComparer.Ordinal).ThenBy(item => item.Kind)
                    .Select(item => new ComparedPriorPreparation(PublicReference(item.Run, direct.LogicalScope),
                        item.Kind.ToString(), Tokens(item.ObservedDirectTokens))).ToArray()),
            ProjectTools(direct.Tools, direct.Tokens.Total.Value, metrics.Inclusive.Total.Value),
            metrics.HasIncompleteEvidence || row.LimitReached, metrics.HasUnknownToolConsumption,
            row.LimitReached || metrics.DependencyReadLimitReached,
            directEvidence, baseline is null ? null : Deltas(row, baseline))
        {
            Dependencies = Bounded(dependencies),
            InclusiveCalls = row.Runs.Count == 1 && !metrics.HasIncompleteEvidence && !row.LimitReached
                ? directEvidence.ModelCalls : Timeline(row.Runs.Values, metrics.Inclusive, row.LimitReached),
            PreparationCalls = row.Preparation.Count == 0 ? new(0, [])
                : Timeline(row.Runs.Values, prep.AttributedTokens, row.LimitReached, row.Preparation)
        };
    }

    private static ComparedTools ProjectTools(ExecutionToolMetrics metrics, long? directTotal, long? inclusiveTotal)
    {
        var tools = metrics.Attempts.Where(attempt => !string.IsNullOrWhiteSpace(attempt.ToolId) || !string.IsNullOrWhiteSpace(attempt.Name))
            .GroupBy(attempt => (Id: string.IsNullOrWhiteSpace(attempt.ToolId) ? attempt.Name : attempt.ToolId,
                Namespace: attempt.ToolNamespace is null or "" or ResourceNamespace.DefaultValue ? null : attempt.ToolNamespace))
            .OrderBy(group => group.Key.Namespace, StringComparer.Ordinal).ThenBy(group => group.Key.Id, StringComparer.Ordinal)
            .Select(group =>
            {
                var totals = group.Select(attempt => attempt.FollowingModelCall).OfType<ExecutionModelObservation>()
                    .DistinctBy(call => call.Id).Select(call => KnownCount(call.Tokens.Total)).OfType<long>().ToArray();
                long? following = totals.Length == 0 ? null : totals.Sum();
                var attempts = group.OrderBy(attempt => attempt.ObservedAt).ThenBy(attempt => attempt.Sequence)
                    .Select(attempt => new ComparedToolAttempt(attempt.Outcome, attempt.EstimatedResultTokens,
                        attempt.FollowingModelCall is { } call ? CallTokens(call.Tokens) : null,
                        attempt.FollowingModelCall?.ReceivedToolCallIds.Distinct().Skip(1).Any() == true)
                    {
                        CallId = attempt.ModelToolCallId?.ToString("D"),
                        FollowingModelCallId = attempt.FollowingModelCall?.Id
                    });
                return new ComparedTool(group.Key.Id, group.Key.Namespace,
                    group.Select(attempt => attempt.Name).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? group.Key.Id,
                    group.Select(attempt => attempt.CallId).Distinct(StringComparer.Ordinal).Count(),
                    following, Bounded(attempts))
                {
                    TechnicalId = group.Select(attempt => attempt.ToolId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)),
                    DirectShare = Share(following, directTotal),
                    InclusiveShare = Share(following, inclusiveTotal)
                };
            });
        var page = Bounded(tools);
        return new(metrics.ObservedCalls, metrics.ObservedAttempts, metrics.Coverage.ToString(),
            metrics.EstimatedResultTokens, metrics.AttemptsWithResultEstimate)
        {
            Tools = page,
            MissingDetails = page.ObservedCount > page.Items.Count
                || page.Items.Sum(tool => tool.Attempts.Items.Count) < metrics.ObservedAttempts
        };

        static decimal? Share(long? following, long? total) =>
            total is > 0 && following <= total ? following / (decimal)total : null;
    }

    private static ComparedDirectEvidence Evidence(ExecutionDirectMetrics direct)
    {
        var calls = direct.ModelCalls;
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
        return new(direct.JournalFullyRead, Bounded(models), Bounded(agents), Bounded(steps), Timeline([direct], direct.Tokens));

        ExecutionComparisonTokens GroupTokens(IEnumerable<ExecutionModelObservation> group) => Tokens(ExecutionTokenMetrics.FromUnits(
            [new(group.Select(call => call.Tokens).ToArray(), null, direct.Tokens.ModelCallCoverage == ExecutionMetricCoverage.Complete)]));
    }

    private static ExecutionEvidencePage<ComparedModelCall> Timeline(IReadOnlyCollection<ExecutionDirectMetrics> runs,
        ExecutionTokenMetrics summary, bool incomplete = false, IReadOnlySet<ExecutionRunReference>? selection = null)
    {
        // Sort by actual completion. The tie breakers are for stable presentation, not causal order.
        var calls = runs.Where(run => selection is null || selection.Contains(run.Reference))
            .SelectMany(run => run.ModelCalls, (run, call) => (Run: run, Call: call))
            .OrderBy(item => item.Call.CompletedAt).ThenBy(item => item.Call.StartedAt).ThenBy(item => item.Call.Id)
            .ThenBy(item => item.Run.Reference.Kind).ThenBy(item => item.Run.Reference.RunId, StringComparer.Ordinal)
            .DistinctBy(item => item.Call.Id).Take(MaxEvidenceItems).ToArray();
        var ids = calls.Select(item => item.Call.Id).ToHashSet();
        var evidence = runs.SelectMany(run => run.ModelCalls).Where(call => ids.Contains(call.Id)).ToLookup(call => call.Id);
        var selected = selection is null ? evidence : runs.Where(run => selection.Contains(run.Reference))
            .SelectMany(run => run.ModelCalls).Where(call => ids.Contains(call.Id)).ToLookup(call => call.Id);
        var complete = !incomplete && Complete(summary.ModelCallCoverage, summary.Total.Coverage)
            && !summary.Total.Evidence.HasFlag(ExecutionTokenEvidence.RecordedAggregate);
        var items = new List<ComparedModelCall>(calls.Length);
        long? cumulative = null;
        foreach (var (run, call) in calls)
        {
            var tokens = CallTokens(new(Counter(counts => counts.Input), Counter(counts => counts.Output), Counter(counts => counts.Total)));
            if (tokens.Total is { } reported) cumulative = (cumulative ?? 0) + reported;
            else complete = false;
            items.Add(new(call.Id, call.Model, call.ProviderContribution, call.ModelProfile, call.AgentName, call.AgentRevisionUid,
                call.ParticipantId, call.StepName, call.StepExecutionId, call.TurnId, call.TurnAttemptId, call.StartedAt,
                call.CompletedAt, call.Succeeded, tokens)
            {
                Source = PublicReference(run.Reference, run.LogicalScope),
                CumulativeProviderTotal = cumulative,
                CumulativeCoverage = cumulative is null ? "Unavailable" : complete ? "Complete" : "Partial",
                ReceivedToolCallIds = call.ReceivedToolCallIds.Take(MaxEvidenceItems).Select(id => id.ToString("D")).ToArray(),
                ReceivedToolCallIdsTruncated = call.ReceivedToolCallIds.Count > MaxEvidenceItems
            });

            // Preparation cannot borrow a field missing from its own journal.
            long? Counter(Func<ExecutionTokenCounts, long?> field) =>
                selected[call.Id].Any(item => field(item.Tokens) is >= 0)
                    ? ExecutionUsageRollup.ReconcileCounter(evidence[call.Id], field).Value : null;
        }
        return new(summary.ObservedModelCalls, items);
    }

    private static long? KnownCount(long? count) => count is >= 0 ? count : null;

    private static ComparedCallTokens CallTokens(ExecutionTokenCounts counts) =>
        new(KnownCount(counts.Input), KnownCount(counts.Output), KnownCount(counts.Total))
        { ComponentsMatchTotal = ComponentsMatch(counts.Input, counts.Output, counts.Total) };

    private static bool? ComponentsMatch(long? input, long? output, long? total) =>
        input is >= 0 && output is >= 0 && total is >= 0 ? input == total - output : null;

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
            Coverage(value.ModelCallCoverage, incomplete).ToString())
        {
            ComponentsMatchTotal = !incomplete && Complete(value.Input.Coverage, value.Output.Coverage)
                && value.Total.Coverage == ExecutionMetricCoverage.Complete
                ? ComponentsMatch(value.Input.Value, value.Output.Value, value.Total.Value) : null
        };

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
                var sharedRuns = runs[first].Runs.Keys.Count(runs[second].Runs.ContainsKey);
                var sharedCalls = runs[first].Calls.Count(runs[second].Calls.Contains);
                if (sharedRuns > 0 || sharedCalls > 0) result.Add(new(first, second, sharedRuns, sharedCalls));
            }
        return result;
    }

    private sealed record ModelIdentity(string? Model, string? Provider, string? Profile);

    private sealed record Measurement(ExecutionInclusiveMetrics Metrics, bool LimitReached,
        Dictionary<ExecutionRunReference, ExecutionDirectMetrics> Runs, HashSet<ExecutionRunReference> Preparation,
        HashSet<ModelIdentity> DirectModels, HashSet<ModelIdentity> InclusiveModels, HashSet<ModelIdentity> PreparationModels, HashSet<Guid> Calls);
}
