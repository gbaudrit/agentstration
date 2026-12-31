using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Runtime;

public enum ExecutionDependencyKind { ChildFlow, ToolFlow, KnowledgePreparation }

public sealed record ExecutionUsageDependency(ExecutionRunReference Parent, ExecutionRunReference Child, ExecutionDependencyKind Kind);

public sealed record ExecutionPriorPreparation(ExecutionRunReference Run, ExecutionCausalEvidenceKind Kind, ExecutionTokenMetrics ObservedDirectTokens);

public sealed record ExecutionPreparationMetrics(ExecutionTokenMetrics AttributedTokens, ExecutionMetricCoverage EvidenceCoverage,
    bool ObservedReusedPublication, bool ObservedSharedPreparation, bool HasUnknownAttribution,
    IReadOnlyList<ExecutionPriorPreparation> PriorObservations);

public sealed record ExecutionInclusiveMetrics(ExecutionDirectMetrics Direct, ExecutionTokenMetrics Inclusive,
    ExecutionMetricsState State, ExecutionPreparationMetrics Preparation, IReadOnlyList<ExecutionUsageDependency> Dependencies,
    bool HasIncompleteEvidence, bool HasUnknownToolConsumption)
{
    internal bool DependencyReadLimitReached { get; init; }
}

internal sealed record ExecutionUsageNode(ExecutionDirectMetrics Direct, ExactExecutionScope? Scope, FlowRun? Flow,
    IReadOnlyList<ExecutionCausalEvidence> Facts, bool HasLegacyPreparation, bool HasUnclassifiedTools)
{
    public IReadOnlyList<DeferredToolRunCandidate> DeferredToolRuns { get; init; } = [];
}

internal sealed record DeferredToolRunCandidate(string RunId, Guid AssignmentId, Guid CallId);

internal static class ExecutionUsageRollup
{
    private const int MaxDepth = 8;
    internal const int MaxDependencyReads = 64;
    private const int MaxEdges = 256;

    // Metrics stop after one window. The independent link query can resume the
    // same breadth-first queue, preserving the global depth and candidate caps.
    internal sealed class DependencyScan
    {
        private readonly Queue<(ExecutionUsageNode Parent, int Depth, Candidate Relation)> pending = new();
        private int remainingEdges = MaxEdges;

        internal Dictionary<ExecutionRunReference, ExecutionUsageNode?> Loaded { get; } = [];
        internal Dictionary<ExecutionRunReference, ExecutionUsageNode> Included { get; } = [];
        internal Dictionary<ExecutionUsageDependency, string?> Steps { get; } = [];
        internal bool Incomplete { get; private set; }
        internal bool ReadLimitReached { get; private set; }

        internal DependencyScan(ExecutionUsageNode root)
        {
            Loaded.Add(root.Direct.Reference, root);
            Enqueue(root, 0);
        }

        private void Enqueue(ExecutionUsageNode node, int depth)
        {
            if (!Included.TryAdd(node.Direct.Reference, node)) return;
            Incomplete |= !node.Direct.JournalFullyRead;
            foreach (var candidate in Candidates(node).Distinct())
            {
                if (remainingEdges == 0)
                {
                    Incomplete = true;
                    break;
                }
                remainingEdges--;
                pending.Enqueue((node, depth, candidate));
            }
        }

        internal async Task<bool> ReadWindowAsync(
            Func<ExecutionRunReference, CancellationToken, Task<ExecutionUsageNode?>> load,
            bool allowContinuation, CancellationToken token)
        {
            var remainingReads = MaxDependencyReads;
            while (pending.TryPeek(out var current))
            {
                token.ThrowIfCancellationRequested();
                var candidate = current.Relation;
                var reference = new ExecutionRunReference(ExecutionRunKind.FlowRun, current.Parent.Direct.Reference.Scope, candidate.RunId);
                if (current.Depth >= MaxDepth && !Included.ContainsKey(reference))
                {
                    pending.Dequeue();
                    Incomplete = true;
                    continue;
                }
                if (!Loaded.TryGetValue(reference, out var child))
                {
                    if (remainingReads == 0)
                    {
                        if (allowContinuation) return true;
                        pending.Dequeue();
                        Incomplete = true;
                        ReadLimitReached = true;
                        continue;
                    }
                    remainingReads--;
                    child = await LoadAsync(reference, load, token);
                    Loaded.Add(reference, child);
                }
                pending.Dequeue();
                if (child?.Flow is not { } flow || child.Scope is null || child.Scope != current.Parent.Scope
                    || child.Direct.LogicalScope != current.Parent.Direct.LogicalScope || !Matches(current.Parent, candidate, flow))
                {
                    Incomplete |= candidate.DeferredTool is null || child is not null;
                    continue;
                }

                var edge = new ExecutionUsageDependency(current.Parent.Direct.Reference, reference, candidate.Kind);
                var step = string.IsNullOrWhiteSpace(candidate.Step) ? null : candidate.Step;
                if (!Steps.TryAdd(edge, step) && Steps[edge] != step) Steps[edge] = null;
                Enqueue(child, current.Depth + 1);
            }
            return false;
        }

