using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Runtime;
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
    public async Task ScopedDirectMetricsAgreeAcrossFamiliesAndExcludeToolEstimates()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var workspace = new WorkspaceId(caller.WorkspaceId);
        var scope = ResourceScopeRef.Workspace(workspace.Value);
        var flowRepository = factory.Services.GetRequiredService<IFlowRepository>();
        var runtimeStore = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var reader = factory.Services.GetRequiredService<ExecutionMetricsQueryService>();
        using var access = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(caller);

        const string runId = "direct-metrics-shared-id";
        const string neverReturned = "private-agent-and-flow-input";
        var turnId = Guid.NewGuid();
        var stepId = Guid.NewGuid();
        var call = new RuntimeModelCall(Guid.NewGuid(), "agent", turnId, Now, true, true, false,
            new(10, 2, 15), "local-contribution", "test-model")
        { TurnAttemptId = Guid.NewGuid() };
        var run = new RuntimeRun
        {
            WorkspaceId = workspace,
            Scope = RuntimeRunScope.Workspace(caller.TenantId, workspace, caller.PrincipalId),
            Id = runId,
            Name = runId,
            Properties = new()
            {
                Agent = new("agent", 17),
                Execution = new(),
                Input = new() { Messages = [new(RuntimeMessageRole.User, neverReturned)] }
            },
            Status = new() { State = RuntimeRunState.Succeeded, CreatedAt = Now, StartedAt = Now, CompletedAt = Now.AddSeconds(1) }
        };
        var flow = UsageRun(runId, [AgentStep("collect", FlowStepRunStatus.Succeeded, new(10, 2, 15)) with { UsageStepExecutionId = stepId }]) with
        {
            WorkspaceId = workspace,
            Scope = FlowRunScope.Workspace(caller.TenantId, workspace, caller.PrincipalId),
            Input = JsonSerializer.SerializeToElement(neverReturned),
            StartedAt = Now,
            CompletedAt = Now.AddSeconds(1)
        };
        await runtimeStore.CreateAsync(run, default);
        await flowRepository.CreateRunAsync(flow, default);
        await runtimeStore.AppendEventAsync(new()
        {
            ScopeRef = scope,
            RunId = runId,
            EventId = call.Id,
            Timestamp = Now.AddSeconds(1),
            Kind = RuntimeRunEventKind.ModelCallCompleted,
            ModelCall = call
        }, default);
        await flowRepository.AppendRunEventAsync(new(scope, runId, 0, FlowRunEventType.ModelCallCompleted, "collect",
            JsonSerializer.SerializeToElement(call with { StepExecutionId = stepId }, JsonOptions), Now.AddSeconds(1)), default);
        await flowRepository.AppendRunEventAsync(new(scope, runId, 0, FlowRunEventType.ToolCallCompleted, "collect",
            JsonSerializer.SerializeToElement(new
            {
                ToolCallId = "tool-call",
                InvocationId = "tool-attempt",
                EstimatedResultTokens = 900,
                Result = neverReturned
            }), Now), default);

        var agent = await reader.GetAsync(new(ExecutionRunKind.AgentRun, scope, runId), default);
        var measuredFlow = await reader.GetAsync(new(ExecutionRunKind.FlowRun, scope, runId), default);
        Assert.IsNotNull(agent);
        Assert.IsNotNull(measuredFlow);
        Assert.AreEqual(new ExecutionTokenCounts(10, 2, 15), agent.ModelCalls.Single().Tokens);
        Assert.AreEqual(agent.ModelCalls.Single().Tokens, measuredFlow.ModelCalls.Single().Tokens);
        Assert.AreEqual(agent.Tokens.Total.Value, measuredFlow.Tokens.Total.Value);
        Assert.AreEqual(agent.Tokens.ObservedModelCalls, measuredFlow.Tokens.ObservedModelCalls);
        Assert.AreEqual(ExecutionMetricCoverage.Complete, measuredFlow.Tokens.Total.Coverage);
        Assert.AreEqual(1, measuredFlow.Tools.ObservedAttempts);
        Assert.AreEqual(900L, measuredFlow.Tools.EstimatedResultTokens);
        Assert.AreEqual(TimeSpan.FromSeconds(1), measuredFlow.Duration);
        Assert.AreEqual(ExecutionMetricsState.Final, measuredFlow.State);
        Assert.DoesNotContain(neverReturned, JsonSerializer.Serialize(new[] { agent, measuredFlow }));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => reader.GetAsync(new(ExecutionRunKind.FlowRun,
            ResourceScopeRef.Workspace(Guid.NewGuid()), runId), default));

        var firstPage = await flowRepository.ReadRunEventPageAsync(scope, runId, 0, 1, default);
        var secondPage = await flowRepository.ReadRunEventPageAsync(scope, runId, firstPage.Single().Sequence, 1, default);
        Assert.AreEqual(FlowRunEventType.ToolCallCompleted, secondPage.Single().Type);
    }

    [TestMethod]
    [DataRow("agentstration.data-source.publication.seal")]
    [DataRow("agentstration.connected-service.operations.acquire")]
    public async Task NonModelToolRequiresBothPinnedDefinitionAndCompletedToolToProveZeroDirectModelCalls(string operation)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        using var access = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(caller);
        var workspace = new WorkspaceId(caller.WorkspaceId);
        var scope = ResourceScopeRef.Workspace(workspace.Value);
        var repository = factory.Services.GetRequiredService<IFlowRepository>();
        var reader = factory.Services.GetRequiredService<ExecutionMetricsQueryService>();
        var consolidator = factory.Services.GetRequiredService<FlowRunTokenUsageConsolidator>();
        foreach (var scenario in new[] { "instance", "workspace", "foreign", "namespace", "missingRetry", "wrongFirst", "opaque", "relay", "missingNamespace" })
        {
            var owner = scenario == "workspace" ? scope : ResourceScopeRef.Instance;
            var target = scenario == "opaque" ? "custom.tool" : operation;
            var graph = new FlowGraphDefinition
            {
                EntryStep = "seal",
                Steps = [new ToolFlowStepDefinition { Name = "seal", Tool = new(target, ScopeRef: owner) }]
            };
            var saved = UsageRun($"publication-{scenario}", [new()
            {
                StepName = "seal", StepType = "tool", Status = FlowStepRunStatus.Succeeded,
                Attempt = scenario is "missingRetry" or "wrongFirst" ? 2 : 1
            }]);
            var run = saved with
            {
                WorkspaceId = workspace,
                Scope = FlowRunScope.Workspace(caller.TenantId, workspace, caller.PrincipalId),
                DefinitionSnapshot = saved.DefinitionSnapshot with { Graph = graph }
            };
            await repository.CreateRunAsync(run, default);
            var reference = new ExecutionRunReference(ExecutionRunKind.FlowRun, scope, run.Id);
            var missing = await reader.GetAsync(reference, default);
            Assert.IsNotNull(missing);
            Assert.IsNull(missing.Tokens.Total.Value);
            Assert.AreEqual(ExecutionMetricCoverage.Unavailable, missing.Tools.Coverage);

            var direct = $"flow:{run.Id}:step:seal";
            async Task RecordAsync(int number, string tool, string suffix = "")
            {
                var payload = JsonSerializer.SerializeToElement(new
                {
                    ToolId = tool,
                    ToolCallId = direct + suffix,
                    ToolNamespace = scenario switch
                    {
                        "missingNamespace" => null,
                        "namespace" => "foreign",
                        _ => ResourceNamespace.DefaultValue
                    },
                    InvocationId = scenario == "foreign" ? $"awp-deferred:{Guid.NewGuid():D}" : $"{direct}:attempt:{number}{suffix}"
                });
                foreach (var type in new[] { FlowRunEventType.ToolCallStarted, FlowRunEventType.ToolCallCompleted })
                    await repository.AppendRunEventAsync(new(scope, run.Id, 0, type, "seal", payload, Now), default);
            }
            if (scenario == "wrongFirst") await RecordAsync(1, "other");
            await RecordAsync(saved.Steps[0].Attempt, target);
            if (scenario == "relay") await RecordAsync(1, "custom.tool", ":relay:other");
            var observed = await reader.GetAsync(reference, default);
            Assert.IsNotNull(observed);
            Assert.AreEqual(scenario is "wrongFirst" or "relay" ? 2 : 1, observed.Tools.ObservedAttempts);
            var summary = await consolidator.FinalizeAsync(run, default);
            Assert.AreEqual(observed.Tokens.Total.Value, summary.Direct.TotalTokens);
            Assert.AreEqual(summary.Direct, summary.Inclusive);
            Assert.AreEqual(summary, await consolidator.FinalizeAsync(run with { TokenUsage = summary }, default));
            if (scenario != "instance") Assert.IsNull(observed.Tokens.Total.Value);
            else Assert.AreEqual(new ExecutionTokenMetric(0, ExecutionMetricCoverage.Complete, ExecutionTokenEvidence.NoModelCalls, 0),
                observed.Tokens.Total);
        }
    }

    [TestMethod]
    public async Task FinalTokenUsageKeepsUnmeasuredChildrenDistinctFromProvenZero()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var parent = UsageRun("zero-parent", [new()
        {
            StepName = "child", StepType = "flow", Status = FlowStepRunStatus.Succeeded, ChildFlowRunId = "unknown-child"
        }]) with
        { AuthorityCoordinated = true };
        var child = UsageRun("unknown-child", [new() { StepName = "unknown", StepType = "tool", Status = FlowStepRunStatus.Succeeded }])
            with
        { ParentFlowRunId = parent.Id, RootFlowRunId = parent.Id, NestingDepth = 1 };
        var consolidator = new FlowRunTokenUsageConsolidator(fixture.Repository);
        await fixture.Repository.CreateRunAsync(parent, default);
        await fixture.Repository.CreateRunAsync(child with { TokenUsage = FlowRunTokenUsage.Initial with { State = FlowRunTokenUsageState.Final } }, default);
        var summary = await consolidator.FinalizeAsync(parent, default);
        Assert.AreEqual(0L, summary.Direct.TotalTokens);
        Assert.AreEqual(FlowRunTokenUsageCoverage.Complete, summary.Direct.Coverage);
        Assert.IsNull(summary.Inclusive.TotalTokens);
        Assert.AreEqual(FlowRunTokenUsageCoverage.Unavailable, summary.Inclusive.Coverage);
        foreach (var total in new[] { 0, 15 })
        {
            var known = new FlowRunTokenUsageTotal(total, 0, total, FlowRunTokenUsageCoverage.Complete, 1, 1);
            var measured = child with
            {
                Id = $"measured-{total}",
                Steps = [AgentStep("agent", FlowStepRunStatus.Succeeded, new(total, 0, total))],
                TokenUsage = new(FlowRunTokenUsageState.Final, known, known)
            };
            await fixture.Repository.CreateRunAsync(measured, default);
            var mixed = parent with { Steps = [parent.Steps.Single() with { ChildFlowRunIds = [child.Id, measured.Id] }] };
            var inclusive = (await consolidator.FinalizeAsync(mixed, default)).Inclusive;
            Assert.AreEqual(known with { Coverage = FlowRunTokenUsageCoverage.Partial }, inclusive);
        }

        var damaged = FlowRunUsageMetrics.Project(parent with { TokenUsage = summary }, [], [], journalFullyRead: false);
        Assert.IsNull(damaged.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, damaged.ModelCallCoverage);
    }

    [TestMethod]
    public void RepeatedFlowStepUsesDisjointEvidenceAndKeepsMissingCountersUnknown()
    {
        var firstAttempt = Guid.NewGuid();
        var secondAttempt = Guid.NewGuid();
        var run = UsageRun("step-attempts", [AgentStep("collect", FlowStepRunStatus.Succeeded, new(8, null, 13)) with
        { UsageStepExecutionId = secondAttempt }]);
        var body = JsonSerializer.SerializeToElement(new { usage = new { inputTokens = 8, totalTokens = 13 } });
        var detailed = new FlowModelCall(Guid.NewGuid(), "first-agent", Guid.NewGuid(), Now, false, false, false, new(5, 0, 6))
        { StepExecutionId = firstAttempt };
        var detail = new FlowRunEvent(run.ExecutionScopeRef, run.Id, 1, FlowRunEventType.ModelCallCompleted, "collect",
            JsonSerializer.SerializeToElement(detailed, JsonOptions), Now);
        FlowRunEvent[] history = [detail, detail with { Sequence = 2 },
            new(run.ExecutionScopeRef, run.Id, 3, FlowRunEventType.StepRunCompleted, "collect", body, Now) { StepExecutionId = secondAttempt }];

        var metrics = FlowRunUsageMetrics.Project(run, history, FlowRunUsageMetrics.ReadModelCalls(history));

        Assert.AreEqual(1, metrics.ObservedModelCalls);
        Assert.AreEqual(new ExecutionTokenMetric(13, ExecutionMetricCoverage.Partial,
            ExecutionTokenEvidence.ModelCalls | ExecutionTokenEvidence.RecordedAggregate, 1), metrics.Input);
        Assert.AreEqual(0L, metrics.Output.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, metrics.Output.Coverage);
        Assert.AreEqual(19L, metrics.Total.Value);
        var deterministic = run with { Steps = [new() { StepName = "output", StepType = "output", Status = FlowStepRunStatus.Succeeded }] };
        Assert.AreEqual(new ExecutionTokenMetric(0, ExecutionMetricCoverage.Complete, ExecutionTokenEvidence.NoModelCalls, 0),
            FlowRunUsageMetrics.Project(deterministic, [], []).Total);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, FlowRunUsageMetrics.Project(run, [], [], journalFullyRead: false).ModelCallCoverage);
    }

    [TestMethod]
    public void StepCompletionDoesNotCompleteAMissingCallCounter()
    {
        var step = Guid.NewGuid();
        var turn = Guid.NewGuid();
        var run = UsageRun("partial-step-total", [AgentStep("collect", FlowStepRunStatus.Succeeded, new(12, 3, 12)) with
        { UsageStepExecutionId = step }]);
        var first = new FlowModelCall(Guid.NewGuid(), "agent", turn, Now, true, false, false, new(5, 0, 12))
        { StepExecutionId = step };
        var second = first with { Id = Guid.NewGuid(), Usage = new(7, 3, null) };
        var completion = new FlowRunEvent(run.ExecutionScopeRef, run.Id, 1, FlowRunEventType.StepRunCompleted, "collect",
            JsonSerializer.SerializeToElement(new { usage = new { inputTokens = 12, outputTokens = 3, totalTokens = 12 } }), Now)
        { StepExecutionId = step };

        var metrics = FlowRunUsageMetrics.Project(run, [completion], [new("collect", first, Now), new("collect", second, Now)]);

        Assert.AreEqual(new ExecutionTokenMetric(12, ExecutionMetricCoverage.Partial,
            ExecutionTokenEvidence.RecordedAggregate, 1), metrics.Total);
        Assert.AreEqual(new ExecutionTokenMetric(12, ExecutionMetricCoverage.Complete,
            ExecutionTokenEvidence.ModelCalls, 2), metrics.Input);
        Assert.AreEqual(new ExecutionTokenMetric(3, ExecutionMetricCoverage.Complete,
            ExecutionTokenEvidence.ModelCalls, 2), metrics.Output);
        Assert.AreEqual(2, metrics.ObservedModelCalls);
        Assert.AreEqual(ExecutionMetricCoverage.Complete, metrics.ModelCallCoverage);
    }

    [TestMethod]
    public async Task FinalTokenUsageIsPersistedWithSeparateDirectAndInclusiveMetrics()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        const string rootId = "usage-root";
        const string childId = "usage-child";
        var root = UsageRun(rootId,
            [
                AgentStep("first", FlowStepRunStatus.Succeeded, new(20, 5, 25)),
                AgentStep("second", FlowStepRunStatus.Succeeded, null),
                new FlowStepRun
                {
                    StepName = "child",
                    StepType = "flowCall",
                    Status = FlowStepRunStatus.Succeeded,
                    ChildFlowRunId = childId,
                    ChildFlowRunIds = [childId, childId]
                }
            ]);
        var child = UsageRun(childId, [AgentStep("nested", FlowStepRunStatus.Succeeded, new(7, 3, 10))]) with
        {
            ParentFlowRunId = rootId,
            RootFlowRunId = rootId,
            NestingDepth = 1
        };
        var storedRoot = await fixture.Repository.CreateRunAsync(root, default);
        var storedChild = await fixture.Repository.CreateRunAsync(child, default);
        var consolidator = new FlowRunTokenUsageConsolidator(fixture.Repository);
        var childUsage = await consolidator.FinalizeAsync(child, default);
        await fixture.Repository.UpdateRunAsync(child with { TokenUsage = childUsage }, storedChild.ETag, default);

        var usage = await consolidator.FinalizeAsync(root, default);
        await fixture.Repository.UpdateRunAsync(root with { TokenUsage = usage }, storedRoot.ETag, default);
        var persisted = await fixture.Repository.GetRunAsync(TestScope.WorkspaceId, rootId, default);

        Assert.IsNotNull(persisted);
        Assert.AreEqual(FlowRunTokenUsageState.Final, persisted.Value.TokenUsage.State);
        Assert.AreEqual(20, persisted.Value.TokenUsage.Direct.InputTokens);
        Assert.AreEqual(5, persisted.Value.TokenUsage.Direct.OutputTokens);
        Assert.AreEqual(25, persisted.Value.TokenUsage.Direct.TotalTokens);
        Assert.AreEqual(FlowRunTokenUsageCoverage.Partial, persisted.Value.TokenUsage.Direct.Coverage);
        Assert.AreEqual(1, persisted.Value.TokenUsage.Direct.ReportedInvocationCount);
        Assert.AreEqual(2, persisted.Value.TokenUsage.Direct.InvocationCount);
        Assert.AreEqual(27, persisted.Value.TokenUsage.Inclusive.InputTokens);
        Assert.AreEqual(8, persisted.Value.TokenUsage.Inclusive.OutputTokens);
        Assert.AreEqual(35, persisted.Value.TokenUsage.Inclusive.TotalTokens);
        Assert.AreEqual(2, persisted.Value.TokenUsage.Inclusive.ReportedInvocationCount);
        Assert.AreEqual(3, persisted.Value.TokenUsage.Inclusive.InvocationCount);
        var foreignScope = TestScope with { WorkspaceId = new WorkspaceId(Guid.NewGuid()) };
        Assert.IsNull(await fixture.Repository.GetRunAsync(foreignScope, rootId, default));
    }

    [TestMethod]
    public async Task FinalUsageIncludesEveryRecordedRoundOnceAndPreservesPartialCoverage()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var run = UsageRun("usage-rounds", [AgentStep("collect", FlowStepRunStatus.Succeeded, new(88, 88, 176))]);
        await fixture.Repository.CreateRunAsync(run, default);
        var first = new FlowModelCall(Guid.NewGuid(), "collector", Guid.NewGuid(), Now, true, true, false, new(12, 4, 16));
        var second = new FlowModelCall(Guid.NewGuid(), "collector", first.TurnId, Now.AddSeconds(1), true, false, true, new(24, 6, 30));
        var third = new FlowModelCall(Guid.NewGuid(), "collector", first.TurnId, Now.AddSeconds(2), false, false, false, new());
        foreach (var call in new[] { first, second, first, third })
            await fixture.Repository.AppendRunEventAsync(new FlowRunEvent(run.ExecutionScopeRef, run.Id, 0,
                FlowRunEventType.ModelCallCompleted, "collect", JsonSerializer.SerializeToElement(call, JsonOptions), Now), default);

        var usage = await new FlowRunTokenUsageConsolidator(fixture.Repository).FinalizeAsync(run, default);
        Assert.AreEqual(36, usage.Direct.InputTokens);
        Assert.AreEqual(10, usage.Direct.OutputTokens);
        Assert.AreEqual(46, usage.Direct.TotalTokens);
        Assert.AreEqual(FlowRunTokenUsageCoverage.Partial, usage.Direct.Coverage);
        Assert.AreEqual(1, usage.Direct.ReportedInvocationCount);
    }

    [TestMethod]
    public async Task FinalTokenUsageIsIdempotentAndKeepsMeasuredZeroDistinctFromUnavailableUsage()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var run = UsageRun("usage-retry",
            [
                AgentStep("retried", FlowStepRunStatus.Failed, new(0, 0, 0)) with { Attempt = 3 },
                AgentStep("cancelled", FlowStepRunStatus.Cancelled, null)
            ]);
        var consolidator = new FlowRunTokenUsageConsolidator(fixture.Repository);

        var first = await consolidator.FinalizeAsync(run, default);
        var replayed = await consolidator.FinalizeAsync(run, default);

        Assert.AreEqual(first, replayed);
        Assert.AreEqual(0, first.Direct.InputTokens);
        Assert.AreEqual(0, first.Direct.OutputTokens);
        Assert.AreEqual(0, first.Direct.TotalTokens);
        Assert.AreEqual(FlowRunTokenUsageCoverage.Partial, first.Direct.Coverage);
        Assert.AreEqual(1, first.Direct.ReportedInvocationCount);
        Assert.AreEqual(2, first.Direct.InvocationCount);

        var unavailable = await consolidator.FinalizeAsync(
            UsageRun("usage-unavailable", [AgentStep("missing", FlowStepRunStatus.Succeeded, null)]), default);
        Assert.IsNull(unavailable.Direct.InputTokens);
        Assert.IsNull(unavailable.Direct.OutputTokens);
        Assert.IsNull(unavailable.Direct.TotalTokens);
        Assert.AreEqual(FlowRunTokenUsageCoverage.Unavailable, unavailable.Direct.Coverage);
        Assert.AreEqual(0, unavailable.Direct.ReportedInvocationCount);
        Assert.AreEqual(1, unavailable.Direct.InvocationCount);
    }

    internal static FlowRun UsageRun(string id, IReadOnlyList<FlowStepRun> steps)
    {
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
        return new FlowRun
        {
            WorkspaceId = TestScope.WorkspaceId,
            Id = id,
            FlowId = new FlowId("usage-flow"),
            FlowVersion = "1.0.0",
            Status = FlowRunStatus.Succeeded,
            Trigger = FlowRunTrigger.Manual,
            Scope = TestScope,
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = Now,
            CompletedAt = Now,
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(TestScope.WorkspaceId.Value), new FlowId("usage-flow"), "1.0.0", null,
                definition, new Dictionary<string, string>(), Now),
            Steps = steps
        };
    }

    internal static FlowStepRun AgentStep(string name, FlowStepRunStatus status, FlowStepRunUsage? usage) => new()
    {
        StepName = name,
        StepType = "agent",
        Status = status,
        StartedAt = Now,
        CompletedAt = Now,
        Attempt = 1,
        Usage = usage
    };
}
