using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Agentstration.DependencyGraph.Tests;

[TestClass]
public sealed class DependencyGraphTests
{
    [TestMethod]
    public void ShuffledDiamondHasStableLayersAndEveryPrerequisitePrecedesItsConsumer()
    {
        string[] nodes = ["model", "agent-b", "agent-a", "flow", "independent"];
        DependencyEdge<string>[] edges = [new("flow", "agent-a"), new("flow", "agent-b"), new("agent-a", "model"), new("agent-b", "model")];
        var expected = new DependencyGraph<string>(nodes, edges, StringComparer.Ordinal).GetApplicationPlan();
        for (var seed = 0; seed < 30; seed++)
        {
            var random = new Random(seed);
            var plan = new DependencyGraph<string>(nodes.OrderBy(_ => random.Next()), edges.OrderBy(_ => random.Next()), StringComparer.Ordinal).GetApplicationPlan();
            Assert.IsTrue(plan.IsComplete);
            CollectionAssert.AreEqual(expected.Order.ToArray(), plan.Order.ToArray());
            CollectionAssert.AreEqual(new[] { "independent,model", "agent-a,agent-b", "flow" }, plan.Layers.Select(layer => string.Join(',', layer)).ToArray());
            foreach (var edge in edges) Assert.IsTrue(plan.Order.ToList().IndexOf(edge.Prerequisite) < plan.Order.ToList().IndexOf(edge.Dependent));
        }
    }

    [TestMethod]
    public void CyclicRegionsAreDistinctFromDownstreamBlockedNodes()
    {
        var graph = new DependencyGraph<string>(["a", "b", "c", "d", "e", "free"],
            [new("a", "b"), new("b", "a"), new("c", "b"), new("d", "d"), new("e", "c")], StringComparer.Ordinal);
        var plan = graph.GetApplicationPlan();
        Assert.IsFalse(plan.IsComplete);
        CollectionAssert.AreEqual(new[] { "a,b", "d" }, plan.Cycles.Select(component => string.Join(',', component)).ToArray());
        CollectionAssert.AreEqual(new[] { "c", "e" }, plan.BlockedNodes.ToArray());
        CollectionAssert.AreEqual(new[] { "free" }, plan.Order.ToArray());
        CollectionAssert.AreEqual(new[] { "b" }, graph.DependenciesOf("a").ToArray());
        CollectionAssert.AreEqual(new[] { "b", "c", "e" }, graph.ConsumersOf("a").ToArray());
    }

    [TestMethod]
    public void InvalidInputNeverReturnsAValidSubsetAsAnExecutablePlan()
    {
        var graph = new DependencyGraph<string>(["a", "a", "b"], [new("a", "missing")], StringComparer.Ordinal);
        var plan = graph.GetApplicationPlan();
        Assert.IsFalse(plan.IsComplete);
        Assert.IsEmpty(plan.Order);
        CollectionAssert.AreEqual(new[] { "duplicate-node", "missing-endpoint" }, plan.Diagnostics.Select(error => error.Code).ToArray());
        Assert.IsFalse(graph.Subgraph(["missing"]).GetApplicationPlan().IsComplete);
    }

    [TestMethod]
    public void TraversalsAndInducedSubgraphsRespectDirectionAndSharedNodes()
    {
        var graph = new DependencyGraph<string>(["a", "b", "c", "d"], [new("a", "b"), new("b", "c"), new("d", "c"), new("a", "b")], StringComparer.Ordinal);
        CollectionAssert.AreEqual(new[] { "b" }, graph.DependenciesOf("a", false).ToArray());
        CollectionAssert.AreEqual(new[] { "b", "c" }, graph.DependenciesOf("a").ToArray());
        CollectionAssert.AreEqual(new[] { "a", "b", "d" }, graph.ConsumersOf("c").ToArray());
        var subgraph = graph.Subgraph(["a", "b"]);
        Assert.HasCount(1, subgraph.Edges);
        CollectionAssert.AreEqual(new[] { "b", "a" }, subgraph.GetApplicationPlan().Order.ToArray());
    }

    [TestMethod]
    public void ConsumerOwnedTaskKeysNeedNoResourceDomainAndCancellationIsObserved()
    {
        var comparer = Comparer<TaskKey>.Create((left, right) => left.Number.CompareTo(right.Number));
        var a = new TaskKey(1); var b = new TaskKey(2); var c = new TaskKey(3);
        var graph = new DependencyGraph<TaskKey>([c, b, a], [new(c, a), new(c, b)], comparer);
        var plan = graph.GetApplicationPlan();
        Assert.IsTrue(plan.IsComplete);
        CollectionAssert.AreEqual(new[] { a, b }, plan.Layers[0].ToArray());
        Assert.IsTrue(new DependencyGraph<TaskKey>([], [], comparer).GetApplicationPlan().IsComplete);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => graph.GetApplicationPlan(cancelled.Token));
    }

    [TestMethod]
    public void LongChainsDoNotUseTheCallStack()
    {
        const int length = 20_000;
        var graph = new DependencyGraph<int>(Enumerable.Range(0, length), Enumerable.Range(1, length - 1).Select(index => new DependencyEdge<int>(index, index - 1)), Comparer<int>.Default);
        var plan = graph.GetApplicationPlan();
        Assert.IsTrue(plan.IsComplete);
        Assert.HasCount(length, plan.Order);
        Assert.AreEqual(length - 1, plan.Order[^1]);
    }

    private sealed record TaskKey(int Number);

    [TestMethod]
    public void EveryThreeNodeGraphAgreesWithIndependentReachabilityForCyclesAndBlockedConsumers()
    {
        int[] nodes = [0, 1, 2];
        for (var mask = 0; mask < 512; mask++)
        {
            var edges = (from fromNode in nodes
                         from toNode in nodes
                         where (mask & (1 << (fromNode * 3 + toNode))) != 0
                         select new DependencyEdge<int>(fromNode, toNode)).ToArray();
            var reachability = nodes.ToDictionary(root => root, root => Reachable(root));
            var cyclic = nodes.Where(node => reachability[node].Contains(node)).ToArray();
            var expectedBlocked = nodes.Where(node => !cyclic.Contains(node) && cyclic.Any(reachability[node].Contains)).ToArray();
            var plan = new DependencyGraph<int>(nodes, edges, Comparer<int>.Default).GetApplicationPlan();
            CollectionAssert.AreEquivalent(cyclic, plan.Cycles.SelectMany(component => component).ToArray(), $"graph {mask}");
            CollectionAssert.AreEquivalent(expectedBlocked, plan.BlockedNodes.ToArray(), $"graph {mask}");
            Assert.AreEqual(cyclic.Length == 0, plan.IsComplete, $"graph {mask}");
            foreach (var component in plan.Cycles)
                foreach (var left in component)
                    foreach (var right in component) Assert.IsTrue(reachability[left].Contains(right));
            foreach (var edge in edges.Where(edge => plan.Order.Contains(edge.Dependent)))
                Assert.IsTrue(plan.Order.ToList().IndexOf(edge.Prerequisite) < plan.Order.ToList().IndexOf(edge.Dependent));

            HashSet<int> Reachable(int root)
            {
                var result = new HashSet<int>();
                var pending = new Queue<int>(edges.Where(edge => edge.Dependent == root).Select(edge => edge.Prerequisite));
                while (pending.TryDequeue(out var node))
                    if (result.Add(node)) foreach (var edge in edges.Where(edge => edge.Dependent == node)) pending.Enqueue(edge.Prerequisite);
                return result;
            }
        }
    }
}
