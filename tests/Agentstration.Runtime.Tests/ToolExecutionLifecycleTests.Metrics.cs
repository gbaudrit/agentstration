using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Moq;

namespace Agentstration.Runtime.Tests;

public sealed partial class ToolExecutionLifecycleTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task MetricsReconcileFailureCancellationAndRetryAgainstTheRuntimeStatus()
    {
        var store = new ProjectionRuntimeRunStore(Run());
        var pipeline = new ToolExecutionPipeline(new DelegateInvoker((context, _) => context.InvocationId switch
        {
            "failed" => throw new InvalidOperationException(),
            "cancelled" => throw new OperationCanceledException(),
            _ => ValueTask.FromResult<JsonElement?>(null)
        }), [new RuntimeToolExecutionEventSink(new RuntimeRunStateManager(store, TimeProvider.System))], new AdvancingTimeProvider());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await pipeline.ExecuteAsync(Context() with { InvocationId = "failed" }));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            await pipeline.ExecuteAsync(Context() with { InvocationId = "cancelled" }));
        await pipeline.ExecuteAsync(Context());

        var run = store.Current.Value;
        var reader = Reader(store, run.Scope);
        var reference = new ExecutionRunReference(ExecutionRunKind.AgentRun, run.Scope.ScopeRef, run.Id);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, (await reader.GetAsync(reference, default))!.Tools.Coverage);

        await store.UpdateAsync(run with { Status = run.Status with { State = RuntimeRunState.Succeeded } }, store.Current.ETag, default);
        var complete = (await reader.GetAsync(reference, default))!.Tools;
        Assert.AreEqual(ExecutionMetricCoverage.Complete, complete.Coverage);
        Assert.AreEqual(1, complete.ObservedCalls);
        Assert.AreEqual(3, complete.ObservedAttempts);
        Assert.AreEqual(1, complete.AttemptsWithResultEstimate);

        // A missing terminal append must not be repaired by the status write that preceded it.
        store.Events.RemoveAt(store.Events.Count - 1);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, (await reader.GetAsync(reference, default))!.Tools.Coverage);
        store.Events.Clear();
        var legacy = (await reader.GetAsync(reference, default))!.Tools;
        Assert.AreEqual(ExecutionMetricCoverage.Partial, legacy.Coverage);
        Assert.AreEqual(1, legacy.ObservedAttempts);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("replay", ExecutionMetricCoverage.Complete)]
    [DataRow("counter", ExecutionMetricCoverage.Partial)]
    [DataRow("hole", ExecutionMetricCoverage.Partial)]
    [DataRow("truncated", ExecutionMetricCoverage.Partial)]
    [DataRow("unstable", ExecutionMetricCoverage.Partial)]
    [DataRow("conflict", ExecutionMetricCoverage.Partial)]
    [DataRow("missingPayload", ExecutionMetricCoverage.Partial)]
    public async Task AgentMetricsRequireAConsistentSnapshotAndCompleteJournal(string scenario, ExecutionMetricCoverage expected)
    {
        var run = Run();
        var store = new ProjectionRuntimeRunStore(run);
        var pipeline = new ToolExecutionPipeline(new DelegateInvoker((_, _) => ValueTask.FromResult<JsonElement?>(null)),
            [new RuntimeToolExecutionEventSink(new RuntimeRunStateManager(store, TimeProvider.System))], new AdvancingTimeProvider());
        await pipeline.ExecuteAsync(Context());
        var call = store.Current.Value.Status.ToolCalls.Single();
        var events = store.Events;
        switch (scenario)
        {
            case "replay":
                foreach (var entry in events.ToArray()) await store.AppendEventAsync(entry, default);
                break;
            case "counter":
                call = call with { Attempt = 2 };
                break;
            case "hole":
                events.RemoveAt(1);
                break;
            case "truncated":
                while (events.Count < 4001)
                    await store.AppendEventAsync(events[0] with { Kind = RuntimeRunEventKind.Metrics, ToolCall = null }, default);
                break;
            case "conflict":
                await store.AppendEventAsync(events[^1] with
                {
                    Kind = RuntimeRunEventKind.ToolCallFailed,
                    ToolCall = call with { State = RuntimeRunState.Failed }
                }, default);
                break;
            case "missingPayload":
                await store.AppendEventAsync(events[0] with { ToolCall = null }, default);
                break;
        }

        var scope = run.Scope.ScopeRef;
        var snapshot = store.Current with { Value = run with { Status = run.Status with { State = RuntimeRunState.Failed, ToolCalls = [call] } } };
        var runtime = new Mock<IRuntimeRunStore>();
        runtime.SetupSequence(value => value.GetExactAsync(scope, run.Id, default))
            .ReturnsAsync(snapshot).ReturnsAsync(scenario == "unstable" ? snapshot with { ETag = "changed" } : snapshot);
        runtime.Setup(value => value.ListEventsExactAsync(scope, run.Id, It.IsAny<long>(), default))
            .ReturnsAsync((ResourceScopeRef _, string _, long cursor, CancellationToken _) =>
                events.Where(entry => entry.Sequence > cursor).Take(1000).ToArray());
        var metrics = await Reader(runtime.Object, run.Scope).GetAsync(new(ExecutionRunKind.AgentRun, scope, run.Id), default);
        Assert.IsNotNull(metrics);
        Assert.AreEqual(expected, metrics.Tools.Coverage);
        Assert.AreEqual(1, metrics.Tools.ObservedCalls);
        Assert.AreEqual(1, metrics.Tools.ObservedAttempts);
        Assert.AreEqual(1, metrics.Tools.AttemptsWithResultEstimate);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("retry", ExecutionMetricCoverage.Complete)]
    [DataRow("cancelled", ExecutionMetricCoverage.Complete)]
    [DataRow("missingStep", ExecutionMetricCoverage.Partial)]
    [DataRow("missingRetry", ExecutionMetricCoverage.Partial)]
    [DataRow("artifact", ExecutionMetricCoverage.Partial)]
    [DataRow("unpaired", ExecutionMetricCoverage.Partial)]
    [DataRow("mismatch", ExecutionMetricCoverage.Partial)]
    [DataRow("reversed", ExecutionMetricCoverage.Partial)]
    [DataRow("unidentified", ExecutionMetricCoverage.Unavailable)]
    public async Task FlowMetricsReconcileEachReachedToolStepAndPhysicalAttempt(string scenario, ExecutionMetricCoverage expected)
    {
        var scope = Run().Scope;
        var now = DateTimeOffset.UnixEpoch;
        var cancelled = scenario == "cancelled";
        var step = new FlowStepRun
        {
            StepName = "collect",
            StepType = "tool",
            Tools = ["search"],
            Status = cancelled ? FlowStepRunStatus.Cancelled : FlowStepRunStatus.Succeeded,
            Attempt = scenario == "missingRetry" ? 3 : 2
        };
        var flow = new FlowRun
        {
            Id = "flow-run",
            WorkspaceId = Workspace,
            Scope = new(scope.TenantId, Workspace, scope.PrincipalId),
            FlowId = new("flow"),
            FlowVersion = "1.0.0",
            CreatedAt = now,
            Input = JsonSerializer.SerializeToElement(new { }),
            DefinitionSnapshot = new(scope.ScopeRef, new("flow"), "1.0.0", null,
                new DirectFlowDefinition(new(FlowTargetKind.Agent, "agent")), new Dictionary<string, string>(), now),
            Status = cancelled ? FlowRunStatus.Cancelled : FlowRunStatus.Succeeded,
            Steps = scenario == "missingStep" ? [step, step with { StepName = "missing" }] : [step],
            ArtifactProcessing = scenario == "artifact" ? new("parent", "files", 1, 0) : null
        };
        var events = new List<FlowRunEvent>();
        Add(FlowRunEventType.ToolCallStarted, "first", "running");
        if (scenario != "unpaired") Add(FlowRunEventType.ToolCallFailed, "first", "failed");
        Add(FlowRunEventType.ToolCallStarted, "retry", "running");
        Add(cancelled ? FlowRunEventType.ToolCallFailed : FlowRunEventType.ToolCallCompleted,
            "retry", cancelled ? "cancelled" : "succeeded", scenario == "mismatch" ? "other" : "search");
        if (scenario == "reversed")
            (events[0], events[1]) = (events[1] with { Sequence = 1 }, events[0] with { Sequence = 2 });

        var flows = new Mock<IFlowRepository>();
        flows.Setup(value => value.GetRunExactAsync(scope.ScopeRef, flow.Id, default)).ReturnsAsync(new StoredFlowRun(flow, "v1", now));
        flows.Setup(value => value.ReadRunEventPageAsync(scope.ScopeRef, flow.Id, 0, 1000, default)).ReturnsAsync(events);
        var metrics = await Reader(Mock.Of<IRuntimeRunStore>(), scope, flows.Object)
            .GetAsync(new(ExecutionRunKind.FlowRun, scope.ScopeRef, flow.Id), default);
        Assert.IsNotNull(metrics);
        Assert.AreEqual(expected, metrics.Tools.Coverage);
        Assert.AreEqual(scenario == "unidentified" ? null : (int?)1, metrics.Tools.ObservedCalls);
        Assert.AreEqual(scenario == "unidentified" ? null : (int?)2, metrics.Tools.ObservedAttempts);

        void Add(FlowRunEventType type, string invocation, string outcome, string tool = "search") =>
            events.Add(new(scope.ScopeRef, flow.Id, events.Count + 1, type, step.StepName, JsonSerializer.SerializeToElement(new
            {
                ToolCallId = "call",
                InvocationId = scenario == "unidentified" ? " " : invocation,
                ToolId = tool,
                Outcome = outcome
            }), now));
    }

    private static ExecutionMetricsQueryService Reader(IRuntimeRunStore store, RuntimeRunScope scope, IFlowRepository? flows = null)
    {
        var caller = new RequestContext(scope.PrincipalId, scope.TenantId, scope.WorkspaceId.Value);
        return new(store, flows ?? Mock.Of<IFlowRepository>(), Mock.Of<IRuntimeWorkerAssignmentStore>(),
            Mock.Of<IRuntimeRunExecutionScope>(), Mock.Of<IFlowRunExecutionScope>(),
            Mock.Of<ICurrentRequestContext>(context => context.AccessMode == ControlPlaneAccessMode.Workspace && context.Current == caller));
    }
}
