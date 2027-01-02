extern alias OllamaExtension;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Aep.MicrosoftExtensionsAI;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using OllamaExtension::Agentstration.Extensions.Ollama;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task DeferredGraphFailsBeforeDispatchWhenRequiredOllamaContinuationIsMissing()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        const string lookupName = "continuation-lookup";
        const string deliveryName = "continuation-delivery";
        using var model = new GraphCorrectionModel("valid", native: true, preserveToolDefinitions: false);
        await using var ollama = new GraphOllamaFixture(model, omitContinuation: true);
        using var nativeHttp = ollama.CreateClient();
        var optionSet = OllamaOptionContracts.ModelProfile;
        var version = optionSet.Versions.Single();
        using var nativeModel = new AepChatClient(new AepClient(nativeHttp).CreateModelProvider("ollama"), "qwen3.5:4b",
            new AepVersionedOptions(optionSet.Id, version.Version, version.SchemaDigest, JsonSerializer.SerializeToElement(new { think = true })));
        using var probe = new DeferredKnowledgeProbe();
        await using var factory = DeferredFlowFactory(probe, model: new GraphNativeResolver(nativeModel));
        await using var worker = await AwpTestWorker.StartAsync(factory, scenarioDeadline: ct);
        var fixture = await PrepareAsync(factory.Services, discoverOperation: false);
        using var context = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);

        var flows = factory.Services.GetRequiredService<FlowService>();
        var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
        var lookup = await PublishWorkflowEchoAsync(flows, definitions, ct, lookupName);
        var delivery = await PublishWorkflowEchoAsync(flows, definitions, ct, deliveryName, ToolExecutionMode.Immediate);
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"message":{"type":"string"}},"required":["message"],"additionalProperties":false}
            """);
        var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "continuation-author", [lookup], ct, outputSchema: schema);
        var graph = DeliveryGraph(delivery, agent.Name, new FlowOutputContractConstraint { Id = "format", Retries = 0 });
        var flow = await flows.CreateExactAsync(Owner, new("continuation-graph", null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []), Graph: graph),
            ResourceNamespace.Default, ct);
        var published = await flows.PublishVersionExactAsync(Owner, flow.Value.Id, "1.0.0", true, ct);
        using var response = await client.PostAsJsonAsync($"/api/flows/{flow.Value.Id.Value}/runs",
            new CreateFlowRunRequest(JsonSerializer.SerializeToElement(new { message = "prepare a summary" }), published.Value.Version), ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        var run = (await response.Content.ReadFromJsonAsync<FlowRun>(ct))!;
        var runs = factory.Services.GetRequiredService<FlowRunService>();
        while (!run.Status.IsTerminal())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
        }

        Assert.AreEqual(FlowRunStatus.Failed, run.Status);
        Assert.AreEqual(1, ollama.RequestCount);
        Assert.AreEqual(1, model.ToolRequests);
        Assert.IsEmpty((await runs.ListAsync(new FlowId(lookupName), null, 0, 10, run.Scope, ct)).Items);
        Assert.IsEmpty((await runs.ListAsync(new FlowId(deliveryName), null, 0, 10, run.Scope, ct)).Items);
        Assert.AreEqual(AepProtocol.ModelContinuationMissing, run.Steps.Single(step => step.StepName == "compose").Error?.Code);
    }

    private sealed class GraphNativeResolver(IChatClient chat) : IChatClientResolver
    {
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(chat);
    }

    private sealed class GraphOllamaFixture(GraphCorrectionModel model, bool omitContinuation = false) : WebApplicationFactory<OllamaAepModelProvider>
    {
        private int requestCount;
        private JsonElement? declarationsBeforeCorrection;
        public int RequestCount => Volatile.Read(ref requestCount);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Ollama:Endpoint", "http://ollama.test");
            builder.ConfigureServices(services => services.AddHttpClient(OllamaInferenceOptions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new NativeHandler(this, model, omitContinuation)));
        }

        private sealed class NativeHandler(GraphOllamaFixture fixture, GraphCorrectionModel model, bool omitContinuation) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("/api/chat", request.RequestUri?.AbsolutePath);
                Assert.IsNotNull(request.Content);
                using var document = JsonDocument.Parse(await request.Content.ReadAsByteArrayAsync(cancellationToken));
                var body = document.RootElement;
                if (omitContinuation) Assert.IsTrue(body.GetProperty("think").GetBoolean());
                var nativeMessages = body.GetProperty("messages").EnumerateArray().ToArray();
                var system = nativeMessages.Single(message => message.GetProperty("role").GetString() == "system");
                Assert.IsTrue(JsonElement.DeepEquals(system, nativeMessages[0]));
                var options = new ChatOptions { Instructions = system.GetProperty("content").GetString() };
                if (body.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
                    options.Tools = tools.EnumerateArray().Select(tool =>
                    {
                        var function = tool.GetProperty("function");
                        return (AITool)AIFunctionFactory.CreateDeclaration(function.GetProperty("name").GetString()!,
                            function.GetProperty("description").GetString(), function.GetProperty("parameters"));
                    }).ToList();
                var history = nativeMessages.Skip(1).Select(MapMessage).ToArray();
                if (tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0)
                {
                    fixture.declarationsBeforeCorrection ??= tools.Clone();
                    Assert.IsTrue(JsonElement.DeepEquals(fixture.declarationsBeforeCorrection.Value, tools));
                }
                var response = await model.GetResponseAsync(history, options, cancellationToken);
                var assistant = response.Messages.Single();
                var calls = assistant.Contents.OfType<FunctionCallContent>().Select((call, index) => new
                {
                    id = call.CallId,
                    function = new { index, name = call.Name, arguments = call.Arguments }
                }).ToArray();
                var json = JsonSerializer.Serialize(new
                {
                    model = "qwen3.5:4b",
                    message = new
                    {
                        role = "assistant",
                        content = assistant.Text,
                        thinking = omitContinuation ? null : assistant.Contents.OfType<TextReasoningContent>().SingleOrDefault()?.Text,
                        tool_calls = calls.Length == 0 ? null : calls
                    },
                    done = true,
                    done_reason = "stop"
                });
                Interlocked.Increment(ref fixture.requestCount);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json + "\n", Encoding.UTF8, "application/x-ndjson")
                };
            }

            private static ChatMessage MapMessage(JsonElement message)
            {
                var role = new ChatRole(message.GetProperty("role").GetString()!);
                var text = message.GetProperty("content").GetString();
                if (role == ChatRole.Tool)
                {
                    Assert.IsFalse(string.IsNullOrWhiteSpace(message.GetProperty("tool_name").GetString()));
                    return new(role, [new FunctionResultContent(message.GetProperty("tool_call_id").GetString()!,
                        JsonSerializer.Deserialize<JsonElement>(text!))]);
                }
                List<AIContent> contents = [];
                if (text is { Length: > 0 }) contents.Add(new TextContent(text));
                if (message.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.String)
                    contents.Add(new TextReasoningContent(thinking.GetString()));
                if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    foreach (var call in calls.EnumerateArray())
                    {
                        var function = call.GetProperty("function");
                        contents.Add(new FunctionCallContent(call.GetProperty("id").GetString()!,
                            function.GetProperty("name").GetString()!,
                            function.GetProperty("arguments").Deserialize<Dictionary<string, object?>>()));
                    }
                return new(role, contents);
            }
        }
    }
}
