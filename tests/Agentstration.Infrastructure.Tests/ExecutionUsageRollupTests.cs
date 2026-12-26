using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class ExecutionUsageRollupTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly FlowRunScope Scope = FlowRunScope.Workspace(Guid.NewGuid(), WorkspaceId.New(), Guid.NewGuid());

    [TestMethod]
    public async Task InclusiveUsageCountsNestedAndRelayedCallsOnceAndSeparatesPreparation()
    {
        var physical = Guid.NewGuid();
        var owner = new ToolInvocationOwner(Scope.ScopeRef, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now.AddSeconds(1));
        var rootFlow = Flow("root") with
        {
            Steps = [new() { StepName = "child-step", StepType = "flow", ChildFlowRunId = "nested", ChildFlowRunIds = ["nested"] }]
        };
        var nestedFlow = Flow("nested") with { ParentFlowRunId = "root", RootFlowRunId = "root", NestingDepth = 1 };
        var toolFlow = Flow("tool-flow") with { ToolInvocationOwner = owner };
        var root = Node(rootFlow, 5, facts:
        [
            new(ExecutionCausalEvidenceKind.ToolFlow, "tool:original", "tool-flow", owner),
            new(ExecutionCausalEvidenceKind.ToolFlow, "tool:retry", "tool-flow", owner),
            new(ExecutionCausalEvidenceKind.AttributedPreparation, "preparation", "index"),
            new(ExecutionCausalEvidenceKind.ReusedPreparation, "retained", "prior"),
            new(ExecutionCausalEvidenceKind.SharedPreparation, "join")
        ]);
        var nested = Node(nestedFlow, 11, physical, [new(ExecutionCausalEvidenceKind.ToolFlow, "tool:relay", "tool-flow", owner)]);
        var tool = Node(toolFlow, 11, physical);
        var preparation = Node(Flow("index"), 7);
        var prior = Node(Flow("prior"), 101);
        var lookup = new[] { root, nested, tool, preparation, prior }.ToDictionary(node => node.Direct.Reference);

        var result = await ExecutionUsageRollup.ReadAsync(root, Load, default);
        var overlapping = await ExecutionUsageRollup.ReadAsync(nested, Load, default);

        Assert.AreEqual(5L, result.Direct.Tokens.Total.Value);
        Assert.AreEqual(23L, result.Inclusive.Total.Value);
        Assert.AreEqual(3, result.Inclusive.ObservedModelCalls);
        Assert.AreEqual(3, result.Inclusive.Total.ReportingModelCalls);
        Assert.AreEqual(ExecutionMetricCoverage.Complete, result.Inclusive.Total.Coverage);
        Assert.AreEqual(7L, result.Preparation.AttributedTokens.Total.Value);
        Assert.IsTrue(result.Preparation.ObservedSharedPreparation);
        Assert.IsTrue(result.Preparation.ObservedReusedPublication);
        Assert.AreEqual(101L, result.Preparation.PriorObservations.Single().ObservedDirectTokens.Total.Value);
        Assert.IsFalse(result.HasIncompleteEvidence);
        Assert.HasCount(4, result.Dependencies);
        Assert.AreEqual(11L, overlapping.Inclusive.Total.Value);

        Task<ExecutionUsageNode?> Load(ExecutionRunReference key, CancellationToken _) => Task.FromResult(lookup.GetValueOrDefault(key));
    }

    [TestMethod]
    public async Task AQueryReadingItsOwnAcquisitionDoesNotReportItAsPriorPreparation()
    {
        var publication = Node(Flow("acquisition"), 17);
        var relay = new ExecutionCausalEvidence(ExecutionCausalEvidenceKind.ReusedPreparation, "tool:relay", "acquisition");
        var cold = Node(Flow("cold"), 3, facts: [new(ExecutionCausalEvidenceKind.AttributedPreparation, "tool", "acquisition"), relay]);
        var warm = Node(Flow("warm"), 3, facts: [relay]);

        var first = await ExecutionUsageRollup.ReadAsync(cold, Load, default);
        var next = await ExecutionUsageRollup.ReadAsync(warm, Load, default);

        Assert.AreEqual(20L, first.Inclusive.Total.Value);
        Assert.AreEqual(17L, first.Preparation.AttributedTokens.Total.Value);
        Assert.IsFalse(first.Preparation.ObservedReusedPublication);
        Assert.IsEmpty(first.Preparation.PriorObservations);
        Assert.AreEqual(3L, next.Inclusive.Total.Value);
        Assert.AreEqual(0L, next.Preparation.AttributedTokens.Total.Value);
        Assert.IsTrue(next.Preparation.ObservedReusedPublication);
        Assert.AreEqual(17L, next.Preparation.PriorObservations.Single().ObservedDirectTokens.Total.Value);

        Task<ExecutionUsageNode?> Load(ExecutionRunReference key, CancellationToken _) =>
            Task.FromResult(key == publication.Direct.Reference ? publication : null);
    }

    [TestMethod]
    public async Task ToolRelayJoiningPreparationAggregatesUsesTheSameOverlapForBothTotals()
    {
        var first = HistoricalPreparation("first-preparation");
        var second = HistoricalPreparation("second-preparation");
        var independent = Node(Flow("independent-preparation"), 7);
        var relayCalls = new[] { first.Direct.ModelCalls.Single(), second.Direct.ModelCalls.Single() };
        var relayTokens = ExecutionTokenMetrics.FromUnits([new(relayCalls.Select(call => call.Tokens).ToArray(), null, CallsComplete: true)]);
        var tool = Node(Flow("tool"), 10);
        tool = tool with { Direct = tool.Direct with { ModelCalls = relayCalls, Tokens = relayTokens } };
        var root = Node(Flow("root"), 5, facts:
        [
            new(ExecutionCausalEvidenceKind.AttributedPreparation, "prep-1", first.Direct.Reference.RunId),
            new(ExecutionCausalEvidenceKind.AttributedPreparation, "prep-2", second.Direct.Reference.RunId),
            new(ExecutionCausalEvidenceKind.AttributedPreparation, "prep-3", independent.Direct.Reference.RunId),
            new(ExecutionCausalEvidenceKind.ToolFlow, "tool", tool.Direct.Reference.RunId)
        ]);
        var lookup = new[] { first, second, independent, tool }.ToDictionary(node => node.Direct.Reference);

        var result = await ExecutionUsageRollup.ReadAsync(root,
            (key, _) => Task.FromResult(lookup.GetValueOrDefault(key)), default);

        Assert.AreEqual(107L, result.Preparation.AttributedTokens.Total.Value);
        Assert.AreEqual(112L, result.Inclusive.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, result.Preparation.AttributedTokens.Total.Coverage);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, result.Inclusive.Total.Coverage);
        Assert.AreEqual(3, result.Preparation.AttributedTokens.ObservedModelCalls);
        Assert.AreEqual(4, result.Inclusive.ObservedModelCalls);

        static ExecutionUsageNode HistoricalPreparation(string name)
        {
            var node = Node(Flow(name), 5);
            var tokens = ExecutionTokenMetrics.FromUnits(
                [new([node.Direct.ModelCalls.Single().Tokens], new(null, null, 100), CallsComplete: false)]);
            return node with { Direct = node.Direct with { Tokens = tokens } };
        }
    }

    [TestMethod]
    public async Task PreparationUsesTheSameLowerBoundForAConflictingPhysicalCall()
    {
        var physical = Guid.NewGuid();
        var preparation = Node(Flow("preparation"), 11, physical);
        var originalCall = preparation.Direct.ModelCalls.Single();
        var call = originalCall with { Tokens = originalCall.Tokens with { Input = null } };
        var tokens = ExecutionTokenMetrics.FromUnits([new([call.Tokens], null, CallsComplete: true)]);
        preparation = preparation with { Direct = preparation.Direct with { ModelCalls = [call], Tokens = tokens } };
        var tool = Node(Flow("tool"), 5, physical);
        var root = Node(Flow("root"), 2, facts:
        [
            new(ExecutionCausalEvidenceKind.AttributedPreparation, "prep", "preparation"),
            new(ExecutionCausalEvidenceKind.ToolFlow, "tool", "tool")
        ]);

        var result = await ExecutionUsageRollup.ReadAsync(root, (key, _) =>
            Task.FromResult<ExecutionUsageNode?>(key.RunId == "preparation" ? preparation : tool), default);

        Assert.IsNull(result.Preparation.AttributedTokens.Input.Value);
        Assert.AreEqual(5L, result.Preparation.AttributedTokens.Total.Value);
        Assert.AreEqual(7L, result.Inclusive.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, result.Preparation.AttributedTokens.Total.Coverage);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, result.Inclusive.Total.Coverage);
    }

    [TestMethod]
    public async Task OverlappingJournalsWithoutProviderTotalsDoNotInventZeroOrReportingCalls()
    {
        var physical = Guid.NewGuid();
        var child = WithoutTotals(Node(Flow("child"), 5, physical));
        var root = WithoutTotals(Node(Flow("root"), 5, physical,
            [new(ExecutionCausalEvidenceKind.AttributedPreparation, "prep", "child")]));

        var result = await ExecutionUsageRollup.ReadAsync(root, (_, _) => Task.FromResult<ExecutionUsageNode?>(child), default);

        foreach (var totals in new[] { result.Inclusive, result.Preparation.AttributedTokens })
        {
            Assert.AreEqual(1, totals.ObservedModelCalls);
            Assert.AreEqual(4L, totals.Input.Value);
            Assert.IsNull(totals.Total.Value);
            Assert.AreEqual(0, totals.Total.ReportingModelCalls);
            Assert.AreEqual(ExecutionMetricCoverage.Unavailable, totals.Total.Coverage);
        }

        static ExecutionUsageNode WithoutTotals(ExecutionUsageNode node)
        {
            var call = node.Direct.ModelCalls.Single();
            var counts = call.Tokens with { Total = null };
            var tokens = ExecutionTokenMetrics.FromUnits([new([counts], null, true)]);
            return node with { Direct = node.Direct with { ModelCalls = [call with { Tokens = counts }], Tokens = tokens } };
        }
    }

    [TestMethod]
    public async Task IncompleteAndUnauthorizedEvidenceDoesNotExposeDescendantsOrPromotePartialUsage()
    {
        var reference = Flow("root");
        var root = Node(reference, 5, facts:
        [
            new(ExecutionCausalEvidenceKind.ToolFlow, "active", "active"),
            new(ExecutionCausalEvidenceKind.ToolFlow, "hidden", "hidden"),
            new(ExecutionCausalEvidenceKind.AttributedPreparation, "foreign", "foreign"),
            new(ExecutionCausalEvidenceKind.ToolFlow, "lost", "lost"),
            new(ExecutionCausalEvidenceKind.UnknownPreparation, "refresh-without-receipt")
        ]);
        var active = Node(Flow("active"), 4, facts: [new(ExecutionCausalEvidenceKind.ToolFlow, "cycle", "root")]);
        active = active with { Direct = active.Direct with { State = ExecutionMetricsState.Collecting }, HasUnclassifiedTools = true };
        var foreign = Node(Flow("foreign") with { Scope = Scope with { WorkspaceId = WorkspaceId.New() } }, 500);

        var result = await ExecutionUsageRollup.ReadAsync(root, (key, _) => key.RunId switch
        {
            "root" => Task.FromResult<ExecutionUsageNode?>(root),
            "active" => Task.FromResult<ExecutionUsageNode?>(active),
            "foreign" => Task.FromResult<ExecutionUsageNode?>(foreign),
            "hidden" => throw new UnauthorizedAccessException(),
            _ => Task.FromResult<ExecutionUsageNode?>(null)
        }, default);

        Assert.AreEqual(9L, result.Inclusive.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, result.Inclusive.Total.Coverage);
        Assert.AreEqual(ExecutionMetricsState.Collecting, result.State);
        Assert.IsTrue(result.HasIncompleteEvidence);
        Assert.IsTrue(result.HasUnknownToolConsumption);
        Assert.IsTrue(result.Preparation.HasUnknownAttribution);
        Assert.IsNull(result.Preparation.AttributedTokens.Total.Value);
        var json = JsonSerializer.Serialize(result);
        foreach (var hidden in new[] { "hidden", "foreign", "lost", "refresh-without-receipt" })
            Assert.DoesNotContain(hidden, json, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task TraversalBoundsLookupsEvenWhenEveryDependencyIsMissing()
    {
        var root = Node(Flow("root"), 5, facts: Enumerable.Range(0, 1000)
            .Select(index => new ExecutionCausalEvidence(ExecutionCausalEvidenceKind.ToolFlow, $"tool-{index}", $"absent-{index}")).ToArray());
        var reads = 0;
        var result = await ExecutionUsageRollup.ReadAsync(root, (_, _) =>
        {
            reads++;
            return Task.FromResult<ExecutionUsageNode?>(null);
        }, default);

        Assert.AreEqual(64, reads);
        Assert.IsTrue(result.DependencyReadLimitReached);
        Assert.IsEmpty(result.Dependencies);
        Assert.AreEqual(5L, result.Inclusive.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, result.Inclusive.Total.Coverage);
    }

    [TestMethod]
    public async Task PriorPreparationReadLimitDoesNotLowerInclusiveCoverage()
    {
        var publications = Enumerable.Range(0, 65).Select(index => Node(Flow($"prior-{index}"), 1)).ToArray();
        var root = Node(Flow("root"), 5, facts: publications
            .Select(node => new ExecutionCausalEvidence(ExecutionCausalEvidenceKind.ReusedPreparation,
                node.Direct.Reference.RunId, node.Direct.Reference.RunId)).ToArray());
        var lookup = publications.ToDictionary(node => node.Direct.Reference);

        var result = await ExecutionUsageRollup.ReadAsync(root,
            (key, _) => Task.FromResult(lookup.GetValueOrDefault(key)), default);

        Assert.IsTrue(result.DependencyReadLimitReached);
        Assert.IsFalse(result.HasIncompleteEvidence);
        Assert.HasCount(64, result.Preparation.PriorObservations);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, result.Preparation.EvidenceCoverage);
        Assert.AreEqual(5L, result.Inclusive.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Complete, result.Inclusive.Total.Coverage);
    }

    [TestMethod]
    public async Task HistoricalToolCandidateRequiresTheRecordedOwnerAndDepthIsBounded()
    {
        var call = Guid.NewGuid();
        var owner = new ToolInvocationOwner(Scope.ScopeRef, Guid.NewGuid(), call, Guid.NewGuid(), Now.AddSeconds(1));
        var nodes = Enumerable.Range(0, 11).Select(index => Node(Flow($"run-{index}") with
        { ToolInvocationOwner = index == 1 ? owner : null }, 1, facts: index is > 0 and < 10
            ? [new(ExecutionCausalEvidenceKind.ToolFlow, $"tool-{index}", $"run-{index + 1}")]
            : [])).ToArray();
        nodes[0] = nodes[0] with { DeferredToolRuns = [new("run-1", owner.AssignmentId, call), new("no-flow-tool", owner.AssignmentId, Guid.NewGuid())] };
        var read = new List<string>();

        var result = await ExecutionUsageRollup.ReadAsync(nodes[0], (key, _) =>
        {
            read.Add(key.RunId);
            return Task.FromResult<ExecutionUsageNode?>(nodes.FirstOrDefault(node => node.Direct.Reference == key));
        }, default);

        Assert.AreEqual(9L, result.Inclusive.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, result.Inclusive.Total.Coverage);
        Assert.DoesNotContain("run-9", read);
        Assert.HasCount(8, result.Dependencies);
    }

    private static FlowRun Flow(string id) => new()
    {
        Id = id,
        FlowId = new("flow"),
        FlowVersion = "1.0.0",
        WorkspaceId = Scope.WorkspaceId,
        Scope = Scope,
        Input = JsonSerializer.SerializeToElement(new { }),
        CreatedAt = Now,
        DefinitionSnapshot = new(Scope.ScopeRef, new("flow"), "1.0.0", null, new DirectFlowDefinition(new(FlowTargetKind.Agent, "agent")),
            new Dictionary<string, string>(), Now)
    };

    private static ExecutionUsageNode Node(FlowRun flow, int total, Guid? modelCall = null, ExecutionCausalEvidence[]? facts = null)
    {
        var counts = new ExecutionTokenCounts(total - 1, 1, total);
        var metrics = new ExecutionDirectMetrics(new(ExecutionRunKind.FlowRun, flow.ExecutionScopeRef, flow.Id), flow.Scope.AccessScopeRef,
            new("flow", "1.0.0", null, null, null), "Succeeded", ExecutionMetricsState.Final, Now, Now, Now, TimeSpan.Zero, true,
            ExecutionTokenMetrics.FromUnits([new([counts], null, true)]), [],
            [new(modelCall ?? Guid.NewGuid(), "model", "provider", null, "agent", null, null, null, null, null, null, Now, Now, true, counts)],
            new(0, 0, ExecutionMetricCoverage.Complete, null, 0));
        return new(metrics, flow.Scope.Exact, flow, facts ?? [], false, false);
    }
}
