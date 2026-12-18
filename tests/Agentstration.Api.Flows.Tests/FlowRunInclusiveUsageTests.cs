using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task InclusiveReaderFollowsTheRecordedToolDispatchAndHidesInternalEvidence()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var workspace = new WorkspaceId(caller.WorkspaceId);
        var scope = ResourceScopeRef.Workspace(workspace.Value);
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var flows = factory.Services.GetRequiredService<IFlowRepository>();
        var evidence = factory.Services.GetRequiredService<ExecutionCausalEvidenceRecorder>();
        var reader = factory.Services.GetRequiredService<ExecutionMetricsQueryService>();
        using var request = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(caller);

        const string parent = "inclusive-agent";
        const string childId = "governed-tool-flow";
        var parentRun = new RuntimeRun
        {
            Id = parent,
            Name = parent,
            WorkspaceId = workspace,
            Scope = RuntimeRunScope.Workspace(caller.TenantId, workspace, caller.PrincipalId),
            Properties = new() { Agent = new("qualified-agent", 1), Input = new() { Messages = [] }, Execution = new() },
            Status = new() { State = RuntimeRunState.Failed, CreatedAt = Now, CompletedAt = Now, InputTokens = 0, OutputTokens = 3, TotalTokens = 4 }
        };
        await runs.CreateAsync(parentRun, default);
        var owner = new ToolInvocationOwner(scope, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now.AddSeconds(1));
        var child = UsageRun(childId, [AgentStep("query", FlowStepRunStatus.Succeeded, new(5, 1, 7))]) with
        {
            WorkspaceId = workspace,
            Scope = FlowRunScope.Workspace(caller.TenantId, workspace, caller.PrincipalId),
            ToolInvocationOwner = owner
        };
        await flows.CreateRunAsync(child, default);
        var context = new ToolDefinitionInvocationContext(RuntimeRunId: parent, InvocationId: "original")
        { ExecutionScopeRef = scope, InvocationOwner = owner };
        await evidence.RecordToolFlowAsync(context, child, default);
        // A replay of the same Tool can return the already-admitted child through a relay.
        await evidence.RecordToolFlowAsync(context with { InvocationId = "relay", InvocationOwner = owner with { AttemptId = Guid.NewGuid() } }, child, default);
        await evidence.RecordToolFlowAsync(context with { InvocationId = "wrong-owner", InvocationOwner = owner with { ToolCallId = Guid.NewGuid() } }, child, default);

        var result = await reader.GetInclusiveAsync(new(ExecutionRunKind.AgentRun, scope, parent), default);

        Assert.IsNotNull(result);
        Assert.AreEqual(4L, result.Direct.Tokens.Total.Value);
        Assert.AreEqual(11L, result.Inclusive.Total.Value);
        Assert.AreEqual(ExecutionDependencyKind.ToolFlow, result.Dependencies.Single().Kind);
        Assert.AreEqual(childId, result.Dependencies.Single().Child.RunId);
        var journal = await runs.ListEventsExactAsync(scope, parent, 0, default);
        Assert.HasCount(2, journal.Where(entry => entry.CausalEvidence is not null).ToArray());
        Assert.DoesNotContain(childId, JsonSerializer.Serialize(journal, JsonOptions), StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TerminalProjectionRetainsItsAttachedChildUsageAcrossReplay(bool publicationFails)
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var runs = Service(fixture, new TestFlowRunQueue());
        const string coordinatorId = "projection-coordinator";
        const string childId = "projection-child";
        const string publication = "publish";
        var coordinator = UsageRun(coordinatorId,
        [
            new() { StepName = "input", StepType = "input", Status = FlowStepRunStatus.Succeeded },
            new() { StepName = publication, StepType = "transform", Status = FlowStepRunStatus.Running, ChildFlowRunIds = [childId, childId] },
            new() { StepName = "output", StepType = "output" }
        ]) with
        { AuthorityCoordinated = true, Status = FlowRunStatus.Running, CompletedAt = null };
        coordinator = coordinator with
        {
            DefinitionSnapshot = coordinator.DefinitionSnapshot with
            {
                Graph = new()
                {
                    EntryStep = "input",
                    Steps = [new InputFlowStepDefinition { Name = "input" }, new TransformFlowStepDefinition { Name = publication },
                        new OutputFlowStepDefinition { Name = "output" }],
                    Transitions = [new("prepare", "input", "completed", publication), new("published", publication, "completed", "output")]
                }
            }
        };
        var child = UsageRun(childId, [AgentStep("project", FlowStepRunStatus.Succeeded, new(13, 2, 17))]) with
        {
            ParentFlowRunId = coordinatorId,
            CausalParentStepName = publication
        };
        var consolidator = new Agentstration.Flows.Application.FlowRunTokenUsageConsolidator(fixture.Repository);
        await fixture.Repository.CreateRunAsync(coordinator, default);
        await fixture.Repository.CreateRunAsync(child with { TokenUsage = await consolidator.FinalizeAsync(child, default) }, default);
        var status = publicationFails ? FlowStepRunStatus.Failed : FlowStepRunStatus.Succeeded;
        var error = publicationFails ? new FlowRunError("fixture_failed", "Publication failed after the child completed.") : null;

        await runs.ReportAuthorityStepAsync(coordinatorId, TestScope, publication, status, error, null, null, default);
        await runs.ReportAuthorityStepAsync(coordinatorId, TestScope, publication, status, error, null, null, default);

        var stored = await fixture.Repository.GetRunExactAsync(TestScope.ScopeRef, coordinatorId, default);
        Assert.IsNotNull(stored);
        Assert.AreEqual(publicationFails ? FlowRunStatus.Failed : FlowRunStatus.Succeeded, stored.Value.Status);
        Assert.AreEqual(FlowRunTokenUsageState.Final, stored.Value.TokenUsage.State);
        Assert.AreEqual(17L, stored.Value.TokenUsage.Inclusive.TotalTokens);
        Assert.AreEqual(1, stored.Value.TokenUsage.Inclusive.InvocationCount);
    }
}
