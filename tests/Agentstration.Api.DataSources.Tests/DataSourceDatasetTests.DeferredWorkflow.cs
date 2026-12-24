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
    public Task SequentialWorkflowRestoresItsParticipantCheckpointAfterAuthorityRestart() =>
        RunSequentialWorkflowAsync(cancel: false);

    [TestMethod]
    public Task CancelledSequentialWorkflowDiscardsTheCheckpointAndCannotResumeAfterRestart() =>
        RunSequentialWorkflowAsync(cancel: true);

    private async Task RunSequentialWorkflowAsync(bool cancel)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe();
        using var model = new DeferredWorkflowModel();
        var directory = Directory.CreateTempSubdirectory("agentstration-deferred-workflow-");
        try
        {
            var flowId = new FlowId("deferred-sequence");
            FlowRun run;
            RuntimeWorkerAssignment waiting;
            await using (var factory = DeferredFlowFactory(probe, directory.FullName, model))
            {
                await using var worker = await AwpTestWorker.StartAsync(factory);
                var fixture = await PrepareAsync(factory.Services);
                using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
                var flows = factory.Services.GetRequiredService<FlowService>();
                var deferredTool = await PublishWorkflowEchoAsync(flows, factory.Services.GetRequiredService<ToolDefinitionService>(), ct);
                var first = await CreateDeferredKnowledgeAgentAsync(factory.Services, "prepare-draft", [], ct);
                var second = await CreateDeferredKnowledgeAgentAsync(factory.Services, "verify-draft", [deferredTool], ct);
                var flow = await flows.CreateExactAsync(Owner, new(flowId.Value, null, "1.0.0", true,
                    new OrchestrationFlowDefinition([
                        new(FlowTargetKind.Agent, first.Name, first.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), ScopeRef: Owner),
                        new(FlowTargetKind.Agent, second.Name, second.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), ScopeRef: Owner)],
                        new SequentialOrchestrationPattern(IncludeFullHistory: false)),
                    new Dictionary<string, string> { [FlowMetadataKeys.DeferredTools] = "true" }), ResourceNamespace.Default, ct);
                var publication = await flows.PublishVersionExactAsync(Owner, flow.Value.Id, "1.0.0", true, ct);
                using var client = factory.CreateClient();
                SelectConsoleContext(client, Owner);
                using var started = await client.PostAsJsonAsync($"/api/flows/{flowId.Value}/runs", new CreateFlowRunRequest(
                    JsonSerializer.SerializeToElement("Create a draft"), publication.Value.Version)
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
                    waiting = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun, run.Id, ct))!.Value;
                } while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned);
                Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State, waiting.CurrentAttempt?.ErrorMessage);
                Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, waiting.CurrentAttempt?.State);
                Assert.AreEqual("verify-draft", waiting.DeferredBatch?.Next?.ParticipantId);
                Assert.AreEqual(1, model.FirstParticipantCalls);
                Assert.AreEqual(1, model.DecisionsToUseTool);
                Assert.IsNull(model.ToolOutput);
                Assert.AreEqual(JsonValueKind.String, waiting.Checkpoints.Single().Payload.ValueKind);
                var timeout = factory.Services.GetRequiredService<IOptions<FlowRunExecutionOptions>>().Value.OrchestrationTimeout;
                Assert.AreEqual(run.CreatedAt + timeout, waiting.RunDeadline);

                // The worker has a single slot. Prove it can run unrelated work while the workflow remains parked.
                using var capacity = await client.PostAsJsonAsync("/api/flows/workflow-deferred-echo/runs", new CreateFlowRunRequest(
                    JsonSerializer.SerializeToElement(new { message = "capacity" }), "1.0.0"), ct);
                Assert.AreEqual(HttpStatusCode.Accepted, capacity.StatusCode, await capacity.Content.ReadAsStringAsync(ct));
                var other = (await capacity.Content.ReadFromJsonAsync<FlowRun>(ct))!;
                RuntimeWorkerAssignment placement;
                do
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                    placement = (await assignments.GetByTargetExactAsync(other.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun, other.Id, ct))!.Value;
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
            await using var otherWorker = await AwpTestWorker.StartAsync(restarted);
            var runs = restarted.Services.GetRequiredService<FlowRunService>();
            while (!run.Status.IsTerminal())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
            }
            var completed = (await restarted.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>()
                .GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun, run.Id, ct))!.Value;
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
            Assert.HasCount(2, completed.Attempts);
            Assert.AreNotEqual(waiting.CurrentAttempt!.WorkerId, completed.CurrentAttempt!.WorkerId);
            Assert.IsEmpty(completed.Checkpoints);
            Assert.AreEqual(1, model.FirstParticipantCalls);
            Assert.AreEqual(1, model.DecisionsToUseTool);
            Assert.AreEqual("retained draft", model.ToolOutput);
            Assert.AreEqual("Verified retained draft", run.Output?.GetString());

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
        CancellationToken cancellationToken)
    {
        const string name = "workflow-deferred-echo";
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
                Execution = new() { Mode = ToolExecutionMode.Deferred }
            }
        }, null, true, cancellationToken);
        var published = await definitions.PublishAsync(Owner, name, ResourceNamespace.Default, "1.0.0", cancellationToken);
        return new(AgentstrationToolProvider.ToolResourceName(published.Name), Owner);
    }

    private sealed class DeferredWorkflowModel : IChatClientResolver, IChatClient
    {
        private int firstParticipantCalls;
        private int decisionsToUseTool;
        public int FirstParticipantCalls => Volatile.Read(ref firstParticipantCalls);
        public int DecisionsToUseTool => Volatile.Read(ref decisionsToUseTool);
        public string? ToolOutput { get; private set; }

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) => ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var calls = options?.Tools?.OfType<AIFunctionDeclaration>().ToArray() ?? [];
            if (calls.Length == 0)
            {
                Interlocked.Increment(ref firstParticipantCalls);
                return Final("retained draft");
            }
            var history = messages.ToArray();
            Assert.Contains("retained draft", history.First(message => message.Role == ChatRole.User).Text);
            var result = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>().SingleOrDefault();
            if (result is not null)
            {
                Assert.AreEqual("verify-draft-call", result.CallId);
                ToolOutput = JsonSerializer.SerializeToElement(result.Result).GetProperty("message").GetString();
                return Final("Verified " + ToolOutput);
            }
            Interlocked.Increment(ref decisionsToUseTool);
            var call = new FunctionCallContent("verify-draft-call", calls.Single().Name, new Dictionary<string, object?> { ["message"] = "retained draft" });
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
