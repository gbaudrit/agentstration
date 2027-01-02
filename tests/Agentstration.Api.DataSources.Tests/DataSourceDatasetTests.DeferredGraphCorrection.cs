using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Client;
using Agentstration.Aep.MicrosoftExtensionsAI;
using Agentstration.Awp.Abstractions;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow("valid", 1, 0, true, false)]
    [DataRow("knowledge", 1, 1, true, false)]
    [DataRow("repair", 1, 1, true, false)]
    [DataRow("required-then-repair", 1, 1, true, false)]
    [DataRow("restart-before-review", 1, 1, true, false)]
    [DataRow("restart", 1, 1, true, false)]
    [DataRow("restart-native", 1, 1, true, false)]
    [DataRow("restart-accepted", 1, 1, true, false)]
    [DataRow("invalid", 0, 0, false, false)]
    [DataRow("invalid", 2, 2, false, false)]
    [DataRow("tool-call", 1, 1, false, false)]
    [DataRow("cancel", 1, 0, false, false)]
    [DataRow("restart-native", 1, 1, true, true)]
    [DataRow("tool-call", 1, 1, false, true)]
    public async Task DeferredGraphCorrectsOnlyTheOutputAndRetainsAllToolResults(
        string behavior, int retries, int expectedCorrections, bool succeeds, bool preserveToolDefinitions)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        const string lookupFlow = "correction-lookup";
        const string deliveryFlow = "corrected-delivery";
        using var probe = new DeferredKnowledgeProbe();
        var useNativeFixture = behavior == "restart-native" || behavior == "tool-call" && preserveToolDefinitions;
        var retainModelPrompt = behavior == "restart-native" && preserveToolDefinitions;
        using var model = new GraphCorrectionModel(behavior, useNativeFixture, preserveToolDefinitions);
        var required = behavior == "required-then-repair";
        await using var ollama = useNativeFixture ? new GraphOllamaFixture(model) : null;
        using var nativeHttp = ollama?.CreateClient();
        using var nativeModel = nativeHttp is null ? null : new AepChatClient(
            new AepClient(nativeHttp).CreateModelProvider("ollama"), "qwen3.5:4b");
        await using var factory = DeferredFlowFactory(probe, model: nativeModel is null ? model : new GraphNativeResolver(nativeModel)).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton(new RuntimeDeferredToolOptions
                {
                    PreserveToolDefinitionsDuringOutputCorrection = preserveToolDefinitions
                }));
                if (required)
                    services.Replace(ServiceDescriptor.Singleton(new ToolRetryDefaults { ModelCorrection = new() { MaximumRetries = 1 } }));
            }));
        var restart = behavior.StartsWith("restart", StringComparison.Ordinal);
        var cancel = behavior == "cancel";
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = await AwpTestWorker.StartAsync(factory, configureTransport: restart || cancel
            ? transport => new HoldGraphCorrectionReview(transport, paused, behavior) : null, scenarioDeadline: ct);
        var fixture = await PrepareAsync(factory.Services);
        using var context = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var flows = factory.Services.GetRequiredService<FlowService>();
        var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
        var knowledge = behavior == "knowledge";
        await using var storage = knowledge ? await StructuredStorageFixture.StartAsync(factory.Services, client, Owner,
            postgres: false, legacyCollections: false) : null;
        ResourceReference lookup;
        if (storage is not null)
        {
            var source = await CreateUnpreparedKnowledgeSourceAsync(factory.Services, fixture, storage, ct);
            var exposure = await factory.Services.GetRequiredService<KnowledgeSourceToolExposureService>()
                .PublishAsync(source, "1.0.0", false, ct);
            lookup = exposure.Value.Operations.Single(item => item.Operation == KnowledgeSourceOperation.StructuredQuery).Tool;
        }
        else lookup = await PublishWorkflowEchoAsync(flows, definitions, ct, lookupFlow);
        var delivery = await PublishWorkflowEchoAsync(flows, definitions, ct, deliveryFlow, ToolExecutionMode.Immediate);
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"message":{"type":"string"}},"required":["message"],"additionalProperties":false}
            """);
        var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "correction-author", [lookup], ct, outputSchema: schema);
        var rule = new FlowOutputContractConstraint { Id = "format", Retries = retries };
        var flow = await flows.CreateExactAsync(Owner, new("correction-graph", null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []),
            Graph: DeliveryGraph(delivery, agent.Name, rule, required ? lookup.Name : null)), ResourceNamespace.Default, ct);
        var published = await flows.PublishVersionExactAsync(Owner, flow.Value.Id, "1.0.0", true, ct);
        using var response = await client.PostAsJsonAsync($"/api/flows/{flow.Value.Id.Value}/runs",
            new CreateFlowRunRequest(JsonSerializer.SerializeToElement(new { message = "prepare a summary" }), published.Value.Version)
            {
                PersistModelPrompt = retainModelPrompt
            }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        var run = (await response.Content.ReadFromJsonAsync<FlowRun>(ct))!;
        var runs = factory.Services.GetRequiredService<FlowRunService>();
        if (restart || cancel)
        {
            await paused.Task.WaitAsync(ct);
            var assignments = factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>();
            var assignment = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun, run.Id, ct))!.Value;
            Assert.AreEqual(RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection, assignment.ExecutionMaterialVersion);
            Assert.AreEqual(behavior != "restart-before-review", assignment.HasGraphCorrectionCheckpoint(assignment.StepExecutions.Last().Id));
            if (cancel)
            {
                using var cancelled = await client.PostAsync($"/api/flows/{flow.Value.Id.Value}/runs/{run.Id}/cancel", null, ct);
                Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync(ct));
            }
            else await assignments.InterruptSupersededSessionsAsync(assignment.CurrentAttempt!.WorkerId, new(Guid.NewGuid()), ct);
            await worker.DisposeAsync();
        }
        await using var replacement = restart ? await AwpTestWorker.StartAsync(factory, scenarioDeadline: ct) : null;
        while (!run.Status.IsTerminal())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
        }

        var execution = await WaitForFlowAssignmentAsync(factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>(), run, ct);
        Assert.AreEqual(RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection, execution.ExecutionMaterialVersion);
        Assert.IsFalse(execution.Checkpoints.Any(item => item.SchemaVersion == RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema));
        Assert.AreEqual(1, execution.StepExecutions.Count(step => step.StepDefinitionId == "compose"));
        var status = cancel ? FlowRunStatus.Cancelled : succeeds ? FlowRunStatus.Succeeded : FlowRunStatus.Failed;
        Assert.AreEqual(status, run.Status, JsonSerializer.Serialize(run.Error));
        Assert.AreEqual(knowledge ? 1 : 2, model.ToolRequests);
        Assert.AreEqual(1, model.FirstCandidates);
        Assert.AreEqual(expectedCorrections, model.Corrections);
        var causality = await client.GetFromJsonAsync<FlowRunCausalityPageResponse>(
            $"/api/flowRuns/{run.Id}/causality?scopeRef={Uri.EscapeDataString(run.ExecutionScopeRef.Value)}", ct);
        Assert.IsNotNull(causality);
        var causalRun = causality.Value.Single(node => node.FlowRunId == run.Id);
        if (retainModelPrompt)
        {
            var causalAgent = causalRun.AgentExecutions.Single(item => item.StepName == "compose");
            Assert.AreEqual(ScopedResourceAddress.Create(Owner, ResourceNamespace.Default, "Agent", agent.Name), causalAgent.AgentAddress);
        }
        var correctionCalls = causalRun.OutputCorrectionCalls;
        Assert.HasCount(expectedCorrections, correctionCalls);
        foreach (var call in correctionCalls)
        {
            Assert.AreEqual("compose", call.StepName);
            Assert.AreNotEqual(Guid.Empty, call.ModelCallId);
            Assert.IsTrue(call.CompletedAt >= call.StartedAt);
            Assert.AreEqual(retainModelPrompt, call.HasPrompt);
            var promptPath = $"/api/tool-governance/flow/{run.Id}/model-calls/{call.ModelCallId:D}/prompt?scopeRef={Uri.EscapeDataString(run.ExecutionScopeRef.Value)}";
            using var promptResponse = await client.GetAsync(promptPath, ct);
            if (!retainModelPrompt)
            {
                Assert.AreEqual(HttpStatusCode.NotFound, promptResponse.StatusCode);
                continue;
            }

            Assert.AreEqual(HttpStatusCode.OK, promptResponse.StatusCode, await promptResponse.Content.ReadAsStringAsync(ct));
            Assert.IsTrue(promptResponse.Headers.CacheControl?.NoStore == true);
            var capture = await promptResponse.Content.ReadFromJsonAsync<ToolResponseCapture>(ct);
            Assert.IsNotNull(capture);
            Assert.Contains("invalid draft", capture.Content);
            var correction = capture.OutputCorrection;
            Assert.IsNotNull(correction);
            Assert.StartsWith("Correct the previous answer.", correction.Instruction);
            Assert.IsFalse(correction.IsTruncated);
            Assert.IsNotNull(correction.Response);
            using var corrected = JsonDocument.Parse(correction.Response);
            Assert.AreEqual(model.Summary, corrected.RootElement.GetProperty("message").GetString());
            Assert.DoesNotContain("synthetic continuation", JsonSerializer.Serialize(capture));
        }
        if (ollama is not null) Assert.AreEqual(4, ollama.RequestCount);
        Assert.AreEqual(required, model.ReceivedRequiredToolCorrection);
        if (!knowledge)
        {
            var lookups = (await runs.ListAsync(new FlowId(lookupFlow), null, 0, 10, run.Scope, ct)).Items;
            CollectionAssert.AreEquivalent(new[] { "first", "second" },
                lookups.Select(item => item.Value.Input.GetProperty("message").GetString()).ToArray());
        }
        var deliveries = (await runs.ListAsync(new FlowId(deliveryFlow), null, 0, 10, run.Scope, ct)).Items;
        if (cancel)
        {
            Assert.IsEmpty(deliveries);
            return;
        }
        var step = run.Steps.Single(item => item.StepName == "compose");
        if (succeeds)
        {
            Assert.AreEqual("send", step.SelectedTransition);
            Assert.AreEqual(model.Summary, deliveries.Single().Value.Input.GetProperty("message").GetString());
            Assert.AreEqual(model.Summary, run.Output?.GetProperty("message").GetString());
            return;
        }

        Assert.AreEqual("agent-failed", step.SelectedTransition);
        var cause = behavior switch
        {
            "tool-call" => "agent_constraint_output_correction_tool_call",
            _ when retries == 0 => "data_contract_json_invalid",
            _ => "data_contract_violation"
        };
        Assert.AreEqual(cause, step.Error?.Code);
        Assert.IsEmpty(deliveries);
    }

    private sealed class HoldGraphCorrectionReview(HttpMessageHandler inner, TaskCompletionSource paused, string interruption) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var hold = false;
            var path = request.RequestUri?.AbsolutePath;
            if (interruption != "restart-before-review" && path == AwpProtocol.ReviewAgentConstraintsPath && request.Content is not null)
            {
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                hold = body.RootElement.GetProperty("payload").TryGetProperty("candidate", out var candidate)
                    && candidate.ValueKind == JsonValueKind.String
                    && (candidate.GetString() != "invalid draft") == (interruption == "restart-accepted");
            }
            var response = await base.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return response;
            if (interruption == "restart-before-review" && path == AwpProtocol.InvokeModelPath)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                hold = body.Contains("invalid draft", StringComparison.Ordinal);
            }
            if (!hold) return response;
            response.Dispose();
            paused.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The interrupted Worker cannot receive this acknowledgement.");
        }
    }

    private sealed class GraphCorrectionModel(string behavior, bool native, bool preserveToolDefinitions) : IChatClientResolver, IChatClient
    {
        private const string Continuation = "synthetic continuation";
        private string? toolName;
        private bool Knowledge => behavior == "knowledge";
        private string[] ExpectedResults => Knowledge ? ["Value 42"] : ["first", "second"];
        public string Summary => string.Join(" and ", ExpectedResults);
        public int ToolRequests { get; private set; }
        public int FirstCandidates { get; private set; }
        public int Corrections { get; private set; }
        public bool ReceivedRequiredToolCorrection { get; private set; }
        private string? initialInstructions;

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Assert.IsNotNull(options?.Instructions);
            initialInstructions ??= options.Instructions;
            Assert.AreEqual(initialInstructions, options.Instructions);
            var history = messages.ToArray();
            foreach (var message in history.Where(message => message.Contents.OfType<FunctionCallContent>().Any()))
            {
                Assert.IsEmpty(message.Text);
                var reasoning = message.Contents.OfType<TextReasoningContent>().Single();
                Assert.AreEqual(Continuation, reasoning.Text);
                Assert.AreEqual(native ? null : "opaque-fixture", reasoning.ProtectedData);
            }
            var results = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
                .Select(result => JsonSerializer.SerializeToElement(result.Result))
                .Select(result => Knowledge ? $"Value {DocumentValue(result)}" : result.GetProperty("message").GetString()).ToArray();
            if (history.Any(message => message.Role == ChatRole.User && message.Text.Contains("Correct the previous answer.", StringComparison.Ordinal)))
            {
                Corrections++;
                if (preserveToolDefinitions)
                    Assert.AreEqual(toolName, options.Tools!.OfType<AIFunctionDeclaration>().Single().Name);
                else
                    Assert.IsTrue(options.Tools is null or { Count: 0 });
                CollectionAssert.AreEqual(ExpectedResults, results);
                Assert.IsTrue(history.Any(message => message.Role == ChatRole.Assistant && message.Text == "invalid draft"));
                return behavior switch
                {
                    "tool-call" => Call("extra"),
                    "invalid" => Final("""{"message":42}"""),
                    _ => Valid()
                };
            }

            if (behavior == "required-then-repair" && !ReceivedRequiredToolCorrection)
            {
                if (!history.Any(message => message.Role == ChatRole.User
                    && message.Text.Contains("required_tool_not_called", StringComparison.Ordinal)))
                    return Final("initial draft");
                ReceivedRequiredToolCorrection = true;
            }

            var tool = (options?.Tools ?? []).OfType<AIFunctionDeclaration>().Single();
            toolName = tool.Name;
            if (results.Length < ExpectedResults.Length)
            {
                ToolRequests++;
                return Call(results.Length == 0 ? "first" : "second");
            }
            CollectionAssert.AreEqual(ExpectedResults, results);
            FirstCandidates++;
            return behavior == "valid" ? Valid() : Final("invalid draft");
        }

        private Task<ChatResponse> Call(string value)
        {
            var arguments = Knowledge ? new Dictionary<string, object?> { ["query"] = new { }, ["pageSize"] = 10 }
                : new Dictionary<string, object?> { ["message"] = value };
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new TextReasoningContent(Continuation) { ProtectedData = "opaque-fixture" },
                    new FunctionCallContent(value, toolName!, arguments)]))
            { FinishReason = ChatFinishReason.ToolCalls });
        }

        private Task<ChatResponse> Valid() => Final(JsonSerializer.Serialize(new { message = Summary }));

        private static Task<ChatResponse> Final(string text) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new TextReasoningContent(Continuation) { ProtectedData = "opaque-fixture" }, new TextContent(text)]))
        { FinishReason = ChatFinishReason.Stop });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
