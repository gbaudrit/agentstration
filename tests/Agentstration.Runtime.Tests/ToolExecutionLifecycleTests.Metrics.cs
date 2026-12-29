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
    [DataRow("consistent", ExecutionMetricCoverage.Complete)]
    [DataRow("execution", ExecutionMetricCoverage.Partial)]
    [DataRow("model", ExecutionMetricCoverage.Partial)]
    [DataRow("denied", ExecutionMetricCoverage.Partial)]
    [DataRow("missing", ExecutionMetricCoverage.Partial)]
    [DataRow("undispatched", ExecutionMetricCoverage.Partial)]
    [DataRow("deniedButStarted", ExecutionMetricCoverage.Partial)]
    [DataRow("malformedMarker", ExecutionMetricCoverage.Partial)]
    [DataRow("wrongSuspension", ExecutionMetricCoverage.Partial)]
    public async Task CurrentDeferredBatchRequiresMatchingResultEvidence(string scenario, ExecutionMetricCoverage expected)
    {
        var run = Run();
        var store = new ProjectionRuntimeRunStore(run);
        var manager = new RuntimeRunStateManager(store, TimeProvider.System);
        var work = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var model = Guid.NewGuid();
        var turn = Guid.NewGuid();
        var batch = Guid.NewGuid();
        var context = Context() with
        {
            ToolCallId = work.ToString("D"),
            InvocationId = $"awp-deferred:{execution:D}",
            ModelToolCallId = model
        };
        var now = run.Status.CreatedAt;
        await manager.ProjectToolCallAsync(run.Scope.ScopeRef, run.Id, new ToolExecutionStarted(context, now), default);
        await manager.ProjectToolCallAsync(run.Scope.ScopeRef, run.Id, new ToolExecutionCompleted(context, now, TimeSpan.Zero), default);
        await manager.TransitionAsync(store.Current, RuntimeRunState.Succeeded, null, null, default);
        var dispatched = scenario is not ("undispatched" or "deniedButStarted");
        var denied = scenario is "denied" or "deniedButStarted" ? "deferred_tool_approval_denied" : null;
        await store.AppendEventAsync(new()
        {
            ScopeRef = run.Scope.ScopeRef,
            RunId = run.Id,
            EventId = batch,
            Kind = RuntimeRunEventKind.StatusChanged,
            Timestamp = now,
            DeferredTool = new(batch, 1, 1) { ExecutionId = scenario == "malformedMarker" ? execution : null }
        }, default);
        if (scenario != "missing")
            await store.AppendEventAsync(new()
            {
                ScopeRef = run.Scope.ScopeRef,
                RunId = run.Id,
                EventId = work,
                Kind = RuntimeRunEventKind.StatusChanged,
                Timestamp = now,
                DeferredTool = new(batch, scenario == "wrongSuspension" ? 2 : 1, 1, 1, context.ToolId, denied)
                {
                    ExecutionId = scenario == "execution" ? Guid.NewGuid() : dispatched ? execution : null,
                    ModelToolCallId = scenario == "model" ? Guid.NewGuid() : model
                }
            }, default);
        var assignments = new Mock<IRuntimeWorkerAssignmentStore>();
        var assignment = new RuntimeAssignmentMetrics(new(Guid.NewGuid()), RuntimeAssignmentTargetKind.RuntimeRun,
            run.Id, RuntimeAssignmentState.Succeeded, false, 1, [new(turn, run.Id, null)], [],
            new Dictionary<Guid, ExecutionTokenCounts>(), new(batch, [new(work, turn, dispatched ? execution : null, null, null,
                context.ToolId, model, dispatched ? 1 : 0, false, dispatched ? null : denied)]));
        assignments.Setup(value => value.ReadAssignmentMetricsExactAsync(run.Scope.ScopeRef, assignment.TargetKind, run.Id, default))
            .ReturnsAsync(assignment);
        var metrics = await Reader(store, run.Scope, assignments: assignments.Object)
            .GetAsync(new(ExecutionRunKind.AgentRun, run.Scope.ScopeRef, run.Id), default);
        Assert.IsNotNull(metrics);
        Assert.AreEqual(expected, metrics.Tools.Coverage);
        Assert.AreEqual(1, metrics.Tools.ObservedCalls);
        Assert.AreEqual(1, metrics.Tools.ObservedAttempts);
    }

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
        var direct = $"flow:{flow.Id}:step:{step.StepName}";
        var events = new List<FlowRunEvent>();
        Add(FlowRunEventType.ToolCallStarted, 1, "running");
        if (scenario != "unpaired") Add(FlowRunEventType.ToolCallFailed, 1, "failed");
        Add(FlowRunEventType.ToolCallStarted, 2, "running");
        Add(cancelled ? FlowRunEventType.ToolCallFailed : FlowRunEventType.ToolCallCompleted,
            2, cancelled ? "cancelled" : "succeeded", scenario == "mismatch" ? "other" : "search");
        if (scenario == "reversed")
            (events[0], events[1]) = (events[1] with { Sequence = 1 }, events[0] with { Sequence = 2 });

        var tools = await ReadFlowTools(scope, flow, events);
        Assert.AreEqual(expected, tools.Coverage);
        Assert.AreEqual(scenario == "unidentified" ? null : (int?)1, tools.ObservedCalls);
        Assert.AreEqual(scenario == "unidentified" ? null : (int?)2, tools.ObservedAttempts);
        Assert.AreEqual(cancelled ? null : (long?)22, tools.EstimatedResultTokens);
        Assert.AreEqual(cancelled ? 0 : 1, tools.AttemptsWithResultEstimate);

        void Add(FlowRunEventType type, int attempt, string outcome, string tool = "search") =>
            events.Add(new(scope.ScopeRef, flow.Id, events.Count + 1, type, step.StepName, JsonSerializer.SerializeToElement(new
            {
                ToolCallId = direct,
                InvocationId = scenario == "unidentified" ? " " : $"{direct}:attempt:{attempt}",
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
    [DataRow("orphanRelay", ExecutionMetricCoverage.Partial)]
    [DataRow("wrongSuffix", ExecutionMetricCoverage.Partial)]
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
        Add(scenario == "orphanRelay" ? 3 : 1, "target", step.Attempt == 1, ":relay:abc");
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
            var invocationSuffix = scenario == "wrongSuffix" && suffix.Length > 0 ? ":relay:other" : suffix;
            var payload = JsonSerializer.SerializeToElement(new
            {
                ToolCallId = direct + suffix,
                InvocationId = $"{direct}:attempt:{number}{invocationSuffix}",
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
    public async Task ToolActivityOnInactiveAgentStepCannotProveZeroModelCalls(FlowStepRunStatus status)
    {
        var scope = Run().Scope;
        var flow = ToolFlow(scope, new() { StepName = "collect", StepType = "agent", Status = status });
        var payload = JsonSerializer.SerializeToElement(new { ToolCallId = "call", InvocationId = "invocation", ToolId = "search" });
        FlowRunEvent[] events =
        [
            new(scope.ScopeRef, flow.Id, 1, FlowRunEventType.ToolCallStarted, "collect", payload, flow.CreatedAt),
            new(scope.ScopeRef, flow.Id, 2, FlowRunEventType.ToolCallCompleted, "collect", payload, flow.CreatedAt)
        ];
        var tools = await ReadFlowTools(scope, flow, events);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, tools.Coverage);
        Assert.AreEqual(1, tools.ObservedAttempts);
        var tokens = FlowRunUsageMetrics.Project(flow, events, []);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, tokens.ModelCallCoverage);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, tokens.Total.Coverage);
        Assert.IsNull(tokens.Total.Value);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(FlowStepRunStatus.Skipped, ExecutionMetricCoverage.Partial)]
    [DataRow(FlowStepRunStatus.Succeeded, ExecutionMetricCoverage.Complete)]
    public async Task RelayActivityResolvesPhysicalStepBeforeCheckingCoverage(FlowStepRunStatus status, ExecutionMetricCoverage expected)
    {
        var scope = Run().Scope;
        var id = Guid.NewGuid();
        var agent = new FlowStepRun { StepName = "collect", StepType = "agent", Status = status };
        var flow = ToolFlow(scope, agent) with
        {
            Steps = [new() { StepName = "input", StepType = "input", Status = FlowStepRunStatus.Succeeded }, agent]
        };
        var assignments = new Mock<IRuntimeWorkerAssignmentStore>();
        assignments.Setup(value => value.ReadAssignmentMetricsExactAsync(scope.ScopeRef, RuntimeAssignmentTargetKind.FlowRun,
            flow.Id, default)).ReturnsAsync(new RuntimeAssignmentMetrics(new(Guid.NewGuid()), RuntimeAssignmentTargetKind.FlowRun,
                flow.Id, RuntimeAssignmentState.Succeeded, false, 0, [], [new(id, flow.Id, agent.StepName)],
                new Dictionary<Guid, ExecutionTokenCounts>(), null));
        var payload = JsonSerializer.SerializeToElement(new
        {
            ToolCallId = "call:relay:1",
            InvocationId = "inv:relay:1",
            ToolId = "search",
            FlowStepId = id
        });
        var parent = JsonSerializer.SerializeToElement(new { ToolCallId = "call", InvocationId = "inv", ToolId = "parent", FlowStepId = id });
        FlowRunEvent[] events =
        [
            new(scope.ScopeRef, flow.Id, 1, FlowRunEventType.ToolCallStarted, agent.StepName, parent, flow.CreatedAt),
            new(scope.ScopeRef, flow.Id, 2, FlowRunEventType.ToolCallStarted, id.ToString("D"), payload, flow.CreatedAt),
            new(scope.ScopeRef, flow.Id, 3, FlowRunEventType.ToolCallCompleted, id.ToString("D"), payload, flow.CreatedAt),
            new(scope.ScopeRef, flow.Id, 4, FlowRunEventType.ToolCallCompleted, agent.StepName, parent, flow.CreatedAt)
        ];
        var flows = new Mock<IFlowRepository>();
        flows.Setup(value => value.GetRunExactAsync(scope.ScopeRef, flow.Id, default)).ReturnsAsync(new StoredFlowRun(flow, "v1", flow.CreatedAt));
        flows.Setup(value => value.ReadMetricsExactAsync(scope.ScopeRef, flow.Id, default))
            .ReturnsAsync(new ExecutionMetricProjection<FlowRunEvent>(events, true));
        var metrics = await Reader(Mock.Of<IRuntimeRunStore>(), scope, flows.Object, assignments.Object)
            .GetAsync(new(ExecutionRunKind.FlowRun, scope.ScopeRef, flow.Id), default);
        Assert.IsNotNull(metrics);
        Assert.AreEqual(expected, metrics.Tools.Coverage);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, metrics.Tokens.ModelCallCoverage);
        Assert.IsNull(metrics.Tokens.Total.Value);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("named", FlowRunTokenUsageCoverage.Complete)]
    [DataRow("physical", FlowRunTokenUsageCoverage.Complete)]
    [DataRow("unknown", FlowRunTokenUsageCoverage.Partial)]
    [DataRow("ambiguous", FlowRunTokenUsageCoverage.Partial)]
    public async Task RelayCoverageAgreesWithFinalizedUsage(string scenario, FlowRunTokenUsageCoverage expected)
    {
        var scope = Run().Scope;
        var id = Guid.NewGuid();
        var usage = new FlowStepRunUsage(1, 14, 15);
        var flow = ToolFlow(scope, new()
        {
            StepName = "collect",
            StepType = "agent",
            Status = FlowStepRunStatus.Succeeded,
            UsageStepExecutionId = id,
            Usage = usage
        });
        var relay = scenario == "unknown" ? Guid.NewGuid() : id;
        var name = scenario == "named" ? "collect" : relay.ToString("D");
        var payload = JsonSerializer.SerializeToElement(new
        {
            ToolCallId = "call:relay:1",
            InvocationId = "inv:relay:1",
            ToolId = "search",
            FlowStepId = relay
        });
        var call = new FlowModelCall(Guid.NewGuid(), "agent", Guid.NewGuid(), flow.CreatedAt, true, true, false, usage)
        { StepExecutionId = id };
        List<FlowRunEvent> events =
        [
            new(scope.ScopeRef, flow.Id, 1, FlowRunEventType.StepRunStarted, "collect", null, flow.CreatedAt) { StepExecutionId = id },
            new(scope.ScopeRef, flow.Id, 2, FlowRunEventType.ModelCallCompleted, "collect",
                JsonSerializer.SerializeToElement(call, JsonSerializerOptions.Web), flow.CreatedAt) { StepExecutionId = id },
            new(scope.ScopeRef, flow.Id, 3, FlowRunEventType.ToolCallStarted, name, payload, flow.CreatedAt),
            new(scope.ScopeRef, flow.Id, 4, FlowRunEventType.ToolCallCompleted, name, payload, flow.CreatedAt),
            new(scope.ScopeRef, flow.Id, 5, FlowRunEventType.StepRunCompleted, "collect",
                JsonSerializer.SerializeToElement(new { usage }, JsonSerializerOptions.Web), flow.CreatedAt) { StepExecutionId = id }
        ];
        if (scenario == "ambiguous")
        {
            flow = flow with { Steps = [.. flow.Steps, new() { StepName = "input", StepType = "input", Status = FlowStepRunStatus.Succeeded }] };
            events.Add(events[0] with { Sequence = 6, StepId = "input" });
        }
        var flows = new Mock<IFlowRepository>();
        flows.Setup(value => value.GetRunExactAsync(scope.ScopeRef, flow.Id, default)).ReturnsAsync(new StoredFlowRun(flow, "v1", flow.CreatedAt));
        flows.Setup(value => value.ReadMetricsExactAsync(scope.ScopeRef, flow.Id, default))
            .ReturnsAsync(new ExecutionMetricProjection<FlowRunEvent>(events, true));
        var finalized = await new FlowRunTokenUsageConsolidator(flows.Object).FinalizeAsync(flow, default);
        Assert.AreEqual(expected, finalized.Direct.Coverage);
        Assert.AreEqual(expected, finalized.Inclusive.Coverage);
        Assert.AreEqual(15L, finalized.Direct.TotalTokens);
        Assert.AreEqual(15L, finalized.Inclusive.TotalTokens);
        var metrics = await Reader(Mock.Of<IRuntimeRunStore>(), scope, flows.Object)
            .GetAsync(new(ExecutionRunKind.FlowRun, scope.ScopeRef, flow.Id), default);
        Assert.IsNotNull(metrics);
        Assert.AreEqual(15L, metrics.Tokens.Total.Value);
        Assert.AreEqual(expected == FlowRunTokenUsageCoverage.Complete ? ExecutionMetricCoverage.Complete
            : ExecutionMetricCoverage.Partial, metrics.Tokens.Total.Coverage);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(15, "identified", 15L, ExecutionMetricCoverage.Complete)]
    [DataRow(15, "absent", 15L, ExecutionMetricCoverage.Complete)]
    [DataRow(17, "identified", 15L, ExecutionMetricCoverage.Partial)]
    [DataRow(17, "absent", 15L, ExecutionMetricCoverage.Partial)]
    [DataRow(17, "unidentified", 15L, ExecutionMetricCoverage.Partial)]
    [DataRow(17, "distinct", 32L, ExecutionMetricCoverage.Partial)]
    public async Task ReplayedStepUsageMustAgreeWithinOneExecution(int replay, string snapshot, long totalTokens, ExecutionMetricCoverage expected)
    {
        var scope = Run().Scope;
        var id = Guid.NewGuid();
        var flow = ToolFlow(scope, new()
        {
            StepName = "collect",
            StepType = "agent",
            Status = FlowStepRunStatus.Succeeded,
            UsageStepExecutionId = snapshot == "identified" ? id : null,
            Usage = snapshot == "absent" ? null : new(1, 14, 15)
        });
        FlowRunEvent Completion(int sequence, int total) => new(scope.ScopeRef, flow.Id, sequence,
            FlowRunEventType.StepRunCompleted, "collect", JsonSerializer.SerializeToElement(new
            {
                usage = new { inputTokens = 1, outputTokens = 14, totalTokens = total }
            }), flow.CreatedAt)
        { StepExecutionId = id };
        FlowRunEvent[] events = [Completion(1, 15), Completion(2, replay) with { StepExecutionId = snapshot == "distinct" ? Guid.NewGuid() : id }];
        var metrics = FlowRunUsageMetrics.Project(flow, events, []);
        Assert.AreEqual(expected, metrics.Total.Coverage);
        Assert.AreEqual(totalTokens, metrics.Total.Value);
        var flows = new Mock<IFlowRepository>();
        flows.Setup(value => value.ReadMetricsExactAsync(scope.ScopeRef, flow.Id, default))
            .ReturnsAsync(new ExecutionMetricProjection<FlowRunEvent>(events, true));
        var finalized = await new FlowRunTokenUsageConsolidator(flows.Object).FinalizeAsync(flow, default);
        var coverage = replay == 15 ? FlowRunTokenUsageCoverage.Complete : FlowRunTokenUsageCoverage.Partial;
        Assert.AreEqual(coverage, finalized.Direct.Coverage);
        Assert.AreEqual(coverage, finalized.Inclusive.Coverage);
        Assert.AreEqual(totalTokens, finalized.Inclusive.TotalTokens);
        Assert.AreEqual(1, finalized.Direct.ReportedInvocationCount);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(FlowStepRunStatus.Skipped, true)]
    [DataRow(FlowStepRunStatus.NotStarted, true)]
    [DataRow(FlowStepRunStatus.Skipped, false)]
    [DataRow(FlowStepRunStatus.NotStarted, false)]
    public async Task InactiveAgentStepCannotHideReportedModelUsage(FlowStepRunStatus status, bool identified)
    {
        var scope = Run().Scope;
        var flow = ToolFlow(scope, new() { StepName = "collect", StepType = "agent", Status = status });
        var completed = new FlowRunEvent(scope.ScopeRef, flow.Id, 1, FlowRunEventType.StepRunCompleted, "collect",
            JsonSerializer.SerializeToElement(new { usage = new { totalTokens = 15 } }), flow.CreatedAt)
        { StepExecutionId = identified ? Guid.NewGuid() : null };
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

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("dispatched", ExecutionMetricCoverage.Complete)]
    [DataRow("denied", ExecutionMetricCoverage.Partial)]
    [DataRow("deniedWithExecution", ExecutionMetricCoverage.Partial)]
    [DataRow("unclaimed", ExecutionMetricCoverage.Partial)]
    [DataRow("extraExecution", ExecutionMetricCoverage.Partial)]
    [DataRow("wrongStep", ExecutionMetricCoverage.Partial)]
    [DataRow("deniedSibling", ExecutionMetricCoverage.Complete)]
    [DataRow("relay", ExecutionMetricCoverage.Complete)]
    [DataRow("orphanRelay", ExecutionMetricCoverage.Partial)]
    [DataRow("deniedRelay", ExecutionMetricCoverage.Partial)]
    [DataRow("foreignRelay", ExecutionMetricCoverage.Partial)]
    [DataRow("siblingStep", ExecutionMetricCoverage.Partial)]
    [DataRow("missingStep", ExecutionMetricCoverage.Partial)]
    public async Task FlowDeferredLifecycleMustMatchItsDispatch(string scenario, ExecutionMetricCoverage expected)
    {
        var scope = Run().Scope;
        var flow = ToolFlow(scope, new() { StepName = "collect", StepType = "agent", Status = FlowStepRunStatus.Succeeded });
        var step = Guid.NewGuid();
        var turn = Guid.NewGuid();
        var work = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var model = Guid.NewGuid();
        var dispatched = scenario is not ("denied" or "unclaimed");
        var call = new RuntimeAssignmentMetrics.Dispatch(work, turn, dispatched ? execution : null, step, null, "search",
            model, dispatched ? 1 : 0, false, scenario is "denied" or "deniedWithExecution" ? "deferred_tool_approval_denied" : null);
        var sibling = Guid.NewGuid();
        var deniedWork = Guid.NewGuid();
        if (scenario == "siblingStep") call = call with { StepExecutionId = sibling };
        if (scenario == "missingStep") call = call with { StepExecutionId = null };
        List<RuntimeAssignmentMetrics.Dispatch> batch = [call];
        if (scenario is "deniedSibling" or "deniedRelay")
            batch.Add(call with { Id = deniedWork, ExecutionId = null, AttemptNumber = 0, OutcomeCode = "deferred_tool_approval_denied" });
        var assignments = FlowAssignment(scope, flow, [new(turn, flow.Id, step)],
            [new(step, flow.Id, scenario == "wrongStep" ? "other" : "collect"), new(sibling, "child", "collect")],
            new(Guid.NewGuid(), batch));
        var events = new List<FlowRunEvent>();
        Add(execution);
        if (scenario == "extraExecution") Add(Guid.NewGuid());
        var relay = scenario is "relay" or "orphanRelay" or "deniedRelay" or "foreignRelay";
        if (relay) Add(scenario == "orphanRelay" ? Guid.NewGuid() : execution, ":relay:abc");
        var tools = await ReadFlowTools(scope, flow, events, assignments);
        Assert.AreEqual(expected, tools.Coverage);
        Assert.AreEqual(relay ? 2 : 1, tools.ObservedCalls);
        Assert.AreEqual(events.Count / 2, tools.ObservedAttempts);

        void Add(Guid attempt, string suffix = "")
        {
            var payload = JsonSerializer.SerializeToElement(new
            {
                ToolCallId = $"{(suffix.Length > 0 && scenario == "deniedRelay" ? deniedWork : work):D}{suffix}",
                ModelToolCallId = model,
                InvocationId = $"awp-deferred:{attempt:D}{suffix}",
                ToolId = "search",
                FlowStepId = scenario == "siblingStep" || suffix.Length > 0 && scenario == "foreignRelay" ? sibling : step
            });
            foreach (var type in new[] { FlowRunEventType.ToolCallStarted, FlowRunEventType.ToolCallCompleted })
                events.Add(new(scope.ScopeRef, flow.Id, events.Count + 1, type, "collect", payload, flow.CreatedAt));
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("turn", FlowStepRunStatus.Skipped)]
    [DataRow("turn", FlowStepRunStatus.NotStarted)]
    [DataRow("stepOnly", FlowStepRunStatus.Skipped)]
    [DataRow("dispatch", FlowStepRunStatus.Skipped)]
    [DataRow("otherRun", FlowStepRunStatus.Skipped)]
    [DataRow("unknownStep", FlowStepRunStatus.Skipped)]
    [DataRow("preparation", FlowStepRunStatus.Skipped)]
    public async Task WorkerActivityCannotProveAnInactiveFlowStepWasIdle(string scenario, FlowStepRunStatus status)
    {
        var scope = Run().Scope;
        var flow = ToolFlow(scope, new() { StepName = "collect", StepType = "agent", Status = status });
        var owner = scenario == "otherRun" ? "child" : flow.Id;
        var step = Guid.NewGuid();
        var turn = Guid.NewGuid();
        var assignments = FlowAssignment(scope, flow, scenario == "stepOnly" ? [] : [new(turn, owner, step)],
            scenario == "unknownStep" ? [] : [new(step, owner, "collect")],
            scenario == "dispatch" ? new(Guid.NewGuid(), [new(Guid.NewGuid(), turn, Guid.NewGuid(), step, null,
                "search", Guid.NewGuid(), 1, false, null)]) : null);
        if (scenario == "preparation")
            assignments = FlowAssignment(scope, flow, [], [], new(Guid.NewGuid(), [new(Guid.NewGuid(), Guid.Empty,
                Guid.NewGuid(), step, flow.Id, "search", Guid.NewGuid(), 1, false, null)]));
        var metrics = await ReadFlowMetrics(scope, flow, [], assignments);
        var idle = scenario == "otherRun";
        var expected = idle ? ExecutionMetricCoverage.Complete : ExecutionMetricCoverage.Unavailable;
        Assert.AreEqual(expected, metrics.Tokens.ModelCallCoverage);
        foreach (var field in new[] { metrics.Tokens.Input, metrics.Tokens.Output, metrics.Tokens.Total })
        {
            Assert.AreEqual(expected, field.Coverage);
            Assert.AreEqual(idle ? 0L : (long?)null, field.Value);
        }
        Assert.AreEqual(expected, metrics.Tools.Coverage);
        Assert.AreEqual(idle ? 0 : (int?)null, metrics.Tools.ObservedCalls);
        Assert.AreEqual(idle ? 0 : (int?)null, metrics.Tools.ObservedAttempts);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("direct", ExecutionMetricCoverage.Complete)]
    [DataRow("deferred", ExecutionMetricCoverage.Partial)]
    [DataRow("foreign", ExecutionMetricCoverage.Partial)]
    [DataRow("foreignInvocation", ExecutionMetricCoverage.Partial)]
    public async Task DirectToolRequiresTheFlowCallAndNumberedInvocation(string scenario, ExecutionMetricCoverage expected)
    {
        var scope = Run().Scope;
        var flow = ToolFlow(scope, new() { StepName = "collect", StepType = "tool", Status = FlowStepRunStatus.Succeeded, Attempt = 1 });
        var direct = $"flow:{flow.Id}:step:collect";
        var payload = JsonSerializer.SerializeToElement(new
        {
            ToolCallId = scenario is "direct" or "foreignInvocation" ? direct : Guid.NewGuid().ToString("D"),
            InvocationId = scenario == "deferred" ? $"awp-deferred:{Guid.NewGuid():D}"
                : scenario == "direct" ? $"{direct}:attempt:1" : "unrelated",
            ToolId = "search"
        });
        var metrics = await ReadFlowTools(scope, flow, [
            new(scope.ScopeRef, flow.Id, 1, FlowRunEventType.ToolCallStarted, "collect", payload, flow.CreatedAt),
            new(scope.ScopeRef, flow.Id, 2, FlowRunEventType.ToolCallCompleted, "collect", payload, flow.CreatedAt)
        ]);
        Assert.AreEqual(expected, metrics.Coverage);
        Assert.AreEqual(1, metrics.ObservedCalls);
        Assert.AreEqual(1, metrics.ObservedAttempts);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("matched", ExecutionMetricCoverage.Complete)]
    [DataRow("swapped", ExecutionMetricCoverage.Partial)]
    [DataRow("sibling", ExecutionMetricCoverage.Partial)]
    [DataRow("siblingTurn", ExecutionMetricCoverage.Partial)]
    public async Task FlowModelCallsMustAgreeWithTheirTurnCoordinates(string scenario, ExecutionMetricCoverage expected)
    {
        var scope = Run().Scope;
        var usage = new FlowStepRunUsage(1, 14, 15);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var turn = Guid.NewGuid();
        var other = Guid.NewGuid();
        var step = new FlowStepRun
        {
            StepName = "collect",
            StepType = "agent",
            Status = FlowStepRunStatus.Succeeded,
            UsageStepExecutionId = first,
            Usage = usage
        };
        var flow = ToolFlow(scope, step) with { Steps = [step, step with { StepName = "check", UsageStepExecutionId = second }] };
        var siblingTurn = Guid.NewGuid();
        var siblingStep = Guid.NewGuid();
        var assignments = FlowAssignment(scope, flow,
            [new(turn, flow.Id, scenario == "swapped" ? second : first), new(other, flow.Id, scenario == "swapped" ? first : second),
                new(siblingTurn, "child", siblingStep)],
            [new(first, flow.Id, "collect"), new(second, scenario == "sibling" ? "child" : flow.Id, "check"),
                new(siblingStep, "child", "check")]);
        FlowRunEvent Model(int sequence, Guid id, string name, Guid turnId)
        {
            var call = new FlowModelCall(Guid.NewGuid(), "agent", turnId, flow.CreatedAt, true, true, false, usage) { StepExecutionId = id };
            return new(scope.ScopeRef, flow.Id, sequence, FlowRunEventType.ModelCallCompleted, name,
                JsonSerializer.SerializeToElement(call, JsonSerializerOptions.Web), flow.CreatedAt);
        }
        var observed = scenario == "siblingTurn" ? siblingTurn : other;
        var metrics = await ReadFlowMetrics(scope, flow, [Model(1, first, "collect", turn), Model(2, second, "check", observed)], assignments);
        Assert.AreEqual(expected, metrics.Tokens.ModelCallCoverage);
        Assert.AreEqual(expected, metrics.Tokens.Total.Coverage);
        Assert.AreEqual(2, metrics.Tokens.ObservedModelCalls);
        Assert.AreEqual(30L, metrics.Tokens.Total.Value);
    }

    private static IRuntimeWorkerAssignmentStore FlowAssignment(RuntimeRunScope scope, FlowRun flow,
        IReadOnlyList<RuntimeAssignmentMetrics.Turn> turns, IReadOnlyList<RuntimeAssignmentMetrics.Step> steps,
        RuntimeAssignmentMetrics.Batch? batch = null)
    {
        var assignments = new Mock<IRuntimeWorkerAssignmentStore>();
        assignments.Setup(value => value.ReadAssignmentMetricsExactAsync(scope.ScopeRef, RuntimeAssignmentTargetKind.FlowRun,
            flow.Id, default)).ReturnsAsync(new RuntimeAssignmentMetrics(new(Guid.NewGuid()), RuntimeAssignmentTargetKind.FlowRun,
                flow.Id, RuntimeAssignmentState.Succeeded, false, batch is null ? 0 : 1, turns, steps,
                new Dictionary<Guid, ExecutionTokenCounts>(), batch));
        return assignments.Object;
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
        IReadOnlyList<FlowRunEvent> events, IRuntimeWorkerAssignmentStore? assignments = null) =>
        (await ReadFlowMetrics(scope, flow, events, assignments)).Tools;

    private static async Task<ExecutionDirectMetrics> ReadFlowMetrics(RuntimeRunScope scope, FlowRun flow,
        IReadOnlyList<FlowRunEvent> events, IRuntimeWorkerAssignmentStore? assignments)
    {
        var flows = new Mock<IFlowRepository>();
        flows.Setup(value => value.GetRunExactAsync(scope.ScopeRef, flow.Id, default)).ReturnsAsync(new StoredFlowRun(flow, "v1", flow.CreatedAt));
        flows.Setup(value => value.ReadMetricsExactAsync(scope.ScopeRef, flow.Id, default))
            .ReturnsAsync(new ExecutionMetricProjection<FlowRunEvent>(events, true));
        var metrics = await Reader(Mock.Of<IRuntimeRunStore>(), scope, flows.Object, assignments)
            .GetAsync(new(ExecutionRunKind.FlowRun, scope.ScopeRef, flow.Id), default);
        flows.Verify(store => store.ReadRunEventPageAsync(scope.ScopeRef, flow.Id, It.IsAny<long>(), It.IsAny<int>(), default), Times.Never);
        return metrics!;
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
