using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PublishedDeferredFlowToolReleasesTheOnlyWorkerSlot(bool cancelParent)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe();
        await using var factory = DeferredKnowledgeFactory(probe, null, null);
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var flowId = new FlowId("delayed-echo");
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { message = new { type = "string" } },
            required = new[] { "message" }
        });
        var flows = factory.Services.GetRequiredService<FlowService>();
        await flows.CreateExactAsync(Owner, new(flowId.Value, null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []),
            Graph: new FlowGraphDefinition
            {
                EntryStep = "input",
                InputSchema = schema,
                OutputSchema = schema,
                Steps = [
                    new InputFlowStepDefinition { Name = "input", DisplayName = "Input", Schema = schema },
                    new OutputFlowStepDefinition { Name = "output", DisplayName = "Output", OutputMapping = JsonSerializer.SerializeToElement("${input}") }
                ],
                Transitions = [new FlowTransitionDefinition("input-output", "input", "completed", "output")]
            }), ResourceNamespace.Default, ct);
        await flows.PublishVersionExactAsync(Owner, flowId, "1.0.0", true, ct);
        var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
        await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = "deferred-flow-echo" },
            ScopeRef = Owner,
            Definition = new FlowToolDefinitionProperties
            {
                DisplayName = "Deferred Flow Echo",
                Version = "1.0.0",
                InputSchema = schema,
                OutputSchema = schema,
                Flow = new() { Name = flowId.Value, Version = "1.0.0", ScopeRef = Owner, UseActiveVersion = false },
                Execution = new() { Mode = ToolExecutionMode.Deferred }
            }
        }, null, true, ct);
        var published = await definitions.PublishAsync(Owner, "deferred-flow-echo", ResourceNamespace.Default, "1.0.0", ct);
        var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "flow-tool-caller",
            [new ResourceReference(AgentstrationToolProvider.ToolResourceName(published.Name), Owner)], ct);
        using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new(agent.Name, agent.Generation) { ScopeRef = Owner, ResourceUid = agent.Uid },
            ExecutionScopeRef = Owner,
            Input = new() { Messages = [new(RuntimeMessageRole.User, "Use the assigned Tool exactly once.\nCase: flow-echo\nArguments: {\"message\":\"one eligible slot\"}")] }
        }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        var run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
        var runtimeRuns = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
        var scope = new FlowRunScope(run.Scope.TenantId, run.Scope.WorkspaceId, run.Scope.PrincipalId) { LogicalScopeRef = Owner };
        var flowRuns = factory.Services.GetRequiredService<FlowRunService>();
        if (cancelParent)
        {
            var waiting = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
            while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned)
            {
                await Task.Delay(25, ct);
                waiting = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
            }
            Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State);
            await worker.DisposeAsync();
            var childrenBeforeCancellation = await flowRuns.ListAsync(flowId, null, 0, 10, scope, ct);
            while (childrenBeforeCancellation.Items.Count == 0)
            {
                await Task.Delay(50, ct);
                childrenBeforeCancellation = await flowRuns.ListAsync(flowId, null, 0, 10, scope, ct);
            }
            var submittedChild = childrenBeforeCancellation.Items.Single().Value;
            Assert.AreEqual(FlowRunStatus.Pending, submittedChild.Status);
            Assert.AreEqual(waiting.Id.Value, submittedChild.ToolInvocationOwner?.AssignmentId);
            Assert.AreEqual(waiting.DeferredBatch?.Next?.Id, submittedChild.ToolInvocationOwner?.ToolCallId);
            using var cancelled = await client.PostAsync($"/api/runtime/runs/{run.Id}/cancel", null, ct);
            Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync(ct));
            await using var otherWorker = await AwpTestWorker.StartAsync(factory);
            while (!submittedChild.Status.IsTerminal())
            {
                await Task.Delay(50, ct);
                submittedChild = (await flowRuns.GetAsync(submittedChild.Id, scope, ct))!.Value;
            }
            Assert.AreEqual(FlowRunStatus.Cancelled, submittedChild.Status);
            var childAssignment = (await assignments.GetByTargetExactAsync(submittedChild.ExecutionScopeRef,
                RuntimeAssignmentTargetKind.FlowRun, submittedChild.Id, ct))!.Value;
            Assert.IsEmpty(childAssignment.Attempts);
            var cancelledParent = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
            Assert.AreEqual(RuntimeAssignmentState.Cancelled, cancelledParent.State);
            Assert.HasCount(1, cancelledParent.Attempts);
            Assert.IsFalse(probe.Results.ContainsKey("flow-echo"));
            return;
        }
        while (!run.Status.State.IsTerminal())
        {
            await Task.Delay(50, ct);
            run = (await runtimeRuns.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
        }
        Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, JsonSerializer.Serialize(run.Status));
        var parent = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
        Assert.HasCount(2, parent.Attempts);
        Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, parent.Attempts[0].State);
        Assert.AreEqual("one eligible slot", probe.Results["flow-echo"].Value.GetProperty("message").GetString());

        var children = await flowRuns.ListAsync(flowId, null, 0, 10, scope, ct);
        var child = children.Items.Single().Value;
        Assert.AreEqual(FlowRunStatus.Succeeded, child.Status);
        var placement = (await assignments.GetByTargetExactAsync(child.Scope.ScopeRef, RuntimeAssignmentTargetKind.FlowRun, child.Id, ct))!.Value;
        var childAttempt = placement.Attempts.Single();
        Assert.AreEqual(parent.Attempts[0].WorkerId, childAttempt.WorkerId);
        Assert.AreEqual(parent.Attempts[1].WorkerId, childAttempt.WorkerId);
        Assert.IsTrue(parent.Attempts[0].CompletedAt <= childAttempt.AcquiredAt);
        Assert.IsTrue(childAttempt.CompletedAt <= parent.Attempts[1].AcquiredAt);
    }
}
