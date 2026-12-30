using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    private const string ComparisonPath = "/api/execution-comparisons/query";
    private const string LinksPath = "/api/execution-comparisons/links/query";

    [TestMethod]
    public async Task ExecutionComparisonPreservesOrderAndReusesCanonicalMetricsAcrossFamilies()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var evidence = factory.Services.GetRequiredService<ExecutionCausalEvidenceRecorder>();
        var canonical = factory.Services.GetRequiredService<ExecutionMetricsQueryService>();
        const string sharedId = "cross-family";
        const string privateContent = "sensitive-comparison-fixture";
        var agent = ComparisonAgent(caller, sharedId, RuntimeRunState.Failed);
        await runs.CreateAsync(agent with
        {
            Properties = agent.Properties with { Input = new() { Messages = [new(RuntimeMessageRole.User, privateContent)] } },
            Status = agent.Status with { InputTokens = 0, OutputTokens = 3, TotalTokens = 4 }
        }, default);

        var owner = new ToolInvocationOwner(scope, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now);
        var child = await CreateMeasuredFlowAsync(flows, caller, sharedId, new(5, 1, 7), owner: owner);
        var baseline = await CreateMeasuredFlowAsync(flows, caller, "baseline", new(10, 2, 15));
        var zero = ComparisonFlow(caller, "stopped",
            [new() { StepName = "output", StepType = "output", Status = FlowStepRunStatus.Cancelled }]) with
        { Status = FlowRunStatus.Cancelled, CompletedAt = Now.AddMilliseconds(200) };
        await flows.CreateRunAsync(zero, default);
        await runs.CreateAsync(ComparisonAgent(caller, "timeout", RuntimeRunState.TimedOut), default);
        var context = new ToolDefinitionInvocationContext(RuntimeRunId: sharedId, InvocationId: "original")
        { ExecutionScopeRef = scope, InvocationOwner = owner };
        await evidence.RecordToolFlowAsync(context, child, default);
        await evidence.RecordToolFlowAsync(context with { InvocationId = "replayed" }, child, default);
        var preparation = new InternalMcpToolInvocation(caller.TenantId, new(caller.WorkspaceId), caller.PrincipalId,
            "prepare", null, JsonSerializer.SerializeToElement(new { }), ToolDefinitionCallerKind.Agent, RunId: sharedId)
        {
            ExecutionScopeRef = scope,
            ExecutionInvocationId = "prepare"
        };
        await evidence.RecordPreparationAsync(preparation, ExecutionCausalEvidenceKind.AttributedPreparation, child.Id, default);
        await evidence.RecordPreparationAsync(preparation with { ExecutionInvocationId = "reuse" },
            ExecutionCausalEvidenceKind.ReusedPreparation, baseline.Id, default);
        await flows.AppendRunEventAsync(new(scope, child.Id, 0, FlowRunEventType.ToolCallCompleted, "collect",
            JsonSerializer.SerializeToElement(new
            {
                ToolCallId = "tool-call",
                InvocationId = "tool-attempt",
                EstimatedResultTokens = 900,
                Result = privateContent
            }), Now), default);

        ExecutionComparisonReference[] references =
        [
            new("AgentRun", scope.Value, sharedId),
            new("FlowRun", scope.Value, child.Id),
            new("FlowRun", scope.Value, baseline.Id),
            new("FlowRun", scope.Value, zero.Id),
            new("AgentRun", scope.Value, "timeout")
        ];
        using var pushed = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(caller);
        var expected = await canonical.GetInclusiveAsync(new(ExecutionRunKind.AgentRun, scope, sharedId), default);
        Assert.IsNotNull(expected);
        var before = await runs.GetExactAsync(scope, sharedId, default);
        var historyBefore = await runs.ListEventsExactAsync(scope, sharedId, 0, default);

        using var response = await client.PostAsJsonAsync(ComparisonPath + "?api-version=agentstration.io/v1",
            new ExecutionComparisonRequest(references, 2));
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain(privateContent, body);
        var result = JsonSerializer.Deserialize<ExecutionComparison>(body, JsonOptions)!;
        Assert.AreEqual("agentstration.io/v1", result.ApiVersion);
        Assert.AreEqual(2, result.BaselineIndex);
        CollectionAssert.AreEqual(references, result.Runs.Select(row => row.Reference).ToArray());
        var parent = result.Runs[0];
        Assert.AreEqual("Failed", parent.Status);
        Assert.AreEqual("17", parent.Definition.Version);
        Assert.AreEqual(expected.Direct.Tokens.Total.Value, parent.Direct.ProviderTotal.Value);
        Assert.AreEqual(expected.Inclusive.Total.Value, parent.Inclusive.ProviderTotal.Value);
        Assert.AreEqual(11L, parent.Inclusive.ProviderTotal.Value);
        Assert.AreEqual(7L, parent.Preparation.Attributed.ProviderTotal.Value);
        Assert.HasCount(2, parent.Dependencies.Items);
        using var shared = await client.PostAsJsonAsync(LinksPath, new ExecutionLinkQuery(references[0]));
        var sharedLinks = (await shared.Content.ReadFromJsonAsync<ExecutionLinkPage>())!;
        CollectionAssert.AreEquivalent(new[] { "KnowledgePreparation", "ToolFlow" }, sharedLinks.Items.Select(edge => edge.Kind).ToArray());
        Assert.IsTrue(sharedLinks.Items.All(edge => edge.Child == references[1] && edge.ParentStep is null));
        Assert.IsTrue(parent.Dependencies.Items.All(edge => edge.Parent == references[0] && edge.Child == references[1]
            && edge.Direct.ProviderTotal.Value == 7));
        Assert.AreEqual(7L, parent.InclusiveCalls.Items.Single().CumulativeProviderTotal);
        Assert.AreEqual("Partial", parent.InclusiveCalls.Items.Single().CumulativeCoverage);
        Assert.AreEqual(references[1], parent.InclusiveCalls.Items.Single().Source);
        Assert.AreEqual(7L, parent.PreparationCalls.Items.Single().CumulativeProviderTotal);
        Assert.AreEqual("Complete", parent.PreparationCalls.Items.Single().CumulativeCoverage);
        Assert.IsEmpty(parent.DirectEvidence.ModelCalls.Items);
        Assert.IsTrue(parent.Preparation.ObservedReusedPublication);
        Assert.AreEqual(15L, parent.Preparation.PriorObservations.Single().ObservedDirect.ProviderTotal.Value);
        Assert.AreEqual("Partial", parent.Direct.ProviderTotal.Coverage);
        Assert.AreEqual(new ExecutionMetricDelta(null, null, "partial_coverage"), parent.Deltas!.Direct.ProviderTotal);
        Assert.AreEqual(new ExecutionOverlap(0, 1, 1, 1), result.Overlaps.Single());

        var measured = result.Runs[1];
        Assert.AreEqual("1.0.0", measured.Definition.Version);
        Assert.AreEqual("Partial", measured.DirectTools.Coverage);
        Assert.AreEqual(1, measured.DirectTools.ObservedAttempts);
        Assert.AreEqual(900L, measured.DirectTools.EstimatedResultTokens);
        Assert.AreEqual(7L, measured.Direct.ProviderTotal.Value);
        Assert.HasCount(1, measured.DirectEvidence.Agents.Items);
        Assert.AreEqual("collect", measured.DirectEvidence.Steps.Items.Single().StepName);
        Assert.IsFalse(measured.Direct.ComponentsMatchTotal);
        Assert.AreEqual(new ComparedCallTokens(5, 1, 7) { ComponentsMatchTotal = false }, measured.DirectEvidence.ModelCalls.Items.Single().Tokens);
        Assert.IsTrue(measured.DirectTools.MissingDetails);
        Assert.AreEqual(new ExecutionMetricDelta(-5, -50, null), measured.Deltas!.Direct.Input);
        Assert.AreEqual(-8m, measured.Deltas.Direct.ProviderTotal.Absolute);
        Assert.AreEqual(-100m, measured.Deltas.DurationMilliseconds.Absolute);
        Assert.AreEqual("same_observed", measured.Deltas.Direct.ModelBasis);
        Assert.AreEqual("unverified", measured.Deltas.Direct.TokenizerBasis);
        Assert.IsNull(result.Runs[2].Deltas);
        Assert.AreEqual("Cancelled", result.Runs[3].Status);
        Assert.AreEqual("TimedOut", result.Runs[4].Status);
        Assert.IsNull(result.Runs[4].Direct.ProviderTotal.Value);

        using var detail = await client.GetAsync(measured.DetailHref);
        Assert.AreEqual(HttpStatusCode.OK, detail.StatusCode);
        Assert.AreEqual(before!.ETag, (await runs.GetExactAsync(scope, sharedId, default))!.ETag);
        CollectionAssert.AreEqual(historyBefore.Select(entry => entry.EventId).ToArray(),
            (await runs.ListEventsExactAsync(scope, sharedId, 0, default)).Select(entry => entry.EventId).ToArray());
    }

    [TestMethod]
    public async Task ComparisonReturnsExactToolDeltasOnlyForReconciledRuns()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var agent = ComparisonAgent(caller, "retry", RuntimeRunState.Succeeded);
        await runs.CreateAsync(agent, default);
        await runs.CreateAsync(ComparisonAgent(caller, "legacy", RuntimeRunState.Succeeded), default);
        var flow = ComparisonFlow(caller, "recorded",
            [AgentStep("collect", FlowStepRunStatus.Succeeded, null), AgentStep("check", FlowStepRunStatus.Succeeded, null)]);
        await flows.CreateRunAsync(flow, default);
        await flows.CreateRunAsync(ComparisonFlow(caller, "empty",
            [new() { StepName = "input", StepType = "input", Status = FlowStepRunStatus.Succeeded }]), default);

        var pipeline = new ToolExecutionPipeline(new ComparisonInvoker(), factory.Services.GetServices<IToolExecutionEventSink>(), TimeProvider.System);
        var attempt = new ToolExecutionContext
        {
            OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
            WorkspaceId = new WorkspaceId(caller.WorkspaceId),
            RunId = agent.Id,
            ToolId = "search",
            ToolName = "Search",
            ToolCallId = "logical",
            InvocationId = "failed"
        };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await pipeline.ExecuteAsync(attempt));
        await pipeline.ExecuteAsync(attempt with { InvocationId = "retry" });
        var flowAttempt = attempt with { OwnerKind = ToolExecutionOwnerKind.FlowRun, RunId = flow.Id, FlowStepName = "collect" };
        await pipeline.ExecuteAsync(flowAttempt with { InvocationId = "first" });
        // Both the logical and physical identifiers can recur in an unrelated step.
        await pipeline.ExecuteAsync(flowAttempt with { FlowStepName = "check", InvocationId = "first" });
        var journal = await flows.ListRunEventsExactAsync(scope, flow.Id, 0, default);
        foreach (var entry in journal) await flows.AppendRunEventAsync(entry, default);

        var request = new ExecutionComparisonRequest([new("AgentRun", scope.Value, agent.Id), new("FlowRun", scope.Value, flow.Id),
            new("AgentRun", scope.Value, "legacy"), new("FlowRun", scope.Value, "empty")], 0);
        using var response = await client.PostAsJsonAsync(ComparisonPath, request);
        response.EnsureSuccessStatusCode();
        var rows = (await response.Content.ReadFromJsonAsync<ExecutionComparison>())!.Runs;
        Assert.AreEqual("Complete", rows[0].DirectTools.Coverage);
        Assert.AreEqual(1, rows[0].DirectTools.ObservedCalls);
        Assert.AreEqual(2, rows[0].DirectTools.ObservedAttempts);
        Assert.AreEqual("Complete", rows[1].DirectTools.Coverage);
        Assert.AreEqual(2, rows[1].DirectTools.ObservedCalls);
        Assert.AreEqual(2, rows[1].DirectTools.Tools.Items.Single().ObservedCalls);
        Assert.AreEqual(2, rows[1].DirectTools.ObservedAttempts);
        Assert.AreEqual(1m, rows[1].Deltas!.DirectToolCalls.Absolute);
        Assert.AreEqual(0m, rows[1].Deltas!.DirectToolAttempts.Absolute);
        Assert.AreEqual("Unavailable", rows[2].DirectTools.Coverage);
        Assert.IsNull(rows[2].DirectTools.ObservedCalls);
        Assert.IsNull(rows[2].DirectTools.ObservedAttempts);
        Assert.IsNull(rows[2].Deltas!.DirectToolCalls.Absolute);
        Assert.AreEqual("Complete", rows[3].DirectTools.Coverage);
        Assert.AreEqual(0, rows[3].DirectTools.ObservedCalls);
        Assert.AreEqual(0, rows[3].DirectTools.ObservedAttempts);

        await flows.AppendRunEventAsync(new(scope, flow.Id, 0, FlowRunEventType.ToolCallStarted, "collect",
            JsonSerializer.SerializeToElement(new { ToolCallId = "incomplete" }), Now), default);
        using var incomplete = await client.PostAsJsonAsync(ComparisonPath, request);
        incomplete.EnsureSuccessStatusCode();
        var partial = (await incomplete.Content.ReadFromJsonAsync<ExecutionComparison>())!.Runs[1];
        Assert.AreEqual("Partial", partial.DirectTools.Coverage);
        Assert.AreEqual(2, partial.DirectTools.ObservedAttempts);
        Assert.IsNull(partial.Deltas!.DirectToolCalls.Absolute);
        Assert.IsNull(partial.Deltas.DirectToolAttempts.Absolute);
    }

    private sealed class ComparisonInvoker : IToolInvoker
    {
        public ValueTask<JsonElement?> InvokeAsync(ToolExecutionContext context, CancellationToken cancellationToken) =>
            context.InvocationId == "failed" ? throw new InvalidOperationException() : ValueTask.FromResult<JsonElement?>(null);
    }

    [TestMethod]
    public async Task ExecutionComparisonShowsToolAttemptsAndOnlyLinksTheFirstModelWithRecordedResults()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        const string privateContent = "sensitive-tool-response";
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var agent = ComparisonAgent(caller, "tool-agent", RuntimeRunState.Succeeded);
        var first = new RuntimeToolCall
        {
            Id = firstId.ToString("D"),
            InvocationId = "search-attempt",
            ToolId = "search",
            Name = "Search",
            State = RuntimeRunState.Succeeded,
            StartedAt = Now,
            CompletedAt = Now.AddMilliseconds(10),
            EstimatedResultTokens = 9,
            HasResponse = true,
            Result = privateContent
        };
        var second = first with { Id = secondId.ToString("D"), InvocationId = "details-attempt", ToolId = "details", Name = "Details" };
        await runs.CreateAsync(agent with { Status = agent.Status with { ToolCalls = [first, second] } }, default);
        await AppendAgentModel(Now, 111);
        foreach (var tool in new[] { first, second })
        {
            await runs.AppendEventAsync(new()
            {
                ScopeRef = scope,
                RunId = agent.Id,
                Kind = RuntimeRunEventKind.ToolCallStarted,
                EventId = Guid.NewGuid(),
                Timestamp = Now,
                ToolCall = tool with { CompletedAt = null, State = RuntimeRunState.Running }
            }, default);
            await runs.AppendEventAsync(new()
            {
                ScopeRef = scope,
                RunId = agent.Id,
                Kind = RuntimeRunEventKind.ToolCallCompleted,
                EventId = Guid.NewGuid(),
                Timestamp = tool.CompletedAt!.Value,
                ToolCall = tool
            }, default);
        }
        await AppendAgentModel(Now.AddMilliseconds(20), 30);
        await AppendAgentModel(Now.AddMilliseconds(40), 90);

        var flowStep = Guid.NewGuid();
        var flowCall = Guid.NewGuid();
        var flow = ComparisonFlow(caller, "tool-flow",
            [AgentStep("collect", FlowStepRunStatus.Succeeded, null) with { UsageStepExecutionId = flowStep }]);
        await flows.CreateRunAsync(flow, default);
        foreach (var step in new[] { flowStep, Guid.NewGuid() })
        {
            await flows.AppendRunEventAsync(new(scope, flow.Id, 0, FlowRunEventType.ToolCallCompleted, "collect",
                JsonSerializer.SerializeToElement(new
                {
                    ToolCallId = flowCall.ToString("D"),
                    InvocationId = step,
                    ToolId = "flow-search",
                    ToolName = "Flow Search",
                    EstimatedResultTokens = 4,
                    Result = privateContent
                }), Now.AddMilliseconds(10)), default);
        }
        await flows.AppendRunEventAsync(new(scope, flow.Id, 0, FlowRunEventType.ToolCallCompleted, "collect",
            JsonSerializer.SerializeToElement(new
            {
                ToolCallId = Guid.NewGuid().ToString("D"),
                InvocationId = "legacy-tool-attempt",
                ToolName = "Legacy Tool"
            }), Now.AddMilliseconds(10)), default);
        var model = new FlowModelCall(Guid.NewGuid(), "comparison-agent", null, Now.AddMilliseconds(20), true,
            false, true, new(13, 2, 15))
        { StepExecutionId = flowStep, ReceivedToolCallIds = [flowCall] };
        await flows.AppendRunEventAsync(new(scope, flow.Id, 0, FlowRunEventType.ModelCallCompleted, "collect",
            JsonSerializer.SerializeToElement(model, JsonOptions), Now.AddMilliseconds(21)), default);

        using var response = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest(
            [new("AgentRun", scope.Value, agent.Id), new("FlowRun", scope.Value, flow.Id)], 0));
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.DoesNotContain(privateContent, body);
        var comparison = JsonSerializer.Deserialize<ExecutionComparison>(body, JsonOptions)!;
        var agentTools = comparison.Runs[0].DirectTools;
        var agentCalls = comparison.Runs[0].DirectEvidence.ModelCalls.Items;
        CollectionAssert.AreEqual(new long?[] { 111, 141, 231 }, agentCalls.Select(call => call.CumulativeProviderTotal).ToArray());
        Assert.IsFalse(agentTools.MissingDetails);
        Assert.AreEqual("Partial", agentTools.Coverage); // Legacy events have no attempt numbers.
        Assert.AreEqual("Partial", comparison.Runs[1].DirectTools.Coverage);
        Assert.AreEqual(2, agentTools.ObservedAttempts);
        Assert.HasCount(2, agentTools.Tools.Items);
        foreach (var tool in agentTools.Tools.Items)
        {
            Assert.AreEqual(tool.Id, tool.TechnicalId);
            Assert.AreEqual(30L, tool.FollowingModelTotalTokens);
            Assert.AreEqual(30m / 231, tool.DirectShare);
            Assert.AreEqual(tool.DirectShare, tool.InclusiveShare);
            var attempt = tool.Attempts.Items.Single();
            Assert.AreEqual(9, attempt.EstimatedResultTokens);
            Assert.AreEqual(30L, attempt.FollowingModelTokens!.Total);
            Assert.IsTrue(attempt.SharedModelCall);
            Assert.AreEqual(agentCalls[1].Id, attempt.FollowingModelCallId);
            Assert.Contains(attempt.CallId!, agentCalls[1].ReceivedToolCallIds);
        }

        var flowTools = comparison.Runs[1].DirectTools.Tools.Items;
        var flowTool = flowTools.Single(tool => tool.Name == "Flow Search");
        Assert.AreEqual("flow-search", flowTool.TechnicalId);
        Assert.IsNull(flowTools.Single(tool => tool.Name == "Legacy Tool").TechnicalId);
        Assert.AreEqual(15L, flowTool.FollowingModelTotalTokens);
        Assert.HasCount(2, flowTool.Attempts.Items);
        Assert.HasCount(1, flowTool.Attempts.Items.Where(attempt => attempt.FollowingModelTokens is null).ToArray());

        async Task AppendAgentModel(DateTimeOffset startedAt, int total)
        {
            var call = new RuntimeModelCall(Guid.NewGuid(), "qualified-agent", Guid.NewGuid(), startedAt,
                true, false, true, new(total - 2, 2, total))
            { ReceivedToolCallIds = [firstId, secondId] };
            await runs.AppendEventAsync(new()
            {
                ScopeRef = scope,
                RunId = agent.Id,
                Kind = RuntimeRunEventKind.ModelCallCompleted,
                EventId = call.Id,
                Timestamp = startedAt.AddMilliseconds(1),
                ModelCall = call
            }, default);
        }
    }

    [TestMethod]
    public async Task ExecutionComparisonBoundsCallEvidenceAndDistinguishesZeroUnknownAndDifferentModelBases()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var zero = await CreateMeasuredFlowAsync(flows, caller, "zero", new(0, 0, 0));
        var large = await CreateMeasuredFlowAsync(flows, caller, "many", new(1, 2, 4), model: "different-model", calls: 53);
        var historical = ComparisonFlow(caller, "historical", [AgentStep("collect", FlowStepRunStatus.Succeeded, new(6, null, 9))]);
        await flows.CreateRunAsync(historical, default);
        ExecutionComparisonReference[] references =
        [
            new("FlowRun", scope.Value, large.Id), new("FlowRun", scope.Value, zero.Id), new("FlowRun", scope.Value, historical.Id)
        ];
        using var response = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest(references, 1));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var result = (await response.Content.ReadFromJsonAsync<ExecutionComparison>())!;
        CollectionAssert.AreEqual(references, result.Runs.Select(row => row.Reference).ToArray());
        var measured = result.Runs[0];
        Assert.AreEqual(212L, measured.Direct.ProviderTotal.Value);
        Assert.AreEqual(53, measured.DirectEvidence.ModelCalls.ObservedCount);
        Assert.HasCount(50, measured.DirectEvidence.ModelCalls.Items);
        Assert.AreEqual(200L, measured.DirectEvidence.ModelCalls.Items[^1].CumulativeProviderTotal);
        Assert.IsTrue(result.Runs[1].Direct.ComponentsMatchTotal);
        Assert.IsNull(result.Runs[2].Direct.ComponentsMatchTotal);
        Assert.IsEmpty(result.Runs[2].InclusiveCalls.Items);
        Assert.AreEqual(Now, measured.DirectEvidence.ModelCalls.Items[0].StartedAt);
        Assert.AreEqual(Now.AddMilliseconds(49), measured.DirectEvidence.ModelCalls.Items[^1].StartedAt);
        Assert.AreEqual("different", measured.Deltas!.Direct.ModelBasis);
        Assert.AreEqual(new ExecutionMetricDelta(212, null, "zero_baseline"), measured.Deltas.Direct.ProviderTotal);
        Assert.AreEqual("RecordedAggregate", result.Runs[2].Direct.ProviderTotal.Provenance.Single());
        Assert.AreEqual("unverified", result.Runs[2].Deltas!.Direct.ModelBasis);
        Assert.AreEqual(new ExecutionMetricDelta(null, null, "unavailable"), result.Runs[2].Deltas!.Direct.Output);

        using var pairResponse = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest(references[..2], 0));
        Assert.AreEqual(HttpStatusCode.OK, pairResponse.StatusCode, await pairResponse.Content.ReadAsStringAsync());
        var pair = (await pairResponse.Content.ReadFromJsonAsync<ExecutionComparison>())!;
        Assert.AreEqual(new ExecutionMetricDelta(-212, null, "model_basis_differs_or_unverified"), pair.Runs[1].Deltas!.Direct.ProviderTotal);
    }

    [TestMethod]
    public async Task ExecutionComparisonAcceptsEightAgentsAndExcludesUnverifiedDescendants()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var evidence = factory.Services.GetRequiredService<ExecutionCausalEvidenceRecorder>();
        var references = new List<ExecutionComparisonReference>();
        for (var index = 0; index < ExecutionComparisonRequest.MaxRuns; index++)
        {
            var run = ComparisonAgent(caller, $"agent-{index}", RuntimeRunState.Succeeded);
            await runs.CreateAsync(run with { Properties = run.Properties with { Agent = new($"variant-{index % 2}", index + 1) } }, default);
            references.Add(new("AgentRun", scope.Value, run.Id));
        }
        var context = new ToolDefinitionInvocationContext(RuntimeRunId: references[0].RunId, InvocationId: "tool-trigger")
        { ExecutionScopeRef = scope };
        // Same operational Workspace, different execution Principal. The causal check must
        // reject this candidate, including its identity and detailed call evidence.
        var unrelated = await CreateMeasuredFlowAsync(flows, caller with { PrincipalId = Guid.NewGuid() },
            "unrelated-child", new(1, 2, 3), model: "unrelated-model");
        await evidence.RecordToolFlowAsync(context, unrelated, default);

        using var response = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest(references, 7));
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.DoesNotContain("unrelated-child", body);
        Assert.DoesNotContain("unrelated-model", body);
        var comparison = JsonSerializer.Deserialize<ExecutionComparison>(body, JsonOptions)!;
        CollectionAssert.AreEqual(references.ToArray(), comparison.Runs.Select(run => run.Reference).ToArray());
        var first = comparison.Runs[0];
        Assert.AreEqual("variant-0", first.Definition.Id);
        Assert.AreEqual("1", first.Definition.Version);
        Assert.IsTrue(first.HasIncompleteCausalEvidence);
        Assert.IsEmpty(first.Dependencies.Items);
        Assert.IsEmpty(first.InclusiveCalls.Items);
        Assert.IsNull(first.Inclusive.ProviderTotal.Value);
        Assert.AreEqual("variant-1", comparison.Runs[7].Definition.Id);
        Assert.AreEqual("8", comparison.Runs[7].Definition.Version);
        Assert.IsNull(comparison.Runs[7].Deltas);
    }

    [TestMethod]
    public async Task ExecutionComparisonOrdersParallelCallsByCompletionAndKeepsMissingTotalsUnknown()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var step = Guid.NewGuid();
        var parallel = ComparisonFlow(caller, "parallel",
            [AgentStep("parallel-search", FlowStepRunStatus.Succeeded, null) with { UsageStepExecutionId = step }]);
        await flows.CreateRunAsync(parallel, default);
        var baseline = await CreateMeasuredFlowAsync(flows, caller, "single", new(4, 1, 5));
        var last = new FlowModelCall(Guid.NewGuid(), "writer", null, Now, true, false, false, new(7, 1, 12), "local", "first")
        { StepExecutionId = step, ParticipantId = "writer" };
        var first = last with
        {
            Id = Guid.NewGuid(),
            StartedAt = Now.AddMilliseconds(4),
            Succeeded = false,
            AgentName = "reader",
            ParticipantId = "reader",
            Model = "second",
            Usage = new(3, null, null)
        };
        var second = first with { Id = Guid.NewGuid(), Succeeded = true, Usage = new(5, 0, 5) };
        foreach (var (call, elapsed) in new[] { (last, 50), (first, 6), (second, 10), (last, 50) })
            await flows.AppendRunEventAsync(new(scope, parallel.Id, 0, FlowRunEventType.ModelCallCompleted, "parallel-search",
                JsonSerializer.SerializeToElement(call, JsonOptions), Now.AddMilliseconds(elapsed)), default);

        var request = new ExecutionComparisonRequest(
            [new("FlowRun", scope.Value, parallel.Id), new("FlowRun", scope.Value, baseline.Id)], 1);
        using var response = await client.PostAsJsonAsync(ComparisonPath, request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var result = (await response.Content.ReadFromJsonAsync<ExecutionComparison>())!;
        var row = result.Runs[0];
        var calls = row.DirectEvidence.ModelCalls.Items;
        CollectionAssert.AreEqual(new[] { first.Id, second.Id, last.Id }, calls.Select(call => call.Id).ToArray());
        CollectionAssert.AreEqual(new long?[] { null, 5, 17 }, calls.Select(call => call.CumulativeProviderTotal).ToArray());
        CollectionAssert.AreEqual(new[] { "Unavailable", "Partial", "Partial" }, calls.Select(call => call.CumulativeCoverage).ToArray());
        Assert.IsFalse(calls[0].Succeeded);
        Assert.IsNull(calls[0].Tokens.ComponentsMatchTotal);
        Assert.IsTrue(calls[1].Tokens.ComponentsMatchTotal);
        Assert.IsFalse(calls[2].Tokens.ComponentsMatchTotal);
        Assert.AreEqual(17L, row.Direct.ProviderTotal.Value);
        Assert.AreEqual("Partial", row.Direct.ProviderTotal.Coverage);
        Assert.IsNull(row.Direct.ComponentsMatchTotal);
        Assert.AreEqual(new ExecutionMetricDelta(null, null, "partial_coverage"), row.Deltas!.Direct.ProviderTotal);
        Assert.AreEqual("parallel-search", row.DirectEvidence.Steps.Items.Single().StepName);
        Assert.AreEqual("collect", result.Runs[1].DirectEvidence.Steps.Items.Single().StepName);
        Assert.HasCount(2, row.DirectEvidence.Models.Items);
        Assert.HasCount(2, row.DirectEvidence.Agents.Items);
        Assert.AreEqual(5L, result.Runs[1].DirectEvidence.ModelCalls.Items.Single().CumulativeProviderTotal);
    }

    [TestMethod]
    public async Task ExecutionComparisonValidatesTheSelectionAndHidesForeignRunExistence()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var foreignCaller = caller with { WorkspaceId = Guid.NewGuid() };
        var foreignScope = ResourceScopeRef.Workspace(foreignCaller.WorkspaceId);
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        await runs.CreateAsync(ComparisonAgent(caller, "visible", RuntimeRunState.Succeeded), default);
        await runs.CreateAsync(ComparisonAgent(caller, "active", RuntimeRunState.Running), default);
        await runs.CreateAsync(ComparisonAgent(foreignCaller, "secret-run", RuntimeRunState.Failed), default);
        var visible = new ExecutionComparisonReference("AgentRun", scope.Value, "visible");
        var active = visible with { RunId = "active" };
        var missing = visible with { RunId = "missing" };
        var inaccessible = new ExecutionComparisonReference("AgentRun", foreignScope.Value, "secret-run");
        using var foreignLinks = await client.PostAsJsonAsync(LinksPath, new ExecutionLinkQuery(inaccessible));
        Assert.AreEqual(HttpStatusCode.NotFound, foreignLinks.StatusCode);
        Assert.DoesNotContain("secret-run", await foreignLinks.Content.ReadAsStringAsync());
        foreach (var invalid in new ExecutionLinkQuery[]
            { new(visible, 0), new(visible, PageSize: 51), new(visible, Kind: "0"), new(visible, Identifier: new string('a', 65)),
                new(visible, ParentStep: " ") })
        {
            using var invalidLinks = await client.PostAsJsonAsync(LinksPath, invalid);
            Assert.AreEqual(HttpStatusCode.BadRequest, invalidLinks.StatusCode);
        }
        await Expect([visible, missing], 0, HttpStatusCode.NotFound, "execution_not_found");
        await Expect([visible, inaccessible], 0, HttpStatusCode.NotFound, "execution_not_found");
        await Expect([active, inaccessible], 0, HttpStatusCode.NotFound, "execution_not_found");
        await Expect([active, visible], 0, HttpStatusCode.Conflict, "execution_not_terminal");
        await Expect([visible, visible], 0, HttpStatusCode.BadRequest, "duplicate_execution_reference");
        await Expect([visible, visible with { Kind = "ToolRun" }], 0, HttpStatusCode.BadRequest, "invalid_comparison_selection");
        await Expect([visible, visible with { ScopeRef = "current" }], 0, HttpStatusCode.BadRequest, "invalid_comparison_selection");
        await Expect([visible, active], 2, HttpStatusCode.BadRequest, "invalid_comparison_selection");
        await Expect([visible], 0, HttpStatusCode.BadRequest, "invalid_comparison_selection");
        await Expect(Enumerable.Range(0, 9).Select(index => visible with { RunId = $"run-{index}" }).ToArray(),
            0, HttpStatusCode.BadRequest, "invalid_comparison_selection");
        using var malformed = await client.PostAsync(ComparisonPath, new StringContent("{\"runs\":[", Encoding.UTF8, "application/json"));
        await AssertProblem(malformed, HttpStatusCode.BadRequest, "invalid_comparison_body");
        using var oversized = await client.PostAsync(ComparisonPath, new StringContent(new string(' ', 8193), Encoding.UTF8, "application/json"));
        await AssertProblem(oversized, HttpStatusCode.RequestEntityTooLarge, "comparison_body_too_large");
        using var plain = await client.PostAsync(ComparisonPath, new StringContent("{}"));
        await AssertProblem(plain, HttpStatusCode.UnsupportedMediaType, "Unsupported Media Type");
        using var unsupportedVersion = await client.PostAsJsonAsync(ComparisonPath + "?api-version=other",
            new ExecutionComparisonRequest([visible, active], 0));
        await AssertProblem(unsupportedVersion, HttpStatusCode.BadRequest, "api_version_not_supported");

        async Task Expect(ExecutionComparisonReference[] references, int baseline, HttpStatusCode status, string warning)
        {
            using var response = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest(references, baseline));
            await AssertProblem(response, status, warning);
        }

        static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode status, string code)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(status, response.StatusCode, body);
            Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            using var problem = JsonDocument.Parse(body);
            Assert.AreEqual(code, problem.RootElement.GetProperty("title").GetString());
            Assert.DoesNotContain("secret-run", body);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExecutionComparisonChecksLogicalAdministrativeScopeAndRejectsDuplicateAliases(bool instance)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        await factory.Services.GetRequiredService<IIdentityStore>().AddPlatformAdministratorAsync(new(caller.PrincipalId, Now), default);
        var topology = factory.Services.GetRequiredService<IOperationalTopologyProvisioner>();
        var workspace = instance ? await topology.GetInstanceOperationsWorkspaceAsync(default)
            : await topology.GetTenantOperationsWorkspaceAsync(caller.TenantId, default);
        var scope = instance ? ResourceScopeRef.Instance : ResourceScopeRef.Tenant(caller.TenantId);
        var operational = caller with { TenantId = workspace.TenantId, WorkspaceId = workspace.Id };
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        await runs.CreateAsync(ComparisonAgent(caller, "local", RuntimeRunState.Cancelled), default);
        await runs.CreateAsync(ComparisonAgent(operational, "other-logical-scope", RuntimeRunState.Failed), default);
        foreach (var id in new[] { "administrative-a", "administrative-b" })
        {
            var run = ComparisonAgent(operational, id, RuntimeRunState.Succeeded);
            await runs.CreateAsync(run with { Scope = run.Scope with { LogicalScopeRef = scope } }, default);
        }

        var logical = new ExecutionComparisonReference("AgentRun", scope.Value, "administrative-a");
        var physical = logical with { ScopeRef = ResourceScopeRef.Workspace(workspace.Id).Value };
        var local = new ExecutionComparisonReference("AgentRun", ResourceScopeRef.Workspace(caller.WorkspaceId).Value, "local");
        client.DefaultRequestHeaders.Add(RequestContextMiddleware.ConsoleContextHeader, scope.Value);

        using var aliases = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest([logical, physical], 0));
        Assert.AreEqual(HttpStatusCode.BadRequest, aliases.StatusCode, await aliases.Content.ReadAsStringAsync());
        using var wrongLogicalScope = await client.PostAsJsonAsync(ComparisonPath,
            new ExecutionComparisonRequest([logical, physical with { RunId = "other-logical-scope" }], 0));
        Assert.AreEqual(HttpStatusCode.NotFound, wrongLogicalScope.StatusCode, await wrongLogicalScope.Content.ReadAsStringAsync());
        using var denial = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest([logical, local], 0));
        Assert.AreEqual(HttpStatusCode.NotFound, denial.StatusCode, await denial.Content.ReadAsStringAsync());
        using var comparison = await client.PostAsJsonAsync(ComparisonPath,
            new ExecutionComparisonRequest([logical, physical with { RunId = "administrative-b" }], 1));
        Assert.AreEqual(HttpStatusCode.OK, comparison.StatusCode, await comparison.Content.ReadAsStringAsync());
        var result = (await comparison.Content.ReadFromJsonAsync<ExecutionComparison>())!;
        Assert.IsTrue(result.Runs.All(row => row.Reference.ScopeRef == scope.Value));
    }

    [TestMethod]
    [DataRow(33, 33, 1)]
    [DataRow(64, 0, -1)]
    [DataRow(65, 0, 0)]
    public async Task ExecutionComparisonReportsSharedAndPerRunDependencyLimits(int firstCount, int secondCount, int boundedIndex)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var selection = new List<ExecutionComparisonReference>();
        foreach (var (name, count) in new[] { ("first", firstCount), ("second", secondCount) })
        {
            var children = Enumerable.Range(0, count).Select(index => $"{name}-{index}").ToArray();
            var root = ComparisonFlow(caller, name,
                [new() { StepName = "attached", StepType = "flowCall", Status = FlowStepRunStatus.Succeeded, ChildFlowRunIds = children }]);
            await flows.CreateRunAsync(root with { AuthorityCoordinated = true }, default);
            foreach (var id in children)
                await flows.CreateRunAsync(ComparisonFlow(caller, id,
                    [new() { StepName = "output", StepType = "output", Status = FlowStepRunStatus.Succeeded }]) with
                { ParentFlowRunId = name, RootFlowRunId = name, NestingDepth = 1 }, default);
            selection.Add(new("FlowRun", scope.Value, name));
        }

        using var response = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest(selection, boundedIndex == 0 ? 1 : 0));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var result = (await response.Content.ReadFromJsonAsync<ExecutionComparison>())!;
        for (var index = 0; index < result.Runs.Count; index++)
        {
            var row = result.Runs[index];
            var bounded = index == boundedIndex;
            var authorized = index == 0 ? Math.Min(firstCount, 64) : Math.Min(secondCount, 64 - Math.Min(firstCount, 64));
            Assert.AreEqual(authorized, row.Dependencies.ObservedCount);
            Assert.HasCount(Math.Min(authorized, 50), row.Dependencies.Items);
            Assert.AreEqual(bounded, row.DependencyReadLimitReached);
            Assert.AreEqual(bounded, row.HasIncompleteCausalEvidence);
            Assert.AreEqual("Complete", row.Direct.ProviderTotal.Coverage);
            Assert.AreEqual(bounded ? "Partial" : "Complete", row.Inclusive.ProviderTotal.Coverage);
            Assert.AreEqual(bounded ? "Partial" : "Complete", row.Preparation.EvidenceCoverage);
            if (bounded)
                Assert.AreEqual(new ExecutionMetricDelta(null, null, "partial_coverage"), row.Deltas!.Inclusive.ProviderTotal);
        }
    }

    [TestMethod]
    public async Task ExecutionComparisonPagesAndFiltersAllVerifiedLinksWithoutChangingSummaryLimits()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var children = Enumerable.Range(1, 81).Select(index => $"child-{index:D2}").ToArray();
        var root = ComparisonFlow(caller, "nantes", [Step("read-actualites", children[..78]), Step("read-alertes", children[78..]),
            Step("ambiguous", [children[0]])]);
        await flows.CreateRunAsync(root, default);
        foreach (var child in children)
        {
            var run = ComparisonFlow(caller, child, child == children[0] ? [Step("nested", ["grandchild"])] : []);
            await flows.CreateRunAsync(run with { ParentFlowRunId = root.Id, RootFlowRunId = root.Id, NestingDepth = 1 }, default);
        }
        await flows.CreateRunAsync(ComparisonFlow(caller, "grandchild", []) with
            { ParentFlowRunId = children[0], RootFlowRunId = root.Id, NestingDepth = 2 }, default);
        var query = new ExecutionLinkQuery(new("FlowRun", scope.Value, root.Id), PageSize: 50);
        var first = await ReadAsync(query);
        Assert.AreEqual(82, first.Total);
        Assert.HasCount(50, first.Items);
        Assert.IsTrue(first.HasMore);
        Assert.IsNull(first.Items[0].ParentStep);
        CollectionAssert.AreEqual(new[] { "nested", "read-actualites", "read-alertes" }, first.ParentSteps.ToArray());
        var last = await ReadAsync(query with { Page = 2 });
        Assert.IsFalse(last.HasMore);
        Assert.HasCount(32, last.Items);
        Assert.AreEqual("nested", last.Items[^1].ParentStep);
        Assert.AreEqual(children[0], last.Items[^1].Parent.RunId);
        CollectionAssert.AreEqual(children.Append("grandchild").ToArray(), first.Items.Concat(last.Items).Select(edge => edge.Child.RunId).ToArray());
        var filtered = await ReadAsync(query with { Identifier = "CHILD-8", ParentStep = "read-alertes", Kind = "ChildFlow" });
        Assert.AreEqual(2, filtered.FilteredTotal);
        Assert.AreEqual(82, filtered.Total);
        Assert.AreEqual("child-80", filtered.Items[0].Child.RunId);
        Assert.AreEqual(3, (await ReadAsync(query with { ParentStep = "read-alertes" })).FilteredTotal);
        Assert.AreEqual(0, (await ReadAsync(query with { Kind = "ToolFlow", ParentStep = "nested" })).FilteredTotal);
        CollectionAssert.AreEqual(first.Items.Select(item => item.Child).ToArray(), (await ReadAsync(query)).Items.Select(item => item.Child).ToArray());
        using var summary = await client.PostAsJsonAsync(ComparisonPath, new ExecutionComparisonRequest(
            [query.Run, query.Run with { RunId = "grandchild" }], 0));
        var comparison = (await summary.Content.ReadFromJsonAsync<ExecutionComparison>())!;
        Assert.IsTrue(comparison.Runs[0].DependencyReadLimitReached);
        Assert.HasCount(50, comparison.Runs[0].Dependencies.Items);

        await flows.CreateRunAsync(ComparisonFlow(caller, "unresolved", [Step("hidden", ["missing"])]), default);
        var incomplete = await ReadAsync(query with { Run = query.Run with { RunId = "unresolved" } });
        Assert.IsTrue(incomplete.Incomplete);
        Assert.IsNull(incomplete.Total);
        Assert.IsNull(incomplete.FilteredTotal);
        Assert.IsEmpty(incomplete.Items);
        Assert.IsEmpty(incomplete.ParentSteps);

        static FlowStepRun Step(string name, string[] ids) =>
            new() { StepName = name, StepType = "flowCall", Status = FlowStepRunStatus.Succeeded, ChildFlowRunIds = ids };

        async Task<ExecutionLinkPage> ReadAsync(ExecutionLinkQuery request)
        {
            using var response = await client.PostAsJsonAsync(LinksPath, request);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.IsTrue(response.Headers.CacheControl?.NoStore);
            return (await response.Content.ReadFromJsonAsync<ExecutionLinkPage>())!;
        }
    }

    [TestMethod]
    public async Task ExecutionComparisonIsDocumentedInVersionedOpenApi()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var operation = document.RootElement.GetProperty("paths").GetProperty(ComparisonPath).GetProperty("post");
        var links = document.RootElement.GetProperty("paths").GetProperty(LinksPath).GetProperty("post");
        Assert.AreEqual("QueryExecutionLinks", links.GetProperty("operationId").GetString());
        Assert.IsTrue(links.GetProperty("requestBody").GetProperty("content").TryGetProperty("application/json", out _));
        Assert.AreEqual("QueryExecutionComparison", operation.GetProperty("operationId").GetString());
        Assert.AreEqual("api-version", operation.GetProperty("parameters")[0].GetProperty("name").GetString());
        Assert.IsTrue(operation.GetProperty("requestBody").GetProperty("content").TryGetProperty("application/json", out _));
        var codes = operation.GetProperty("responses");
        foreach (var status in new[] { "200", "400", "401", "403", "404", "409", "413", "415" })
            Assert.IsTrue(codes.TryGetProperty(status, out _), status);
    }

    private static RuntimeRun ComparisonAgent(RequestContext caller, string id, RuntimeRunState state) => new()
    {
        Id = id,
        Name = id,
        WorkspaceId = new(caller.WorkspaceId),
        Scope = RuntimeRunScope.Workspace(caller.TenantId, new(caller.WorkspaceId), caller.PrincipalId),
        Properties = new() { Agent = new("qualified-agent", 17), Input = new() { Messages = [] }, Execution = new() },
        Status = new() { State = state, CreatedAt = Now, StartedAt = Now, CompletedAt = state.IsTerminal() ? Now.AddSeconds(1) : null }
    };

    private static FlowRun ComparisonFlow(RequestContext caller, string id, IReadOnlyList<FlowStepRun> steps) => UsageRun(id, steps) with
    {
        WorkspaceId = new(caller.WorkspaceId),
        Scope = FlowRunScope.Workspace(caller.TenantId, new(caller.WorkspaceId), caller.PrincipalId),
        StartedAt = Now,
        CompletedAt = Now.AddMilliseconds(200)
    };

    private static async Task<FlowRun> CreateMeasuredFlowAsync(IFlowRepository flows, RequestContext caller, string id,
        FlowStepRunUsage usage, string model = "comparison-model", int calls = 1, ToolInvocationOwner? owner = null)
    {
        var step = Guid.NewGuid();
        var flow = ComparisonFlow(caller, id, [AgentStep("collect", FlowStepRunStatus.Succeeded, null) with { UsageStepExecutionId = step }]) with
        {
            CompletedAt = Now.AddMilliseconds(owner is not null ? 100 : 200),
            ToolInvocationOwner = owner
        };
        await flows.CreateRunAsync(flow, default);
        for (var index = calls - 1; index >= 0; index--)
        {
            var call = new FlowModelCall(Guid.NewGuid(), "comparison-agent", null, Now.AddMilliseconds(index), true,
                false, false, usage, "local-provider", model)
            { StepExecutionId = step };
            await flows.AppendRunEventAsync(new(flow.ExecutionScopeRef, id, 0, FlowRunEventType.ModelCallCompleted, "collect",
                JsonSerializer.SerializeToElement(call, JsonOptions), call.StartedAt.AddMilliseconds(1)), default);
        }
        return flow;
    }
}
