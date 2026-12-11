using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Schemas;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OllamaSharp;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public Task DeferredKnowledgePublishesAndResumesTheSameRunOnAnotherWorker() =>
        RunDeferredKnowledgeAsync(null);

    [TestMethod]
    public async Task DeferredKnowledgeResumesAfterAuthorityRestart()
    {
        var directory = Directory.CreateTempSubdirectory("agentstration-deferred-restart-");
        try { await RunDeferredKnowledgeAsync(null, directory.FullName); }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task DeferredKnowledgeWithLocalOllama()
    {
        var model = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_DEFERRED_OLLAMA_MODEL");
        if (string.IsNullOrWhiteSpace(model)) Assert.Inconclusive("Set AGENTSTRATION_TEST_DEFERRED_OLLAMA_MODEL to run the local Ollama scenario.");
        await RunDeferredKnowledgeAsync(model);
    }

    private async Task RunDeferredKnowledgeAsync(string? ollamaModel, string? restartDirectory = null)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(ollamaModel is null ? 3 : 4));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe(ollamaModel);
        await using var factory = DeferredKnowledgeFactory(probe, ollamaModel, restartDirectory);
        if (ollamaModel is not null) factory.UseKestrel(0);
        var firstWorker = await StartDeferredKnowledgeWorkerAsync(factory, ollamaModel is not null, ct);
        var firstWorkerStopped = false;
        try
        {
            var input = await PrepareAsync(factory.Services);
            using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(input.Context);
            using var client = factory.CreateClient();
            SelectConsoleContext(client, Owner);
            using var forwarding = ollamaModel is not null
                ? new SwitchableTestTransport(new SocketsHttpHandler(), client.BaseAddress)
                : restartDirectory is not null ? new SwitchableTestTransport(factory.Server.CreateHandler()) : null;
            using var secretClient = forwarding is null ? null : new HttpClient(forwarding, disposeHandler: false);
            await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, secretClient ?? client, Owner, postgres: false);
            var source = await CreateDeferredKnowledgeSourceAsync(factory.Services, input, storage, ct);
            var exposure = await factory.Services.GetRequiredService<KnowledgeSourceToolExposureService>()
                .PublishAsync(source.Id, "1.0.0", false, ct);
            var queryTool = exposure.Value.Operations.Single(operation => operation.Operation == KnowledgeSourceOperation.StructuredQuery).Tool;
            var resources = factory.Services.GetRequiredService<IResourceStore>();
            var tool = (await resources.GetExactAsync<ToolResource>(new(queryTool.ScopeRef!.Value, queryTool.Namespace ?? default,
                ToolResourceKinds.Tool, queryTool.Name), ct))!.Value;
            var pin = new RuntimeDeferredKnowledgeSelection(source.Id.Value, queryTool.ScopeRef.Value.Value, tool.Uid, tool.Generation);
            var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, exposure.Value, queryTool, ct);
            var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();

            async Task<RuntimeRun> SubmitAsync(string name, string snapshot, RuntimeDeferredKnowledgeSelection? selection)
            {
                var args = JsonSerializer.Serialize(new { snapshotId = snapshot, query = new { }, pageSize = 10 });
                using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
                {
                    Agent = new RuntimeAgentReference(agent.Name, agent.Generation) { ScopeRef = Owner, ResourceUid = agent.Uid },
                    ExecutionScopeRef = Owner,
                    Input = new RuntimeRunInput
                    {
                        Messages = [new(RuntimeMessageRole.User,
                            $"Use the assigned query_documents tool exactly once with the following arguments. Then report the returned value.\nCase: {name}\nArguments: {args}")]
                    },
                    Execution = new RuntimeExecutionOptions
                    {
                        Parameters = selection is null ? new Dictionary<string, JsonElement>
                        {
                            ["temperature"] = JsonSerializer.SerializeToElement(0),
                            ["maxOutputTokens"] = JsonSerializer.SerializeToElement(512)
                        }
                            : new Dictionary<string, JsonElement>
                            {
                                ["temperature"] = JsonSerializer.SerializeToElement(0),
                                ["maxOutputTokens"] = JsonSerializer.SerializeToElement(512),
                                [RuntimeDeferredKnowledgeSelection.Parameter] = JsonSerializer.SerializeToElement(selection, JsonSerializerOptions.Web)
                            }
                    }
                }, ct);
                Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
                return (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
            }

            async Task<RuntimeWorkerAssignment> AssignmentAsync(RuntimeRun run) =>
                (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;

            async Task<RuntimeRun> FinishedAsync(RuntimeRun run)
            {
                var current = run;
                while (!current.Status.State.IsTerminal())
                {
                    await Task.Delay(35, ct);
                    current = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
                }
                return current;
            }

            var immediate = await SubmitAsync("immediate", source.Snapshot, null);
            var ordinary = await FinishedAsync(immediate);
            Assert.AreEqual(RuntimeRunState.Succeeded, ordinary.Status.State, JsonSerializer.Serialize(ordinary.Status));
            Assert.AreEqual(42, DocumentValue(probe.Results["immediate"].Value));

            var deferred = await SubmitAsync("deferred", source.Snapshot, pin);
            var waiting = await AssignmentAsync(deferred);
            while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned)
            {
                await Task.Delay(25, ct);
                waiting = await AssignmentAsync(deferred);
            }
            Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State, waiting.CurrentAttempt?.ErrorMessage);
            Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, waiting.CurrentAttempt!.State);
            Assert.IsNotNull(waiting.DeferredTool);
            Assert.IsNull(waiting.DeferredTool.ProtectedResult);
            Assert.IsTrue(waiting.Checkpoints.Single().Payload.ValueKind == JsonValueKind.String);
            Assert.IsFalse(probe.Results.ContainsKey("deferred"));

            var capacity = await SubmitAsync("capacity", source.Snapshot, null);
            Assert.AreEqual(RuntimeRunState.Succeeded, (await FinishedAsync(capacity)).Status.State);
            Assert.AreEqual(waiting.CurrentAttempt.WorkerId, (await AssignmentAsync(capacity)).CurrentAttempt!.WorkerId);
            Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, (await AssignmentAsync(deferred)).State);
            await firstWorker.DisposeAsync();
            firstWorkerStopped = true;

            await using var restarted = restartDirectory is null ? null : DeferredKnowledgeFactory(probe, null, restartDirectory);
            if (restarted is not null)
            {
                await factory.DisposeAsync();
                forwarding!.SwitchTo(restarted.Server.CreateHandler());
                assignments = restarted.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
                runs = restarted.Services.GetRequiredService<IRuntimeRunStore>();
                Assert.AreEqual(waiting.DeferredTool.CheckpointId, (await AssignmentAsync(deferred)).DeferredTool!.CheckpointId);
                Console.WriteLine($"Restarted Agentstration authority with durable Run {deferred.Id} and checkpoint {waiting.DeferredTool.CheckpointId}.");
            }
            await using var otherWorker = await StartDeferredKnowledgeWorkerAsync(restarted ?? factory, ollamaModel is not null, ct);
            var resumed = await FinishedAsync(deferred);
            Assert.AreEqual(RuntimeRunState.Succeeded, resumed.Status.State, JsonSerializer.Serialize(resumed.Status));
            var completed = await AssignmentAsync(deferred);
            Assert.AreEqual(waiting.Id, completed.Id);
            Assert.HasCount(2, completed.Attempts);
            Assert.AreNotEqual(completed.Attempts[0].WorkerId, completed.Attempts[1].WorkerId);
            Assert.IsFalse(completed.Checkpoints.Any(value => value.CheckpointId == waiting.DeferredTool.CheckpointId));
            Assert.IsNotNull(completed.DeferredTool);
            Assert.AreEqual(waiting.DeferredTool.CallId, completed.DeferredTool.CallId);
            Assert.AreEqual(waiting.DeferredTool.CheckpointId, completed.DeferredTool.CheckpointId);
            Assert.IsNull(completed.DeferredTool.ProtectedArguments);
            Assert.IsNull(completed.DeferredTool.ProtectedResult);
            Assert.IsNotEmpty(waiting.ExecutionEvents);
            Assert.IsTrue(waiting.ExecutionEvents.All(before => completed.ExecutionEvents.Any(after => after.EventId == before.EventId)));
            Assert.IsTrue(completed.ExecutionEvents.Any(value => value.Kind == "TurnCompleted"));
            Assert.IsTrue(completed.ExecutionEvents.Any(value => value.Kind == "RunCompleted"));
            var runEvents = await runs.ListEventsExactAsync(deferred.ExecutionScopeRef, deferred.Id, 0, ct);
            Assert.IsTrue(runEvents.Any(value => value.Kind == RuntimeRunEventKind.RunCompleted && value.State == RuntimeRunState.Succeeded));
            Assert.AreEqual(waiting.DeferredTool.CallId, probe.Results["deferred"].CallId);
            Assert.AreEqual(source.Snapshot, probe.Results["deferred"].Value.GetProperty("snapshotId").GetString());
            Assert.AreEqual(source.Snapshot, probe.Results["immediate"].Value.GetProperty("snapshotId").GetString());
            Assert.IsTrue(JsonElement.DeepEquals(probe.Arguments["immediate"], probe.Arguments["deferred"]));
            Assert.AreEqual(DocumentValue(probe.Results["immediate"].Value), DocumentValue(probe.Results["deferred"].Value));
            Assert.IsTrue(JsonElement.DeepEquals(
                probe.Results["immediate"].Value.GetProperty("documentPage").GetProperty("documents"),
                probe.Results["deferred"].Value.GetProperty("documentPage").GetProperty("documents")));
            Console.WriteLine($"Run {deferred.Id}; assignment {completed.Id.Value}; worker {completed.Attempts[0].WorkerId.Value} → " +
                $"{completed.Attempts[1].WorkerId.Value}; attempt {completed.Attempts[0].Id.Value} → {completed.Attempts[1].Id.Value}; " +
                $"Turn {waiting.DeferredTool.TurnId}; CallId {waiting.DeferredTool.CallId}; checkpoint {waiting.DeferredTool.CheckpointId}; value 42");

            if (ollamaModel is null && restartDirectory is null)
            {
                var failedTool = await SubmitAsync("missing-snapshot", "snapshot-not-found", pin);
                Assert.AreEqual(RuntimeRunState.Succeeded, (await FinishedAsync(failedTool)).Status.State);
                Assert.AreEqual("error", probe.Results["missing-snapshot"].Value.GetProperty("state").GetString());
                var unauthorized = await SubmitAsync("invalid-tool-pin", source.Snapshot, pin with { ToolUid = Guid.NewGuid() });
                Assert.AreEqual(RuntimeRunState.Failed, (await FinishedAsync(unauthorized)).Status.State);
                Assert.IsNull((await AssignmentAsync(unauthorized)).DeferredTool);
                Assert.IsFalse(probe.Results.ContainsKey("invalid-tool-pin"));
                var invalidLot = await SubmitAsync("unsupported-lot", source.Snapshot, pin);
                Assert.AreEqual(RuntimeRunState.Failed, (await FinishedAsync(invalidLot)).Status.State);
                Assert.IsNull((await AssignmentAsync(invalidLot)).DeferredTool);
                Assert.IsFalse(probe.Results.ContainsKey("unsupported-lot"));
            }
        }
        finally
        {
            if (!firstWorkerStopped) await firstWorker.DisposeAsync();
        }
    }

    private static WebApplicationFactory<Program> DeferredKnowledgeFactory(DeferredKnowledgeProbe probe, string? ollamaModel,
        string? restartDirectory) => Factory().WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
        builder.UseSetting("Agentstration:RuntimeWorker:DeferredKnowledge:Enabled", "true");
        builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost");
        builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(probe)));
        if (restartDirectory is null)
        {
            builder.UseSetting("Agentstration:RuntimeWorker:DeferredKnowledge:TestDelay", ollamaModel is null ? "00:00:06" : "00:00:20");
            return;
        }

        // Use the ordinary durable host configuration for restart rather than the isolated Testing stores.
        builder.UseEnvironment("Development")
            .UseSetting("Agentstration:Authentication:Mode", "Development")
            .UseSetting("Data:Directory", restartDirectory)
            .UseSetting("ConnectionStrings:Identity", "Data Source=" + Path.Combine(restartDirectory, "identity.db"))
            .UseSetting("Data:ControlPlanePath", Path.Combine(restartDirectory, "control-plane.db"))
            .UseSetting("Data:WorkPlanePath", Path.Combine(restartDirectory, "work-plane.db"))
            .UseSetting("Data:FlowPath", Path.Combine(restartDirectory, "flow-plane.db"))
            .UseSetting("Data:RuntimePath", Path.Combine(restartDirectory, "runtime-plane.db"))
            .UseSetting("Agentstration:Authentication:DataProtectionKeysPath", Path.Combine(restartDirectory, "keys"));
        builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton(new RuntimeDeferredKnowledgeOptions
        {
            Enabled = true,
            TestDelay = TimeSpan.FromSeconds(15)
        })));
    });

    private sealed class SwitchableTestTransport(HttpMessageHandler initial, Uri? localAuthority = null) : HttpMessageHandler
    {
        private HttpMessageInvoker transport = new(initial);

        public void SwitchTo(HttpMessageHandler next) => Interlocked.Exchange(ref transport, new HttpMessageInvoker(next)).Dispose();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (localAuthority is not null)
                request.RequestUri = new Uri(localAuthority, request.RequestUri!.PathAndQuery);
            return Volatile.Read(ref transport).SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) transport.Dispose();
            base.Dispose(disposing);
        }
    }

    private static async Task<IAsyncDisposable> StartDeferredKnowledgeWorkerAsync(WebApplicationFactory<Program> factory,
        bool separateProcess, CancellationToken ct) => separateProcess
        ? await DeferredKnowledgeProcessWorker.StartAsync(factory, ct)
        : await AwpTestWorker.StartAsync(factory);

    private static async Task<(KnowledgeSourceId Id, string Snapshot)> CreateDeferredKnowledgeSourceAsync(IServiceProvider services,
        Fixture input, StructuredStorageFixture storage, CancellationToken ct)
    {
        var draft = Source("deferred-structured-input", input, JsonSerializer.SerializeToElement(new { dataset = "structured" }));
        var dataSource = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(draft, ct);
        var contract = DataContracts.Declared(StructuredStorageFixture.Schema, "deferred-structured-record", "application/json")!;
        var normalize = await PublishAsync(services, "deferred-structured-normalize", KnowledgeFlowContracts.ArtifactTransformation,
            JsonSerializer.SerializeToElement(new
            {
                artifacts = new[]
                {
                    new
                    {
                        artifactId = "answer", kind = "inline", disposition = "publishable", mediaType = "application/json",
                        dataContract = contract, contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"status":"ready","value":42}"""))
                    }
                }
            }));
        var source = await services.GetRequiredService<KnowledgeSourceManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            ScopeRef = Owner,
            Metadata = new() { Name = "deferred-structured-knowledge" },
            Definition = new()
            {
                DisplayName = "Deferred structured knowledge",
                Output = new(storage.Reference, new(Write: true)) { DocumentCollectionUid = storage.Collection },
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new() { Name = "json", DataSource = new(dataSource.Value.Name, Owner), RefreshIfNecessary = true,
                    MaximumAge = TimeSpan.FromHours(1), TransformationFlow = new()
                    {
                        Name = normalize.Flow.Name, ScopeRef = Owner, Version = normalize.Version, UseActiveVersion = false
                    } }]
            }
        }, ct);
        var id = new KnowledgeSourceId(source.Value.Name, ScopeRef: Owner);
        var access = services.GetRequiredService<KnowledgeAccessService>();
        var profile = (await access.DescribeDocumentsAsync(id, null, ct)).QueryProfiles.Single();
        var query = new KnowledgeDocumentQueryRequest { Profile = profile, Query = Empty, PageSize = 10 };
        var first = await AwaitNativeAsync(await access.QueryDocumentsAsync(id, query, ct),
            pending => access.QueryDocumentsAsync(id, query with { PreparationId = pending.PreparationId }, ct));
        Assert.AreEqual("ready", first.State);
        return (id, first.SnapshotId!);
    }

    private static async Task<AgentResource> CreateDeferredKnowledgeAgentAsync(IServiceProvider services,
        KnowledgeSourceToolExposureResource exposure, ResourceReference queryTool, CancellationToken ct)
    {
        var agents = services.GetRequiredService<AgentManagementService>();
        var agent = await agents.PutAgentAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "deferred-knowledge-reader" },
            ScopeRef = Owner,
            Definition = new AgentProperties
            {
                DisplayName = "Deferred Knowledge reader",
                Instructions = "Use the assigned structured Knowledge tool and report its result.",
                ModelProfile = new("reasoning-default", Owner),
                RuntimeProfile = new("maf-builtin", Owner),
                ToolSets = [new() { ToolSet = exposure.ToolSet, Version = exposure.ToolSetVersion, Members = [queryTool.Name] }]
            }
        }, null, true, ct);
        await agents.EnsureExecutionRevisionAsync(agent.Value.Namespace, agent.Value.Name, Owner, agent.Value.Generation, ct);
        return agent.Value;
    }

    private static int DocumentValue(JsonElement value) =>
        value.GetProperty("documentPage").GetProperty("documents")[0].GetProperty("value").GetProperty("value").GetInt32();

    private sealed class DeferredKnowledgeProbe(string? model) : IChatClientResolver, IChatClient
    {
        private readonly IChatClient? ollama = model is null ? null : new OllamaApiClient(new Uri("http://127.0.0.1:11434"), model);
        public ConcurrentDictionary<string, (string CallId, JsonElement Value)> Results { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, JsonElement> Arguments { get; } = new(StringComparer.Ordinal);

        public ValueTask<IChatClient> ResolveAsync(string name, CancellationToken ct = default) => ValueTask.FromResult<IChatClient>(this);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var history = messages.ToArray();
            var input = history.First(message => message.Role == ChatRole.User).Text;
            var lines = input.Split('\n');
            var testCase = lines.Single(line => line.StartsWith("Case: ", StringComparison.Ordinal))[6..].Trim();
            if (testCase == "capacity")
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Capacity probe completed")) { FinishReason = ChatFinishReason.Stop };
            var result = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>().SingleOrDefault();
            if (result is not null)
                Results.TryAdd(testCase, (result.CallId, JsonSerializer.SerializeToElement(result.Result)));
            if (ollama is not null)
            {
                var response = await ollama.GetResponseAsync(history, options, ct);
                var emitted = response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().FirstOrDefault();
                if (emitted is not null) Arguments.TryAdd(testCase, JsonSerializer.SerializeToElement(emitted.Arguments));
                return response;
            }
            if (result is not null)
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Received the governed Knowledge result")) { FinishReason = ChatFinishReason.Stop };
            var tool = options!.Tools!.OfType<AIFunctionDeclaration>().Single();
            var arguments = lines.Single(line => line.StartsWith("Arguments: ", StringComparison.Ordinal))[11..];
            var inputArguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments);
            Arguments.TryAdd(testCase, JsonSerializer.SerializeToElement(inputArguments));
            List<AIContent> calls = [new FunctionCallContent("knowledge-" + testCase, tool.Name, inputArguments)];
            if (testCase == "unsupported-lot")
                calls.Add(new FunctionCallContent("knowledge-second", tool.Name, inputArguments));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, calls)) { FinishReason = ChatFinishReason.ToolCalls };
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();

        public object? GetService(Type type, object? key = null) => type.IsInstanceOfType(this) ? this : null;
        public void Dispose() => ollama?.Dispose();
    }
}
