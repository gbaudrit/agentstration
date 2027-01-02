using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow("unprotected")]
    [DataRow("immediate")]
    [DataRow("approved")]
    [DataRow("denied")]
    public Task SequentialWorkflowRestoresItsParticipantCheckpointAfterAuthorityRestart(string scenario) =>
        RunDeferredWorkflowAsync(scenario, cancel: false);

    [TestMethod]
    public Task CancelledSequentialWorkflowDiscardsTheCheckpointAndCannotResumeAfterRestart() =>
        RunDeferredWorkflowAsync("unprotected", cancel: true);

    [TestMethod]
    [DataRow("unprotected", false)]
    [DataRow("unprotected", true)]
    [DataRow("denied", false)]
    public Task DeferredGraphRestoresOneAgentAfterRestartUnlessCancelled(string scenario, bool cancel) =>
        RunDeferredWorkflowAsync(scenario, cancel, graph: true);

    private async Task RunDeferredWorkflowAsync(string scenario, bool cancel, bool graph = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var requiresApproval = scenario != "unprotected";
        var immediate = scenario == "immediate";
        var approved = scenario == "approved";
        var childId = new FlowId("workflow-deferred-echo");
        using var probe = new DeferredKnowledgeProbe();
        using var model = new DeferredWorkflowModel();
        var directory = Directory.CreateTempSubdirectory("agentstration-deferred-workflow-");
        var firstOrigin = new AwpOriginProbe();
        var resumedOrigin = new AwpOriginProbe();
        try
        {
            var flowId = new FlowId(graph ? "review-graph" : "deferred-sequence");
            FlowRun run;
            string capacityRunId;
            RuntimeWorkerAssignment waiting;
            await using (var factory = DeferredFlowFactory(probe, directory.FullName, model))
            {
                await using var worker = await AwpTestWorker.StartAsync(factory, firstOrigin.Intercept);
                var fixture = await PrepareAsync(factory.Services);
                using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
                var flows = factory.Services.GetRequiredService<FlowService>();
                var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
                var deferredTool = await PublishWorkflowEchoAsync(flows, definitions, ct, requiresApproval: requiresApproval && !immediate);
                var tools = immediate
                    ? new[] { deferredTool, await PublishWorkflowEchoAsync(flows, definitions, ct, "workflow-immediate-echo",
                        ToolExecutionMode.Immediate, requiresApproval: true) }
                    : new[] { deferredTool };
                var first = await CreateDeferredKnowledgeAgentAsync(factory.Services, "prepare-draft", [], ct);
                var second = await CreateDeferredKnowledgeAgentAsync(factory.Services, "verify-draft", tools, ct);
                var command = graph ? new CreateFlowCommand(flowId.Value, null, "1.0.0", true,
                    new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []),
                    Graph: new FlowGraphDefinition
                    {
                        EntryStep = "input",
                        Steps = [new InputFlowStepDefinition { Name = "input" },
                            new AgentFlowStepDefinition { Name = "write", Agent = new(first.Name, ScopeRef: Owner) },
                            new AgentFlowStepDefinition { Name = "inspect", Agent = new(second.Name, ScopeRef: Owner) },
                            new OutputFlowStepDefinition { Name = "done" }],
                        Transitions = [new("input-write", "input", "completed", "write"),
                            new("write-inspect", "write", "success", "inspect"),
                            new("inspect-done", "inspect", "success", "done")]
                    }) : new CreateFlowCommand(flowId.Value, null, "1.0.0", true,
                    new OrchestrationFlowDefinition([
                        new(FlowTargetKind.Agent, first.Name, first.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), ScopeRef: Owner),
                        new(FlowTargetKind.Agent, second.Name, second.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), ScopeRef: Owner)],
                        new SequentialOrchestrationPattern(IncludeFullHistory: false)),
                    new Dictionary<string, string> { [FlowMetadataKeys.DeferredTools] = "true" });
                var flow = await flows.CreateExactAsync(Owner, command, ResourceNamespace.Default, ct);
                var publication = await flows.PublishVersionExactAsync(Owner, flow.Value.Id, "1.0.0", true, ct);
                using var client = factory.CreateClient();
                SelectConsoleContext(client, Owner);
                using var started = await client.PostAsJsonAsync($"/api/flows/{flowId.Value}/runs", new CreateFlowRunRequest(
                    graph ? JsonSerializer.SerializeToElement(new { message = "Create a draft" })
                        : JsonSerializer.SerializeToElement("Create a draft"), publication.Value.Version)
                {
                    PersistToolArguments = true,
                    PersistToolResponses = false
                }, ct);
                Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync(ct));
                run = (await started.Content.ReadFromJsonAsync<FlowRun>(ct))!;
                var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
                do
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                    waiting = await WaitForFlowAssignmentAsync(assignments, run, ct);
                } while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned);
                if (immediate)
                {
                    Assert.AreEqual(RuntimeAssignmentState.Failed, waiting.State);
                    Assert.AreEqual("deferred_workflow_tools_unsupported", waiting.CurrentAttempt?.ErrorCode);
                    Assert.AreEqual(0, model.DecisionsToUseTool);
                    Assert.IsNull(waiting.DeferredBatch);
                    return;
                }
                Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State, waiting.CurrentAttempt?.ErrorMessage);
                Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, waiting.CurrentAttempt?.State);
                Assert.AreEqual(graph ? "inspect" : "verify-draft", waiting.DeferredBatch?.Next?.ParticipantId);
                if (graph)
                {
                    Assert.AreEqual(RuntimeExecutionMaterialVersions.DeferredGraph, waiting.ExecutionMaterialVersion);
                    Assert.AreEqual(RuntimeDeferredToolProtocol.GraphCheckpointSchema, waiting.Checkpoints.Single().SchemaVersion);
                }
                Assert.AreEqual(1, model.FirstParticipantCalls);
                Assert.AreEqual(1, model.DecisionsToUseTool);
                Assert.IsNull(model.ToolOutput);
                var call = waiting.DeferredBatch!.Calls.Single();
                if (requiresApproval)
                {
                    Assert.IsNotNull(call.Approval);
                    Assert.IsNull(call.Approval.Decision);
                    Assert.AreEqual(0, call.AttemptNumber);
                    Assert.IsNull(call.ProtectedResult);
                    Assert.IsEmpty((await factory.Services.GetRequiredService<FlowRunService>()
                        .ListAsync(childId, null, 0, 10, run.Scope, ct)).Items);
                }
                Assert.AreEqual(JsonValueKind.String, waiting.Checkpoints.Single().Payload.ValueKind);
                var timeout = factory.Services.GetRequiredService<IOptions<FlowRunExecutionOptions>>().Value.OrchestrationTimeout;
                Assert.AreEqual(run.CreatedAt + timeout, waiting.RunDeadline);

                // The worker has a single slot. Prove it can run unrelated work while the workflow remains parked.
                using var capacity = await client.PostAsJsonAsync("/api/flows/workflow-deferred-echo/runs", new CreateFlowRunRequest(
                    JsonSerializer.SerializeToElement(new { message = "capacity" }), "1.0.0"), ct);
                Assert.AreEqual(HttpStatusCode.Accepted, capacity.StatusCode, await capacity.Content.ReadAsStringAsync(ct));
                var other = (await capacity.Content.ReadFromJsonAsync<FlowRun>(ct))!;
                capacityRunId = other.Id;
                RuntimeWorkerAssignment placement;
                do
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                    placement = await WaitForFlowAssignmentAsync(assignments, other, ct);
                } while (placement.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned);
                Assert.AreEqual(RuntimeAssignmentState.Succeeded, placement.State);
                Assert.AreEqual(waiting.CurrentAttempt!.WorkerId, placement.Attempts.Single().WorkerId);
                Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, (await assignments.GetByTargetExactAsync(
                    run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun, run.Id, ct))!.Value.State);
                if (cancel)
                {
                    using var cancelled = await client.PostAsync($"/api/flows/{flowId.Value}/runs/{run.Id}/cancel", null, ct);
                    Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync(ct));
                }
            }

            await using var restarted = DeferredFlowFactory(probe, directory.FullName, model);
            if (requiresApproval)
            {
                using var approvalClient = restarted.CreateClient();
                SelectConsoleContext(approvalClient, Owner);
                var inputPath = $"/api/runtime/flow-runs/{run.Id}/inputs";
                var input = (await approvalClient.GetFromJsonAsync<RuntimeToolApprovalInput[]>(inputPath, ct))!.Single();
                Assert.AreEqual(waiting.DeferredBatch!.Calls.Single().Id, input.Id);
                for (var index = 0; index < 2; index++)
                {
                    using var decision = await approvalClient.PostAsJsonAsync($"{inputPath}/{input.Id}/response", new { value = approved }, ct);
                    Assert.AreEqual(HttpStatusCode.Accepted, decision.StatusCode, await decision.Content.ReadAsStringAsync(ct));
                }
            }

            await using var otherWorker = await AwpTestWorker.StartAsync(restarted, resumedOrigin.Intercept);
            var runs = restarted.Services.GetRequiredService<FlowRunService>();
            while (!run.Status.IsTerminal())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
            }
            var assignmentsAfter = restarted.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            RuntimeWorkerAssignment completed;
            do
            {
                completed = (await assignmentsAfter.GetByTargetExactAsync(run.ExecutionScopeRef,
                    RuntimeAssignmentTargetKind.FlowRun, run.Id, ct))!.Value;
                if (completed.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned)
                    await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            } while (completed.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned);
            Assert.AreEqual(waiting.Id, completed.Id);
            Assert.AreEqual(waiting.RunDeadline, completed.RunDeadline);
            Assert.AreEqual(waiting.DeferredBatch!.CheckpointId, completed.DeferredBatch!.CheckpointId);
            if (cancel)
            {
                Assert.AreEqual(FlowRunStatus.Cancelled, run.Status);
                Assert.AreEqual(RuntimeAssignmentState.Cancelled, completed.State);
                Assert.HasCount(1, completed.Attempts);
                Assert.IsEmpty(completed.Checkpoints);
                Assert.IsNull(completed.DeferredBatch.Calls.Single().ProtectedArguments);
                Assert.IsNull(completed.DeferredBatch.Calls.Single().ProtectedResult);
                Assert.AreEqual(1, model.FirstParticipantCalls);
                Assert.AreEqual(1, model.DecisionsToUseTool);
                Assert.IsNull(model.ToolOutput);
                return;
            }
            Assert.AreEqual(FlowRunStatus.Succeeded, run.Status, JsonSerializer.Serialize(run.Error));
            firstOrigin.AssertMatches(run.Id, run.VerifiedOrigin);
            resumedOrigin.AssertMatches(run.Id, run.VerifiedOrigin);
            Assert.AreEqual(RuntimeAssignmentState.Succeeded, completed.State, completed.CurrentAttempt?.ErrorMessage);
            var recorded = completed.DeferredBatch!.Calls.Single();
            var denied = requiresApproval && !approved;
            Assert.AreEqual(waiting.DeferredBatch!.Calls.Single().Id, recorded.Id);
            if (requiresApproval) Assert.AreEqual(approved, recorded.Approval!.Decision!.Approved);
            Assert.AreEqual(denied ? 0 : 1, recorded.AttemptNumber);
            Assert.AreEqual(denied ? "deferred_tool_approval_denied" : null, recorded.OutcomeCode);
            Assert.HasCount(2, completed.Attempts);
            Assert.AreNotEqual(waiting.CurrentAttempt!.WorkerId, completed.CurrentAttempt!.WorkerId);
            Assert.IsEmpty(completed.Checkpoints);
            Assert.AreEqual(1, model.FirstParticipantCalls);
            Assert.AreEqual(1, model.DecisionsToUseTool);
            Assert.AreEqual(1, model.Results);
            Assert.AreEqual(denied ? "deferred_tool_approval_denied" : "retained draft", model.ToolOutput);
            Assert.AreEqual(denied ? "Handled declined tool" : "Verified retained draft", run.Output?.GetString());
            if (graph)
            {
                Assert.AreEqual("write-inspect", run.Steps.Single(step => step.StepName == "write").SelectedTransition);
                Assert.AreEqual("inspect-done", run.Steps.Single(step => step.StepName == "inspect").SelectedTransition);
            }
            var children = (await runs.ListAsync(childId, null, 0, 10, run.Scope, ct)).Items
                .Where(child => child.Value.Id != capacityRunId).ToArray();
            Assert.HasCount(denied ? 0 : 1, children);
            if (denied) return;
            var child = children.Single().Value;
            Assert.AreEqual(recorded.Id, child.ToolInvocationOwner?.ToolCallId);
            Assert.AreEqual(FlowRunStatus.Succeeded, child.Status);

            var events = await restarted.Services.GetRequiredService<IFlowRepository>()
                .ListRunEventsExactAsync(run.ExecutionScopeRef, run.Id, 0, ct);
            var toolCallId = waiting.DeferredBatch!.Calls.Single().Id.ToString("D");
            var toolCall = events.Single(value => value.Type == FlowRunEventType.ToolCallCompleted
                && value.Payload?.GetProperty("ToolCallId").GetString() == toolCallId).Payload!.Value;
            using var capturedArguments = JsonDocument.Parse(toolCall.GetProperty("Arguments").GetString()!);
            Assert.AreEqual("retained draft", capturedArguments.RootElement.GetProperty("message").GetString());
            Assert.IsFalse(toolCall.TryGetProperty("HasResponse", out _));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static async Task<ResourceReference> PublishWorkflowEchoAsync(FlowService flows, ToolDefinitionService definitions,
        CancellationToken cancellationToken, string name = "workflow-deferred-echo",
        ToolExecutionMode mode = ToolExecutionMode.Deferred, bool requiresApproval = false)
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { message = new { type = "string" } },
            required = new[] { "message" }
        });
        await flows.CreateExactAsync(Owner, new(name, null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []),
            Graph: new FlowGraphDefinition
            {
                EntryStep = "input",
                InputSchema = schema,
                OutputSchema = schema,
                Steps = [new InputFlowStepDefinition { Name = "input", DisplayName = "Input", Schema = schema },
                    new OutputFlowStepDefinition { Name = "output", DisplayName = "Output", OutputMapping = JsonSerializer.SerializeToElement("${input}") }],
                Transitions = [new FlowTransitionDefinition("input-output", "input", "completed", "output")]
            }), ResourceNamespace.Default, cancellationToken);
        await flows.PublishVersionExactAsync(Owner, new(name), "1.0.0", true, cancellationToken);
        await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = name },
            ScopeRef = Owner,
            Definition = new FlowToolDefinitionProperties
            {
                DisplayName = "Deferred Flow Echo",
                Version = "1.0.0",
                InputSchema = schema,
                OutputSchema = schema,
                Flow = new() { Name = name, Version = "1.0.0", ScopeRef = Owner, UseActiveVersion = false },
                RequiresApproval = requiresApproval,
                Execution = new() { Mode = mode }
            }
        }, null, true, cancellationToken);
        var published = await definitions.PublishAsync(Owner, name, ResourceNamespace.Default, "1.0.0", cancellationToken);
        return new(AgentstrationToolProvider.ToolResourceName(published.Name), Owner);
    }

    private sealed class DeferredWorkflowModel(string? scenario = null) : IChatClientResolver, IChatClient
    {
        private int firstParticipantCalls;
        private int decisionsToUseTool;
        public int FirstParticipantCalls => Volatile.Read(ref firstParticipantCalls);
        public int DecisionsToUseTool => Volatile.Read(ref decisionsToUseTool);
        public string? ToolOutput { get; private set; }
        public int Results { get; private set; }
        private int firstPageValue;

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) => ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var calls = options?.Tools?.OfType<AIFunctionDeclaration>().ToArray() ?? [];
            if (calls.Length == 0)
            {
                Interlocked.Increment(ref firstParticipantCalls);
                return Final("retained draft");
            }
            if (scenario == "agent-error") throw new InvalidOperationException("The model failed.");
            if (scenario is "unused" or "rejected" or "uncertain") return Final("Summary without lookup");
            var history = messages.ToArray();
            Assert.Contains("retained draft", history.First(message => message.Role == ChatRole.User).Text);
            var responses = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>();
            var result = scenario == "pages" ? responses.LastOrDefault() : responses.SingleOrDefault();
            if (result is not null)
            {
                Assert.AreEqual(Results == 0 ? "verify-draft-call" : "read-next", result.CallId);
                Results++;
                var value = JsonSerializer.SerializeToElement(result.Result);
                if (value.TryGetProperty("code", out var error))
                {
                    ToolOutput = error.GetString();
                    Assert.AreEqual("error", value.GetProperty("state").GetString());
                    return Final(scenario == "partial" ? "Partial summary" : "Handled declined tool");
                }
                if (scenario == "pages")
                {
                    Assert.AreEqual("ready", value.GetProperty("state").GetString());
                    if (Results == 2) return Final($"Sum {firstPageValue + DocumentValue(value)}");
                    firstPageValue = DocumentValue(value);
                    var cursor = value.GetProperty("nextCursor").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(cursor));
                    Interlocked.Increment(ref decisionsToUseTool);
                    var next = new FunctionCallContent("read-next", calls.Single().Name, new Dictionary<string, object?> { ["cursor"] = cursor });
                    return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [next])) { FinishReason = ChatFinishReason.ToolCalls });
                }
                if (scenario == "knowledge") return Final($"Value {DocumentValue(value)}");
                ToolOutput = value.GetProperty("message").GetString();
                return Final("Verified " + ToolOutput);
            }
            Interlocked.Increment(ref decisionsToUseTool);
            var arguments = scenario is "knowledge" or "partial" or "pages"
                ? new Dictionary<string, object?> { ["query"] = new { }, ["pageSize"] = scenario == "pages" ? 1 : 10 }
                : new Dictionary<string, object?> { ["message"] = "retained draft" };
            if (scenario == "partial") arguments.Add("snapshotId", "missing-snapshot");
            var call = new FunctionCallContent("verify-draft-call", calls.Single().Name, arguments);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])) { FinishReason = ChatFinishReason.ToolCalls });
        }

        private static Task<ChatResponse> Final(string text) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { FinishReason = ChatFinishReason.Stop });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
