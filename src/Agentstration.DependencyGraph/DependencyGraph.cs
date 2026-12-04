using System.Collections.ObjectModel;

namespace Agentstration.DependencyGraph;

/// <summary>An edge points from a dependent to its prerequisite.</summary>
public sealed record DependencyEdge<TKey>(TKey Dependent, TKey Prerequisite) where TKey : notnull;

public sealed record DependencyDiagnostic<TKey>(string Code, IReadOnlyList<TKey> Nodes) where TKey : notnull;

public sealed record DependencyPlan<TKey>(
    IReadOnlyList<TKey> Order,
    IReadOnlyList<IReadOnlyList<TKey>> Layers,
    IReadOnlyList<IReadOnlyList<TKey>> Cycles,
    IReadOnlyList<TKey> BlockedNodes,
    IReadOnlyList<DependencyDiagnostic<TKey>> Diagnostics) where TKey : notnull
{
    public bool IsComplete => Diagnostics.Count == 0;
}

/// <summary>
/// Immutable, domain-neutral dependency graph. The supplied comparer defines both identity
/// (comparison equal to zero) and canonical ordering. Duplicate edges are idempotent.
/// </summary>
public sealed class DependencyGraph<TKey> where TKey : notnull
{
    private readonly IComparer<TKey> comparer;
    private readonly SortedDictionary<TKey, SortedSet<TKey>> prerequisites;
    private readonly SortedDictionary<TKey, SortedSet<TKey>> dependents;
    private readonly ReadOnlyCollection<DependencyDiagnostic<TKey>> diagnostics;

