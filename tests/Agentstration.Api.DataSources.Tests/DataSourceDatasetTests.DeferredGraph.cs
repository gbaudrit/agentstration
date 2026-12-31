using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public Task DeferredGraphResumesTheSameAgentForTheNextPage() =>
        DeferredGraphDispatchesOnlyTheSelectedPathAndNeverRepeatsAnEffect("pages");

    [TestMethod]
    [DataRow("knowledge")]
    [DataRow("partial")]
    [DataRow("unused")]
    [DataRow("agent-error")]
    [DataRow("rejected")]
    [DataRow("uncertain")]
    [DataRow("cancel-dispatch")]
    [DataRow("explicit")]
    [DataRow("skipped")]
    public async Task DeferredGraphDispatchesOnlyTheSelectedPathAndNeverRepeatsAnEffect(string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe();
        using var model = new DeferredWorkflowModel(scenario == "cancel-dispatch" ? "uncertain" : scenario);
        var explicitOnly = scenario is "explicit" or "skipped";
        var knowledge = scenario is "knowledge" or "partial" or "pages";
        var transportFault = scenario is "rejected" or "uncertain";
        var cancelDuringDispatch = scenario == "cancel-dispatch";
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notification = new Mock<IFlowToolExecutor>(MockBehavior.Strict);
        if (transportFault)
        {
            Exception failure = scenario == "rejected"
                ? new FlowValidationException("notification_rejected", "Rejected by the destination.")
                : new IOException("Acknowledgement lost.");
            notification.Setup(value => value.ExecuteAsync(It.IsAny<FlowToolExecutionRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);
        }

        if (cancelDuringDispatch)
        {
            notification.Setup(value => value.ExecuteAsync(It.IsAny<FlowToolExecutionRequest>(), It.IsAny<CancellationToken>()))
                .Returns(async (FlowToolExecutionRequest _, CancellationToken token) =>
                {
                    dispatched.SetResult();
                    await release.Task.WaitAsync(token);
                    throw new IOException("Acknowledgement lost.");
                });
        }

        await using var factory = DeferredFlowFactory(probe, model: model).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton(new RuntimeDeferredToolOptions()));
                if (transportFault || cancelDuringDispatch) services.Replace(ServiceDescriptor.Singleton(notification.Object));
            }));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var context = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var flows = factory.Services.GetRequiredService<FlowService>();
        var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
        var destination = await PublishWorkflowEchoAsync(flows, definitions, ct, "deliver-summary",
            explicitOnly ? ToolExecutionMode.Deferred : ToolExecutionMode.Immediate);
        await using var storage = knowledge ? await StructuredStorageFixture.StartAsync(factory.Services, client, Owner,
            postgres: false, legacyCollections: false) : null;
        string? author = null;
        if (!explicitOnly)
        {
            ResourceReference offer;
            if (storage is not null)
            {
                var source = scenario == "pages"
                    ? (await CreateDeferredKnowledgeSourceAsync(factory.Services, fixture, storage, ct, paginated: true)).Id
                    : await CreateUnpreparedKnowledgeSourceAsync(factory.Services, fixture, storage, ct);
                var exposure = await factory.Services.GetRequiredService<KnowledgeSourceToolExposureService>()
                    .PublishAsync(source, "1.0.0", false, ct);
                offer = exposure.Value.Operations.Single(value => value.Operation == KnowledgeSourceOperation.StructuredQuery).Tool;
            }
            else offer = await PublishWorkflowEchoAsync(flows, definitions, ct, "optional-lookup");
            var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "summary-author", [offer], ct);
            author = agent.Name;
        }
        var flow = await flows.CreateExactAsync(Owner, new("summary-graph", null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []),
            Graph: DeliveryGraph(destination, author)), ResourceNamespace.Default, ct);
        var published = await flows.PublishVersionExactAsync(Owner, flow.Value.Id, "1.0.0", true, ct);
        using var response = await client.PostAsJsonAsync($"/api/flows/{flow.Value.Id.Value}/runs", new CreateFlowRunRequest(
            JsonSerializer.SerializeToElement(new { message = scenario == "skipped" ? "ignore" : "retained draft" }), published.Value.Version), ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        var run = (await response.Content.ReadFromJsonAsync<FlowRun>(ct))!;
        var runs = factory.Services.GetRequiredService<FlowRunService>();
        if (cancelDuringDispatch)
        {
            try
            {
                await dispatched.Task.WaitAsync(ct);
                using var cancelled = await client.PostAsync($"/api/flows/{flow.Value.Id.Value}/runs/{run.Id}/cancel", null, ct);
                Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync(ct));
                var returned = (await cancelled.Content.ReadFromJsonAsync<FlowRun>(ct))!;
                Assert.AreEqual(FlowRunStatus.Cancelled, returned.Status);
                Assert.AreEqual("deferred_tool_outcome_uncertain", returned.Error?.Code);
            }
            finally
            {
                release.TrySetResult();
            }
        }
        while (!run.Status.IsTerminal())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
        }

        var execution = await WaitForFlowAssignmentAsync(factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>(), run, ct);
        Assert.AreEqual(RuntimeExecutionMaterialVersions.DeferredGraph, execution.ExecutionMaterialVersion);
        var expectedStatus = cancelDuringDispatch ? FlowRunStatus.Cancelled
            : transportFault || scenario == "agent-error" ? FlowRunStatus.Failed : FlowRunStatus.Succeeded;
        Assert.AreEqual(expectedStatus, run.Status, JsonSerializer.Serialize(run.Error));
        var calls = scenario == "pages" ? 2 : knowledge ? 1 : 0;
        Assert.AreEqual(calls, model.DecisionsToUseTool);
        Assert.AreEqual(calls, model.Results);
        CollectionAssert.AllItemsAreUnique(execution.StepExecutions.Select(step => step.StepDefinitionId).ToArray());
        var events = await factory.Services.GetRequiredService<IFlowRepository>()
            .ListRunEventsExactAsync(run.ExecutionScopeRef, run.Id, 0, ct);
        var completed = events.Where(item => item.Type == FlowRunEventType.StepRunCompleted).Select(item => item.StepId).ToArray();
        Assert.Contains("input", completed);
        CollectionAssert.AllItemsAreUnique(completed);
        if (!knowledge && !explicitOnly)
            Assert.IsEmpty((await runs.ListAsync(new FlowId("optional-lookup"), null, 0, 10, run.Scope, ct)).Items);
        var deliveries = (await runs.ListAsync(new FlowId("deliver-summary"), null, 0, 10, run.Scope, ct)).Items;
        if (explicitOnly)
        {
            Assert.AreEqual(scenario == "skipped" ? "ignored" : "selected", run.Steps.Single(step => step.StepName == "dispatch").SelectedTransition);
            Assert.IsEmpty(execution.Turns);
            if (scenario == "skipped")
            {
                Assert.AreEqual("skip", run.OutputName);
                Assert.IsNull(execution.DeferredBatch);
                Assert.IsEmpty(deliveries);
                return;
            }
        }
        if (scenario == "agent-error")
        {
            Assert.AreEqual("agent-failed", run.Steps.Single(step => step.StepName == "compose").SelectedTransition);
            Assert.AreEqual("failure", run.OutputName);
            Assert.IsNull(execution.DeferredBatch);
            Assert.IsEmpty(deliveries);
            return;
        }
        if (!explicitOnly) Assert.AreEqual("send", run.Steps.Single(step => step.StepName == "compose").SelectedTransition);
        var delivery = run.Steps.Single(step => step.StepName == "deliver");
        Assert.IsNotNull(execution.DeferredBatch, JsonSerializer.Serialize(run.Error));
        var work = execution.DeferredBatch.Calls.Single();
        Assert.AreEqual("deliver", work.GraphToolStep);
        Assert.AreEqual(explicitOnly, work.Deferred);
        Assert.AreEqual(1, work.AttemptNumber);
        Assert.AreEqual(Guid.Empty, work.TurnId);
        Assert.AreEqual(Guid.Empty, work.TurnAttemptId);
        Assert.IsNotNull(work.ExecutionId);
        if (transportFault || cancelDuringDispatch)
        {
            notification.Verify(value => value.ExecuteAsync(It.Is<FlowToolExecutionRequest>(request =>
                request.InvocationOwner != null && request.InvocationOwner.ToolCallId == work.Id
                && request.InvocationOwner.AttemptId == work.ExecutionId), It.IsAny<CancellationToken>()), Times.Once);
            Assert.IsEmpty(deliveries);
            if (scenario == "uncertain" || cancelDuringDispatch)
            {
                Assert.IsNotNull(run.Error);
                Assert.AreEqual("deferred_tool_outcome_uncertain", run.Error.Code);
                Assert.AreEqual(cancelDuringDispatch ? RuntimeAssignmentState.Cancelled : RuntimeAssignmentState.Failed,
                    execution.State);
                Assert.AreEqual(run.Error.Code, execution.TerminationErrorCode);
                Assert.IsNull(work.ProtectedArguments);
                Assert.IsNull(work.ProtectedResult);
                Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, execution.CurrentAttempt?.State,
                    "The authority must stop an uncertain delivery without readmitting a worker.");
                Assert.AreEqual(work.Id, run.Error.InvocationId);
                Assert.AreEqual(work.ExecutionId, run.Error.AttemptId);
                Assert.AreEqual("deliver", run.Error.Origin?.StepName);
                Assert.IsNull(delivery.SelectedTransition);
                Assert.IsNull(run.OutputName);
                Assert.IsFalse(events.Any(item => item.Type == FlowRunEventType.StepRunStarted && item.StepId is "failure" or "done"));
                return;
            }
            Assert.AreEqual("delivery-failed", delivery.SelectedTransition);
            Assert.AreEqual("failure", run.OutputName);
            return;
        }
        Assert.AreEqual("sent", delivery.SelectedTransition);
        Assert.AreEqual("done", run.OutputName);
        var sent = deliveries.Single().Value;
        Assert.AreEqual(work.Id, sent.ToolInvocationOwner?.ToolCallId);
        Assert.AreEqual(work.ExecutionId, sent.ToolInvocationOwner?.AttemptId);
        Assert.AreEqual(FlowRunStatus.Succeeded, sent.Status);
        var expected = scenario switch
        {
            "knowledge" => "Value 42",
            "pages" => "Sum 85",
            "partial" => "Partial summary",
            "explicit" => "retained draft",
            _ => "Summary without lookup"
        };
        Assert.AreEqual(expected, sent.Input.GetProperty("message").GetString());
        Assert.AreEqual(expected, run.Output?.GetProperty("message").GetString());
    }

    private static FlowGraphDefinition DeliveryGraph(ResourceReference destination, string? author,
        FlowOutputContractConstraint? outputConstraint = null, string? requiredTool = null)
    {
        List<FlowStepDefinition> steps = [new InputFlowStepDefinition { Name = "input" }];
        List<FlowTransitionDefinition> edges = [];
        if (author is not null)
        {
            steps.Add(new AgentFlowStepDefinition
            {
                Name = "compose",
                Agent = new(author, ScopeRef: Owner),
                Constraints = outputConstraint is null ? null : [outputConstraint],
                RequiredToolCalls = requiredTool is null ? null : [requiredTool]
            });
            edges.Add(new("start", "input", "completed", "compose"));
            edges.Add(new("send", "compose", "success", "deliver"));
            edges.Add(new("agent-failed", "compose", "error", "failure"));
        }
        else
        {
            steps.Add(new ConditionFlowStepDefinition { Name = "dispatch", Left = "${input.message}", Right = "retained draft" });
            steps.Add(new OutputFlowStepDefinition { Name = "skip", Outcome = FlowOutputOutcome.Success });
            edges.Add(new("start", "input", "completed", "dispatch"));
            edges.Add(new("selected", "dispatch", "true", "deliver"));
            edges.Add(new("ignored", "dispatch", "false", "skip"));
        }

        steps.Add(new ToolFlowStepDefinition
        {
            Name = "deliver",
            Tool = new(destination.Name, ScopeRef: Owner),
            ArgumentsMapping = JsonSerializer.SerializeToElement(new
            {
                message = outputConstraint is not null ? "${steps.compose.output.message}"
                    : author is null ? "${input.message}" : "${steps.compose.output}"
            })
        });
        steps.Add(new OutputFlowStepDefinition { Name = "done", Outcome = FlowOutputOutcome.Success });
        steps.Add(new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error });
        edges.Add(new("sent", "deliver", "success", "done"));
        edges.Add(new("delivery-failed", "deliver", "error", "failure"));
        return new FlowGraphDefinition { EntryStep = "input", Steps = steps, Transitions = edges };
    }
}
