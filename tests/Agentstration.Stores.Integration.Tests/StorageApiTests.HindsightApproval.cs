using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Agents;
using Agentstration.Extensions.Hindsight;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class StorageApiTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HindsightRecallApprovalsKeepBothTargetsAfterRebindingAndCoreRestart(bool workflow)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var root = Directory.CreateTempSubdirectory("hindsight-store-approval-");
        try
        {
            var provider = new HindsightProvider();
            var selections = new ConcurrentQueue<AepStorageOperationSelection>();
            using var model = new HindsightRecallModel();
            HttpMessageInvoker? secretAuthority = null;
            await using var extension = HindsightExtension(provider, selections, (request, token) => secretAuthority!.SendAsync(request, token));
            await extension.StartAsync(ct);
            var endpoint = new Uri(extension.Urls.Single());
            var scope = ResourceScopeRef.Instance;
            string runId;
            ResourceScopeRef executionScope;
            var targetKind = workflow ? RuntimeAssignmentTargetKind.FlowRun : RuntimeAssignmentTargetKind.RuntimeRun;
            RuntimeWorkerAssignment waiting;
            StoreResource firstStore;
            StoreResource secondStore;
            StoreResource replacementStore;
            Guid sourceUid;
            await using (var first = Factory().WithWebHostBuilder(ConfigureCore))
            {
                await using var worker = await AwpTestWorker.StartAsync(first);
                using var client = first.CreateClient();
                using var transport = new HttpMessageInvoker(first.Server.CreateHandler());
                secretAuthority = transport;
                SelectConsoleContext(client, scope);
                var actor = await GetBootstrapContextAsync(first);
                using var caller = first.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
                var profile = await CreateHindsightProfileAsync(first.Services, endpoint, scope, ct, includeTools: true);
                var resources = first.Services.GetRequiredService<IResourceStore>();
                var toolAddress = new ScopedResourceAddress(scope, ResourceNamespace.Default, ToolResourceKinds.Tool,
                    ToolManagementService.ToolResourceName("hindsight-fixture", HindsightContracts.Recall));
                var discovered = (await resources.GetExactAsync<ToolResource>(toolAddress, ct))!;
                sourceUid = discovered.Value.Uid;
                using (first.Services.GetRequiredService<IResourceGovernanceContext>().Push(discovered.Value.Governance))
                {
                    var enabled = await first.Services.GetRequiredService<ToolManagementService>()
                        .SetToolEnabledAsync(discovered.Value.Name, discovered.Value.Namespace, true, discovered.ETag, ct);
                    await resources.PutExactAsync(scope, enabled.Value with
                    {
                        Definition = enabled.Value.Definition with { RequiresApproval = true }
                    }, enabled.ETag, false, ct);
                }

                firstStore = await CreateStoreAsync("First bank");
                secondStore = await CreateStoreAsync("Second bank");
                replacementStore = await CreateStoreAsync("Replacement bank");
                var operation = new StoreOperationRequirement(HindsightContracts.Recall);
                var policy = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);
                var definitions = first.Services.GetRequiredService<KnowledgeDefinitionService>();
                var definition = await definitions.CreateAsync(new("recall-knowledge", new("Recall Knowledge",
                    [new("first", "First memory", true, new([operation])), new("second", "Second memory", true, new([operation]))]), scope), ct);
                var publication = (await definitions.PublishAsync(Exact(definition.Value), "1.0.0", definition.ETag, ct)).Value;
                var firstUnit = publication.Units.Single(unit => unit.Definition.Key == "first").Uid;
                var secondUnit = publication.Units.Single(unit => unit.Definition.Key == "second").Uid;
                var bindings = first.Services.GetRequiredService<KnowledgeBindingService>();
                var binding = await bindings.CreateAsync(new("recall-local", new(KnowledgeDefinitionService.Reference(publication), policy,
                    [Bind(firstUnit, firstStore), Bind(secondUnit, secondStore)]), scope), ct);
                var address = Exact(binding.Value);
                var offers = first.Services.GetRequiredService<KnowledgeToolOfferService>();
                var proposal = await offers.PreviewAsync(address, ct);
                Assert.HasCount(2, proposal.Operations, string.Join(", ", proposal.Unavailable));
                var offered = await offers.PublishAsync(address, new(proposal.Digest,
                    [new(firstUnit, operation, "recall"), new(secondUnit, operation, "recall")]), binding.ETag, ct);
                Assert.IsTrue(offered.Operations.All(offer => offer.Contract.RequiresApproval && offer.Contract.Source.Uid == sourceUid));
                var agent = await CreateHindsightAgentAsync(first.Services, scope, "memory-reader",
                    [new("notes", true, new(address, binding.Value.Uid), ToolOfferDigest: offered.Digest,
                        Operations: [new(firstUnit, "recall"), new(secondUnit, "recall")])], ct);
                if (workflow)
                {
                    var firstParticipant = await CreateHindsightAgentAsync(first.Services, scope, "prepare-recall", [], ct);
                    var flows = first.Services.GetRequiredService<FlowService>();
                    const string flowName = "read-memories";
                    var flow = await flows.CreateExactAsync(scope, new(flowName, null, "1.0.0", true,
                        new OrchestrationFlowDefinition([
                            new(FlowTargetKind.Agent, firstParticipant.Name, firstParticipant.Generation.ToString(CultureInfo.InvariantCulture), ScopeRef: scope),
                            new(FlowTargetKind.Agent, agent.Name, agent.Generation.ToString(CultureInfo.InvariantCulture), ScopeRef: scope)
                        ], new SequentialOrchestrationPattern(IncludeFullHistory: false)),
                        new Dictionary<string, string> { [FlowMetadataKeys.DeferredTools] = "true" }), ResourceNamespace.Default, ct);
                    var version = await flows.PublishVersionExactAsync(scope, flow.Value.Id, "1.0.0", true, ct);
                    using var submitted = await client.PostAsJsonAsync($"/api/flows/{flowName}/runs",
                        new CreateFlowRunRequest(JsonSerializer.SerializeToElement("Read both memories."), version.Value.Version), ct);
                    await Status(submitted, HttpStatusCode.Accepted);
                    var run = (await submitted.Content.ReadFromJsonAsync<FlowRun>(ct))!;
                    runId = run.Id;
                    executionScope = run.ExecutionScopeRef;
                }
                else
                {
                    using var submitted = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
                    {
                        Agent = new(agent.Name, agent.Generation) { ScopeRef = scope, ResourceUid = agent.Uid },
                        ExecutionScopeRef = scope,
                        Input = new() { Messages = [new(RuntimeMessageRole.User, "Read both memories.")] }
                    }, ct);
                    await Status(submitted, HttpStatusCode.Accepted);
                    var run = (await submitted.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
                    runId = run.Id;
                    executionScope = run.ExecutionScopeRef;
                }
                var assignments = first.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
                do
                {
                    await Task.Delay(25, ct);
                    waiting = (await assignments.GetByTargetExactAsync(executionScope, targetKind, runId, ct))!.Value;
                } while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned);
                Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State, waiting.CurrentAttempt?.ErrorMessage);
                var calls = waiting.DeferredBatch!.Calls;
                Assert.HasCount(2, calls);
                Assert.AreNotEqual(calls[0].ToolId, calls[1].ToolId);
                Assert.IsTrue(calls.All(call => call.ToolUid == sourceUid && call.Approval is { Decision: null } && call.ProtectedResult is null));
                Assert.IsEmpty(provider.Recalls);

                var current = await bindings.GetAsync(address, ct);
                _ = await bindings.UpdateAsync(address, current.Value.Definition with
                {
                    Units = [Bind(firstUnit, replacementStore), Bind(secondUnit, secondStore)]
                }, current.ETag, ct);

                KnowledgeUnitBinding Bind(Guid unit, StoreResource store) =>
                    new(unit, [operation], ExistingStore: new(Exact(store), store.Uid), StorePolicy: policy);

                async Task<StoreResource> CreateStoreAsync(string name)
                {
                    using var response = await client.PostAsJsonAsync("/api/stores/bindings",
                        new ManualStoreBindingRequest(Guid.NewGuid(), name, Profile: profile, ScopeRef: scope), ct);
                    await Status(response, HttpStatusCode.OK);
                    return (await response.Content.ReadFromJsonAsync<StoreResource>(ct))!;
                }
            }

            await using var restarted = Factory().WithWebHostBuilder(ConfigureCore);
            using var resumed = restarted.CreateClient();
            using var resumedTransport = new HttpMessageInvoker(restarted.Server.CreateHandler());
            secretAuthority = resumedTransport;
            SelectConsoleContext(resumed, scope);
            var inputsUri = $"/api/runtime/{(workflow ? "flow-runs" : "runs")}/{runId}/inputs";
            var approvals = (await resumed.GetFromJsonAsync<RuntimeToolApprovalInput[]>(inputsUri, ct))!;
            CollectionAssert.AreEqual(waiting.DeferredBatch!.Calls.Select(call => call.Id).ToArray(), approvals.Select(approval => approval.Id).ToArray());
            using (var approved = await resumed.PostAsJsonAsync($"{inputsUri}/{approvals[0].Id}/response", new { value = true }, ct))
                await Status(approved, HttpStatusCode.Accepted);
            var assignmentStore = restarted.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            RuntimeWorkerAssignment partiallyApproved;
            do
            {
                await Task.Delay(25, ct);
                partiallyApproved = (await assignmentStore.GetByTargetExactAsync(executionScope, targetKind, runId, ct))!.Value;
            } while (partiallyApproved.DeferredBatch!.Calls[0].ProtectedResult is null);
            Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, partiallyApproved.State);
            Assert.IsNull(partiallyApproved.DeferredBatch!.Calls[1].Approval!.Decision);
            Assert.HasCount(1, provider.Recalls);
            using (var approved = await resumed.PostAsJsonAsync($"{inputsUri}/{approvals[1].Id}/response", new { value = true }, ct))
                await Status(approved, HttpStatusCode.Accepted);

            await using var otherWorker = await AwpTestWorker.StartAsync(restarted);
            RuntimeWorkerAssignment completed;
            do
            {
                await Task.Delay(25, ct);
                completed = (await assignmentStore.GetByTargetExactAsync(executionScope, targetKind, runId, ct))!.Value;
            } while (completed.State is RuntimeAssignmentState.WaitingForTool or RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned);
            Assert.AreEqual(RuntimeAssignmentState.Succeeded, completed.State, completed.CurrentAttempt?.ErrorMessage);
            Assert.AreEqual(waiting.Id, completed.Id);
            Assert.AreNotEqual(waiting.CurrentAttempt!.WorkerId, completed.CurrentAttempt!.WorkerId);
            Assert.IsTrue(completed.DeferredBatch!.Calls.All(call => call.OutcomeCode is null && call.ToolUid == sourceUid));
            var dispatched = selections.Where(selection => selection.Operation == HindsightContracts.Recall).ToArray();
            CollectionAssert.AreEqual(new[] { firstStore.Uid, secondStore.Uid }, dispatched.Select(selection => selection.Target!.StoreUid).ToArray());
            Assert.IsFalse(dispatched.Any(selection => selection.Target!.StoreUid == replacementStore.Uid));
            CollectionAssert.AreEqual(new[] { "same question", "same question" }, provider.Recalls.Select(recall => recall.Query).ToArray());
            CollectionAssert.AreEqual(provider.Creations.Take(2).ToArray(), provider.Recalls.Select(recall => recall.Bank).ToArray());
            Assert.HasCount(3, provider.Creations);
            StringAssert.Contains(model.ReceivedResults!, "memory 1");
            StringAssert.Contains(model.ReceivedResults!, "memory 2");
            Assert.IsFalse(provider.Creations.Any(bank => model.ReceivedResults!.Contains(bank, StringComparison.Ordinal)));

            if (!workflow)
                await VerifyHindsightContextPreparationAsync(restarted, resumed, model, provider, secondStore, scope);

            void ConfigureCore(IWebHostBuilder builder)
            {
                ConfigurePersistentCore(builder
                    .UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost")
                    .UseSetting("Agentstration:Testing:HostedServicesEnabled", "true"), root.FullName);
                builder.ConfigureServices(services => services.AddSingleton<IChatClientResolver>(model));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task VerifyHindsightContextPreparationAsync(WebApplicationFactory<Program> application,
        HttpClient client, HindsightRecallModel model, HindsightProvider provider, StoreResource store, ResourceScopeRef scope)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var actor = await GetBootstrapContextAsync(application);
        var services = application.Services;
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
        var bindings = services.GetRequiredService<KnowledgeBindingService>();
        var template = await bindings.GetAsync(new(scope, ResourceNamespace.Default, KnowledgeKinds.Binding, "recall-local"), ct);
        var binding = await bindings.CreateAsync(new("context-local", template.Value.Definition, scope), ct);
        var address = Exact(binding.Value);
        var unit = binding.Value.Definition.Units.Single(unit => unit.ExistingStore?.Uid == store.Uid);
        var prepared = await services.GetRequiredService<KnowledgeContextProviderService>().PublishAsync(address,
            new("reference", unit.UnitUid, new(HindsightContracts.Recall), JsonSerializer.SerializeToElement(new { query = "prepare this context" }),
                "/text", 256), binding.ETag, ct);
        var agent = await CreateHindsightAgentAsync(services, scope, "context-reader",
            [new("notes", true, new(address, binding.Value.Uid), ContextProviders: [prepared.Digest])], ct);
        using var submitted = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new(agent.Name, agent.Generation) { ScopeRef = scope, ResourceUid = agent.Uid },
            ExecutionScopeRef = scope,
            Input = new() { Messages = [new(RuntimeMessageRole.User, "Read prepared memory.")] }
        }, ct);
        await Status(submitted, HttpStatusCode.Accepted);
        var run = (await submitted.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
        var assignments = services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
        RuntimeWorkerAssignment waiting;
        do
        {
            await Task.Delay(25, ct);
            waiting = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
        } while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned
            || waiting.State == RuntimeAssignmentState.WaitingForTool && waiting.DeferredBatch?.Next?.Approval is null);
        Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State, waiting.CurrentAttempt?.ErrorMessage);
        Assert.IsNotNull(waiting.DeferredBatch!.PreparationKey);
        var retirement = services.GetRequiredService<StoreRetirementService>();
        var held = await retirement.PreviewAsync(Exact(store), ct);
        var current = await services.GetRequiredService<StoreService>().GetAsync(scope, store.Namespace, store.Name, ct);
        Assert.IsTrue(current.Value.Provisioning!.UseLeases.Any(lease =>
            lease.GrantUid == waiting.Id.Value && lease.ExecutionScope == run.ExecutionScopeRef));
        Assert.IsFalse(held.CanRetire);
        Assert.IsEmpty(waiting.Turns);
        Assert.IsNull(model.PreparedContext);
        Assert.HasCount(2, provider.Recalls);
        var approval = waiting.DeferredBatch.Calls.Single();
        Assert.IsNotNull(approval.Approval);
        using (var approved = await client.PostAsJsonAsync($"/api/runtime/runs/{run.Id}/inputs/{approval.Id}/response", new { value = true }, ct))
            await Status(approved, HttpStatusCode.Accepted);

        var runs = services.GetRequiredService<IRuntimeRunStore>();
        while (!run.Status.State.IsTerminal())
        {
            await Task.Delay(25, ct);
            run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
        }
        Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, JsonSerializer.Serialize(run.Status));
        var released = await retirement.PreviewAsync(Exact(store), ct);
        Assert.AreEqual(held.ActiveReferences - 1, released.ActiveReferences);
        Assert.IsTrue(released.ActiveReferences > 0, "Other retained borrowers must remain protected.");
        Assert.IsFalse(released.CanRetire);
        Assert.HasCount(3, provider.Recalls);
        Assert.AreEqual((provider.Creations.ToArray()[1], "prepare this context"), provider.Recalls.Last());
        StringAssert.Contains(model.PreparedContext!, "memory 2");
        Assert.IsFalse(provider.Creations.Any(bank => model.PreparedContext!.Contains(bank, StringComparison.Ordinal)));
    }

    private static async Task<AgentResource> CreateHindsightAgentAsync(IServiceProvider services, ResourceScopeRef scope, string name,
        IReadOnlyList<RuntimeKnowledgeRequirement> knowledge, CancellationToken ct) =>
        (await services.GetRequiredService<AgentManagementService>().PutAgentAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            ScopeRef = scope,
            Metadata = new() { Name = name },
            Definition = new()
            {
                DisplayName = name,
                Instructions = "Read the available memories.",
                ModelProfile = new("reasoning-default", scope),
                RuntimeProfile = new("maf-builtin", scope),
                Knowledge = knowledge
            }
        }, null, true, ct)).Value;

    private static ScopedResourceAddress Exact(Resource resource) =>
        new(resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Name);

    private sealed class HindsightRecallModel : IChatClientResolver, IChatClient
    {
        public FunctionCallContent? PrivateCall { get; set; }
        public string? ReceivedResults { get; private set; }
        public string? PreparedContext { get; private set; }

        public ValueTask<IChatClient> ResolveAsync(string name, CancellationToken ct = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var results = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToArray();
            if (results.Length > 0)
            {
                ReceivedResults = JsonSerializer.Serialize(results.Select(result => result.Result));
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Read both memories."))
                { FinishReason = ChatFinishReason.Stop });
            }

            var names = options?.Tools?.OfType<AIFunctionDeclaration>().Select(tool => tool.Name).ToArray() ?? [];
            if (PrivateCall is { } call)
            {
                Assert.IsTrue(names.Contains(call.Name));
                ReceivedResults = null;
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]))
                { FinishReason = ChatFinishReason.ToolCalls });
            }
            if (names.Length == 0)
            {
                PreparedContext = string.Join("\n", messages.Select(message => message.Text));
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Ready to recall."))
                { FinishReason = ChatFinishReason.Stop });
            }

            CollectionAssert.AreEquivalent(new[] { "notes_first_recall", "notes_second_recall" }, names);
            var arguments = new Dictionary<string, object?> { ["query"] = "same question" };
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("recall-first", "notes_first_recall", arguments),
                 new FunctionCallContent("recall-second", "notes_second_recall", arguments)]))
            { FinishReason = ChatFinishReason.ToolCalls });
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