    public DependencyGraph(IEnumerable<TKey> nodes, IEnumerable<DependencyEdge<TKey>> edges, IComparer<TKey> comparer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(comparer);
        this.comparer = comparer;
        prerequisites = new(comparer);
        dependents = new(comparer);
        var errors = new List<DependencyDiagnostic<TKey>>();
        var nodeCount = 0;
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(node);
            if (!prerequisites.TryAdd(node, new(comparer))) errors.Add(new("duplicate-node", ReadOnly([node])));
            else dependents.Add(node, new(comparer));
            if (++nodeCount > 100_000) throw new ArgumentException("dependency_node_limit", nameof(nodes));
        }
        var count = 0;
        foreach (var edge in edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(edge);
            ArgumentNullException.ThrowIfNull(edge.Dependent);
            ArgumentNullException.ThrowIfNull(edge.Prerequisite);
            if (++count > 500_000) throw new ArgumentException("dependency_edge_limit", nameof(edges));
            if (!prerequisites.ContainsKey(edge.Dependent) || !prerequisites.ContainsKey(edge.Prerequisite))
            {
                errors.Add(new("missing-endpoint", ReadOnly([edge.Dependent, edge.Prerequisite])));
                continue;
            }
            prerequisites[edge.Dependent].Add(edge.Prerequisite);
            dependents[edge.Prerequisite].Add(edge.Dependent);
        }
        diagnostics = errors.OrderBy(error => error.Code, StringComparer.Ordinal)
            .ThenBy(error => error.Nodes[0], comparer).ThenBy(error => error.Nodes[^1], comparer).ToList().AsReadOnly();
        Nodes = ReadOnly(prerequisites.Keys);
        Edges = Array.AsReadOnly(prerequisites.SelectMany(item => item.Value.Select(target => new DependencyEdge<TKey>(item.Key, target))).ToArray());
    }

    public IReadOnlyList<TKey> Nodes { get; }
    public IReadOnlyList<DependencyEdge<TKey>> Edges { get; }

    public DependencyPlan<TKey> GetApplicationPlan(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // An invalid input graph never yields a deceptively complete order of its valid subset.
        if (diagnostics.Count != 0) return new([], [], [], Nodes, diagnostics);
        var remaining = new SortedDictionary<TKey, int>(comparer);
        var ready = new SortedSet<TKey>(comparer);
        foreach (var node in Nodes)
        {
            remaining.Add(node, prerequisites[node].Count);
            if (remaining[node] == 0) ready.Add(node);
        }
        var order = new List<TKey>();
        var layers = new List<IReadOnlyList<TKey>>();
        while (ready.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var layer = ReadOnly(ready);
            ready.Clear();
            layers.Add(layer);
            foreach (var node in layer)
            {
                order.Add(node);
                foreach (var dependent in dependents[node])
                    if (--remaining[dependent] == 0) ready.Add(dependent);
            }
        }
        var cycles = FindCycles(cancellationToken);
        var cyclic = new SortedSet<TKey>(cycles.SelectMany(component => component), comparer);
        var blocked = remaining.Where(item => item.Value > 0 && !cyclic.Contains(item.Key)).Select(item => item.Key);
        var errors = cycles.Select(component => new DependencyDiagnostic<TKey>("dependency-cycle", component)).ToList().AsReadOnly();
        return new(order.AsReadOnly(), layers.AsReadOnly(), cycles, ReadOnly(blocked), errors);
    }

    public IReadOnlyList<TKey> DependenciesOf(TKey node, bool transitive = true, CancellationToken cancellationToken = default) =>
        Traverse(node, prerequisites, transitive, cancellationToken);

    public IReadOnlyList<TKey> ConsumersOf(TKey node, bool transitive = true, CancellationToken cancellationToken = default) =>
        Traverse(node, dependents, transitive, cancellationToken);

    /// <summary>Returns the induced subgraph. Selected unknown nodes retain a missing-node diagnostic.</summary>
    public DependencyGraph<TKey> Subgraph(IEnumerable<TKey> nodes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        var selected = new SortedSet<TKey>(nodes, comparer);
        var resultEdges = Edges.Where(edge => selected.Contains(edge.Dependent) && selected.Contains(edge.Prerequisite)).ToList();
        foreach (var node in selected.Where(node => !prerequisites.ContainsKey(node)))
            resultEdges.Add(new(node, node));
        return new DependencyGraph<TKey>(selected.Where(prerequisites.ContainsKey), resultEdges, comparer, cancellationToken);
    }

    private IReadOnlyList<TKey> Traverse(TKey root, SortedDictionary<TKey, SortedSet<TKey>> index,
        bool transitive, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!index.TryGetValue(root, out var first)) throw new KeyNotFoundException("dependency_node_not_found");
        var visited = new SortedSet<TKey>(comparer) { root };
        var pending = new Queue<TKey>(first);
        while (pending.TryDequeue(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(node)) continue;
            if (transitive) foreach (var next in index[node]) pending.Enqueue(next);
        }
        visited.Remove(root);
        return ReadOnly(visited);
    }

    private IReadOnlyList<IReadOnlyList<TKey>> FindCycles(CancellationToken cancellationToken)
    {
        // Iterative Kosaraju avoids call-stack exhaustion on long dependency chains.
        var visited = new SortedSet<TKey>(comparer);
        var finished = new List<TKey>();
        foreach (var root in Nodes)
        {
            var pending = new Stack<(TKey Node, bool Exit)>();
            pending.Push((root, false));
            while (pending.TryPop(out var item))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Exit) { finished.Add(item.Node); continue; }
                if (!visited.Add(item.Node)) continue;
                pending.Push((item.Node, true));
                foreach (var next in prerequisites[item.Node].Reverse())
                    if (!visited.Contains(next)) pending.Push((next, false));
            }
        }
        visited.Clear();
        var result = new List<IReadOnlyList<TKey>>();
        for (var index = finished.Count - 1; index >= 0; index--)
        {
            var root = finished[index];
            if (visited.Contains(root)) continue;
            var component = new SortedSet<TKey>(comparer);
            var pending = new Stack<TKey>();
            pending.Push(root);
            while (pending.TryPop(out var node))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!visited.Add(node)) continue;
                component.Add(node);
                foreach (var next in dependents[node]) if (!visited.Contains(next)) pending.Push(next);
            }
            if (component.Count > 1 || prerequisites[root].Contains(root)) result.Add(ReadOnly(component));
        }
        return result.OrderBy(component => component[0], comparer).ToList().AsReadOnly();
    }

    private static ReadOnlyCollection<TKey> ReadOnly(IEnumerable<TKey> nodes) => Array.AsReadOnly(nodes.ToArray());
}
