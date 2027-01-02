using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Awp.Abstractions;
using Agentstration.DataSources;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
    public async Task DeferredKnowledgeApprovalSurvivesAuthorityRestart()
    {
        var directory = Directory.CreateTempSubdirectory("agentstration-deferred-approval-");
        try { await RunDeferredKnowledgeAsync(null, directory.FullName, requiresApproval: true); }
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
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_DEFERRED_OLLAMA_AEP")))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_DEFERRED_OLLAMA_MODEL and AGENTSTRATION_TEST_DEFERRED_OLLAMA_AEP to run the local Ollama AEP scenario.");
        await RunDeferredKnowledgeAsync(model);
    }

    private async Task RunDeferredKnowledgeAsync(string? ollamaModel, string? restartDirectory = null, bool requiresApproval = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(ollamaModel is null ? 3 : 10));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe();
        await using var factory = DeferredKnowledgeFactory(probe, ollamaModel, restartDirectory);
        if (ollamaModel is not null) factory.UseKestrel(0);
        var firstOrigin = new AwpOriginProbe();
        var resumedOrigin = new AwpOriginProbe();
        var firstWorker = await StartDeferredKnowledgeWorkerAsync(factory, ollamaModel is not null, firstOrigin.Intercept, ct);
        var firstWorkerStopped = false;
        try
        {
            var input = await PrepareAsync(factory.Services);
            using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(input.Context);
            using var client = factory.CreateClient();
            SelectConsoleContext(client, Owner);
            if (ollamaModel is not null) await CreateOllamaModelProfileAsync(client, ollamaModel, ct);
            using var forwarding = ollamaModel is not null
                ? new SwitchableTestTransport(new SocketsHttpHandler(), client.BaseAddress)
                : restartDirectory is not null ? new SwitchableTestTransport(factory.Server.CreateHandler()) : null;
            using var secretClient = forwarding is null ? null : new HttpClient(forwarding, disposeHandler: false);
            await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, secretClient ?? client, Owner,
                postgres: false, legacyCollections: false);
            var source = await CreateDeferredKnowledgeSourceAsync(factory.Services, input, storage, ct);
            var exposure = await factory.Services.GetRequiredService<KnowledgeSourceToolExposureService>()
                .PublishAsync(source.Id, "1.0.0", requiresApproval, ct);
            var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
            var operation = exposure.Value.Operations.Single(value => value.Operation == KnowledgeSourceOperation.StructuredQuery);
            var deferredTool = operation.Tool;
            var toolOwner = deferredTool.ScopeRef!.Value;
            var toolNamespace = deferredTool.Namespace ?? default;
            var originalVersion = (await definitions.GetPublicationAsync(operation.CallableName!, toolNamespace, toolOwner, ct))!.Value;
            Assert.AreEqual(ToolExecutionMode.Deferred, originalVersion.Definition.Execution.Mode);
            var draft = (await definitions.GetExactAsync(originalVersion.DefinitionName, toolNamespace, toolOwner, ct))!;
            await definitions.PutAsync(draft.Value with
            {
                Definition = draft.Value.Definition with
                {
                    Version = "1.1.0",
                    Publish = false,
                    RequiresApproval = false,
                    Execution = new() { Mode = ToolExecutionMode.Immediate }
                }
            }, draft.ETag, false, ct);
            var immediateVersion = await definitions.PublishAsync(toolOwner, draft.Value.Name, toolNamespace, "1.1.0", ct);
            var immediateTool = new ResourceReference(AgentstrationToolProvider.ToolResourceName(immediateVersion.Name), toolOwner, toolNamespace);
            var immediateAgent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "immediate-knowledge-reader", [immediateTool], ct, ollamaModel is not null);
            var deferredAgent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "deferred-knowledge-reader", [deferredTool], ct, ollamaModel is not null);
            var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();

            async Task<RuntimeRun> SubmitAsync(string name, string snapshot, AgentResource agent)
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
                        TimeoutSeconds = ollamaModel is null ? new RuntimeExecutionOptions().TimeoutSeconds : 300,
                        Parameters = new Dictionary<string, JsonElement>
                        {
                            ["temperature"] = JsonSerializer.SerializeToElement(0),
                            ["maxOutputTokens"] = JsonSerializer.SerializeToElement(ollamaModel is null ? 512 : 192)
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

            var immediate = await SubmitAsync("immediate", source.Snapshot, immediateAgent);
            var ordinary = await FinishedAsync(immediate);
            Assert.AreEqual(RuntimeRunState.Succeeded, ordinary.Status.State, JsonSerializer.Serialize(ordinary.Status));
            Assert.AreEqual(42, DocumentValue(probe.Results["immediate"].Value));

            var deferred = await SubmitAsync("deferred", source.Snapshot, deferredAgent);
            var waiting = await AssignmentAsync(deferred);
            while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned)
            {
                await Task.Delay(25, ct);
                waiting = await AssignmentAsync(deferred);
            }
            Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State, waiting.CurrentAttempt?.ErrorMessage);
            Assert.AreEqual(RuntimeRunState.WaitingForTool, (await runs.GetExactAsync(deferred.ExecutionScopeRef, deferred.Id, ct))?.Value.Status.State);
            Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, waiting.CurrentAttempt!.State);
            Assert.IsNotNull(waiting.DeferredBatch);
            Assert.IsNull(waiting.DeferredBatch!.Calls.Single().ProtectedResult);
            Assert.IsTrue(waiting.Checkpoints.Single().Payload.ValueKind == JsonValueKind.String);
            Assert.IsFalse(probe.Results.ContainsKey("deferred"));

            if (ollamaModel is null)
            {
                var capacity = await SubmitAsync("capacity", source.Snapshot, immediateAgent);
                Assert.AreEqual(RuntimeRunState.Succeeded, (await FinishedAsync(capacity)).Status.State);
                Assert.AreEqual(waiting.CurrentAttempt.WorkerId, (await AssignmentAsync(capacity)).CurrentAttempt!.WorkerId);
                Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, (await AssignmentAsync(deferred)).State);
            }
            await firstWorker.DisposeAsync();
            firstWorkerStopped = true;

            await using var restarted = restartDirectory is null ? null : DeferredKnowledgeFactory(probe, null, restartDirectory);
            if (restarted is not null)
            {
                await factory.DisposeAsync();
                forwarding!.SwitchTo(restarted.Server.CreateHandler());
                assignments = restarted.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
                runs = restarted.Services.GetRequiredService<IRuntimeRunStore>();
                Assert.AreEqual(waiting.DeferredBatch.CheckpointId, (await AssignmentAsync(deferred)).DeferredBatch!.CheckpointId);
                Console.WriteLine($"Restarted Agentstration authority with durable Run {deferred.Id} and checkpoint {waiting.DeferredBatch.CheckpointId}.");
            }
            if (requiresApproval)
            {
                Assert.IsNotNull(restarted);
                using var approvalsClient = restarted.CreateClient();
                SelectConsoleContext(approvalsClient, Owner);
                var inputsUri = $"/api/runtime/runs/{deferred.Id}/inputs";
                var inputs = await approvalsClient.GetFromJsonAsync<RuntimeToolApprovalInput[]>(inputsUri, ct);
                var approval = inputs!.Single();
                Assert.AreEqual(waiting.DeferredBatch!.Calls.Single().Id, approval.Id);
                Assert.IsNull(approval.Decision);
                Assert.IsFalse(probe.Results.ContainsKey("deferred"));
                for (var index = 0; index < 2; index++)
                {
                    using var answer = await approvalsClient.PostAsJsonAsync($"{inputsUri}/{approval.Id}/response", new { value = true }, ct);
                    Assert.AreEqual(HttpStatusCode.Accepted, answer.StatusCode, await answer.Content.ReadAsStringAsync(ct));
                }
                using var conflicting = await approvalsClient.PostAsJsonAsync($"{inputsUri}/{approval.Id}/response", new { value = false }, ct);
                Assert.AreEqual(HttpStatusCode.Conflict, conflicting.StatusCode, await conflicting.Content.ReadAsStringAsync(ct));
            }
            await using var otherWorker = await StartDeferredKnowledgeWorkerAsync(restarted ?? factory, ollamaModel is not null,
                resumedOrigin.Intercept, ct);
            var resumed = await FinishedAsync(deferred);
            Assert.AreEqual(RuntimeRunState.Succeeded, resumed.Status.State, JsonSerializer.Serialize(resumed.Status));
            if (ollamaModel is null)
            {
                firstOrigin.AssertMatches(deferred.Id, resumed.Properties.VerifiedOrigin);
                resumedOrigin.AssertMatches(deferred.Id, resumed.Properties.VerifiedOrigin);
            }
            var completed = await AssignmentAsync(deferred);
            Assert.AreEqual(waiting.Id, completed.Id);
            Assert.HasCount(2, completed.Attempts);
            Assert.AreNotEqual(completed.Attempts[0].WorkerId, completed.Attempts[1].WorkerId);
            Assert.AreNotEqual(completed.Attempts[0].Id, completed.Attempts[1].Id);
            Assert.IsTrue(completed.Attempts[1].FencingGeneration > completed.Attempts[0].FencingGeneration);
            Assert.AreEqual(waiting.ExecutionMaterialDigest, completed.ExecutionMaterialDigest);
            Assert.AreEqual(deferred.Status.CreatedAt.AddSeconds(deferred.Properties.Execution.TimeoutSeconds), completed.RunDeadline);
            Assert.HasCount(2, completed.Turns);
            Assert.AreEqual(waiting.Turns.Single().Id, completed.Turns[0].Id);
            Assert.AreNotEqual(completed.Turns[0].Id, completed.Turns[1].Id);
            Assert.AreNotEqual(completed.Turns[0].AttemptId, completed.Turns[1].AttemptId);
            Assert.IsTrue(waiting.DeferredBatch.Calls.Single().ReplaySafe);
            Assert.IsFalse(completed.Checkpoints.Any(value => value.CheckpointId == waiting.DeferredBatch.CheckpointId));
            Assert.IsNotNull(completed.DeferredBatch);
            Assert.AreEqual(waiting.DeferredBatch!.Calls.Single().CallId, completed.DeferredBatch!.Calls.Single().CallId);
            Assert.AreEqual(waiting.DeferredBatch.CheckpointId, completed.DeferredBatch.CheckpointId);
            Assert.IsNull(completed.DeferredBatch!.Calls.Single().ProtectedArguments);
            Assert.IsNull(completed.DeferredBatch!.Calls.Single().ProtectedResult);
            Assert.IsNotEmpty(waiting.ExecutionEvents);
            Assert.IsTrue(waiting.ExecutionEvents.All(before => completed.ExecutionEvents.Any(after => after.EventId == before.EventId)));
            Assert.IsTrue(completed.ExecutionEvents.Any(value => value.Kind == "TurnCompleted"));
            Assert.IsTrue(completed.ExecutionEvents.Any(value => value.Kind == "RunCompleted"));
            var runEvents = await runs.ListEventsExactAsync(deferred.ExecutionScopeRef, deferred.Id, 0, ct);
            Assert.IsTrue(runEvents.Any(value => value.Kind == RuntimeRunEventKind.RunCompleted && value.State == RuntimeRunState.Succeeded));
            var deferredEvents = runEvents.Where(value => value.DeferredTool?.BatchId == waiting.DeferredBatch!.Id).ToArray();
            var work = waiting.DeferredBatch.Calls.Single();
            var modelToolCallId = RuntimeToolCallIdentity.FromModelCallId(work.CallId);
            var tracedCall = runEvents.Single(entry => entry.Kind == RuntimeRunEventKind.ToolCallCompleted
                && entry.ToolCall?.Id == work.Id.ToString("D"));
            Assert.AreEqual(modelToolCallId, tracedCall.ToolCall!.ModelToolCallId);
            Assert.IsTrue(runEvents.Any(entry => entry.Sequence < tracedCall.Sequence
                && entry.ModelCall?.RequestedToolCallIds.Contains(modelToolCallId) == true));
            Assert.IsTrue(runEvents.Any(entry => entry.Sequence > tracedCall.Sequence
                && entry.ModelCall?.ReceivedToolCallIds.Contains(modelToolCallId) == true));
            Assert.HasCount(3, deferredEvents);
            Assert.AreEqual(RuntimeRunState.WaitingForTool, deferredEvents[0].State);
            Assert.AreEqual(1, deferredEvents[1].DeferredTool!.CallNumber);
            Assert.IsNull(deferredEvents[1].DeferredTool!.ErrorCode);
            Assert.AreEqual(RuntimeRunState.Running, deferredEvents[2].State);
            Assert.AreEqual(2, deferredEvents[2].DeferredTool!.AssignmentAttempt);
            Assert.IsTrue(deferredEvents.All(value => value.ToolCall is null && value.Content is null));
            Assert.AreEqual(waiting.DeferredBatch!.Calls.Single().CallId, probe.Results["deferred"].CallId);
            Assert.AreEqual(source.Snapshot, probe.Results["deferred"].Value.GetProperty("snapshotId").GetString());
            Assert.AreEqual(source.Snapshot, probe.Results["immediate"].Value.GetProperty("snapshotId").GetString());
            if (ollamaModel is null)
                Assert.IsTrue(JsonElement.DeepEquals(probe.Arguments["immediate"], probe.Arguments["deferred"]));
            Assert.AreEqual(DocumentValue(probe.Results["immediate"].Value), DocumentValue(probe.Results["deferred"].Value));
            Assert.IsTrue(JsonElement.DeepEquals(
                probe.Results["immediate"].Value.GetProperty("documentPage").GetProperty("documents"),
                probe.Results["deferred"].Value.GetProperty("documentPage").GetProperty("documents")));
            Console.WriteLine($"Run {deferred.Id}; assignment {completed.Id.Value}; worker {completed.Attempts[0].WorkerId.Value} → " +
                $"{completed.Attempts[1].WorkerId.Value}; attempt {completed.Attempts[0].Id.Value} → {completed.Attempts[1].Id.Value}; " +
                $"Turn {waiting.DeferredBatch!.Calls.Single().TurnId}; CallId {waiting.DeferredBatch!.Calls.Single().CallId}; checkpoint {waiting.DeferredBatch.CheckpointId}; value 42");

            if (ollamaModel is null && restartDirectory is null)
            {
                var batchAgent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "batch-knowledge-reader",
                    [immediateTool, deferredTool], ct);
                var batch = await SubmitAsync("batch", source.Snapshot, batchAgent);
                var batchRun = await FinishedAsync(batch);
                Assert.AreEqual(RuntimeRunState.Succeeded, batchRun.Status.State, JsonSerializer.Serialize(batchRun.Status));
                var batchAssignment = await AssignmentAsync(batch);
                Assert.HasCount(3, batchAssignment.Attempts);
                Assert.AreEqual("batch-last", probe.Results["batch"].CallId);

                var failedTool = await SubmitAsync("missing-snapshot", "snapshot-not-found", deferredAgent);
                Assert.AreEqual(RuntimeRunState.Succeeded, (await FinishedAsync(failedTool)).Status.State);
                Assert.AreEqual("error", probe.Results["missing-snapshot"].Value.GetProperty("state").GetString());
                var invalidLot = await SubmitAsync("unsupported-lot", source.Snapshot, deferredAgent);
                Assert.AreEqual(RuntimeRunState.Failed, (await FinishedAsync(invalidLot)).Status.State);
                Assert.IsNull((await AssignmentAsync(invalidLot)).DeferredBatch);
                Assert.IsFalse(probe.Results.ContainsKey("unsupported-lot"));

                var cancelled = await SubmitAsync("cancelled", source.Snapshot, deferredAgent);
                var suspended = await AssignmentAsync(cancelled);
                while (suspended.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned)
                {
                    await Task.Delay(25, ct);
                    suspended = await AssignmentAsync(cancelled);
                }
                Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, suspended.State);
                for (var index = 0; index < 2; index++)
                {
                    using var response = await client.PostAsync($"/api/runtime/runs/{cancelled.Id}/cancel", null, ct);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
                }
                var cancelledAssignment = await AssignmentAsync(cancelled);
                Assert.AreEqual(RuntimeAssignmentState.Cancelled, cancelledAssignment.State);
                Assert.HasCount(1, cancelledAssignment.Attempts);
                var cancelledEvents = await runs.ListEventsExactAsync(cancelled.ExecutionScopeRef, cancelled.Id, 0, ct);
                Assert.HasCount(1, cancelledEvents.Where(value => value.Kind == RuntimeRunEventKind.RunCompleted && value.State == RuntimeRunState.Cancelled));
                Assert.IsNull(cancelledAssignment.DeferredBatch!.Next!.ProtectedArguments);
            }
        }
        finally
        {
            if (!firstWorkerStopped) await firstWorker.DisposeAsync();
        }
    }

    private static WebApplicationFactory<Program> DeferredKnowledgeFactory(DeferredKnowledgeProbe probe, string? ollamaModel,
        string? restartDirectory, IChatClientResolver? deterministic = null,
        RuntimeDeferredToolOptions? deferredToolOptions = null) => Factory().WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
        builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost");
        if (ollamaModel is not null)
        {
            var endpoint = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_DEFERRED_OLLAMA_AEP");
            builder.UseSetting("ConnectionStrings:ollama-extension", $"Endpoint={endpoint}");
            builder.UseSetting("Agentstration:Extensions:Agentstration.Extensions.Ollama:Endpoint", endpoint);
        }
        builder.ConfigureServices(services =>
        {
            if (ollamaModel is null)
                services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(deterministic ?? probe));
            else
            {
                services.RemoveAll<IModelProviderDiscovery>();
                services.RemoveAll<IModelProviderCapabilitiesResolver>();
                services.RemoveAll<IExtensionInspector>();
                services.AddSingleton<IModelProviderDiscovery>(provider => provider.GetRequiredService<AepModelProvider>());
                services.AddSingleton<IModelProviderCapabilitiesResolver>(provider => provider.GetRequiredService<AepModelProvider>());
                services.AddSingleton<IExtensionInspector>(provider => provider.GetRequiredService<AepModelProvider>());
                services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(provider =>
                    new ObservedOllamaResolver(ActivatorUtilities.CreateInstance<ChatClientResolver>(provider), probe)));
            }
            services.Replace(ServiceDescriptor.Singleton((deferredToolOptions ?? new()) with
            {
                InitialDispatchDelay = TimeSpan.FromSeconds(restartDirectory is not null ? 15 : ollamaModel is not null ? 20 : 6)
            }));
        });
        if (restartDirectory is null) return;

        builder.UseSetting("Data:Directory", restartDirectory)

            .UseSetting("ConnectionStrings:Identity", "Data Source=" + Path.Combine(restartDirectory, "identity.db"))
            .UseSetting("Data:ControlPlanePath", Path.Combine(restartDirectory, "control-plane.db"))
            .UseSetting("Data:WorkPlanePath", Path.Combine(restartDirectory, "work-plane.db"))
            .UseSetting("Data:FlowPath", Path.Combine(restartDirectory, "flow-plane.db"))
            .UseSetting("Data:RuntimePath", Path.Combine(restartDirectory, "runtime-plane.db"))
            .UseSetting("Agentstration:Authentication:DataProtectionKeysPath", Path.Combine(restartDirectory, "keys"));
    });

    private static async Task CreateOllamaModelProfileAsync(HttpClient client, string model, CancellationToken cancellationToken)
    {
        const string providerName = "deferred-ollama";
        using var provider = await client.PostAsJsonAsync("/api/modelproviders", new
        {
            name = providerName,
            properties = new
            {
                displayName = "Deferred Tool Ollama",
                extension = new { name = "ollama-extension", @namespace = "default" },
                contributionId = "ollama",
                valueBindings = Array.Empty<object>(),
                specificationOverrides = new { }
            }
        }, cancellationToken);
        Assert.AreEqual(HttpStatusCode.Created, provider.StatusCode, await provider.Content.ReadAsStringAsync(cancellationToken));
        using var discovery = await client.PostAsync($"/api/modelproviders/{providerName}/models/refresh", null, cancellationToken);
        Assert.AreEqual(HttpStatusCode.Accepted, discovery.StatusCode, await discovery.Content.ReadAsStringAsync(cancellationToken));
        while (true)
        {
            var status = await client.GetFromJsonAsync<JsonElement>($"/api/modelproviders/{providerName}/status", cancellationToken);
            if (status.TryGetProperty("discovery", out var state) && state.TryGetProperty("state", out var value))
            {
                Assert.AreNotEqual("failed", value.GetString(), state.ToString());
                if (value.GetString() == "succeeded") break;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
        using var profile = await client.PostAsJsonAsync("/api/modelprofiles", new
        {
            name = "deferred-ollama",
            scopeRef = Owner.Value,
            properties = new
            {
                displayName = "Deferred Tool Ollama",
                provider = new { name = providerName, @namespace = "default", scopeRef = Owner.Value },
                model = new { name = model },
                generation = new { temperature = 0 },
                reasoning = new { mode = ReasoningMode.Disabled },
                output = new { format = 0, strict = false },
                providerOptions = new { },
                secretBindings = Array.Empty<object>()
            }
        }, cancellationToken);
        Assert.AreEqual(HttpStatusCode.Created, profile.StatusCode, await profile.Content.ReadAsStringAsync(cancellationToken));
    }

    private sealed class ObservedOllamaResolver(IChatClientResolver inner, DeferredKnowledgeProbe probe) : IChatClientResolver
    {
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ResolveAsync(Owner, ResourceNamespace.Default, modelProfileName, cancellationToken);

        public async ValueTask<IChatClient> ResolveAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace,
            string modelProfileName, CancellationToken cancellationToken = default) =>
            new ObservedOllamaClient(await inner.ResolveAsync(scopeRef, @namespace, modelProfileName, cancellationToken), probe);
    }

    private sealed class ObservedOllamaClient(IChatClient inner, DeferredKnowledgeProbe probe) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var history = messages.ToArray();
            var testCase = DeferredKnowledgeProbe.ReadCase(history);
            DeferredKnowledgeProbe.ObserveToolResult(probe, testCase, history);
            return await base.GetResponseAsync(history, options, cancellationToken);
        }
    }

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
        bool separateProcess, Func<HttpMessageHandler, HttpMessageHandler> configureTransport, CancellationToken ct) => separateProcess
        ? await DeferredKnowledgeProcessWorker.StartAsync(factory, ct)
        : await AwpTestWorker.StartAsync(factory, configureTransport, scenarioDeadline: ct);

    private sealed class AwpOriginProbe
    {
        private readonly ConcurrentDictionary<string, AwpExecutionOrigin> origins = new(StringComparer.Ordinal);

        public HttpMessageHandler Intercept(HttpMessageHandler inner) => new MaterialTransport(inner, origins);

        public void AssertMatches(string runId, ExecutionOriginEvidence? expected)
        {
            Assert.IsNotNull(expected);
            Assert.IsTrue(origins.TryGetValue(runId, out var actual), "The authenticated Worker did not receive any origin for this Run.");
            Assert.AreEqual(expected.Identity.Kind.ToString(), actual.InitiatorIdentity.Kind.ToString());
            Assert.AreEqual(expected.Identity.Uid, actual.InitiatorIdentity.Uid);
            Assert.AreEqual(expected.Occurrence.Kind.ToString(), actual.InitiatorRun.Kind.ToString());
            Assert.AreEqual(expected.Occurrence.Uid, actual.InitiatorRun.Uid);
        }

        private sealed class MaterialTransport(HttpMessageHandler inner, ConcurrentDictionary<string, AwpExecutionOrigin> origins)
            : DelegatingHandler(inner)
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var response = await base.SendAsync(request, ct);
                if (response.IsSuccessStatusCode && request.RequestUri?.AbsolutePath == AwpProtocol.ExecutionMaterialPath)
                {
                    var json = await response.Content.ReadAsStringAsync(ct);
                    var envelope = JsonSerializer.Deserialize<AwpEnvelope<AwpGetExecutionMaterialResponse>>(json, AwpProtocol.JsonOptions);
                    if (envelope?.Payload.Material is { Origin: { } origin } material)
                        origins[material.RunId] = origin;
                }
                return response;
            }
        }
    }

    private static async Task<(ProjectionId Id, string Snapshot)> CreateDeferredKnowledgeSourceAsync(IServiceProvider services,
        Fixture input, StructuredStorageFixture storage, CancellationToken ct, bool paginated = false)
    {
        var id = await CreateUnpreparedKnowledgeSourceAsync(services, input, storage, ct, paginated);
        var access = services.GetRequiredService<KnowledgeAccessService>();
        var profile = (await access.DescribeDocumentsAsync(id, null, ct)).QueryProfiles.Single();
        var query = new KnowledgeDocumentQueryRequest { Profile = profile, Query = Empty, PageSize = 10 };
        var first = await AwaitNativeAsync(await access.QueryDocumentsAsync(id, query, ct),
            pending => access.QueryDocumentsAsync(id, query with { PreparationId = pending.PreparationId }, ct));
        Assert.AreEqual("ready", first.State);
        if (paginated) Assert.AreEqual(2, first.DocumentPage?.Documents.Count);
        return (id, first.SnapshotId!);
    }

    private static async Task<ProjectionId> CreateUnpreparedKnowledgeSourceAsync(IServiceProvider services,
        Fixture input, StructuredStorageFixture storage, CancellationToken ct, bool paginated = false)
    {
        var draft = Source("deferred-structured-input", input, JsonSerializer.SerializeToElement(new { dataset = "structured" }));
        var dataSource = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(draft, ct);
        var record = StructuredStorageFixture.Json("""
            {"type":"object","properties":{"status":{"type":"string"},"value":{"type":"integer"}},"required":["status","value"],"additionalProperties":false}
            """);
        var schema = paginated ? JsonSerializer.SerializeToElement(new { type = "array", items = record }) : StructuredStorageFixture.Schema;
        var design = await storage.AdoptAsync(services, Owner, "deferred-knowledge-space",
            StructuredStorageFixture.InlineSchema(schema), ["status", "value"]);
        var normalize = await PublishAsync(services, "deferred-structured-normalize", KnowledgeFlowContracts.ArtifactTransformation,
            JsonSerializer.SerializeToElement(new
            {
                artifacts = new[] { new
                {
                    artifactId = "answer",
                    kind = "inline",
                    disposition = "publishable",
                    mediaType = "application/json",
                    recordContract = paginated ? Agentstration.Schemas.DataContracts.Declared(record, "answer-records", "application/json") : null,
                    contentBase64 = Convert.ToBase64String(paginated
                        ? JsonSerializer.SerializeToUtf8Bytes(new[] { 42, 43 }.Select(value => new { status = "ready", value }))
                        : JsonSerializer.SerializeToUtf8Bytes(new { status = "ready", value = 42 }))
                } }
            }));
        var source = await services.GetRequiredService<ProjectionCompositionService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.Projection,
            ScopeRef = Owner,
            Metadata = new() { Name = "deferred-structured-knowledge" },
            Definition = new()
            {
                DisplayName = "Deferred structured knowledge",
                StructuredOutput = design,
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new() { Name = "json", DataSource = new(dataSource.Value.Name, Owner), RefreshIfNecessary = true,
                    MaximumAge = TimeSpan.FromHours(1), TransformationFlow = new()
                    {
                        Name = normalize.Flow.Name, ScopeRef = Owner, Version = normalize.Version, UseActiveVersion = false
                    } }]
            }
        }, ct);
        return new ProjectionId(source.Value.Name, ScopeRef: Owner);
    }

    private static async Task<AgentResource> CreateDeferredKnowledgeAgentAsync(IServiceProvider services,
        string agentName, IReadOnlyList<ResourceReference> queryTools, CancellationToken ct, bool useOllama = false, ResourceScopeRef? owner = null, JsonElement? outputSchema = null)
    {
        var scope = owner ?? Owner;
        var agents = services.GetRequiredService<AgentManagementService>();
        var agent = await agents.PutAgentAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = agentName },
            ScopeRef = scope,
            Definition = new AgentProperties
            {
                DisplayName = "Deferred Knowledge reader",
                Instructions = "Use the assigned structured Knowledge tool and report its result.",
                ModelProfile = new(useOllama ? "deferred-ollama" : "reasoning-default", Owner),
                RuntimeProfile = new("maf-builtin", Owner),
                Tools = queryTools,
                OutputSchema = outputSchema
            }
        }, null, true, ct);
        await agents.EnsureExecutionRevisionAsync(agent.Value.Namespace, agent.Value.Name, scope, agent.Value.Generation, ct);
        return agent.Value;
    }

    private static int DocumentValue(JsonElement value) =>
        value.GetProperty("documentPage").GetProperty("documents")[0].GetProperty("value").GetProperty("value").GetInt32();

    private sealed class DeferredKnowledgeProbe : IChatClientResolver, IChatClient
    {
        public ConcurrentDictionary<string, (string CallId, JsonElement Value)> Results { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, JsonElement> Arguments { get; } = new(StringComparer.Ordinal);

        public ValueTask<IChatClient> ResolveAsync(string name, CancellationToken ct = default) => ValueTask.FromResult<IChatClient>(this);

        public static string ReadCase(IEnumerable<ChatMessage> history) => history.First(message => message.Role == ChatRole.User).Text.Split('\n')
            .Single(line => line.StartsWith("Case: ", StringComparison.Ordinal))[6..].Trim();

        public static void ObserveToolResult(DeferredKnowledgeProbe probe, string testCase, IEnumerable<ChatMessage> history)
        {
            var result = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>().FirstOrDefault();
            if (result is not null) probe.Results.TryAdd(testCase, (result.CallId, JsonSerializer.SerializeToElement(result.Result)));
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) =>
            Task.FromResult(GetResponse(messages, options));

        private ChatResponse GetResponse(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            var history = messages.ToArray();
            var lines = history.First(message => message.Role == ChatRole.User).Text.Split('\n');
            var testCase = ReadCase(history);
            if (testCase == "capacity")
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Capacity probe completed")) { FinishReason = ChatFinishReason.Stop };
            var toolResults = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToArray();
            if (testCase == "mixed-approval")
            {
                string[] names = ["first-echo", "second-echo"];
                if (toolResults.Length == 0)
                {
                    var tools = options!.Tools!.OfType<AIFunctionDeclaration>().ToArray();
                    var batch = names.Select(name => (AIContent)new FunctionCallContent(name,
                        tools.Single(tool => tool.Name.Contains(name, StringComparison.Ordinal)).Name,
                        new Dictionary<string, object?> { ["message"] = name })).ToList();
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant, batch)) { FinishReason = ChatFinishReason.ToolCalls };
                }
                CollectionAssert.AreEqual(names, toolResults.Select(item => item.CallId).ToArray());
                CollectionAssert.AreEqual(names, toolResults.Select(item =>
                    JsonSerializer.SerializeToElement(item.Result).GetProperty("message").GetString()).ToArray());
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Received both approved results")) { FinishReason = ChatFinishReason.Stop };
            }
            if (testCase == "batch")
            {
                var batchArguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                    lines.Single(line => line.StartsWith("Arguments: ", StringComparison.Ordinal))[11..]);
                var configured = options!.Tools!.OfType<AIFunctionDeclaration>().ToArray();
                var deferredTool = configured.Single(tool => tool.Name.EndsWith("v1.0.0", StringComparison.Ordinal));
                if (toolResults.Length == 0)
                {
                    var immediateTool = configured.Single(tool => tool.Name.EndsWith("v1.1.0", StringComparison.Ordinal));
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [
                        new FunctionCallContent("batch-immediate", immediateTool.Name, batchArguments),
                        new FunctionCallContent("batch-deferred", deferredTool.Name, batchArguments)
                    ]))
                    { FinishReason = ChatFinishReason.ToolCalls };
                }
                if (toolResults.Length == 2)
                {
                    CollectionAssert.AreEqual(new[] { "batch-immediate", "batch-deferred" }, toolResults.Select(item => item.CallId).ToArray());
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [
                        new FunctionCallContent("batch-last", deferredTool.Name, batchArguments)
                    ]))
                    { FinishReason = ChatFinishReason.ToolCalls };
                }
                CollectionAssert.AreEqual(new[] { "batch-immediate", "batch-deferred", "batch-last" }, toolResults.Select(item => item.CallId).ToArray());
                Results.TryAdd(testCase, ("batch-last", JsonSerializer.SerializeToElement(toolResults[^1].Result)));
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Received both checkpoint batches")) { FinishReason = ChatFinishReason.Stop };
            }
            var result = toolResults.SingleOrDefault();
            if (result is not null)
                Results.TryAdd(testCase, (result.CallId, JsonSerializer.SerializeToElement(result.Result)));
            if (result is not null)
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Received the governed Knowledge result")) { FinishReason = ChatFinishReason.Stop };
            var tool = options!.Tools!.OfType<AIFunctionDeclaration>().Single();
            var arguments = lines.Single(line => line.StartsWith("Arguments: ", StringComparison.Ordinal))[11..];
            var inputArguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments);
            Arguments.TryAdd(testCase, JsonSerializer.SerializeToElement(inputArguments));
            List<AIContent> calls = [new FunctionCallContent("knowledge-" + testCase, tool.Name, inputArguments)];
            if (testCase == "unsupported-lot")
                calls.Add(new FunctionCallContent("knowledge-" + testCase, tool.Name, inputArguments));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, calls)) { FinishReason = ChatFinishReason.ToolCalls };
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();

        public object? GetService(Type type, object? key = null) => type.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
