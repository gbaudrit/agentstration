using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class RuntimeFlowCollectionTraversalTests
{
    private static readonly JsonElement EmptyArguments = JsonSerializer.SerializeToElement(new { });

    [TestMethod]
    public async Task ReplayingAPageUsesFrozenArgumentsAndChecksAuthorizationAndLease()
    {
        var clock = new TraversalClock();
        var reader = Reader(clock);
        reader.Setup(value => value.ReadAsync(It.IsAny<FlowCollectionSourceContext>(), It.IsAny<FlowCollectionSourceLease>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FlowCollectionSourcePage(JsonSerializer.SerializeToElement(new[] { "red" }), null));
        var state = StateStore();
        var (run, iteration) = Fixture();
        var traversal = new RuntimeFlowCollectionTraversal(state, [reader.Object], clock);
        var page = await traversal.ReadAsync(run, iteration, 0, EmptyArguments, default);
        Assert.IsTrue(page.IsLast);
        Assert.AreEqual("red", page.Items.Single().GetString());

        var replacement = new RuntimeFlowCollectionTraversal(state, [reader.Object], clock);
        var replay = await replacement.ReadAsync(run, iteration, 0, EmptyArguments, default);
        Assert.IsTrue(JsonElement.DeepEquals(page.Items.Single(), replay.Items.Single()));
        var changed = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => replacement.ReadAsync(
            run, iteration, 0, JsonSerializer.SerializeToElement(new { changed = true }), default));
        Assert.AreEqual("foreach_source_arguments_changed", changed.Code);
        await replacement.VerifyItemAsync(run, iteration.Name, 0, page.Items.Single(), default);
        var outside = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            replacement.VerifyItemAsync(run, iteration.Name, 1, page.Items.Single(), default));
        Assert.AreEqual("foreach_source_item_not_admitted", outside.Code);

        reader.Setup(value => value.AuthorizeAsync(It.IsAny<FlowCollectionSourceContext>(), It.IsAny<FlowCollectionSourceLease>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RuntimeGovernedOperationException("test_access_revoked", "Fixture revoked collection use."));
        var denied = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            replacement.ReadAsync(run, iteration, 0, EmptyArguments, default));
        Assert.AreEqual("test_access_revoked", denied.Code);
        clock.Now += TimeSpan.FromMinutes(6);
        var expired = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            replacement.ReadAsync(run, iteration, 0, EmptyArguments, default));
        Assert.AreEqual("foreach_source_lease_expired", expired.Code);
        reader.Verify(value => value.ReadAsync(It.IsAny<FlowCollectionSourceContext>(), It.IsAny<FlowCollectionSourceLease>(), null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task PageContextIsAdmittedWithAnIndependentMeasurement()
    {
        var clock = new TraversalClock();
        var reader = Reader(clock);
        var (run, iteration) = Fixture();
        iteration = iteration with
        {
            Source = iteration.Source! with
            {
                ArrayPath = ["measurements"],
                PageContext = new Dictionary<string, IReadOnlyList<string>> { ["station"] = ["metadata", "station"] }
            }
        };
        var body = JsonSerializer.SerializeToElement(new { metadata = new { station = "north" }, measurements = new[] { -3, 5 } });
        reader.Setup(value => value.ReadAsync(It.IsAny<FlowCollectionSourceContext>(), It.IsAny<FlowCollectionSourceLease>(),
            null, It.IsAny<CancellationToken>())).ReturnsAsync(new FlowCollectionSourcePage(body, null));
        var state = StateStore();

        var admitted = await new RuntimeFlowCollectionTraversal(state, [reader.Object], clock)
            .ReadAsync(run, iteration, 0, EmptyArguments, default);
        var replacement = new RuntimeFlowCollectionTraversal(state, [reader.Object], clock);
        var replay = await replacement.ReadAsync(run, iteration, 0, EmptyArguments, default);

        CollectionAssert.AreEqual(new[] { -3, 5 }, replay.Items.Select(value => value.GetProperty("item").GetInt32()).ToArray());
        Assert.IsTrue(replay.Items.All(value => value.GetProperty("context").GetProperty("station").GetString() == "north"));
        Assert.IsTrue(JsonElement.DeepEquals(admitted.Items[0], replay.Items[0]));
        await replacement.VerifyItemAsync(run, iteration.Name, 0, replay.Items[0], default);
    }

    [TestMethod]
    [DataRow("continuation", "foreach_source_continuation_unsupported")]
    [DataRow("no-progress", "foreach_source_no_progress")]
    [DataRow("items", "foreach_source_item_limit")]
    [DataRow("pages", "foreach_source_page_limit")]
    [DataRow("bytes", "foreach_source_page_size")]
    [DataRow("array", "foreach_source_array_missing")]
    public async Task InvalidCollectionsAreRefusedBeforeTheirItemsAreAdmitted(string scenario, string code)
    {
        var clock = new TraversalClock();
        var reader = Reader(clock);
        var (run, iteration) = Fixture();
        var maximumPages = scenario == "pages" ? 1 : 3;
        iteration = iteration with { Source = iteration.Source! with { MaximumPages = maximumPages } };
        reader.Setup(value => value.SupportsDurableContinuation(It.IsAny<FlowCollectionSource>())).Returns(scenario != "continuation");
        var value = scenario switch
        {
            "items" => JsonSerializer.SerializeToElement(new[] { 1, 2, 3 }),
            "bytes" => JsonSerializer.SerializeToElement(new[] { new string('a', FlowCollectionSource.MaximumPageBytes) }),
            "array" => JsonSerializer.SerializeToElement(new { text = "scalar" }),
            _ => JsonSerializer.SerializeToElement(new[] { "row" })
        };
        reader.Setup(provider => provider.ReadAsync(It.IsAny<FlowCollectionSourceContext>(), It.IsAny<FlowCollectionSourceLease>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FlowCollectionSourcePage(value, scenario is "no-progress" or "pages" ? "more" : null));
        var traversal = new RuntimeFlowCollectionTraversal(StateStore(), [reader.Object], clock);

        if (scenario == "no-progress")
            Assert.IsFalse((await traversal.ReadAsync(run, iteration, 0, EmptyArguments, default)).IsLast);
        var error = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            traversal.ReadAsync(run, iteration, scenario == "no-progress" ? 1 : 0, EmptyArguments, default));
        Assert.AreEqual(code, error.Code);
        var unadmitted = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            traversal.VerifyItemAsync(run, iteration.Name, scenario == "no-progress" ? 1 : 0, value, default));
        Assert.AreEqual("foreach_source_item_not_admitted", unadmitted.Code);
    }

    private static Mock<IFlowCollectionSourceReader> Reader(TraversalClock clock)
    {
        var reader = new Mock<IFlowCollectionSourceReader>();
        reader.SetupGet(value => value.Kind).Returns("inventory");
        reader.Setup(value => value.SupportsDurableContinuation(It.IsAny<FlowCollectionSource>())).Returns(true);
        reader.Setup(value => value.AdmitAsync(It.IsAny<FlowCollectionSourceContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FlowCollectionSourceLease("collection-A", null, clock.Now.AddMinutes(5)));
        return reader;
    }

    private static IRuntimeExecutionStateStore StateStore()
    {
        var records = new Dictionary<(ResourceScopeRef Scope, string Run, string Type, string Id), RuntimeExecutionState>();
        var store = new Mock<IRuntimeExecutionStateStore>(MockBehavior.Strict);
        store.Setup(value => value.TryCreateAsync(It.IsAny<RuntimeExecutionState>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RuntimeExecutionState state, CancellationToken _) =>
                records.TryAdd((state.ScopeRef, state.RunId, state.RuntimeType, state.StateId), state));
        store.Setup(value => value.GetExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResourceScopeRef scope, string runId, string type, string id, CancellationToken _) =>
                records.GetValueOrDefault((scope, runId, type, id)));
        store.Setup(value => value.ListExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResourceScopeRef scope, string runId, string type, string parent, CancellationToken _) =>
                (IReadOnlyList<RuntimeExecutionState>)records.Values.Where(state =>
                    state.ScopeRef == scope && state.RunId == runId && state.RuntimeType == type && state.ParentStateId == parent).ToArray());
        return store.Object;
    }

    private static (FlowRun Run, ForeachFlowStepDefinition Step) Fixture()
    {
        var scope = new FlowRunScope(Guid.NewGuid(), new(Guid.NewGuid()), Guid.NewGuid());
        var id = new FlowId("traversal");
        var step = new ForeachFlowStepDefinition
        {
            Name = "loop",
            MaximumItems = 2,
            Source = new() { Kind = "inventory", Resource = new("warehouse"), Output = "stock", Mode = FlowCollectionReadMode.Paged }
        };
        return (new FlowRun
        {
            Id = "run",
            FlowId = id,
            FlowVersion = "1.0.0",
            Scope = scope,
            WorkspaceId = scope.WorkspaceId,
            Input = EmptyArguments,
            CreatedAt = DateTimeOffset.UnixEpoch,
            DefinitionSnapshot = new(scope.ScopeRef, id, "1.0.0", null,
                new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused")), new Dictionary<string, string>(), DateTimeOffset.UnixEpoch),
            Steps = [new() { StepName = step.Name, StepType = "foreach", Attempt = 1 }]
        }, step);
    }

    private sealed class TraversalClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
