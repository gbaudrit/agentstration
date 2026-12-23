using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RequiredDataSourceContextWaitsForApprovalAndResumesOnAnotherWorker(bool approve)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var directory = Directory.CreateTempSubdirectory("agentstration-context-approval-");
        using var fallback = new DeferredKnowledgeProbe();
        using var model = new ContextPreparationModel();
        var clock = new NativeAccessClock(TimeProvider.System.GetUtcNow());
        var freshness = TimeSpan.FromMinutes(5);
        var firstOrigin = new AwpOriginProbe();
        var resumedOrigin = new AwpOriginProbe();
        StructuredStorageFixture? storage = null;
        try
        {
            RuntimeRun run;
            Guid approval;
            string sourceName;
            RequestContext actor;
            RuntimeAssignmentId assignmentId;
            RuntimeWorkerId firstWorkerId;
            await using (var first = FactoryForContext())
            {
                await using var worker = await AwpTestWorker.StartAsync(first, firstOrigin.Intercept);
                var fixture = await PrepareAsync(first.Services);
                actor = fixture.Context;
                using var caller = first.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
                using var client = first.CreateClient();
                SelectConsoleContext(client, Owner);
                storage = await StructuredStorageFixture.StartAsync(first.Services, client, Owner, false, legacyCollections: false);
                var design = await storage.AdoptAsync(first.Services, Owner, "context-documents", StructuredStorageFixture.InlineSchema(
                    StructuredStorageFixture.Json("""{"type":"object","properties":{"dataset":{"type":"string"}}}""")), ["dataset"]);
                var desired = Source("context-source", fixture, JsonSerializer.SerializeToElement(new { dataset = "prepared content" }));
                var source = (await first.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
                {
                    Definition = desired.Definition with
                    {
                        Dataset = desired.Definition.Dataset! with
                        {
                            Storage = null,
                            Structured = design,
                            Lifecycle = new() { TimeToLive = freshness, KeepHistory = true, HistoryRetention = TimeSpan.FromDays(1) }
                        }
                    }
                }, ct)).Value;
                sourceName = source.Name;
                var acquisition = await AcquireAsync(client, sourceName);
                clock.Now = acquisition.CompletedAt!.Value.AddTicks(1);
                var agent = await CreateContextAgentAsync(first.Services, client, source, acquisition, ct);

                using var submitted = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
                {
                    Agent = new(agent.Name, agent.Generation) { ScopeRef = Owner, ResourceUid = agent.Uid },
                    ExecutionScopeRef = Owner,
                    Input = new() { Messages = [new(RuntimeMessageRole.User, "Read the two prepared contributions.")] }
                }, ct);
                Assert.AreEqual(HttpStatusCode.Accepted, submitted.StatusCode, await submitted.Content.ReadAsStringAsync(ct));
                run = (await submitted.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
                var assignments = first.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
                RuntimeWorkerAssignment waiting;
                do
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(30), ct);
                    waiting = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
                } while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned
                    || waiting.State == RuntimeAssignmentState.WaitingForTool && waiting.DeferredBatch?.Next?.Approval is null);
                Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State);
                Assert.HasCount(2, waiting.DeferredBatch!.Calls);
                Assert.IsNotNull(waiting.DeferredBatch.Calls[0].ProtectedResult);
                Assert.IsNull(waiting.DeferredBatch.Calls[1].ProtectedResult);
                Assert.IsNotNull(waiting.DeferredBatch.Calls[1].Approval);
                approval = waiting.DeferredBatch.Calls[1].Id;
                assignmentId = waiting.Id;
                firstWorkerId = waiting.CurrentAttempt!.WorkerId;
                Assert.AreEqual(0, model.Calls);
                Assert.HasCount(1, await first.Services.GetRequiredService<DataSourceAcquisitionService>()
                    .ListAsync(source.Namespace, sourceName, Owner, ct));
                clock.Now = acquisition.CompletedAt.Value.Add(freshness);
            }

            await using var restarted = FactoryForContext();
            using var resumed = restarted.CreateClient();
            SelectConsoleContext(resumed, Owner);
            storage.Bindings.SecretClient = resumed;
            var approvalUri = $"/api/runtime/runs/{run.Id}/inputs/{approval}/response";
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var decision = await resumed.PostAsJsonAsync(approvalUri, new { value = approve }, ct);
                Assert.AreEqual(HttpStatusCode.Accepted, decision.StatusCode, await decision.Content.ReadAsStringAsync(ct));
            }
            await using var replacement = await AwpTestWorker.StartAsync(restarted, resumedOrigin.Intercept);
            var runs = restarted.Services.GetRequiredService<IRuntimeRunStore>();
            while (!run.Status.State.IsTerminal())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(35), ct);
                run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
            }
            using var currentCaller = restarted.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
            var acquisitions = await restarted.Services.GetRequiredService<DataSourceAcquisitionService>()
                .ListAsync(ResourceNamespace.Default, sourceName, Owner, ct);
            if (approve)
            {
                Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, JsonSerializer.Serialize(run.Status));
                Assert.HasCount(2, acquisitions);
                Assert.AreEqual(1, model.Calls);
                Assert.HasCount(2, model.PreparedMessages);
                Assert.IsTrue(model.PreparedMessages.All(message => message.Contains("prepared content", StringComparison.Ordinal)));
                var completed = (await restarted.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>()
                    .GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
                Assert.AreEqual(assignmentId, completed.Id);
                Assert.AreNotEqual(firstWorkerId, completed.CurrentAttempt!.WorkerId);
                firstOrigin.AssertMatches(run.Id, run.Properties.VerifiedOrigin);
                resumedOrigin.AssertMatches(run.Id, run.Properties.VerifiedOrigin);
            }
            else
            {
                Assert.AreEqual(RuntimeRunState.Failed, run.Status.State);
                Assert.HasCount(1, acquisitions);
                Assert.AreEqual(0, model.Calls);
            }
        }
        finally
        {
            if (storage is not null) await storage.DisposeAsync();
            directory.Delete(recursive: true);
        }

        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> FactoryForContext() =>
            DeferredKnowledgeFactory(fallback, null, directory.FullName, model).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.AddSingleton(provider => ActivatorUtilities.CreateInstance<DataSourceDocumentAccessService>(provider, clock))));
    }

    private static async Task<AgentResource> CreateContextAgentAsync(IServiceProvider services, HttpClient client,
        DataSourceResource source, DataSourceAcquisitionResource acquisition, CancellationToken ct)
    {
        var access = services.GetRequiredService<DataSourceDocumentAccessService>();
        var selection = (await access.DescribeAsync(source.Namespace, acquisition.Name, ct)).Selection;
        var desired = new DataSourceQueryResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceQuery,
            ScopeRef = Owner,
            Metadata = new() { Name = "context-query" },
            Definition = new() { DisplayName = "Context query", Selection = selection, Query = Empty }
        };
        using var authored = await client.PostAsJsonAsync("/api/datasourcequeries", desired, ct);
        Assert.AreEqual(HttpStatusCode.Created, authored.StatusCode, await authored.Content.ReadAsStringAsync(ct));
        var query = (await authored.Content.ReadFromJsonAsync<DataSourceQueryResource>(ct))!;
        await services.GetRequiredService<DataSourceQueryService>().PublishAsync(Owner, query.Namespace, query.Name,
            "1.0.0", authored.Headers.ETag!.ToString(), ct);
        var reference = new DataSourceQueryReference { Query = new(query.Name, Owner, query.Namespace), QueryUid = query.Uid };
        var tools = services.GetRequiredService<DataSourceQueryToolService>();
        var automatic = await tools.PublishAsync(reference, new("context-first", "Read first", "1.0.0"), ct);
        var protectedTool = await tools.PublishAsync(reference, new("context-second", "Read after approval", "1.0.0", RequiresApproval: true), ct);
        var operation = new StoreOperationRequirement("query");
        var knowledge = services.GetRequiredService<KnowledgeDefinitionService>();
        var created = await knowledge.CreateAsync(new("context-knowledge", new("Context Knowledge",
        [
            new("first", "Read currently available records", true, new([operation])),
            new("second", "Read records after approval", true, new([operation]))
        ]), Owner), ct);
        var version = (await knowledge.PublishAsync(new(Owner, created.Value.Namespace, created.Value.Kind, created.Value.Name),
            "1.0.0", created.ETag, ct)).Value;
        var sourceReference = new KnowledgeDataSourceReference(new(Owner, source.Namespace, source.Kind, source.Name), source.Uid, source.Generation);
        var bindings = services.GetRequiredService<KnowledgeBindingService>();
        var binding = await bindings.CreateAsync(new("context-local", new(KnowledgeDefinitionService.Reference(version),
            new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None),
        [
            new(version.Units[0].Uid, [operation], DataSource: sourceReference, PublishedQueryTool: automatic),
            new(version.Units[1].Uid, [operation], DataSource: sourceReference, PublishedQueryTool: protectedTool)
        ]), Owner), ct);
        var bindingAddress = new ScopedResourceAddress(Owner, binding.Value.Namespace, binding.Value.Kind, binding.Value.Name);
        var providers = services.GetRequiredService<KnowledgeContextProviderService>();
        var first = await providers.PublishAsync(bindingAddress, new("first", version.Units[0].Uid, operation, Empty,
            "", 8192), binding.ETag, ct);
        var saved = await bindings.GetAsync(bindingAddress, ct);
        var second = await providers.PublishAsync(bindingAddress, new("second", version.Units[1].Uid, operation, Empty,
            "", 8192), saved.ETag, ct);
        var agents = services.GetRequiredService<AgentManagementService>();
        var agent = await agents.PutAgentAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "context-agent" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Prepared context reader",
                Instructions = "Read the prepared contributions.",
                ModelProfile = new("reasoning-default", Owner),
                RuntimeProfile = new("maf-builtin", Owner),
                Knowledge = [new("records", true, new(bindingAddress, binding.Value.Uid), ContextProviders: [first.Digest, second.Digest])]
            }
        }, null, true, ct);
        await agents.EnsureExecutionRevisionAsync(agent.Value.Namespace, agent.Value.Name, Owner, agent.Value.Generation, ct);
        return agent.Value;
    }

    private sealed class ContextPreparationModel : IChatClientResolver, IChatClient
    {
        public int Calls { get; private set; }
        public string[] PreparedMessages { get; private set; } = [];

        public ValueTask<IChatClient> ResolveAsync(string name, CancellationToken ct = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            Calls++;
            PreparedMessages = messages.Take(2).Select(message => message.Text).ToArray();
            Assert.IsEmpty(options?.Tools ?? []);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Received both contributions."))
            { FinishReason = ChatFinishReason.Stop });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, ct)).ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }
}
