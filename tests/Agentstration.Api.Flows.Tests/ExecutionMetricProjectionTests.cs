using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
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