        internal bool HasIncompleteLinks(ExecutionRunReference root) => Incomplete
            || HasCycle(root, Steps.Keys.ToLookup(edge => edge.Parent), [], [])
            || Included.Values.Any(node => node.Direct.State == ExecutionMetricsState.Collecting || HasUnknownPreparation(node));
    }

    private static bool HasUnknownPreparation(ExecutionUsageNode node) => node.HasLegacyPreparation
        || node.Facts.Any(fact => fact.Kind == ExecutionCausalEvidenceKind.UnknownPreparation
            || fact.Kind == ExecutionCausalEvidenceKind.AttributedPreparation && string.IsNullOrWhiteSpace(fact.FlowRunId));

    public static async Task<ExecutionInclusiveMetrics> ReadAsync(ExecutionUsageNode root,
        Func<ExecutionRunReference, CancellationToken, Task<ExecutionUsageNode?>> load, CancellationToken token)
    {
        var rootRef = root.Direct.Reference;
        var scan = new DependencyScan(root);
        await scan.ReadWindowAsync(load, allowContinuation: false, token);
        var loaded = scan.Loaded;
        var included = scan.Included;
        var edges = scan.Steps.Keys;
        var incomplete = scan.Incomplete;
        var readLimitReached = scan.ReadLimitReached;
        var outgoing = edges.ToLookup(edge => edge.Parent);
        incomplete |= HasCycle(rootRef, outgoing, [], []);
        var preparationRefs = PreparationDescendants(edges, outgoing, rootRef);
        var nodes = included.Values.ToArray();
        var facts = nodes.SelectMany(node => node.Facts).ToArray();
        var unknownPreparation = nodes.Any(HasUnknownPreparation);
        var collecting = nodes.Any(node => node.Direct.State == ExecutionMetricsState.Collecting);
        var partial = incomplete || unknownPreparation || collecting;
        var components = OverlapComponents(nodes.Select(node => node.Direct));
        var prep = Sum(components, partial, preparationRefs);
        // A governed Query can read the publication just acquired by its own Tool.
        // At this root that Flow is already charged, so it is not prior preparation.
        var priorFacts = facts.Where(fact => fact.Kind is ExecutionCausalEvidenceKind.SharedPreparation
                or ExecutionCausalEvidenceKind.ReusedPreparation)
            .Where(fact => fact.FlowRunId is null || !preparationRefs.Contains(new(ExecutionRunKind.FlowRun, rootRef.Scope, fact.FlowRunId)))
            .ToArray();
        var (prior, missingPrior, priorReadLimitReached) = await PriorPreparationAsync(root, priorFacts, loaded, load, token);
        return new(root.Direct, Sum(components, partial),
            collecting ? ExecutionMetricsState.Collecting : ExecutionMetricsState.Final,
            new(prep, partial || missingPrior ? ExecutionMetricCoverage.Partial : ExecutionMetricCoverage.Complete,
                priorFacts.Any(fact => fact.Kind == ExecutionCausalEvidenceKind.ReusedPreparation),
                priorFacts.Any(fact => fact.Kind == ExecutionCausalEvidenceKind.SharedPreparation), unknownPreparation || incomplete, prior),
            edges.ToArray(), partial, nodes.Any(node => node.HasUnclassifiedTools))
        { DependencyReadLimitReached = readLimitReached || priorReadLimitReached };
    }

