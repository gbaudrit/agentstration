using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Secrets.Abstractions;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MockServer.Client.Llm;
using MockServer.Client.Models;
using static Agentstration.ModelProviders.MockServerTests.MockServerFixture;
using WorkerProcess = Agentstration.Management.Tests.DeferredKnowledgeProcessWorker;

namespace Agentstration.ModelProviders.MockServerTests;

public sealed partial class ProtocolTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private const string ToolName = "poc-echo";
    private const string ToolVersion = "1.0.0";
    private const string CallableToolName = ToolName + ".v" + ToolVersion;
    private const string FlowName = "poc-echo-flow";
    private const string ProfileName = "poc-ollama";

    [TestMethod]
    [DataRow(false, null)]
    [DataRow(true, null)]
    [DataRow(false, "unknown_tool")]
    [DataRow(true, "tool_argument_unknown")]
    public async Task ManagedRunExecutesPublishedToolAndReinjectsResult(bool deferred, string? failure)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        const string answer = "Poc complete";
        var unknown = failure == "unknown_tool";
        var invalid = failure == "tool_argument_unknown";
        var calledName = unknown ? "unpublished-echo" : CallableToolName;
        var firstArguments = invalid ? """{"message":"first value","unexpected":true}""" : """{"message":"first value"}""";
        var first = Usage(12, 7).WithStreaming(deferred)
            .WithToolCall(ToolUse.Of(calledName).WithId("call_first").WithArguments(firstArguments));
        var second = Usage(20, 4)
            .WithToolCall(ToolUse.Of(CallableToolName).WithId("call_second").WithArguments("""{"message":"second value"}"""));
        var final = Usage(30, 2).WithStreaming(deferred).WithText(answer);
        if (deferred)
            final.WithStreamingPhysics(StreamingPhysics.Create().WithTimeToFirstToken(150).WithTokensPerSecond(20).WithSeed(81));
        var conversation = LlmConversationBuilder.Conversation().WithPath(OllamaChat)
            .WithProvider(Provider.OLLAMA).WithModel(Model)
            .Turn().WhenLatestMessageContains("poc run input").RespondingWith(first);
        if (!deferred && failure is null) conversation.Turn().WhenLatestMessageContains("first value").RespondingWith(second);
        if (!invalid)
            conversation.Turn().WhenLatestMessageContains(unknown ? "not found" : deferred ? "first value" : "second value")
                .RespondingWith(final);
        await Client.UpsertAsync([.. OllamaCatalog(), .. conversation.Build()]);

        await using var extension = ExtensionHosts.OllamaHost();
        using var extensionClient = ExtensionHosts.StartLoopback(extension);
        await using var authority = CreateAuthority(extensionClient.BaseAddress!);
        using var http = ExtensionHosts.StartLoopback(authority);
        using (var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(100)))
        {
            do
            {
                using var ready = await http.GetAsync("/health/ready", ct);
                if (ready.IsSuccessStatusCode) break;
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            }
            while (await poll.WaitForNextTickAsync(ct));
        }
        var services = authority.Services;
        var caller = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        using var access = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(caller);
        http.DefaultRequestHeaders.Add("X-Agentstration-Context", Owner.Value);
        await CreateModelProfileAsync(http, ct);
        var tool = await PublishEchoAsync(services, deferred, ct);
        var agents = services.GetRequiredService<AgentManagementService>();
        var agent = (await agents.PutAgentAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "poc-agent" },
            ScopeRef = Owner,
            Definition = new AgentProperties
            {
                DisplayName = "POC agent",
                Instructions = "Use the assigned echo tool and report its result.",
                ModelProfile = new(ProfileName, Owner),
                RuntimeProfile = new("maf-builtin", Owner),
                Tools = [tool]
            }
        }, null, true, ct)).Value;
        await agents.EnsureExecutionRevisionAsync(agent.Namespace, agent.Name, Owner, agent.Generation, ct);

        RuntimeRun? submitted = null;
        var runs = services.GetRequiredService<IRuntimeRunStore>();
        var assignments = services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
        async Task<RuntimeWorkerAssignment> AssignmentAsync() =>
            (await assignments.GetByTargetExactAsync(submitted!.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, submitted.Id, ct))?.Value
            ?? throw new InvalidOperationException("The Run has no assignment in its execution scope.");
        async Task<RuntimeRun> RunAsync() => (await runs.GetExactAsync(submitted!.ExecutionScopeRef, submitted.Id, ct))?.Value
            ?? throw new InvalidOperationException("The Run is missing from its execution scope.");
        async Task<RuntimeRun> FinishedAsync()
        {
            var run = await RunAsync();
            while (!run.Status.State.IsTerminal())
            {
                await Task.Delay(30, ct);
                run = await RunAsync();
            }
            return run;
        }

        RuntimeRun? finished = null;
        string? suspendedCallId = null;
        // An immediate Flow-backed Tool occupies the caller's slot while its child uses another slot.
        await using var additionalWorker = !deferred && failure is null ? await WorkerProcess.StartAsync(authority, ct) : null;
        await using (var firstWorker = await WorkerProcess.StartAsync(authority, ct))
        {
            using var response = await http.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
            {
                Agent = new(agent.Name, agent.Generation) { ScopeRef = Owner, ResourceUid = agent.Uid },
                ExecutionScopeRef = Owner,
                Input = new() { Messages = [new(RuntimeMessageRole.User, "poc run input")] },
                Execution = new()
                {
                    PersistToolArguments = true,
                    PersistToolResponses = true,
                    Streaming = deferred ? RuntimeStreamingMode.Enabled : RuntimeStreamingMode.Disabled
                }
            }, ct);
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            submitted = await response.Content.ReadFromJsonAsync<RuntimeRun>(ct);
            Assert.IsNotNull(submitted);
            if (deferred && !invalid)
            {
                var waiting = await AssignmentAsync();
                while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned)
                {
                    await Task.Delay(20, ct);
                    waiting = await AssignmentAsync();
                }
                Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State, (await RunAsync()).Status.Error);
                Assert.AreEqual(RuntimeRunState.WaitingForTool, (await RunAsync()).Status.State);
                var batch = waiting.DeferredBatch;
                Assert.IsNotNull(batch);
                var call = batch.Calls.Single();
                suspendedCallId = call.CallId;
                Assert.IsNull(call.ProtectedResult);
                Assert.AreEqual(batch.CheckpointId, waiting.Checkpoints.Single().CheckpointId);
                Assert.AreEqual(JsonValueKind.String, waiting.Checkpoints.Single().Payload.ValueKind);
                await Client.VerifyAsync(Match("POST", OllamaChat), VerificationTimes.ExactlyTimes(1));
            }
            else
            {
                finished = await FinishedAsync();
            }
        }

        if (deferred && !invalid)
        {
            await using var resumedWorker = await WorkerProcess.StartAsync(authority, ct);
            finished = await FinishedAsync();
            var resumed = await AssignmentAsync();
            Assert.HasCount(2, resumed.Attempts);
            Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, resumed.Attempts[0].State);
            Assert.AreNotEqual(resumed.Attempts[0].WorkerId, resumed.Attempts[1].WorkerId);
            Assert.AreEqual(suspendedCallId, resumed.DeferredBatch?.Calls.Single().CallId);
            Assert.IsEmpty(resumed.Checkpoints);
        }

        Assert.IsNotNull(finished);
        var flowScope = new FlowRunScope(finished.Scope.TenantId, finished.Scope.WorkspaceId, finished.Scope.PrincipalId) { LogicalScopeRef = Owner };
        var children = await services.GetRequiredService<FlowRunService>().ListAsync(new FlowId(FlowName), null, 0, 10, flowScope, ct);
        if (invalid)
        {
            Assert.AreEqual(RuntimeRunState.Failed, finished.Status.State);
            Assert.AreEqual(failure, finished.Status.ErrorCode);
            Assert.IsEmpty(finished.Status.ToolCalls);
            Assert.IsEmpty(children.Items);
            Assert.IsNull((await AssignmentAsync()).DeferredBatch);
            await Client.VerifyAsync(Match("POST", OllamaChat), VerificationTimes.ExactlyTimes(1));
            return;
        }

        Assert.AreEqual(RuntimeRunState.Succeeded, finished.Status.State, JsonSerializer.Serialize(finished.Status));
        Assert.AreEqual(answer, finished.Status.Response);
        Assert.AreEqual(ProfileName, finished.Status.ModelProfile);
        var hasTwoEffects = !deferred && !unknown;
        Assert.AreEqual(hasTwoEffects ? 62 : 42, finished.Status.InputTokens);
        Assert.AreEqual(hasTwoEffects ? 13 : 9, finished.Status.OutputTokens);
        Assert.AreEqual(hasTwoEffects ? 75 : 51, finished.Status.TotalTokens);
        var effectCount = unknown ? 0 : deferred ? 1 : 2;
        Assert.HasCount(effectCount, finished.Status.ToolCalls.Where(call => call.State == RuntimeRunState.Succeeded).ToArray());

        var bodies = await BodiesAsync(OllamaChat);
        Assert.HasCount(hasTwoEffects ? 3 : 2, bodies);
        Assert.AreEqual(Model, bodies[0].GetProperty("model").GetString());
        Assert.IsTrue(bodies.All(body => body.GetProperty("stream").GetBoolean() == deferred));
        var function = bodies[0].GetProperty("tools").EnumerateArray().Single().GetProperty("function");
        Assert.AreEqual(CallableToolName, function.GetProperty("name").GetString());
        var schema = function.GetProperty("parameters");
        Assert.AreEqual("string", schema.GetProperty("properties").GetProperty("message").GetProperty("type").GetString());
        Assert.AreEqual("message", schema.GetProperty("required").EnumerateArray().Single().GetString());
        for (var index = 1; index < bodies.Length; index++)
        {
            var expected = index == 1 ? "first value" : "second value";
            var messages = bodies[index].GetProperty("messages").EnumerateArray().ToArray();
            var calls = messages.Where(message => message.TryGetProperty("tool_calls", out _)).ToArray();
            var invoked = calls[^1].GetProperty("tool_calls")[0].GetProperty("function");
            Assert.AreEqual(calledName, invoked.GetProperty("name").GetString());
            Assert.AreEqual(expected, invoked.GetProperty("arguments").GetProperty("message").GetString());
            Assert.AreEqual("tool", messages[^1].GetProperty("role").GetString());
            var wireResult = messages[^1].GetProperty("content").GetString()!;
            Assert.Contains(unknown ? "not found" : expected, wireResult);
            if (unknown) Assert.Contains(calledName, wireResult);
        }

        var events = await runs.ListEventsExactAsync(finished.ExecutionScopeRef, finished.Id, 0, ct);
        var modelCalls = events.Where(item => item.Kind == RuntimeRunEventKind.ModelCallCompleted)
            .Select(item => item.ModelCall ?? throw new InvalidOperationException("Missing model call evidence.")).ToArray();
        Assert.HasCount(bodies.Length, modelCalls);
        Assert.AreEqual(bodies.Length, modelCalls.Select(call => call.Id).Distinct().Count());
        Assert.IsTrue(modelCalls.All(call => call.Succeeded && call.Model == Model));
        AgentExecutionUsage[] usage = hasTwoEffects ? [new(12, 7, 19), new(20, 4, 24), new(30, 2, 32)]
            : [new(12, 7, 19), new(30, 2, 32)];
        CollectionAssert.AreEqual(usage, modelCalls.Select(call => call.Usage).ToArray());
        for (var index = 1; index < bodies.Length; index++)
        {
            var id = modelCalls[index - 1].RequestedToolCallIds.Single();
            Assert.AreEqual(id, modelCalls[index].ReceivedToolCallIds.Last());
            var result = bodies[index].GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
            var callId = JsonSerializer.Deserialize<JsonElement>(result).GetProperty("CallId").GetString()!;
            Assert.AreEqual(id, RuntimeToolCallIdentity.FromModelCallId(callId));
        }
        Assert.AreEqual(finished.Status.TotalTokens, modelCalls.Sum(call => call.Usage.TotalTokens));
        Assert.AreEqual(RuntimeRunState.Succeeded, events.Single(item => item.Kind == RuntimeRunEventKind.RunCompleted).State);
        Assert.HasCount(effectCount, children.Items);
        Assert.IsTrue(children.Items.All(child => child.Value.Status == FlowRunStatus.Succeeded));
        TestContext.WriteLine($"Ollama POST /api/chat x{bodies.Length}, tool results x{children.Items.Count}, usage {finished.Status.InputTokens}/{finished.Status.OutputTokens}/{finished.Status.TotalTokens}, final state {finished.Status.State}");
        if (hasTwoEffects) await CheckFlowUsageAsync(services, http, agent, ct);
    }

    private async Task CheckFlowUsageAsync(IServiceProvider services, HttpClient http, AgentResource agent, CancellationToken ct)
    {
        const string flowName = "poc-metered-flow";
        const string prompt = "poc flow usage input";
        var conversation = LlmConversationBuilder.Conversation().WithPath(OllamaChat).WithProvider(Provider.OLLAMA).WithModel(Model)
            .Turn().WhenLatestMessageContains(prompt).RespondingWith(Usage(8, 3).WithText("metered flow result")).Build();
        await Client.UpsertAsync([.. conversation]);
        var flows = services.GetRequiredService<FlowService>();
        var target = new FlowTargetReference(FlowTargetKind.Agent, agent.Name,
            Namespace: agent.Namespace, ScopeRef: Owner, ResourceUid: agent.Uid);
        await flows.CreateExactAsync(Owner, new(flowName, null, "1.0.0", true, new DirectFlowDefinition(target)), ResourceNamespace.Default, ct);
        await flows.PublishVersionExactAsync(Owner, new FlowId(flowName), "1.0.0", true, ct);
        using var submitted = await http.PostAsJsonAsync($"/api/flows/{flowName}/runs",
            new CreateFlowRunRequest(JsonSerializer.SerializeToElement(new { request = prompt }))
            { ExecutionScopeRef = Owner, DefinitionScopeRef = Owner }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, submitted.StatusCode, await submitted.Content.ReadAsStringAsync(ct));
        var flow = await submitted.Content.ReadFromJsonAsync<FlowRun>(ct);
        Assert.IsNotNull(flow);
        while (!flow.Status.IsTerminal() || (flow.Status == FlowRunStatus.Succeeded && flow.TokenUsage.State != FlowRunTokenUsageState.Final))
        {
            await Task.Delay(50, ct);
            flow = await http.GetFromJsonAsync<FlowRun>($"/api/flowRuns/{flow.Id}?scopeRef={Uri.EscapeDataString(flow.ExecutionScopeRef.Value)}", ct);
            Assert.IsNotNull(flow);
        }
        Assert.AreEqual(FlowRunStatus.Succeeded, flow.Status, JsonSerializer.Serialize(flow.Error));
        var expected = new FlowRunTokenUsageTotal(8, 3, 11, FlowRunTokenUsageCoverage.Complete, 1, 1);
        Assert.AreEqual(expected, flow.TokenUsage.Direct);
        Assert.AreEqual(expected, flow.TokenUsage.Inclusive);
        await Client.VerifyAsync(Match("POST", OllamaChat), VerificationTimes.ExactlyTimes(4));
        TestContext.WriteLine("FlowRun final direct and inclusive usage 8/3/11 from one model call.");
    }

    private static WebApplicationFactory<Program> CreateAuthority(Uri extension) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseEnvironment("Testing")
            .UseSetting("Agentstration:Testing:ApiOnly", "true")
            .UseSetting("Agentstration:Testing:HostedServicesEnabled", "true")
            .UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true")
            .UseSetting("Agentstration:AwpWorkerTrust:Enabled", "true")
            .UseSetting("Agentstration:AwpWorkerTrust:InstanceId", "api-test")
            .UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "false")
            .UseSetting("Agentstration:Runtime:DeferredTools:InitialDispatchDelay", "00:00:02")
            .UseSetting("Agentstration:Extensions:DiscoverOnStartup", "true")
            .UseSetting("Agentstration:Extensions:Agentstration.Extensions.Ollama:Endpoint", extension.AbsoluteUri)
            .UseSetting("Agentstration:Extensions:Agentstration.Extensions.LocalAI:Endpoint", "")
            .UseSetting("Agentstration:Extensions:Agentstration.Extensions.Git:Endpoint", "")
            .UseSetting("Agentstration:Extensions:Agentstration.Extensions.Utilities:Endpoint", "")
            .UseSetting("AI:Provider", "Managed")
            .UseSetting("AI:Endpoint", Endpoint.AbsoluteUri)
            .UseSetting("AI:ApiKey", TestCredential)
            .ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IMasterKeyProvider, EphemeralMasterKey>())));

    private sealed class EphemeralMasterKey : IMasterKeyProvider, IDisposable
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

        public ValueTask<byte[]> GetKeyAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(key.ToArray());
        }

        public void Dispose() => CryptographicOperations.ZeroMemory(key);
    }

    private static async Task CreateModelProfileAsync(HttpClient client, CancellationToken ct)
    {
        using var provider = await client.PostAsJsonAsync("/api/modelproviders", new
        {
            name = ProfileName,
            properties = new
            {
                displayName = "POC Ollama",
                extension = new { name = "ollama-extension", @namespace = "default" },
                contributionId = "ollama",
                valueBindings = Array.Empty<object>(),
                specificationOverrides = new { }
            }
        }, ct);
        Assert.AreEqual(HttpStatusCode.Created, provider.StatusCode, await provider.Content.ReadAsStringAsync(ct));
        using var refresh = await client.PostAsync($"/api/modelproviders/{ProfileName}/models/refresh", null, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, refresh.StatusCode, await refresh.Content.ReadAsStringAsync(ct));
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await poll.WaitForNextTickAsync(ct))
        {
            var status = await client.GetFromJsonAsync<JsonElement>($"/api/modelproviders/{ProfileName}/status", ct);
            if (!status.TryGetProperty("discovery", out var state)) continue;
            var phase = state.GetProperty("state").GetString();
            Assert.AreNotEqual("failed", phase, state.ToString());
            if (phase == "succeeded") break;
        }
        using var profile = await client.PostAsJsonAsync("/api/modelprofiles", new
        {
            name = ProfileName,
            scopeRef = Owner.Value,
            properties = new
            {
                displayName = "POC Ollama",
                provider = new { name = ProfileName, @namespace = "default", scopeRef = Owner.Value },
                model = new { name = Model },
                generation = new { temperature = 0 },
                reasoning = new { mode = ReasoningMode.Disabled },
                output = new { format = 0, strict = false },
                providerOptions = new { },
                secretBindings = Array.Empty<object>()
            }
        }, ct);
        Assert.AreEqual(HttpStatusCode.Created, profile.StatusCode, await profile.Content.ReadAsStringAsync(ct));
    }

    private static async Task<ResourceReference> PublishEchoAsync(IServiceProvider services, bool deferred, CancellationToken ct)
    {
        var schema = JsonSerializer.Deserialize<JsonElement>(
            """{"type":"object","properties":{"message":{"type":"string"}},"required":["message"],"additionalProperties":false}""");
        var flows = services.GetRequiredService<FlowService>();
        await flows.CreateExactAsync(Owner, new(FlowName, null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []),
            Graph: new FlowGraphDefinition
            {
                EntryStep = "input",
                InputSchema = schema,
                OutputSchema = schema,
                Steps =
                [
                    new InputFlowStepDefinition { Name = "input", DisplayName = "Input", Schema = schema },
                    new OutputFlowStepDefinition { Name = "output", DisplayName = "Output", OutputMapping = JsonSerializer.SerializeToElement("${input}") }
                ],
                Transitions = [new FlowTransitionDefinition("input-output", "input", "completed", "output")]
            }), ResourceNamespace.Default, ct);
        await flows.PublishVersionExactAsync(Owner, new FlowId(FlowName), "1.0.0", true, ct);
        var definitions = services.GetRequiredService<ToolDefinitionService>();
        await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = ToolName },
            ScopeRef = Owner,
            Definition = new FlowToolDefinitionProperties
            {
                DisplayName = "POC echo",
                Version = ToolVersion,
                InputSchema = schema,
                OutputSchema = schema,
                Flow = new() { Name = FlowName, Version = ToolVersion, ScopeRef = Owner, UseActiveVersion = false },
                Execution = new() { Mode = deferred ? ToolExecutionMode.Deferred : ToolExecutionMode.Immediate }
            }
        }, null, true, ct);
        var publication = await definitions.PublishAsync(Owner, ToolName, ResourceNamespace.Default, ToolVersion, ct);
        return new(AgentstrationToolProvider.ToolResourceName(publication.Name), Owner);
    }
}
