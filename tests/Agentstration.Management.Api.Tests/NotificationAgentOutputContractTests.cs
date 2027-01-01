using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Aep.MicrosoftExtensionsAI;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Notifications;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Agentstration.Schemas;
using Agentstration.Tools;
using Agentstration.Work.Contracts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class NotificationAgentOutputContractTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task PublishedAgentsSharingAProfileSendFixedAndDynamicContractsToAep()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        using var model = new SharedProfileModel();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(model))));
        var context = await GetBootstrapContextAsync(factory);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, scope);
        var template = await client.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert", ct);
        Assert.IsNotNull(template);
        var authors = factory.Services.GetRequiredService<AgentManagementService>();
        var definitions = new[]
        {
            (Name: "shared-profile-text", Type: (string?)null, Property: (string?)null, Result: "plain"),
            (Name: "shared-profile-title", Type: (string?)"object", Property: (string?)"title", Result: """{"title":"result"}"""),
            (Name: "shared-profile-message", Type: (string?)"object", Property: (string?)"message", Result: """{"message":"result"}"""),
            (Name: "shared-profile-null", Type: (string?)"null", Property: (string?)null, Result: "null"),
            (Name: "shared-profile-json-string", Type: (string?)"string", Property: (string?)null, Result: "\"result\""),
            (Name: "shared-profile-dynamic", Type: (string?)"dynamic", Property: (string?)null, Result: string.Empty)
        };
        var agents = new List<AgentResource>();
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context))
        {
            foreach (var (name, type, property, _) in definitions)
            {
                var stored = await authors.PutAgentAsync(new AgentResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = AgentResourceKinds.Agent,
                    ScopeRef = scope,
                    Metadata = new() { Name = name },
                    Definition = new()
                    {
                        DisplayName = name,
                        Instructions = "Return the requested result.",
                        ModelProfile = template.Definition.ModelProfile,
                        RuntimeProfile = template.Definition.RuntimeProfile,
                        OutputContract = type switch
                        {
                            null => null,
                            "dynamic" => new() { Mode = DataContractMode.Dynamic, Source = "input" },
                            _ => new()
                            {
                                MediaType = "application/json",
                                Schema = property is null ? JsonSerializer.SerializeToElement(new { type }) : ObjectSchema(property)
                            }
                        }
                    }
                }, null, true, ct);
                await authors.EnsureExecutionRevisionAsync(stored.Value.Namespace, name, scope, stored.Value.Generation, ct);
                agents.Add(stored.Value);
            }
        }

        await using var worker = await AwpTestWorker.StartAsync(factory);
        var runs = await Task.WhenAll(agents.Take(agents.Count - 1).Select(agent => RunAsync(client, scope, agent, ct)));
        for (var index = 0; index < runs.Length; index++)
        {
            var run = runs[index];
            var definition = definitions[index];
            Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, run.Status.Error);
            Assert.AreEqual(definition.Result, run.Status.Response);
            var events = await client.GetFromJsonAsync<RuntimeRunEvent[]>($"/api/runtime/runs/{run.Id}/eventHistory", ct);
            Assert.IsNotNull(events);
            var decision = events.Select(entry => entry.ModelCall).OfType<RuntimeModelCall>().Single().OutputFormat;
            Assert.AreEqual(definition.Type is null ? "text" : "jsonSchema", decision?.Format);
            Assert.AreEqual(decision?.ContractDigest, run.Status.ValidatedOutputContract?.Digest);
        }

        var dynamicAgent = agents[^1];
        var workspace = new WorkspaceId(context.WorkspaceId);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context))
        {
            var flows = factory.Services.GetRequiredService<FlowService>();
            foreach (var property in new[] { "title", "message" })
            {
                var name = "dynamic-contract-" + property;
                var schema = ObjectSchema(property);
                var graph = new FlowGraphDefinition
                {
                    EntryStep = "input",
                    Steps =
                    [
                        new InputFlowStepDefinition { Name = "input", Schema = schema },
                        new AgentFlowStepDefinition
                        {
                            Name = "agent",
                            Agent = new(dynamicAgent.Name, Version: dynamicAgent.Generation, ScopeRef: scope)
                        },
                        new OutputFlowStepDefinition { Name = "end" }
                    ],
                    Transitions = [new("start", "input", "completed", "agent"), new("finish", "agent", "success", "end")]
                };
                await flows.CreateAsync(workspace, new CreateFlowCommand(name, null, "1.0.0", true,
                    new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []), Graph: graph),
                    ResourceNamespace.Default, ct);
                await flows.PublishVersionAsync(workspace, new FlowId(name), "1.0.0", true, ct);
            }
        }

        foreach (var property in new[] { "title", "message" })
        {
            var name = "dynamic-contract-" + property;
            var input = JsonSerializer.SerializeToElement(new Dictionary<string, string> { [property] = "input" });
            using var response = await client.PostAsJsonAsync($"/api/flows/{name}/runs", new CreateFlowRunRequest(input), ct);
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            var run = await response.Content.ReadFromJsonAsync<FlowRun>(ct);
            Assert.IsNotNull(run);
            while (run.Status is FlowRunStatus.Pending or FlowRunStatus.Running)
            {
                await Task.Delay(50, ct);
                run = await client.GetFromJsonAsync<FlowRun>($"/api/flowRuns/{run.Id}", ct);
                Assert.IsNotNull(run);
            }
            Assert.AreEqual(FlowRunStatus.Succeeded, run.Status, run.Error?.Message);
            Assert.AreEqual("result", run.Output?.GetProperty(property).GetString());
        }

        CollectionAssert.AreEquivalent(
            new[] { "plain", "title", "message", "null", "string", "title", "message" },
            model.ReceivedFormats.ToArray());
    }

    private static JsonElement ObjectSchema(string property) => JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new Dictionary<string, object> { [property] = new { type = "string" } },
        required = new[] { property },
        additionalProperties = false
    });

    [TestMethod]
    [DataRow(false, DisplayName = "Notification arguments satisfy the Agent output contract")]
    [DataRow(true, DisplayName = "Notification receipt violates the Agent output contract")]
    public async Task AgentCanCallTheInAppNotificationToolWithItsInputSchemaAsFinalOutputContract(bool returnReceipt)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        using var model = new NotificationModel(returnReceipt);
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(model))));
        var context = await GetBootstrapContextAsync(factory);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var toolName = AgentstrationToolProvider.ToolResourceName(AgentstrationInternalTools.NotificationCreate);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, scope);
        var template = await client.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert", ct);
        Assert.IsNotNull(template);
        AgentResource agent;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context))
        {
            await factory.Services.GetRequiredService<InternalMcpToolProjectionService>()
                .EnsureAsync(scope, ResourceNamespace.Default, ct);
            var address = new ResourceKey(ToolResourceKinds.Tool, toolName).AtScope(scope);
            var tool = await factory.Services.GetRequiredService<IResourceStore>().GetExactAsync<ToolResource>(address, ct);
            Assert.IsNotNull(tool?.Value.Definition.Schema);

            var agents = factory.Services.GetRequiredService<AgentManagementService>();
            var stored = await agents.PutAgentAsync(new AgentResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = AgentResourceKinds.Agent,
                ScopeRef = scope,
                Metadata = new() { Name = "notification-contract-test" },
                Definition = new()
                {
                    DisplayName = "Notification contract test",
                    Instructions = "Send one in-app notification and return its original arguments as JSON.",
                    ModelProfile = template.Definition.ModelProfile,
                    RuntimeProfile = template.Definition.RuntimeProfile,
                    Tools = [new(toolName, scope)],
                    OutputContract = new()
                    {
                        Mode = DataContractMode.Fixed,
                        MediaType = "application/json",
                        Schema = tool.Value.Definition.Schema.Input
                    }
                }
            }, null, true, ct);
            agent = stored.Value;
            await agents.EnsureExecutionRevisionAsync(agent.Namespace, agent.Name, scope, agent.Generation, ct);
        }

        await using var worker = await AwpTestWorker.StartAsync(factory);
        var run = await RunAsync(client, scope, agent, ct);

        Assert.AreEqual(returnReceipt ? RuntimeRunState.Failed : RuntimeRunState.Succeeded, run.Status.State, run.Status.Error);
        if (returnReceipt)
        {
            Assert.AreEqual("data_contract_violation", run.Status.ErrorCode);
            Assert.IsNull(run.Status.Response);
            Assert.IsNull(run.Status.ValidatedOutputContract);
            var assignment = await factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>()
                .GetByTargetAsync(new(context.WorkspaceId), RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct);
            var failure = DataContracts.ParseFailure(assignment?.Value.CurrentAttempt?.ErrorDetails);
            Assert.IsNotNull(failure);
            Assert.AreEqual("agent-output", failure.Boundary);
            Assert.AreEqual(run.Id, failure.FlowRunId);
            Assert.AreEqual(failure, run.Status.ContractFailure);
            Assert.DoesNotContain(model.NotificationId.ToString("D"), JsonSerializer.Serialize(run.Status.ContractFailure));
        }
        else
        {
            Assert.IsNotNull(run.Status.Response);
            Assert.IsTrue(JsonElement.DeepEquals(NotificationModel.Payload, JsonSerializer.Deserialize<JsonElement>(run.Status.Response)));
            Assert.IsNotNull(run.Status.ValidatedOutputContract);
        }

        var events = await client.GetFromJsonAsync<RuntimeRunEvent[]>($"/api/runtime/runs/{run.Id}/eventHistory", ct);
        Assert.IsNotNull(events);
        var modelCalls = events.Select(entry => entry.ModelCall).OfType<RuntimeModelCall>().ToArray();
        Assert.HasCount(2, modelCalls);
        Assert.IsTrue(modelCalls[0].RequestedTools);
        Assert.IsTrue(modelCalls[1].ReceivedToolResults);
        Assert.IsTrue(modelCalls.All(call => call.OutputFormat is { Format: "portable", Reason: "toolsAvailable" }));
        Assert.IsTrue(modelCalls.All(call => !string.IsNullOrWhiteSpace(call.OutputFormat!.ContractDigest)));
        var inbox = await client.GetFromJsonAsync<WorkNotificationInboxResponse>("/api/work/notifications", ct);
        Assert.IsNotNull(inbox);
        var notification = inbox.Items.Single();
        Assert.AreEqual(model.NotificationId, notification.Id);
        Assert.AreEqual(NotificationModel.Title, notification.Title);
        Assert.AreEqual(NotificationModel.Message, notification.Message);
    }

    private static async Task<RuntimeRun> RunAsync(HttpClient client, ResourceScopeRef scope, AgentResource agent, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            ExecutionScopeRef = scope,
            Agent = new(agent.Name, agent.Generation) { ScopeRef = scope, ResourceUid = agent.Uid },
            Input = new() { Messages = [new(RuntimeMessageRole.User, "Execute the test Agent.")] },
            Execution = new() { Streaming = RuntimeStreamingMode.Disabled }
        }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        var created = await response.Content.ReadFromJsonAsync<RuntimeRun>(ct);
        Assert.IsNotNull(created);

        while (true)
        {
            var run = await client.GetFromJsonAsync<RuntimeRun>($"/api/runtime/runs/{created.Id}", ct);
            Assert.IsNotNull(run);
            if (run.Status.State is not (RuntimeRunState.Pending or RuntimeRunState.Running)) return run;
            await Task.Delay(50, ct);
        }
    }

    private sealed class SharedProfileModel : IChatClientResolver, IChatClient
    {
        private readonly ModelChatClientMetadata metadata = new("shared", "shared", "llamacpp", "local", "fixture",
            ProviderCapabilities: new() { StructuredOutput = new(CapabilitySupport.Native) },
            AdapterCapabilities: new() { StructuredOutput = new(CapabilitySupport.Native) },
            Specification: new()
            {
                Features = new()
                {
                    StructuredOutput = new()
                    {
                        Support = ModelFeatureSupport.Native,
                        Formats = new Dictionary<ModelStructuredOutputFormat, ModelStructuredOutputFormatSpecification>
                        {
                            [ModelStructuredOutputFormat.JsonSchema] = new()
                        }
                    }
                }
            });

        private readonly AepFixtureHandler handler = new();
        private readonly HttpClient http;
        private readonly AepChatClient client;

        public SharedProfileModel()
        {
            http = new HttpClient(handler) { BaseAddress = new Uri("https://aep-fixture.invalid") };
            client = new AepChatClient(new AepClient(http).CreateModelProvider("shared"), "fixture");
        }

        public IReadOnlyCollection<string> ReceivedFormats => handler.ReceivedFormats;

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => client.GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            client.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ModelChatClientMetadata) ? metadata : null;

        public void Dispose()
        {
            client.Dispose();
            http.Dispose();
        }
    }

    private sealed class AepFixtureHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> ReceivedFormats { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == AepProtocol.DiscoveryPath)
                return JsonResponse(new AepManifest(AepProtocol.Version, new("shared", "Fixture", "1.0.0"),
                    new Dictionary<string, AepCapabilityDescriptor>(), new([])));

            Assert.AreEqual($"{AepProtocol.ModelProvidersPath}/shared/chat", request.RequestUri?.AbsolutePath);
            Assert.IsNotNull(request.Content);
            var call = await request.Content.ReadFromJsonAsync<AepChatRequest>(AepProtocol.JsonOptions, cancellationToken);
            Assert.IsNotNull(call);
            var format = call.Options?.ResponseFormat;
            string type;
            if (format is null || format.Value.ValueKind == JsonValueKind.Null)
                type = "plain";
            else
            {
                Assert.AreEqual("json_schema", format.Value.GetProperty("type").GetString());
                var schema = format.Value.GetProperty("json_schema").GetProperty("schema");
                type = schema.GetProperty("type").GetString()!;
                if (type == "object") type = schema.GetProperty("required")[0].GetString()!;
            }
            ReceivedFormats.Enqueue(type);
            var output = type switch
            {
                "plain" => "plain",
                "null" => "null",
                "string" => "\"result\"",
                _ => JsonSerializer.Serialize(new Dictionary<string, string> { [type] = "result" })
            };
            return JsonResponse(new AepChatResponse([new AepMessage(AepRole.Assistant, [AepContent.FromText(output)])],
                FinishReason: AepFinishReason.Stop));
        }

        private static HttpResponseMessage JsonResponse<T>(T body) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(body, options: AepProtocol.JsonOptions)
        };
    }

    private sealed class NotificationModel(bool returnReceipt) : IChatClientResolver, IChatClient
    {
        public const string Title = "In-app contract test";
        public const string Message = "An Agent sent this notification.";
        public static JsonElement Payload { get; } = JsonSerializer.SerializeToElement(new { title = Title, message = Message });
        public Guid NotificationId { get; private set; }

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var result = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().SingleOrDefault();
            if (result is null)
            {
                var tool = options?.Tools?.OfType<AIFunctionDeclaration>().Single()
                    ?? throw new AssertFailedException("The Agent was not offered its notification Tool.");
                Assert.IsTrue(JsonElement.DeepEquals(new WorkNotificationMcpToolDefinitionProvider().Definition.InputSchema, tool.JsonSchema));
                var arguments = Payload.Deserialize<Dictionary<string, object?>>();
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("notify-in-app", tool.Name, arguments)]))
                {
                    FinishReason = ChatFinishReason.ToolCalls
                });
            }

            var receipt = JsonSerializer.SerializeToElement(result.Result);
            if (receipt.ValueKind == JsonValueKind.String)
                receipt = JsonSerializer.Deserialize<JsonElement>(receipt.GetString()!);
            NotificationId = receipt.GetProperty("notificationId").GetGuid();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                (returnReceipt ? receipt : Payload).GetRawText()))
            { FinishReason = ChatFinishReason.Stop });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
