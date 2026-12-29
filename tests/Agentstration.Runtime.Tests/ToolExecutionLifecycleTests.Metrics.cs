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
    [DataRow("missingPosition", ExecutionMetricCoverage.Partial)]
    [DataRow("duplicatePosition", ExecutionMetricCoverage.Partial)]
    [DataRow("completePositions", ExecutionMetricCoverage.Complete)]
    [DataRow("missingPastSuccess", ExecutionMetricCoverage.Partial)]
    [DataRow("lostBatch", ExecutionMetricCoverage.Partial)]
    [DataRow("deniedBatch", ExecutionMetricCoverage.Complete)]
    [DataRow("missingPayload", ExecutionMetricCoverage.Partial)]
    public async Task AgentMetricsRequireAConsistentSnapshotAndCompleteJournal(string scenario, ExecutionMetricCoverage expected)
    {
        var run = Run();
        var store = new ProjectionRuntimeRunStore(run);
        var pipeline = new ToolExecutionPipeline(new DelegateInvoker((_, _) => ValueTask.FromResult<JsonElement?>(null)),
            [new RuntimeToolExecutionEventSink(new RuntimeRunStateManager(store, TimeProvider.System))], new AdvancingTimeProvider());
        var workId = Guid.NewGuid();
        await pipeline.ExecuteAsync(Context() with { ToolCallId = workId.ToString("D"), InvocationId = $"awp-deferred:{Guid.NewGuid():D}" });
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
                events.RemoveAt(events.Count - 1);
                break;
            case "conflict":
                await store.AppendEventAsync(events[^1] with
                {
                    Kind = RuntimeRunEventKind.ToolCallFailed,
                    ToolCall = call with { State = RuntimeRunState.Failed }
                }, default);
                break;
            case "missingPosition":
            case "duplicatePosition":
            case "completePositions":
            case "missingPastSuccess":
            case "lostBatch":
            case "deniedBatch":
                var count = scenario is "missingPosition" or "duplicatePosition" or "completePositions" ? 2 : 1;
                var batch = Guid.NewGuid();
                await store.AppendEventAsync(events[0] with
                {
                    Kind = RuntimeRunEventKind.StatusChanged,
                    ToolCall = null,
                    EventId = batch,
                    DeferredTool = new(batch, 1, count)
                }, default);
                await store.AppendEventAsync(events[^1] with
                {
                    EventId = Guid.NewGuid(),
                    DeferredTool = new(batch, 1, count, 1, "other", scenario switch
                    {
                        "lostBatch" => "deferred_tool_outcome_uncertain",
                        "missingPastSuccess" => null,
                        _ => "deferred_tool_approval_denied"
                    })
                }, default);
                if (scenario == "duplicatePosition") await store.AppendEventAsync(events[^1], default);
                if (scenario == "completePositions")
                {
                    await store.AppendEventAsync(events[^1] with
                    {
                        EventId = Guid.NewGuid(),
                        DeferredTool = new(batch, 1, count, 2, "third", "deferred_tool_approval_expired")
                    }, default);
                    await store.AppendEventAsync(events[^1], default);
                }
                await store.AppendEventAsync(events[^1] with
                {
                    EventId = workId,
                    DeferredTool = new(Guid.NewGuid(), 2, 1, 1, call.ToolId, null)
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
        runtime.Setup(value => value.ReadMetricsExactAsync(scope, run.Id, default))
            .ReturnsAsync(new ExecutionMetricProjection<RuntimeRunEvent>(events, scenario is not ("hole" or "truncated")));
        var metrics = await Reader(runtime.Object, run.Scope).GetAsync(new(ExecutionRunKind.AgentRun, scope, run.Id), default);
        runtime.Verify(store => store.ListEventsExactAsync(scope, run.Id, It.IsAny<long>(), default), Times.Never);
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

        var tools = await ReadFlowTools(scope, flow, events);
        Assert.AreEqual(expected, tools.Coverage);
        Assert.AreEqual(scenario == "unidentified" ? null : (int?)1, tools.ObservedCalls);
        Assert.AreEqual(scenario == "unidentified" ? null : (int?)2, tools.ObservedAttempts);
        Assert.AreEqual(cancelled ? null : (long?)22, tools.EstimatedResultTokens);
        Assert.AreEqual(cancelled ? 0 : 1, tools.AttemptsWithResultEstimate);

        void Add(FlowRunEventType type, string invocation, string outcome, string tool = "search") =>
            events.Add(new(scope.ScopeRef, flow.Id, events.Count + 1, type, step.StepName, JsonSerializer.SerializeToElement(new
            {
                ToolCallId = "call",
                InvocationId = scenario == "unidentified" ? " " : invocation,
                ToolId = tool,
                EstimatedResultTokens = outcome == "succeeded" ? 22 : (int?)null,
                Outcome = outcome
            }), now));
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("retry", ExecutionMetricCoverage.Complete)]
    [DataRow("lateReplay", ExecutionMetricCoverage.Complete)]
    [DataRow("relayOnlySuccess", ExecutionMetricCoverage.Partial)]
    [DataRow("missingDirectRetry", ExecutionMetricCoverage.Partial)]
    [DataRow("wrongTool", ExecutionMetricCoverage.Partial)]
    [DataRow("wrongNamespace", ExecutionMetricCoverage.Partial)]
    [DataRow("wrongAttempt", ExecutionMetricCoverage.Partial)]
    public async Task OnlyThePinnedDirectToolCanProveAFlowStepRetry(string scenario, ExecutionMetricCoverage expected)
    {
        var scope = Run().Scope;
        var step = new FlowStepRun
        {
            StepName = "collect",
            StepType = "tool",
            Status = FlowStepRunStatus.Succeeded,
            Attempt = scenario == "relayOnlySuccess" ? 1 : 2,
            Tools = scenario is "wrongTool" or "wrongNamespace" ? [] : ["search"]
        };
        var flow = ToolFlow(scope, step);
        var events = new List<FlowRunEvent>();
        var direct = $"flow:{flow.Id}:step:{step.StepName}";
        var tool = scenario == "wrongTool" ? "unrelated" : "search";
        Add(1, tool, false);
        Add(1, "target", step.Attempt == 1, ":relay:abc");
        if (step.Attempt == 2)
        {
            if (scenario != "missingDirectRetry") Add(scenario == "wrongAttempt" ? 3 : 2, tool, true);
            Add(2, "target", true, ":relay:abc");
        }

        var attempts = events.Count / 2;
        if (scenario == "lateReplay") Add(1, tool, false);
        var metrics = await ReadFlowTools(scope, flow, events);
        Assert.AreEqual(expected, metrics.Coverage);
        Assert.AreEqual(2, metrics.ObservedCalls);
        Assert.AreEqual(attempts, metrics.ObservedAttempts);

        void Add(int number, string toolId, bool succeeded, string suffix = "")
        {
            var payload = JsonSerializer.SerializeToElement(new
            {
                ToolCallId = direct + suffix,
                InvocationId = $"{direct}:attempt:{number}{suffix}",
                ToolId = toolId,
                ToolNamespace = scenario == "wrongNamespace" ? "foreign" : ResourceNamespace.DefaultValue
            });
            foreach (var type in new[] { FlowRunEventType.ToolCallStarted,
                succeeded ? FlowRunEventType.ToolCallCompleted : FlowRunEventType.ToolCallFailed })
                events.Add(new(scope.ScopeRef, flow.Id, events.Count + 1, type, step.StepName, payload, flow.CreatedAt));
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(FlowStepRunStatus.NotStarted, FlowRunEventType.StepRunCompleted)]
    [DataRow(FlowStepRunStatus.Skipped, FlowRunEventType.StepRunStarted)]
    [DataRow(FlowStepRunStatus.Skipped, FlowRunEventType.ParticipantTurnStarted)]
    [DataRow(FlowStepRunStatus.Skipped, FlowRunEventType.ParticipantTurnCompleted)]
    [DataRow(FlowStepRunStatus.NotStarted, FlowRunEventType.StepRunFailed)]
    public async Task AContradictoryStepJournalCannotProveZero(FlowStepRunStatus status, FlowRunEventType type)
    {
        var scope = Run().Scope;
        var kind = type is FlowRunEventType.ParticipantTurnStarted or FlowRunEventType.ParticipantTurnCompleted ? "agent" : "tool";
        var flow = ToolFlow(scope, new() { StepName = "collect", StepType = kind, Status = status });
        var empty = await ReadFlowTools(scope, flow, []);
        Assert.AreEqual(ExecutionMetricCoverage.Complete, empty.Coverage);
        Assert.AreEqual(0, empty.ObservedCalls);
        var unknown = await ReadFlowTools(scope, flow, [new(scope.ScopeRef, flow.Id, 1, type, "collect", null, flow.CreatedAt)]);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, unknown.Coverage);
        Assert.IsNull(unknown.ObservedCalls);
        Assert.IsNull(unknown.ObservedAttempts);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(FlowStepRunStatus.Skipped)]
    [DataRow(FlowStepRunStatus.NotStarted)]
    public async Task InactiveAgentStepCannotHideReportedModelUsage(FlowStepRunStatus status)
    {
        var scope = Run().Scope;
        var flow = ToolFlow(scope, new() { StepName = "collect", StepType = "agent", Status = status });
        var completed = new FlowRunEvent(scope.ScopeRef, flow.Id, 1, FlowRunEventType.StepRunCompleted, "collect",
            JsonSerializer.SerializeToElement(new { usage = new { totalTokens = 15 } }), flow.CreatedAt)
        { StepExecutionId = Guid.NewGuid() };
        var flows = new Mock<IFlowRepository>();
        flows.Setup(value => value.GetRunExactAsync(scope.ScopeRef, flow.Id, default)).ReturnsAsync(new StoredFlowRun(flow, "v1", flow.CreatedAt));
        flows.Setup(value => value.ReadMetricsExactAsync(scope.ScopeRef, flow.Id, default))
            .ReturnsAsync(new ExecutionMetricProjection<FlowRunEvent>([completed], true));
        var result = await Reader(Mock.Of<IRuntimeRunStore>(), scope, flows.Object)
            .GetAsync(new(ExecutionRunKind.FlowRun, scope.ScopeRef, flow.Id), default);
        Assert.IsNotNull(result);
        Assert.AreEqual(15L, result.Tokens.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, result.Tokens.Total.Coverage);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, result.Tokens.ModelCallCoverage);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, result.Tools.Coverage);
        var finalized = await new FlowRunTokenUsageConsolidator(flows.Object).FinalizeAsync(flow, default);
        Assert.AreEqual(15L, finalized.Direct.TotalTokens);
        Assert.AreEqual(FlowRunTokenUsageCoverage.Partial, finalized.Direct.Coverage);
        Assert.AreEqual(15L, finalized.Inclusive.TotalTokens);
        Assert.AreEqual(FlowRunTokenUsageCoverage.Partial, finalized.Inclusive.Coverage);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task AnAttemptOnASkippedStepCannotProveZeroEvenWithoutEvents()
    {
        var scope = Run().Scope;
        var flow = ToolFlow(scope, new() { StepName = "collect", StepType = "tool", Status = FlowStepRunStatus.Skipped, Attempt = 1 });
        var tools = await ReadFlowTools(scope, flow, []);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, tools.Coverage);
        Assert.IsNull(tools.ObservedCalls);
        Assert.IsNull(tools.ObservedAttempts);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("replaced", ExecutionMetricCoverage.Partial)]
    [DataRow("wrongWork", ExecutionMetricCoverage.Partial)]
    [DataRow("wrongTool", ExecutionMetricCoverage.Partial)]
    [DataRow("expired", ExecutionMetricCoverage.Partial)]
    [DataRow("missing", ExecutionMetricCoverage.Partial)]
    [DataRow("otherRun", ExecutionMetricCoverage.Complete)]
    [DataRow("notDispatched", ExecutionMetricCoverage.Complete)]
    public async Task ContextPreparationUsesTheOwningRunWithoutATurn(string scenario, ExecutionMetricCoverage expected)
    {
        var scope = Run().Scope;
        var flow = ToolFlow(scope, new() { StepName = "collect", StepType = "agent", Status = FlowStepRunStatus.Failed })
            with
        { Status = FlowRunStatus.Failed };
        var first = new RuntimeDeferredToolWork(Guid.NewGuid(), "ctx", "search", Guid.NewGuid(), 1, "first",
            Guid.Empty, Guid.Empty, null, flow.CreatedAt, Guid.NewGuid())
        { PreparationRunId = flow.Id, AttemptNumber = 1 };
        var second = first with
        {
            Id = Guid.NewGuid(),
            CallId = "second",
            ExecutionId = scenario is "expired" or "missing" or "otherRun" ? Guid.NewGuid() : null,
            PreparationRunId = scenario == "otherRun" ? "another" : flow.Id,
            ExpiredWithoutResult = scenario is "expired" or "otherRun"
        };
        var suspension = new RuntimeAssignmentAttempt
        {
            Id = new(Guid.NewGuid()),
            WorkerId = new(Guid.NewGuid()),
            WorkerSessionId = new(Guid.NewGuid()),
            FencingGeneration = 1,
            AcquiredAt = flow.CreatedAt,
            LeaseExpiresAt = flow.CreatedAt,
            LastHeartbeatAt = flow.CreatedAt,
            State = RuntimeAssignmentAttemptState.Suspended
        };
        var assignment = new RuntimeWorkerAssignment
        {
            Id = new(Guid.NewGuid()),
            WorkspaceId = Workspace,
            TargetRunId = flow.Id,
            TargetKind = RuntimeAssignmentTargetKind.FlowRun,
            RuntimeCapability = "runtime",
            RuntimeCapabilityVersion = "1",
            ExecutionMaterialVersion = "1",
            ExecutionMaterialDigest = "digest",
            ExecutionMaterialId = "material",
            CreatedAt = flow.CreatedAt,
            UpdatedAt = flow.CreatedAt,
            State = RuntimeAssignmentState.Failed,
            Attempts = scenario == "replaced" ? [suspension, suspension with { Id = new(Guid.NewGuid()) }] : [suspension],
            DeferredBatch = new(Guid.NewGuid(), "ctx", [first, second]) { PreparationKey = "ctx" }
        };
        var assignments = new Mock<IRuntimeWorkerAssignmentStore>();
        assignments.Setup(value => value.ReadAssignmentMetricsExactAsync(scope.ScopeRef, assignment.TargetKind, flow.Id, default))
            .ReturnsAsync(RuntimeAssignmentMetrics.From(assignment));
        var payload = JsonSerializer.SerializeToElement(new
        {
            ToolCallId = (scenario == "wrongWork" ? Guid.NewGuid() : first.Id).ToString("D"),
            InvocationId = $"awp-deferred:{first.ExecutionId:D}",
            ToolId = scenario == "wrongTool" ? "unrelated" : first.ToolId
        });
        var metrics = await ReadFlowTools(scope, flow, [
            new(scope.ScopeRef, flow.Id, 1, FlowRunEventType.ToolCallStarted, "collect", payload, flow.CreatedAt),
            new(scope.ScopeRef, flow.Id, 2, FlowRunEventType.ToolCallCompleted, "collect", payload, flow.CreatedAt)
        ], assignments.Object);
        Assert.AreEqual(expected, metrics.Coverage);
        Assert.AreEqual(1, metrics.ObservedCalls);
        Assert.AreEqual(1, metrics.ObservedAttempts);
    }

    private static FlowRun ToolFlow(RuntimeRunScope scope, FlowStepRun step) => new()
    {
        Id = "flow-run",
        WorkspaceId = Workspace,
        Scope = new(scope.TenantId, Workspace, scope.PrincipalId),
        FlowId = new("flow"),
        FlowVersion = "1.0.0",
        CreatedAt = DateTimeOffset.UnixEpoch,
        Input = JsonSerializer.SerializeToElement(new { }),
        DefinitionSnapshot = new(scope.ScopeRef, new("flow"), "1.0.0", null,
            new DirectFlowDefinition(new(FlowTargetKind.Agent, "agent")), new Dictionary<string, string>(), DateTimeOffset.UnixEpoch,
            new FlowGraphDefinition
            {
                EntryStep = step.StepName,
                Steps = [step.StepType == "tool" ? new ToolFlowStepDefinition { Name = step.StepName, Tool = new("search") }
                    : new AgentFlowStepDefinition { Name = step.StepName, Agent = new("lookup") }]
            }),
        Status = FlowRunStatus.Succeeded,
        Steps = [step]
    };

    private static async Task<ExecutionToolMetrics> ReadFlowTools(RuntimeRunScope scope, FlowRun flow,
        IReadOnlyList<FlowRunEvent> events, IRuntimeWorkerAssignmentStore? assignments = null)
    {
        var flows = new Mock<IFlowRepository>();
        flows.Setup(value => value.GetRunExactAsync(scope.ScopeRef, flow.Id, default)).ReturnsAsync(new StoredFlowRun(flow, "v1", flow.CreatedAt));
        flows.Setup(value => value.ReadMetricsExactAsync(scope.ScopeRef, flow.Id, default))
            .ReturnsAsync(new ExecutionMetricProjection<FlowRunEvent>(events, true));
        var metrics = await Reader(Mock.Of<IRuntimeRunStore>(), scope, flows.Object, assignments)
            .GetAsync(new(ExecutionRunKind.FlowRun, scope.ScopeRef, flow.Id), default);
        flows.Verify(store => store.ReadRunEventPageAsync(scope.ScopeRef, flow.Id, It.IsAny<long>(), It.IsAny<int>(), default), Times.Never);
        return metrics!.Tools;
    }

    private static ExecutionMetricsQueryService Reader(IRuntimeRunStore store, RuntimeRunScope scope, IFlowRepository? flows = null,
        IRuntimeWorkerAssignmentStore? assignments = null)
    {
        var caller = new RequestContext(scope.PrincipalId, scope.TenantId, scope.WorkspaceId.Value);
        return new(store, flows ?? Mock.Of<IFlowRepository>(), assignments ?? Mock.Of<IRuntimeWorkerAssignmentStore>(),
            Mock.Of<IRuntimeRunExecutionScope>(), Mock.Of<IFlowRunExecutionScope>(),
            Mock.Of<ICurrentRequestContext>(context => context.AccessMode == ControlPlaneAccessMode.Workspace && context.Current == caller));
    }
}
