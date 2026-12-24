using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task UnsupportedFlowShapesRefusePublishedDeferredToolsAtMaterialAdmission()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe();
        await using var factory = DeferredKnowledgeFactory(probe, null, null);
        var bootstrap = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        await factory.Services.GetRequiredService<IWorkspacePlatformResourceProvisioner>().EnsureAllAsync(ct);
        var workspace = await factory.Services.GetRequiredService<IOperationalTopologyProvisioner>().GetInstanceOperationsWorkspaceAsync(ct);
        var caller = new RequestContext(bootstrap.PrincipalId, workspace.TenantId, workspace.Id);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(caller);
        var flows = factory.Services.GetRequiredService<FlowService>();
        var tool = await PublishWorkflowEchoAsync(flows, factory.Services.GetRequiredService<ToolDefinitionService>(), ct);
        var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "deferred-shape-agent", [tool], ct);
        var helper = await CreateDeferredKnowledgeAgentAsync(factory.Services, "deferred-shape-helper", [], ct);
        var target = new FlowTargetReference(FlowTargetKind.Agent, agent.Name,
            agent.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), ScopeRef: Owner);
        var other = target with { Id = helper.Name, Version = helper.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "agent", Agent = new(agent.Name, ScopeRef: Owner) },
                new OutputFlowStepDefinition { Name = "output" }],
            Transitions = [new("input-agent", "input", "completed", "agent"), new("agent-output", "agent", "success", "output")]
        };
        (string Name, FlowDefinition Definition, FlowGraphDefinition? Graph)[] shapes =
        [
            ("direct", new DirectFlowDefinition(target), null),
            ("routing", new RoutingFlowDefinition(FlowRoutingStrategy.Deterministic, [target, other]), null),
            ("graph", new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []), graph),
            ("sequential", new OrchestrationFlowDefinition([other, target], new SequentialOrchestrationPattern(false)), null),
            ("parallel", new OrchestrationFlowDefinition([other, target], new ConcurrentOrchestrationPattern()), null)
        ];
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
        var materials = factory.Services.GetRequiredService<IRuntimeExecutionMaterialResolver>();
        foreach (var (name, definition, steps) in shapes)
        {
            var (_, assignment) = await SubmitAsync(name, definition, steps);
            var refused = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => materials.ResolveAsync(assignment, ct));
            Assert.AreEqual("deferred_flow_execution_unsupported", refused.Code, name);
        }

        var approvedTool = await PublishDeferredFlowEchoAsync(factory.Services, new("approval-echo"), "approval-echo", ct, requiresApproval: true);
        var protectedAgent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "approval-agent", [approvedTool], ct);
        var approvalTarget = target with
        {
            Id = protectedAgent.Name,
            Version = protectedAgent.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var (_, approval) = await SubmitAsync("approval", new OrchestrationFlowDefinition(
            [other, approvalTarget], new SequentialOrchestrationPattern(false)), null, optIn: true);
        var deniedApproval = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => materials.ResolveAsync(approval, ct));
        Assert.AreEqual("deferred_workflow_tools_unsupported", deniedApproval.Code);
        var (_, history) = await SubmitAsync("history", new OrchestrationFlowDefinition(
            [other, target], new SequentialOrchestrationPattern(true)), null, optIn: true);
        var deniedHistory = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => materials.ResolveAsync(history, ct));
        Assert.AreEqual("deferred_workflow_shape_unsupported", deniedHistory.Code);

        var childGraph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" },
                new FlowCallStepDefinition
                {
                    Name = "invoke-child",
                    Flow = new("no-deferred-direct", FlowCallVersionStrategy.Exact, "1.0.0", ScopeRef: Owner),
                    InputMapping = JsonSerializer.SerializeToElement("${input}")
                },
                new OutputFlowStepDefinition { Name = "output" }],
            Transitions = [new("input-child", "input", "completed", "invoke-child"),
                new("child-output", "invoke-child", "completed", "output")]
        };
        var (parent, parentAssignment) = await SubmitAsync("calls-child", new WorkflowFlowDefinition("input",
            [new FlowNode("input", FlowNodeKind.Input)], []), childGraph);
        var child = await factory.Services.GetRequiredService<FlowRunService>().CreateOrGetAssignedChildExactAsync(
            parent.ExecutionScopeRef, parent.Id, "invoke-child", parent.Input, "flowCall", null, ct);
        Assert.AreEqual(parent.Id, child.Value.RootFlowRunId);
        var childRefusal = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(
            () => materials.ResolveFlowRunAsync(parentAssignment, child.Value.Id, ct));
        Assert.AreEqual("deferred_flow_execution_unsupported", childRefusal.Code);
        Assert.IsEmpty(probe.Results);

        async Task<(FlowRun Run, RuntimeWorkerAssignment Assignment)> SubmitAsync(string name, FlowDefinition definition, FlowGraphDefinition? steps, bool optIn = false)
        {
            var flow = await flows.CreateExactAsync(Owner, new($"no-deferred-{name}", null, "1.0.0", true, definition,
                optIn ? new Dictionary<string, string> { [FlowMetadataKeys.DeferredTools] = "true" } : null,
                Graph: steps), ResourceNamespace.Default, ct);
            var publication = await flows.PublishVersionExactAsync(Owner, flow.Value.Id, "1.0.0", true, ct);
            using var started = await client.PostAsJsonAsync($"/api/flows/{flow.Value.Id.Value}/runs", new CreateFlowRunRequest(
                JsonSerializer.SerializeToElement(new { message = "Use the Tool" }), publication.Value.Version), ct);
            Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, $"{name}: {await started.Content.ReadAsStringAsync(ct)}");
            var run = (await started.Content.ReadFromJsonAsync<FlowRun>(ct))!;
            return (run, await WaitForFlowAssignmentAsync(assignments, run, ct));
        }
    }

    private static async Task<RuntimeWorkerAssignment> WaitForFlowAssignmentAsync(
        IRuntimeWorkerAssignmentStore assignments, FlowRun run, CancellationToken cancellationToken)
    {
        // HTTP 202 can observe an existing root before the hosted submitter finishes queuing its assignment.
        while (true)
        {
            var stored = await assignments.GetByTargetExactAsync(
                run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun, run.Id, cancellationToken);
            if (stored is not null) return stored.Value;
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
    }
}
