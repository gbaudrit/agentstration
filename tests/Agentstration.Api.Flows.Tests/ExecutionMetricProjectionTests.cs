using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Runtime.Storage.Sqlite;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task ComparisonDoesNotReportZeroOrDeltasForSkippedStepWithStoredTurn()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
        var step = new FlowStepRun { StepName = "collect", StepType = "agent", Status = FlowStepRunStatus.Skipped };
        var flow = ComparisonFlow(caller, "worker-activity", [step]);
        await flows.CreateRunAsync(flow, default);
        await flows.CreateRunAsync(ComparisonFlow(caller, "idle", [step]), default);
        var physical = Guid.NewGuid();
        await assignments.CreateAsync(new RuntimeWorkerAssignment
        {
            Id = new(Guid.NewGuid()),
            WorkspaceId = flow.WorkspaceId,
            TargetKind = RuntimeAssignmentTargetKind.FlowRun,
            TargetRunId = flow.Id,
            RuntimeCapability = "runtime",
            RuntimeCapabilityVersion = "1",
            ExecutionMaterialVersion = "1",
            ExecutionMaterialDigest = "digest",
            ExecutionMaterialId = "material",
            CreatedAt = Now,
            UpdatedAt = Now,
            State = RuntimeAssignmentState.Succeeded,
            StepExecutions = [new()
            {
                Id = physical, CommandId = Guid.NewGuid(), FlowRunId = flow.Id, FlowVersion = flow.FlowVersion,
                FlowDefinitionHash = "hash", StepDefinitionId = step.StepName, StepName = step.StepName,
                StepType = step.StepType, DefinitionPosition = 0, OpenedAt = Now
            }],
            Turns = [new()
            {
                Id = Guid.NewGuid(), CommandId = Guid.NewGuid(), RunId = flow.Id, StepExecutionId = physical,
                AttemptId = Guid.NewGuid(), OpenedAt = Now
            }]
        }, default);

        using var response = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest(
            [new("FlowRun", scope.Value, "idle"), new("FlowRun", scope.Value, flow.Id)], 0));
        response.EnsureSuccessStatusCode();
        var rows = (await response.Content.ReadFromJsonAsync<ExecutionComparison>())!.Runs;
        Assert.AreEqual("Complete", rows[0].DirectTools.Coverage);
        Assert.AreEqual(0, rows[0].DirectTools.ObservedCalls);
        Assert.AreEqual(0L, rows[0].Direct.ProviderTotal.Value);
        var active = rows[1];
        Assert.AreEqual("Unavailable", active.DirectTools.Coverage);
        Assert.IsNull(active.DirectTools.ObservedCalls);
        Assert.IsNull(active.DirectTools.ObservedAttempts);
        Assert.AreEqual("Unavailable", active.Direct.ModelCallCoverage);
        Assert.AreEqual("Unavailable", active.Direct.ProviderTotal.Coverage);
        Assert.IsNull(active.Direct.ProviderTotal.Value);
        Assert.IsNull(active.Inclusive.ProviderTotal.Value);
        Assert.IsNull(active.Deltas!.DirectToolCalls.Absolute);
        Assert.IsNull(active.Deltas.DirectToolAttempts.Absolute);
        Assert.IsNull(active.Deltas.Direct.ModelCalls.Absolute);
        Assert.IsNull(active.Deltas.Direct.ProviderTotal.Absolute);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(8001)]
    public async Task ComparisonKeepsEarlierDeferredLinksWithoutLoadingWorkerEvents(int fragments)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var trace = new FlowCommandInterceptor();
            WebApplicationFactory<Program> Open() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
                .UseEnvironment("Testing")
                .UseSetting("Data:ControlPlanePath", Path.Combine(directory.FullName, "control-plane.db"))
                .UseSetting("Data:RuntimePath", Path.Combine(directory.FullName, "runtime.db"))
                .UseSetting("Data:FlowPath", Path.Combine(directory.FullName, "flow.db"))
                .UseSetting("ConnectionStrings:Identity", $"Data Source={directory.FullName}/identity.db")
                .ConfigureServices(services =>
                    services.ConfigureDbContext<RuntimeRunDbContext>(options => options.AddInterceptors(trace), ServiceLifetime.Singleton)));

            const string id = "deferred-links";
            var (scope, providerId, consumerId) = await WriteDeferredBatchesAsync(Open, id, fragments);
            await using var restarted = Open();
            using var client = restarted.CreateClient();
            trace.Reset();
            using var response = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest(
                [new("AgentRun", scope.Value, id), new("FlowRun", scope.Value, id)], 0));
            response.EnsureSuccessStatusCode();
            var comparison = (await response.Content.ReadFromJsonAsync<ExecutionComparison>())!;
            foreach (var row in comparison.Runs)
            {
                var tool = row.DirectTools.Tools.Items.Single();
                var observed = tool.Attempts.Items.Single();
                Assert.AreEqual(providerId.ToString("D"), observed.CallId);
                Assert.AreEqual(consumerId, observed.FollowingModelCallId);
                Assert.AreEqual(7L, tool.FollowingModelTotalTokens);
                Assert.AreEqual(7L, row.Direct.ProviderTotal.Value);
                Assert.AreEqual("Complete", row.Direct.ProviderTotal.Coverage);
            }
            Assert.AreEqual("Complete", comparison.Runs[0].DirectTools.Coverage);
            Assert.AreEqual("Partial", comparison.Runs[1].DirectTools.Coverage);
            var reads = trace.CommandTexts.Where(sql => sql.Contains("RuntimeWorkerAssignments", StringComparison.Ordinal)
                && sql.Contains("TargetRunId", StringComparison.Ordinal)).ToArray();
            Assert.HasCount(2, reads);
            foreach (var sql in reads)
            {
                Assert.Contains("\"MetricsPayload\"", sql);
                Assert.DoesNotContain("\"Payload\"", sql);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<(ResourceScopeRef Scope, Guid ProviderId, Guid ConsumerId)> WriteDeferredBatchesAsync(
        Func<WebApplicationFactory<Program>> open, string id, int fragments)
    {
        await using var factory = open();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
        var agent = ComparisonAgent(caller, id, RuntimeRunState.Succeeded);
        var step = Guid.NewGuid();
        await runs.CreateAsync(agent, default);
        await flows.CreateRunAsync(ComparisonFlow(caller, id,
            [AgentStep("collect", FlowStepRunStatus.Succeeded, null) with { UsageStepExecutionId = step }]), default);

        var work = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var turn = Guid.NewGuid();
        var turnAttempt = Guid.NewGuid();
        var providerId = RuntimeToolCallIdentity.FromModelCallId("first-tool");
        var attempt = new ToolExecutionContext
        {
            OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
            WorkspaceId = agent.WorkspaceId,
            RunId = id,
            ToolId = "search",
            ToolName = "Search",
            ToolCallId = work.ToString("D"),
            ModelToolCallId = providerId,
            InvocationId = $"awp-deferred:{execution:D}"
        };
        var pipeline = new ToolExecutionPipeline(new ComparisonInvoker(), factory.Services.GetServices<IToolExecutionEventSink>(), TimeProvider.System);
        await pipeline.ExecuteAsync(attempt);
        await pipeline.ExecuteAsync(attempt with { OwnerKind = ToolExecutionOwnerKind.FlowRun, FlowStepName = "collect", FlowStepId = step.ToString("D") });
        var afterTool = TimeProvider.System.GetUtcNow().AddSeconds(1);
        var result = new RuntimeRunEvent
        {
            RunId = id,
            ScopeRef = scope,
            EventId = work,
            Kind = RuntimeRunEventKind.StatusChanged,
            Timestamp = afterTool,
            DeferredTool = new(Guid.NewGuid(), 1, 1, 1, "exposure-" + new string('a', 64))
            { ExecutionId = execution, ModelToolCallId = providerId }
        };
        await runs.AppendEventAsync(result, default);
        var consumer = new RuntimeModelCall(Guid.NewGuid(), "agent", turn, afterTool, true, false, true, new(5, 2, 7))
        { ReceivedToolCallIds = [providerId], TurnAttemptId = turnAttempt };
        await runs.AppendEventAsync(result with
        {
            EventId = consumer.Id,
            Kind = RuntimeRunEventKind.ModelCallCompleted,
            DeferredTool = null,
            ModelCall = consumer
        }, default);
        await flows.AppendRunEventAsync(new(scope, id, 0, FlowRunEventType.ModelCallCompleted, "collect",
            JsonSerializer.SerializeToElement(consumer with { StepExecutionId = step }, JsonOptions), afterTool), default);

        // Only the second batch survives on the assignment. The first call's model identity must be durable.
        var denied = new RuntimeDeferredToolWork(Guid.NewGuid(), "second", "another-tool", Guid.NewGuid(), 1,
            "second-tool", turn, turnAttempt, null, afterTool)
        { OutcomeCode = "deferred_tool_approval_denied" };
        var batch = new RuntimeDeferredToolBatch(Guid.NewGuid(), "second", [denied]);
        await runs.AppendEventAsync(result with
        {
            EventId = denied.Id,
            DeferredTool = new(batch.Id, 2, 1, 1, denied.ToolId, denied.OutcomeCode)
        }, default);
        var diagnostic = new RuntimeAssignmentExecutionEvent
        {
            EventId = Guid.NewGuid(),
            RunId = id,
            Kind = "Diagnostic",
            TurnId = turn,
            TurnAttemptId = turnAttempt,
            OccurredAt = afterTool,
            AttemptEventSequence = fragments + 1,
            Payload = JsonSerializer.SerializeToElement(new { inputTokens = 5, outputTokens = 2, totalTokens = 7 })
        };
        var delta = diagnostic with { Kind = "ResponseDelta", Payload = JsonSerializer.SerializeToElement("private-stream") };
        var history = Enumerable.Range(1, fragments).Select(index => delta with
        { EventId = Guid.NewGuid(), AttemptEventSequence = index }).Append(diagnostic).ToArray();
        var suspended = new RuntimeAssignmentAttempt
        {
            Id = new(Guid.NewGuid()),
            WorkerId = new(Guid.NewGuid()),
            WorkerSessionId = new(Guid.NewGuid()),
            FencingGeneration = 1,
            AcquiredAt = Now,
            LeaseExpiresAt = afterTool,
            LastHeartbeatAt = Now,
            State = RuntimeAssignmentAttemptState.Suspended
        };
        foreach (var kind in new[] { RuntimeAssignmentTargetKind.RuntimeRun, RuntimeAssignmentTargetKind.FlowRun })
        {
            await assignments.CreateAsync(new RuntimeWorkerAssignment
            {
                Id = new(Guid.NewGuid()),
                WorkspaceId = agent.WorkspaceId,
                TargetKind = kind,
                TargetRunId = id,
                RuntimeCapability = "runtime",
                RuntimeCapabilityVersion = "1",
                ExecutionMaterialVersion = "1",
                ExecutionMaterialDigest = "digest",
                ExecutionMaterialId = "material",
                CreatedAt = Now,
                UpdatedAt = afterTool,
                State = RuntimeAssignmentState.Succeeded,
                Attempts = [suspended, suspended with { Id = new(Guid.NewGuid()), FencingGeneration = 2 }],
                ExecutionEvents = history,
                DeferredBatch = batch,
                Turns = [new() { CommandId = Guid.NewGuid(), Id = turn, RunId = id, AttemptId = turnAttempt, OpenedAt = Now }]
            }, default);
        }

        return (scope, providerId, consumer.Id);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ComparisonIsIndependentOfJournalLengthAndReplayedEvidence(bool spanBoundary)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        const string id = "shared-projected-run";
        var step = Guid.NewGuid();
        var toolId = Guid.NewGuid();
        var tool = new RuntimeToolCall
        {
            Id = toolId.ToString("D"),
            ToolId = "search",
            Name = "Search",
            InvocationId = "attempt",
            Attempt = 1,
            StartedAt = Now,
            CompletedAt = Now.AddMilliseconds(10),
            State = RuntimeRunState.Succeeded,
            EstimatedResultTokens = 9,
            Result = "private-result",
            Arguments = "private-arguments"
        };
        var agent = ComparisonAgent(caller, id, RuntimeRunState.Succeeded);
        await runs.CreateAsync(agent with { Status = agent.Status with { ToolCalls = [tool] } }, default);
        await flows.CreateRunAsync(ComparisonFlow(caller, id,
            [AgentStep("collect", FlowStepRunStatus.Succeeded, null) with { UsageStepExecutionId = step }]), default);
        var delta = new RuntimeRunEvent
        {
            RunId = id,
            ScopeRef = scope,
            EventId = Guid.NewGuid(),
            Timestamp = Now,
            Kind = RuntimeRunEventKind.ResponseDelta,
            Content = "private-output"
        };
        var progress = new FlowRunEvent(scope, id, 0, FlowRunEventType.StepOutputDelta, "collect",
            JsonSerializer.SerializeToElement("private-output"), Now);
        long sequence = 0;
        async Task PadToAsync(int count)
        {
            while (sequence < count)
            {
                sequence = (await runs.AppendEventAsync(delta with { EventId = Guid.NewGuid() }, default)).Sequence;
                Assert.AreEqual(sequence, (await flows.AppendRunEventAsync(progress, default)).Sequence);
            }
        }

        if (spanBoundary) await PadToAsync(3998);
        var payload = JsonSerializer.SerializeToElement(new
        {
            ToolCallId = tool.Id,
            tool.InvocationId,
            tool.ToolId,
            ToolName = tool.Name,
            tool.EstimatedResultTokens,
            tool.Result
        });
        sequence = (await runs.AppendEventAsync(delta with
        {
            Kind = RuntimeRunEventKind.ToolCallStarted,
            ToolCall = tool with { State = RuntimeRunState.Running, CompletedAt = null }
        }, default)).Sequence;
        await flows.AppendRunEventAsync(progress with { Type = FlowRunEventType.ToolCallStarted, Payload = payload }, default);
        if (spanBoundary) await PadToAsync(4000);
        var terminal = await runs.AppendEventAsync(delta with
        {
            Kind = RuntimeRunEventKind.ToolCallCompleted,
            ToolCall = tool,
            Timestamp = tool.CompletedAt.Value,
            EventId = Guid.NewGuid()
        }, default);
        var finished = await flows.AppendRunEventAsync(progress with
        {
            Type = FlowRunEventType.ToolCallCompleted,
            Payload = payload,
            Timestamp = tool.CompletedAt.Value
        }, default);
        var call = new RuntimeModelCall(Guid.NewGuid(), "agent", null, Now.AddMilliseconds(20), true, false, true,
            new(10, 2, 15), "provider", "model")
        { ReceivedToolCallIds = [toolId] };
        var model = await runs.AppendEventAsync(delta with
        {
            Kind = RuntimeRunEventKind.ModelCallCompleted,
            EventId = call.Id,
            ModelCall = call,
            Timestamp = Now.AddMilliseconds(30)
        }, default);
        var measured = await flows.AppendRunEventAsync(progress with
        {
            Type = FlowRunEventType.ModelCallCompleted,
            Timestamp = model.Timestamp,
            Payload = JsonSerializer.SerializeToElement(call with { StepExecutionId = step }, JsonOptions)
        }, default);
        sequence = model.Sequence;
        Assert.AreEqual(sequence, measured.Sequence);
        if (spanBoundary) Assert.AreEqual(4002L, sequence);

        var request = new ExecutionComparisonRequest([new("AgentRun", scope.Value, id), new("FlowRun", scope.Value, id)], 0);
        async Task<ExecutionComparison> ReadAsync()
        {
            using var response = await client.PostAsJsonAsync(ComparisonPath, request);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<ExecutionComparison>())!;
        }

        foreach (var count in spanBoundary ? new[] { 4002 } : new[] { 3999, 4000, 4001, 8001 })
        {
            await PadToAsync(count);
            var agentMetrics = await runs.ReadMetricsExactAsync(scope, id, default);
            var flowMetrics = await flows.ReadMetricsExactAsync(scope, id, default);
            Assert.IsTrue(agentMetrics.IsComplete && flowMetrics.IsComplete);
            Assert.HasCount(3, agentMetrics.Observations);
            Assert.HasCount(4, flowMetrics.Observations);
            Assert.DoesNotContain("private-", JsonSerializer.Serialize(agentMetrics));
            Assert.DoesNotContain("private-", JsonSerializer.Serialize(flowMetrics));
            AssertEquivalent(await ReadAsync());
        }

        await runs.AppendEventAsync(terminal, default);
        await runs.AppendEventAsync(model, default);
        await flows.AppendRunEventAsync(finished, default);
        await flows.AppendRunEventAsync(measured, default);
        AssertEquivalent(await ReadAsync());

        await flows.AppendRunEventAsync(measured with
        {
            Payload = JsonSerializer.SerializeToElement(call with { StepExecutionId = step, Usage = new(1, 1, 2) }, JsonOptions)
        }, default);
        var conflict = (await ReadAsync()).Runs[1];
        Assert.AreEqual("Partial", conflict.Direct.ProviderTotal.Coverage);
        Assert.AreEqual(15L, conflict.Direct.ProviderTotal.Value);
        Assert.AreEqual("Complete", conflict.DirectTools.Coverage);

        static void AssertEquivalent(ExecutionComparison comparison)
        {
            foreach (var row in comparison.Runs)
            {
                Assert.AreEqual("Complete", row.DirectTools.Coverage);
                Assert.AreEqual(1, row.DirectTools.ObservedCalls);
                Assert.AreEqual(1, row.DirectTools.ObservedAttempts);
                Assert.AreEqual(15L, row.Direct.ProviderTotal.Value);
                Assert.HasCount(1, row.DirectEvidence.ModelCalls.Items);
                var result = row.DirectTools.Tools.Items.Single().Attempts.Items.Single();
                Assert.AreEqual(9, result.EstimatedResultTokens);
                Assert.AreEqual(15L, result.FollowingModelTokens!.Total);
            }
            Assert.AreEqual("Partial", comparison.Runs[0].Direct.ProviderTotal.Coverage);
            Assert.AreEqual("Complete", comparison.Runs[1].Direct.ProviderTotal.Coverage);
            Assert.AreEqual(0m, comparison.Runs[1].Deltas!.DirectToolCalls.Absolute);
            Assert.AreEqual(0m, comparison.Runs[1].Deltas!.DirectToolAttempts.Absolute);
            Assert.IsNull(comparison.Runs[1].Deltas!.Direct.ProviderTotal.Absolute);
        }
    }
}