    private static async Task<(IReadOnlyList<ExecutionPriorPreparation> Observations, bool Incomplete, bool ReadLimitReached)> PriorPreparationAsync(
        ExecutionUsageNode root, IReadOnlyList<ExecutionCausalEvidence> priorFacts, Dictionary<ExecutionRunReference, ExecutionUsageNode?> loaded,
        Func<ExecutionRunReference, CancellationToken, Task<ExecutionUsageNode?>> load, CancellationToken token)
    {
        var result = new Dictionary<(ExecutionRunReference, ExecutionCausalEvidenceKind), ExecutionPriorPreparation>();
        var incomplete = false;
        foreach (var fact in priorFacts)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(fact.FlowRunId)) continue;
            var reference = new ExecutionRunReference(ExecutionRunKind.FlowRun, root.Direct.Reference.Scope, fact.FlowRunId);
            if (!loaded.TryGetValue(reference, out var publication))
            {
                if (loaded.Count > MaxDependencyReads) return (result.Values.ToArray(), true, true);
                publication = await LoadAsync(reference, load, token);
                loaded.Add(reference, publication);
            }
            if (publication?.Scope is null || publication.Scope != root.Scope || publication.Direct.LogicalScope != root.Direct.LogicalScope)
            {
                incomplete = true;
                continue;
            }
            result.TryAdd((reference, fact.Kind), new(reference, fact.Kind, publication.Direct.Tokens));
        }
        return (result.Values.ToArray(), incomplete, false);
    }

    private static async Task<ExecutionUsageNode?> LoadAsync(ExecutionRunReference reference,
        Func<ExecutionRunReference, CancellationToken, Task<ExecutionUsageNode?>> load, CancellationToken token)
    {
        try { return await load(reference, token); }
        catch (Exception exception) when (exception is UnauthorizedAccessException or FlowValidationException or FlowRunNotFoundException)
        { return null; }
    }

    private sealed record Candidate(string RunId, ExecutionDependencyKind Kind, string? Step = null, ToolInvocationOwner? Owner = null,
        DeferredToolRunCandidate? DeferredTool = null);

    private static IEnumerable<Candidate> Candidates(ExecutionUsageNode node)
    {
        if (node.Flow is { } flow)
            foreach (var step in flow.Steps)
                foreach (var child in FlowRunRelationships.AttachedChildren(step))
                    yield return new(child, ExecutionDependencyKind.ChildFlow, step.StepName);

        foreach (var fact in node.Facts)
        {
            if (string.IsNullOrWhiteSpace(fact.FlowRunId)) continue;
            if (fact.Kind == ExecutionCausalEvidenceKind.ToolFlow)
                yield return new(fact.FlowRunId, ExecutionDependencyKind.ToolFlow, Owner: fact.InvocationOwner);
            if (fact.Kind == ExecutionCausalEvidenceKind.AttributedPreparation)
                yield return new(fact.FlowRunId, ExecutionDependencyKind.KnowledgePreparation);
        }
        foreach (var work in node.DeferredToolRuns)
            yield return new(work.RunId, ExecutionDependencyKind.ToolFlow, DeferredTool: work);
    }

    private static bool Matches(ExecutionUsageNode parent, Candidate relation, FlowRun child) => relation.Kind switch
    {
        ExecutionDependencyKind.ChildFlow => FlowRunRelationships.IsAttachedChild(parent.Flow!, relation.Step!, child),
        ExecutionDependencyKind.ToolFlow when relation.DeferredTool is { } work => child.ToolInvocationOwner is { } owner
            && owner.AssignmentScope == parent.Direct.Reference.Scope && owner.AssignmentId == work.AssignmentId && owner.ToolCallId == work.CallId,
        ExecutionDependencyKind.ToolFlow => child.ToolInvocationOwner == relation.Owner
            && (relation.Owner is null || relation.Owner.AssignmentScope == parent.Direct.Reference.Scope),
        _ => true
    };

    private static bool HasCycle(ExecutionRunReference node, ILookup<ExecutionRunReference, ExecutionUsageDependency> outgoing,
        HashSet<ExecutionRunReference> finished, HashSet<ExecutionRunReference> path)
    {
        if (finished.Contains(node)) return false;
        if (!path.Add(node)) return true;
        if (outgoing[node].Any(edge => HasCycle(edge.Child, outgoing, finished, path))) return true;
        path.Remove(node);
        finished.Add(node);
        return false;
    }

    internal static HashSet<ExecutionRunReference> PreparationDescendants(IEnumerable<ExecutionUsageDependency> edges,
        ILookup<ExecutionRunReference, ExecutionUsageDependency> outgoing, ExecutionRunReference root)
    {
        var seen = new HashSet<ExecutionRunReference> { root };
        var queue = new Queue<ExecutionRunReference>(edges.Where(edge => edge.Kind == ExecutionDependencyKind.KnowledgePreparation).Select(edge => edge.Child));
        while (queue.TryDequeue(out var child))
        {
            if (!seen.Add(child)) continue;
            foreach (var nested in outgoing[child]) queue.Enqueue(nested.Child);
        }
        seen.Remove(root);
        return seen;
    }

    private static List<List<ExecutionDirectMetrics>> OverlapComponents(IEnumerable<ExecutionDirectMetrics> nodes)
    {
        // Find overlaps before selecting preparation runs: a non-preparation run can link two aggregates.
        var components = new List<List<ExecutionDirectMetrics>>();
        foreach (var node in nodes)
        {
            var ids = node.ModelCalls.Select(call => call.Id).ToHashSet();
            var joined = components.Where(part => part.Any(run => run.ModelCalls.Any(call => ids.Contains(call.Id)))).ToArray();
            var component = new List<ExecutionDirectMetrics> { node };
            foreach (var part in joined)
            {
                components.Remove(part);
                component.AddRange(part);
            }
            components.Add(component);
        }
        return components;
    }

    private static ExecutionTokenMetrics Sum(List<List<ExecutionDirectMetrics>> components, bool partial,
        IReadOnlySet<ExecutionRunReference>? selection = null)
    {
        var selected = components.Select(component => (All: component,
                Included: component.Where(node => selection is null || selection.Contains(node.Reference)).ToArray()))
            .Where(component => component.Included.Length > 0).ToArray();
        if (selected.Length == 0)
            return ExecutionTokenMetrics.FromUnits([new([], null, !partial)]);

        var nodes = selected.SelectMany(component => component.Included).ToArray();
        var calls = nodes.SelectMany(node => node.ModelCalls).DistinctBy(call => call.Id).Count();
        var callCoverage = Coverage(calls > 0, !partial && nodes.All(node => node.Tokens.ModelCallCoverage == ExecutionMetricCoverage.Complete));
        return new(Field(metrics => metrics.Input, counts => counts.Input), Field(metrics => metrics.Output, counts => counts.Output),
            Field(metrics => metrics.Total, counts => counts.Total), calls, callCoverage);

        ExecutionTokenMetric Field(Func<ExecutionTokenMetrics, ExecutionTokenMetric> field, Func<ExecutionTokenCounts, long?> count)
        {
            var fields = selected.Select(part => ComponentField(part.All, part.Included, field, count)).ToArray();
            var values = fields.Select(value => value.Value).OfType<long>().ToArray();
            return new(values.Length > 0 ? values.Sum() : null,
                Coverage(values.Length > 0, !partial && fields.All(value => value.Coverage == ExecutionMetricCoverage.Complete)),
                fields.Aggregate(ExecutionTokenEvidence.None, (evidence, value) => evidence | value.Evidence), fields.Sum(value => value.ReportingModelCalls));
        }
    }

    private static ExecutionTokenMetric ComponentField(IReadOnlyList<ExecutionDirectMetrics> component,
        IReadOnlyList<ExecutionDirectMetrics> included, Func<ExecutionTokenMetrics, ExecutionTokenMetric> field,
        Func<ExecutionTokenCounts, long?> count)
    {
        if (component.Count == 1) return field(component[0].Tokens);
        var fields = included.Select(run => field(run.Tokens)).ToArray();
        var ids = included.SelectMany(node => node.ModelCalls).Where(call => count(call.Tokens) is >= 0)
            .Select(call => call.Id).ToHashSet();
        // Reconcile conflicting observations of the same selected physical call against the same evidence.
        var measured = component.SelectMany(node => node.ModelCalls).Where(call => ids.Contains(call.Id)).GroupBy(call => call.Id)
            .Select(group => ReconcileCounter(group, count)).Where(item => item.Value.HasValue).ToArray();
        var observed = measured.Length > 0 ? measured.Sum(item => item.Value) : null;
        var aggregate = fields.Any(metric => metric.Evidence.HasFlag(ExecutionTokenEvidence.RecordedAggregate));
        var bestSingle = fields.Select(value => value.Value).Max();
        var value = aggregate && bestSingle is { } known && (observed is null || known > observed) ? known : observed;
        var complete = !aggregate && measured.All(item => !item.Conflict)
            && fields.All(metric => metric.Coverage == ExecutionMetricCoverage.Complete);
        return new(value, Coverage(value is not null, complete),
            fields.Aggregate(ExecutionTokenEvidence.None, (evidence, metric) => evidence | metric.Evidence), measured.Length);
    }

    // A duplicated physical call can have conflicting journal observations. Use the same
    // conservative value for the aggregate and the chronological comparison evidence.
    internal static (long? Value, bool Conflict) ReconcileCounter(IEnumerable<ExecutionModelObservation> observations,
        Func<ExecutionTokenCounts, long?> field)
    {
        long? observed = null;
        var conflict = false;
        foreach (var call in observations)
        {
            if (field(call.Tokens) is not (>= 0 and { } value)) continue;
            conflict |= observed.HasValue && observed != value;
            if (observed is null || value < observed) observed = value;
        }
        return (observed, conflict);
    }

    private static ExecutionMetricCoverage Coverage(bool known, bool complete) => complete ? ExecutionMetricCoverage.Complete
        : known ? ExecutionMetricCoverage.Partial : ExecutionMetricCoverage.Unavailable;
}
