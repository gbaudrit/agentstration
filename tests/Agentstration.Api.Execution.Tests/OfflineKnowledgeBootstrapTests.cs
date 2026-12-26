extern alias awpworker;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using AwpWorker = awpworker::Agentstration.Runtime.Worker.MicrosoftAgentFramework;

namespace Agentstration.Api.Tests;

[TestClass]
public sealed class OfflineKnowledgeBootstrapTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task OfflineProfileReusesItsDependenciesAndRunsDirectAcquisitionWithoutAStore()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:Bootstrap:Path", FindCatalog());
            AwpTestWorker.Configure(builder);
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agentstration-Context", ResourceScopeRef.Instance.Value);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var identities = services.GetRequiredService<IIdentityStore>();
        if (!await identities.IsPlatformAdministratorAsync(actor.PrincipalId, ct))
            await identities.AddPlatformAdministratorAsync(new(actor.PrincipalId, services.GetRequiredService<TimeProvider>().GetUtcNow()), ct);
        var bootstrap = services.GetRequiredService<IBootstrapProfileApiService>();
        var selection = new BootstrapProfileSelection(["knowledge-memory-offline"]);
        var before = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
        Assert.IsTrue(before.CanApply, string.Join("\n", before.Resources.Select(item => item.Message)));
        var application = await bootstrap.ApplyAsync(selection, before.Digest, actor.PrincipalId, ct);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, application.Definition.Status, application.Definition.Error);
        var after = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
        Assert.AreEqual(before.Resources.Count, after.Resources.Count);
        Assert.IsTrue(after.Resources.All(item => item.Disposition == BootstrapResourceDisposition.Skip));

        var readiness = await client.GetFromJsonAsync<KnowledgeBindingStatus>(
            "/api/knowledge-bindings/investigations-local/readiness?scopeRef=%2Finstance", ct);
        Assert.IsNotNull(readiness);
        Assert.IsTrue(readiness.CanInstantiate);
        Assert.AreEqual(KnowledgeUnitReadiness.Direct, readiness.Units.Single(unit => unit.Key == "reference-feed").Readiness);
        Assert.AreEqual(KnowledgeUnitReadiness.Borrowed, readiness.Units.Single(unit => unit.Key == "documentation").Readiness);
        Assert.AreEqual(KnowledgeUnitReadiness.NeedsProvisioning, readiness.Units.Single(unit => unit.Key == "observations").Readiness);

        await using var worker = await AwpTestWorker.StartAsync(factory);
        const string sourceUri = "/api/datasources/investigation-reference";
        const string owner = "?scopeRef=%2Finstance";
        var source = await client.GetFromJsonAsync<DataSourceResource>(sourceUri + owner, ct);
        Assert.IsNotNull(source);
        using var started = await client.PostAsJsonAsync(sourceUri + "/acquisitions" + owner, new { }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync(ct));
        var location = started.Headers.Location;
        Assert.IsNotNull(location);
        DataSourceAcquisitionResource acquired;
        do
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            acquired = (await client.GetFromJsonAsync<DataSourceAcquisitionResource>(location, ct))!;
        } while (acquired.State is DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running);

        Assert.AreEqual(DataSourceAcquisitionState.Succeeded, acquired.State, acquired.ErrorCode);
        Assert.AreEqual(source.Uid, acquired.DataSourceUid);
        Assert.AreEqual(source.Generation, acquired.DataSourceGeneration);
        Assert.AreEqual("1.0.0", acquired.Composition?.Flow.Version);
        Assert.IsNull(acquired.Dataset);
        Assert.IsNull(acquired.Content);
    }

    [TestMethod]
    public async Task ExplicitAcquisitionOfferRunsOnlyTheSelectedSourceAndReturnsABoundedReceipt()
    {
        const string profile = "knowledge-memory-offline";
        const string agentProfile = "knowledge-memory-agent";
        var directory = Directory.CreateTempSubdirectory("knowledge-acquire-");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        try
        {
            CopyProfile(FindCatalog(), directory.FullName, profile);
            CopyProfile(FindCatalog(), directory.FullName, agentProfile);
            var bindingPath = Path.Combine(directory.FullName, profile, "40-knowledge-binding.yaml");
            var agentPath = Path.Combine(directory.FullName, agentProfile, "10-agent.yaml");
            await File.WriteAllTextAsync(bindingPath, (await File.ReadAllTextAsync(bindingPath, ct)).Replace("  toolOffers:",
                "  toolOffers:\n    - unit: reference-feed\n      operation: { operation: acquire }", StringComparison.Ordinal), ct);
            await File.WriteAllTextAsync(agentPath, (await File.ReadAllTextAsync(agentPath, ct)).Replace(
                "unit: documentation, name: list", "unit: reference-feed, name: acquire", StringComparison.Ordinal), ct);
            var model = new AcquisitionModel();
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
                builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
                builder.UseSetting("Agentstration:Bootstrap:Path", directory.FullName);
                AwpTestWorker.Configure(builder);
                builder.ConfigureTestServices(services => services.AddSingleton<IChatClientResolver>(model));
            });
            using var client = factory.CreateClient();
            var owner = ResourceScopeRef.Instance;
            client.DefaultRequestHeaders.Add("X-Agentstration-Context", owner.Value);
            var services = factory.Services;
            var actor = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
            await using var scope = services.CreateAsyncScope();
            var bootstrap = scope.ServiceProvider.GetRequiredService<IBootstrapProfileApiService>();
            var selection = new BootstrapProfileSelection([profile, agentProfile]);
            var plan = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
            Assert.IsTrue(plan.CanApply, string.Join("\n", plan.Resources.Select(item => item.Message)));
            var applied = await bootstrap.ApplyAsync(selection, plan.Digest, actor.PrincipalId, ct);
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Definition.Status, applied.Definition.Error);
            const string query = "?scopeRef=%2Finstance";
            var preview = await client.GetFromJsonAsync<KnowledgeToolOfferProposal>(
                "/api/knowledge-bindings/investigations-local/tool-offers/preview" + query, ct);
            Assert.IsNotNull(preview);
            var direct = preview.Operations.Single(item => item.UnitKey == "reference-feed");
            Assert.AreEqual("acquire", direct.Name);
            Assert.IsTrue(preview.Operations.Any(item => item.UnitKey == "documentation" && item.Name == "list"));
            Assert.IsEmpty(direct.Contract.CallerSchema.GetProperty("properties").EnumerateObject().ToArray());
            Assert.IsFalse(direct.Contract.CallerSchema.GetProperty("additionalProperties").GetBoolean());
            var denied = Assert.ThrowsExactly<ToolInputValidationException>(() => ToolInputSchemaValidator.Validate(
                direct.Contract.CallerSchema, JsonSerializer.SerializeToElement(new { dataSourceUid = Guid.NewGuid() })));
            Assert.AreEqual("tool_argument_unknown", denied.Code);
            var unbound = services.GetServices<IInternalMcpToolHandler>().Single(item => item.Definition.Name == direct.Contract.Source.ExternalId);
            Assert.IsFalse(unbound.Definition.ExposeThroughMcp);
            var refused = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => unbound.ExecuteAsync(
                new(actor.TenantId, new(actor.WorkspaceId), actor.PrincipalId, "unbound", null,
                    JsonSerializer.SerializeToElement(new { }), ToolDefinitionCallerKind.Agent), ct));
            Assert.AreEqual("knowledge_binding_required", refused.Code);
            const string history = "/api/datasources/investigation-reference/acquisitions" + query;
            Assert.IsEmpty((await client.GetFromJsonAsync<DataSourceAcquisitionResource[]>(history, ct))!);

            await using var worker = await AwpTestWorker.StartAsync(factory);
            var agent = await client.GetFromJsonAsync<AgentResource>("/api/agents/investigation-assistant" + query, ct);
            Assert.IsNotNull(agent);
            Assert.AreEqual(new RuntimeKnowledgeOperationSelection(direct.UnitUid, direct.Name),
                agent.Definition.Knowledge.Single().Operations!.Single());
            using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
            {
                Agent = new(agent.Name, agent.Generation) { ScopeRef = owner, ResourceUid = agent.Uid },
                ExecutionScopeRef = owner,
                Input = new() { Messages = [new(RuntimeMessageRole.User, "Acquire the reference feed.")] },
                Origin = RuntimeRunOrigin.Api
            }, ct);
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            var run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
            do
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                run = (await client.GetFromJsonAsync<RuntimeRun>("/api/runtime/runs/" + run.Id + query, ct))!;
            } while (run.Status.State is RuntimeRunState.Pending or RuntimeRunState.Running or RuntimeRunState.WaitingForTool);
            Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, run.Status.ErrorCode);
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new { status = "succeeded", artifactCount = 0 }),
                model.Receipt), model.Receipt.ToString());
            var acquisition = (await client.GetFromJsonAsync<DataSourceAcquisitionResource[]>(history, ct))!.Single();
            Assert.AreEqual(DataSourceAcquisitionState.Succeeded, acquisition.State);
            Assert.AreEqual(owner, acquisition.LogicalScopeRef);
            Assert.AreEqual("investigation-reference", acquisition.DataSourceName);
            var events = await services.GetRequiredService<IRuntimeRunStore>().ListEventsExactAsync(run.ExecutionScopeRef, run.Id, 0, ct);
            var attempt = events.Single(item => item.Kind == RuntimeRunEventKind.ToolCallAcquisitionStarted).ToolCall;
            Assert.AreEqual(acquisition.Name, attempt?.AcquisitionId);
            Assert.AreEqual(acquisition.FlowRunId, attempt?.AcquisitionFlowRunId);
            Assert.IsNull(acquisition.Dataset);
            Assert.IsNull(acquisition.Content);
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class AcquisitionModel : IChatClientResolver, IChatClient
    {
        public JsonElement Receipt { get; private set; }

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var result = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().SingleOrDefault();
            if (result is not null)
            {
                Receipt = JsonSerializer.SerializeToElement(result.Result);
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")) { FinishReason = ChatFinishReason.Stop });
            }
            var tools = options!.Tools!.OfType<AIFunctionDeclaration>().Select(tool => tool.Name).ToArray();
            Assert.DoesNotContain("investigation_documentation_list", tools);
            var name = tools.Single(value => value == "investigation_reference_feed_acquire");
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("acquire-reference", name, new Dictionary<string, object?>())]))
            { FinishReason = ChatFinishReason.ToolCalls });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RetainedKnowledgeUsesTheAdmittedStoreAndRequiresCurrentAuthority(bool disableKnowledge)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:Bootstrap:Path", FindCatalog());
            AwpTestWorker.Configure(builder);
        });
        using var client = factory.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var owner = ResourceScopeRef.Instance;
        var ns = ResourceNamespace.Default;
        var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        await using var serviceScope = factory.Services.CreateAsyncScope();
        var services = serviceScope.ServiceProvider;
        var identities = services.GetRequiredService<IIdentityStore>();
        if (!await identities.IsPlatformAdministratorAsync(actor.PrincipalId, ct))
            await identities.AddPlatformAdministratorAsync(new(actor.PrincipalId, services.GetRequiredService<TimeProvider>().GetUtcNow()), ct);
        var bootstrap = services.GetRequiredService<IBootstrapProfileApiService>();
        var selection = new BootstrapProfileSelection(["knowledge-memory-offline", "knowledge-memory-agent"]);
        var plan = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
        Assert.IsTrue(plan.CanApply, string.Join("\n", plan.Resources.Select(item => item.Message)));
        var application = await bootstrap.ApplyAsync(selection, plan.Digest, actor.PrincipalId, ct);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, application.Definition.Status, application.Definition.Error);

        client.DefaultRequestHeaders.Add("X-Agentstration-Context", owner.Value);
        var agent = await client.GetFromJsonAsync<AgentResource>("/api/agents/investigation-assistant?scopeRef=%2Finstance", ct);
        Assert.IsNotNull(agent);
        using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new(agent.Name, agent.Generation) { ScopeRef = owner, ResourceUid = agent.Uid },
            ExecutionScopeRef = owner,
            Input = new() { Messages = [new(RuntimeMessageRole.User, "Read the documentation.")] },
            Origin = RuntimeRunOrigin.Api
        }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        var run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
        var assignment = await services.GetRequiredService<IRuntimeWorkerAssignmentStore>().GetByTargetExactAsync(
            run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct);
        Assert.IsNotNull(assignment);
        var resolver = services.GetRequiredService<IRuntimeExecutionMaterialResolver>();
        var original = await ResolveDocumentationToolAsync();
        var target = original.BoundExposure!.Resources["target"];
        await using var worker = await AwpTestWorker.StartAsync(factory, processAssignments: false);
        var claim = await worker.ClaimAsync();
        Assert.IsNotNull(claim.Assignment);
        var session = worker.OpenSession(claim.Assignment, claim.ServerTime);
        await session.Client.OpenTurnAsync(new(session.Context, run.Id, ParticipantId: "agent"), Guid.NewGuid(), ct);
        var payload = JsonSerializer.SerializeToElement(new { Notes = "Fixture result" });
        await session.Client.StoreCheckpointAsync(new(session.Context, "retained", "maf-json-v1", claim.Assignment.ExecutionMaterial.Digest, payload), ct);
        var artifact = await session.Client.StoreArtifactAsync(new(session.Context, "retained.txt", "text/plain", "fixture"u8.ToArray()), ct);

        using (services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor))
        {
            var bindings = services.GetRequiredService<KnowledgeBindingService>();
            var address = new ScopedResourceAddress(owner, ns, KnowledgeKinds.Binding, "investigations-local");
            var binding = await bindings.GetAsync(address, ct);
            var stores = services.GetRequiredService<StoreService>();
            var admittedStore = await stores.GetAsync(owner, ns, target.Address.Name, ct);
            var replacement = await stores.CreateAsync(new("replacement-documentation", "Replacement documentation",
                owner, ns, ProfileVersion: admittedStore.Value.Definition.ProfileVersion), ct);
            var ready = await services.GetRequiredService<StoreBindingService>().ReconcileManualAsync(replacement, ct);
            Assert.AreEqual(ProvisioningState.Succeeded, ready.Value.Status.ProvisioningState);
            var revised = await bindings.UpdateAsync(address, binding.Value.Definition with
            {
                Units = binding.Value.Definition.Units.Select(unit => unit.ExistingStore?.Uid != target.Uid ? unit
                    : unit with { ExistingStore = new(new(owner, ns, StoreResourceKinds.Store, ready.Value.Name), ready.Value.Uid) }).ToArray()
            }, binding.ETag, ct);
            Assert.AreEqual(binding.Value.Generation + 1, revised.Value.Generation);
            Assert.AreNotEqual(target.Uid, revised.Value.Definition.Units.Single(unit => unit.ExistingStore is not null).ExistingStore!.Uid);
        }

        var resumed = await ResolveDocumentationToolAsync();
        Assert.AreEqual(original.Id, resumed.Id);
        Assert.AreEqual(target, resumed.BoundExposure!.Resources["target"]);
        await session.Client.GetCheckpointAsync(new(session.Context, "retained"), ct);
        await session.Client.GetArtifactAsync(new(session.Context, artifact.ArtifactId), ct);

        using (services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor))
        {
            if (disableKnowledge)
            {
                var definitions = services.GetRequiredService<KnowledgeDefinitionService>();
                var address = new ScopedResourceAddress(owner, ns, KnowledgeKinds.Knowledge, "investigations");
                var definition = await definitions.GetAsync(address, ct);
                _ = await definitions.UpdateAsync(address, definition.Value.Definition with { Enabled = false }, definition.ETag, ct);
            }
            else
            {
                var stores = services.GetRequiredService<StoreService>();
                var store = await stores.GetAsync(owner, ns, target.Address.Name, ct);
                var storeVersion = (await services.GetRequiredService<IResourceStore>().GetExactAsync<StoreProfileVersionResource>(
                    store.Value.Definition.ProfileVersion!.Address, ct))!;
                var profile = storeVersion.Value.Definition;
                var profiles = services.GetRequiredService<StoreProfileManagementService>();
                var definition = await profiles.GetAsync(profile.ScopeRef, profile.Namespace, profile.Name, ct);
                _ = await profiles.UpdateAsync(profile.ScopeRef, profile.Namespace, profile.Name,
                    definition.Value.Definition with { Enabled = false }, definition.ETag, ct);
            }
        }

        var code = disableKnowledge ? "knowledge_version_unavailable" : "required_context_unavailable";
        await DeniedAsync(() => session.Client.GetCheckpointAsync(new(session.Context, "retained"), ct));
        await DeniedAsync(() => session.Client.GetArtifactAsync(new(session.Context, artifact.ArtifactId), ct));
        var materialDenied = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => ResolveDocumentationToolAsync());
        Assert.AreEqual(code, materialDenied.Code);

        async Task DeniedAsync(Func<Task> request)
        {
            var denied = await Assert.ThrowsExactlyAsync<AwpWorker.AwpClientException>(request);
            Assert.AreEqual(HttpStatusCode.Conflict, denied.StatusCode);
            Assert.AreEqual(code, denied.Code);
        }

        async Task<RuntimeExecutionToolMaterial> ResolveDocumentationToolAsync()
        {
            var material = (RuntimeDirectAgentExecutionMaterial)await resolver.ResolveAsync(assignment.Value, ct);
            return material.Agent.Tools.Single(tool => tool.Name == "investigation_documentation_list");
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BootstrapPinsNamedAgentOperationsAndDefersContextualStoresUntilAdmission(bool inlineStore)
    {
        const string agentName = "investigation-assistant";
        const string scopeQuery = "?scopeRef=%2Finstance";
        var owner = ResourceScopeRef.Instance;
        var ns = ResourceNamespace.Default;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("knowledge-bootstrap-");
        var localStorage = Path.Combine(directory.FullName, "local-storage");
        var catalog = FindCatalog();
        string commonMarker;
        Guid commonUid;
        KnowledgeInstanceView? incomplete = null;
        try
        {
            if (inlineStore)
            {
                var testCatalog = Directory.CreateDirectory(Path.Combine(directory.FullName, "catalog"));
                foreach (var name in new[] { "knowledge-memory-offline", "knowledge-memory-agent" })
                    CopyProfile(catalog, testCatalog.FullName, name);
                catalog = testCatalog.FullName;
                await File.WriteAllTextAsync(Path.Combine(catalog, "knowledge-memory-offline", "20-common-store.yaml"), """
                    apiVersion: agentstration.io/v1
                    kind: Store
                    metadata:
                      name: common-documentation
                    definition:
                      displayName: Common documentation
                      storage:
                        name: investigation-storage
                      storeType: { id: local-content, version: 1.0.0 }
                    """, ct);
            }
            var selection = new BootstrapProfileSelection(["knowledge-memory-offline", "knowledge-memory-agent"]);
            Guid uid;
            Guid memory;
            string offer;
            InstallationUid installation;
            await using (var factory = CreateFactory(loseAllocationReply: true))
            {
                using var client = CreateClient(factory);
                await using var scope = factory.Services.CreateAsyncScope();
                var actor = await GetActorAsync(factory, ct);
                installation = await factory.Services.GetRequiredService<IInstallationIdentity>().ReadAsync(ct);
                var bootstrap = scope.ServiceProvider.GetRequiredService<IBootstrapProfileApiService>();
                var invalid = await bootstrap.PreviewAsync(new(["knowledge-memory-agent", "knowledge-memory-offline"]), actor.PrincipalId, ct);
                Assert.IsFalse(invalid.CanApply);
                Assert.AreEqual(BootstrapResourceDisposition.Invalid, invalid.Resources.Single(item => item.Kind == "Agent").Disposition);
                await CheckStoresAsync(factory, actor, 0);

                var plan = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
                Assert.IsTrue(plan.CanApply, Describe(plan));
                await CheckStoresAsync(factory, actor, 0);
                var interrupted = await bootstrap.ApplyAsync(selection, plan.Digest, actor.PrincipalId, ct);
                Assert.AreNotEqual(BootstrapApplicationStatus.Succeeded, interrupted.Definition.Status);
                var pending = await GetCommonStoreAsync(factory, actor);
                Assert.AreEqual("outcome-uncertain", pending.Provisioning?.Observation);
                Assert.IsNotNull(pending.Provisioning?.RetryAfter);
                commonUid = pending.Uid;
                commonMarker = Directory.EnumerateFiles(localStorage, "store-configuration.json", SearchOption.AllDirectories).Single();
                var remaining = pending.Provisioning.RetryAfter.Value - factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
                var recovery = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
                Assert.IsTrue(recovery.CanApply, Describe(recovery));
                var applied = await bootstrap.ApplyAsync(selection, recovery.Digest, actor.PrincipalId, ct);
                Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Definition.Status, applied.Definition.Error);
                var ready = await GetCommonStoreAsync(factory, actor);
                Assert.AreEqual(commonUid, ready.Uid);
                Assert.AreEqual(ProvisioningState.Succeeded, ready.Status.ProvisioningState);
                Assert.AreEqual(commonMarker, Directory.EnumerateFiles(localStorage, "store-configuration.json", SearchOption.AllDirectories).Single());
                await CheckStoresAsync(factory, actor, 1);

                var agent = await client.GetFromJsonAsync<AgentResource>("/api/agents/" + agentName + scopeQuery, ct);
                Assert.IsNotNull(agent);
                uid = agent.Uid;
                var knowledge = agent.Definition.Knowledge.Single();
                var selected = knowledge.Operations!.Single();
                Assert.AreEqual("list", selected.Name);
                Assert.AreNotEqual(Guid.Empty, selected.UnitUid);
                Assert.IsNotNull(knowledge.Version);
                Assert.IsNotNull(knowledge.ToolOfferDigest);
                offer = knowledge.ToolOfferDigest;
                var requirement = agent.Definition.PrivateStores.Single();
                memory = requirement.BindingUid;
                Assert.AreEqual("investigation", requirement.KnowledgeKey);
                Assert.AreEqual(LogicalContextKind.RuntimeRun, requirement.Target.Policy.ContextScope);
                Assert.IsNotNull(requirement.Target.Profile);

                var projection = await client.GetFromJsonAsync<ProjectionResource>("/api/projections/investigation-reference-projection" + scopeQuery, ct);
                Assert.IsNotNull(projection);
                Assert.IsNotNull(projection.Composition);
                Assert.AreEqual("1.0.0", projection.Composition.ProjectionFlow.Version);
                using var removedRoute = await client.GetAsync("/api/knowledgesources/investigation-reference-projection" + scopeQuery, ct);
                Assert.AreEqual(HttpStatusCode.NotFound, removedRoute.StatusCode);

                if (!inlineStore)
                {
                    incomplete = await LaunchAsync(client, HttpStatusCode.Accepted);
                    Assert.AreEqual(ProvisioningState.Accepted, incomplete.State);
                    Assert.AreEqual(commonUid, incomplete.Units.Single(unit => unit.TargetKind == KnowledgeUnitReadiness.Borrowed).Store?.Uid);
                    Assert.IsTrue(incomplete.Units.Single(unit => unit.TargetKind == KnowledgeUnitReadiness.Direct).Ready);
                    var pendingUnit = incomplete.Units.Single(unit => !unit.Ready);
                    Assert.IsNotNull(pendingUnit.Store);
                    using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
                    var reserved = await factory.Services.GetRequiredService<StoreService>().GetAsync(owner, ns, pendingUnit.Store.Address.Name, ct);
                    Assert.AreEqual(pendingUnit.Store.Uid, reserved.Value.Uid);
                    Assert.IsNotNull(reserved.Value.Provisioning?.RetryAfter);
                    var delay = reserved.Value.Provisioning.RetryAfter.Value - factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
                }
            }

            await using (var restarted = CreateFactory())
            {
                using var client = CreateClient(restarted);
                await using var scope = restarted.Services.CreateAsyncScope();
                var actor = await GetActorAsync(restarted, ct);
                Assert.AreEqual(installation, await restarted.Services.GetRequiredService<IInstallationIdentity>().ReadAsync(ct));
                var bootstrap = scope.ServiceProvider.GetRequiredService<IBootstrapProfileApiService>();
                var plan = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
                Assert.IsTrue(plan.CanApply, Describe(plan));
                Assert.IsTrue(plan.Resources.All(item => item.Disposition == BootstrapResourceDisposition.Skip), Describe(plan));
                var applied = await bootstrap.ApplyAsync(selection, plan.Digest, actor.PrincipalId, ct);
                Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Definition.Status, applied.Definition.Error);
                var agent = await client.GetFromJsonAsync<AgentResource>("/api/agents/" + agentName + scopeQuery, ct);
                Assert.IsNotNull(agent);
                Assert.AreEqual(uid, agent.Uid);
                Assert.AreEqual(memory, agent.Definition.PrivateStores.Single().BindingUid);
                Assert.AreEqual(offer, agent.Definition.Knowledge.Single().ToolOfferDigest);
                if (incomplete is null)
                    await CheckStoresAsync(restarted, actor, 1);
                else
                {
                    await CheckStoresAsync(restarted, actor, 2);
                    var recovered = await LaunchAsync(client, HttpStatusCode.OK);
                    Assert.AreEqual(incomplete.Uid, recovered.Uid);
                    Assert.AreEqual(ProvisioningState.Succeeded, recovered.State);
                    Assert.IsTrue(recovered.Units.All(unit => unit.Ready));
                    CollectionAssert.AreEqual(incomplete.Units.Select(unit => unit.Store).ToArray(),
                        recovered.Units.Select(unit => unit.Store).ToArray());
                    await CheckStoresAsync(restarted, actor, 2);
                }

                await using var worker = await AwpTestWorker.StartAsync(restarted);
                var catalogue = await CatalogueAsync();
                for (var admission = 0; admission < 2; admission++)
                {
                    using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
                    {
                        Agent = new(agentName, agent.Generation) { ScopeRef = owner, ResourceUid = uid },
                        ExecutionScopeRef = owner,
                        Input = new() { Messages = [new(RuntimeMessageRole.User, "Summarize the available investigation material.")] },
                        Origin = RuntimeRunOrigin.Api
                    }, ct);
                    Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
                    var run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
                    do
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                        run = (await client.GetFromJsonAsync<RuntimeRun>("/api/runtime/runs/" + run.Id + scopeQuery, ct))!;
                    } while (run.Status.State is RuntimeRunState.Pending or RuntimeRunState.Running);
                    Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, run.Status.ErrorCode);
                    CollectionAssert.AreEqual(catalogue, await CatalogueAsync());
                }

                async Task<Guid[]> CatalogueAsync()
                {
                    using var caller = restarted.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
                    var resources = restarted.Services.GetRequiredService<IResourceStore>();
                    var tools = await resources.ListExactAsync<ToolResource>(owner, ToolResourceKinds.Tool, 0, 1000, ct);
                    var definitions = await resources.ListExactAsync<ToolDefinitionResource>(owner, ToolResourceKinds.ToolDefinition, 0, 1000, ct);
                    var sets = await resources.ListExactAsync<ToolSetResource>(owner, ToolResourceKinds.ToolSet, 0, 1000, ct);
                    Assert.IsTrue(tools.Count < 1000 && definitions.Count < 1000 && sets.Count < 1000);
                    return tools.Select(item => item.Value.Uid).Concat(definitions.Select(item => item.Value.Uid))
                        .Concat(sets.Select(item => item.Value.Uid)).Order().ToArray();
                }

                using (restarted.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor))
                {
                    var stores = await restarted.Services.GetRequiredService<IResourceStore>().ListExactAsync<StoreResource>(owner, StoreResourceKinds.Store, 0, 100, ct);
                    var privateStores = stores.Select(item => item.Value).Where(item => item.Provisioning?.Policy?.Visibility == StoreVisibility.Private).ToArray();
                    Assert.HasCount(2, privateStores);
                    Assert.AreEqual(2, privateStores.Select(item => item.Provisioning?.ResolutionKey?.Context).Distinct().Count());
                    foreach (var privateStore in privateStores)
                    {
                        var key = privateStore.Provisioning?.ResolutionKey;
                        Assert.IsNotNull(key);
                        Assert.AreEqual(memory, key.BindingUid);
                        Assert.AreEqual(installation, key.Installation);
                        Assert.AreEqual(new InstanceOwner(AgentResourceKinds.Agent, uid), key.FunctionalOwner);
                        Assert.AreEqual(LogicalContextKind.RuntimeRun, key.Context?.Kind);
                        Assert.AreEqual(agent.Definition.PrivateStores.Single().Target.Profile, privateStore.Definition.ProfileVersion);
                    }
                }

                // A formerly ready allocation is missing from the provider. Reapplication must not create it again.
                File.Move(commonMarker, commonMarker + ".removed-by-test");
                var missing = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
                if (missing.CanApply)
                {
                    var refused = await bootstrap.ApplyAsync(selection, missing.Digest, actor.PrincipalId, ct);
                    Assert.AreNotEqual(BootstrapApplicationStatus.Succeeded, refused.Definition.Status);
                    Assert.AreEqual("previous-allocation-unavailable", (await GetCommonStoreAsync(restarted, actor)).Provisioning?.Observation);
                }
                else
                    Assert.IsTrue(missing.Resources.Any(item => item.Disposition == BootstrapResourceDisposition.Invalid));
                Assert.AreEqual(commonUid, (await GetCommonStoreAsync(restarted, actor)).Uid);
                Assert.IsFalse(File.Exists(commonMarker));
            }
        }
        finally { directory.Delete(recursive: true); }

        WebApplicationFactory<Program> CreateFactory(bool loseAllocationReply = false) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Data:Directory", directory.FullName);
            builder.UseSetting("Agentstration:LocalStorage:RootDirectory", localStorage);
            builder.UseSetting("Data:ControlPlanePath", Path.Combine(directory.FullName, "control-plane.db"));
            builder.UseSetting("Data:WorkPlanePath", Path.Combine(directory.FullName, "work-plane.db"));
            builder.UseSetting("Data:FlowPath", Path.Combine(directory.FullName, "flow-plane.db"));
            builder.UseSetting("Data:RuntimePath", Path.Combine(directory.FullName, "runtime-plane.db"));
            builder.UseSetting("ConnectionStrings:Identity", $"Data Source={Path.Combine(directory.FullName, "identity.db")}");
            builder.UseSetting("AI:Provider", "Deterministic");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:Bootstrap:Path", catalog);
            AwpTestWorker.Configure(builder);
            if (loseAllocationReply)
                builder.ConfigureTestServices(services =>
                {
                    var original = services.Single(item => item.ServiceType == typeof(IStoreAllocation));
                    services.Remove(original);
                    services.AddSingleton<IStoreAllocation>(provider =>
                        new LostAllocationReply((IStoreAllocation)original.ImplementationFactory!(provider)));
                });
        });

        async Task<KnowledgeInstanceView> LaunchAsync(HttpClient client, HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/knowledge-bindings/investigations-local/instances" + scopeQuery);
            request.Headers.Add("Idempotency-Key", "resume-investigation");
            using var response = await client.SendAsync(request, ct);
            Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            return (await response.Content.ReadFromJsonAsync<KnowledgeInstanceView>(ct))!;
        }

        HttpClient CreateClient(WebApplicationFactory<Program> factory)
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Agentstration-Context", owner.Value);
            return client;
        }

        static string Describe(BootstrapCompositionPreview plan) =>
            string.Join("\n", plan.Resources.Select(item => $"{item.Kind}/{item.Name} {item.Disposition} {item.Message}"));

        static async Task<RequestContext> GetActorAsync(
            WebApplicationFactory<Program> factory, CancellationToken token)
        {
            var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(token);
            var identities = factory.Services.GetRequiredService<IIdentityStore>();
            if (!await identities.IsPlatformAdministratorAsync(actor.PrincipalId, token))
                await identities.AddPlatformAdministratorAsync(new(actor.PrincipalId, factory.Services.GetRequiredService<TimeProvider>().GetUtcNow()), token);
            return actor;
        }

        async Task<StoreResource> GetCommonStoreAsync(WebApplicationFactory<Program> factory, RequestContext actor)
        {
            using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
            return (await factory.Services.GetRequiredService<StoreService>().GetAsync(owner, ns, "common-documentation", ct)).Value;
        }

        async Task CheckStoresAsync(WebApplicationFactory<Program> factory, RequestContext actor, int expected)
        {
            using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
            var stores = await factory.Services.GetRequiredService<IResourceStore>().ListExactAsync<StoreResource>(owner, StoreResourceKinds.Store, 0, 100, ct);
            Assert.AreEqual(expected, stores.Count(store => store.Value.Namespace == ns && store.Value.Definition.ProfileVersion?.Address.ScopeRef == owner
                && store.Value.Definition.Storage.Storage.Name == "investigation-storage"));
        }
    }

    [TestMethod]
    [DataRow(false, false, "borrow-capability")]
    [DataRow(true, false, "borrow-capability")]
    [DataRow(false, true, "borrow-capability")]
    [DataRow(false, true, "profile-capability")]
    [DataRow(false, true, "borrow-isolation")]
    [DataRow(false, true, "direct-offer")]
    [DataRow(false, false, "direct-disabled")]
    [DataRow(false, false, "direct-discovery")]
    [DataRow(false, false, "query-without-tool")]
    [DataRow(false, false, "direct-isolation")]
    [DataRow(false, false, "projection-lifecycle")]
    public async Task BootstrapPreviewChecksKnownBindingsBeforePublishingTheKnowledge(bool inline, bool alreadyProvisioned, string fault)
    {
        var directory = Directory.CreateTempSubdirectory("knowledge-bootstrap-plan-");
        const string profile = "knowledge-memory-offline";
        var ct = TestContext.CancellationToken;
        try
        {
            CopyProfile(FindCatalog(), directory.FullName, profile);
            var manifest = Path.Combine(directory.FullName, profile, "10-store-profile.yaml");
            if (fault == "borrow-capability")
            {
                var lines = await File.ReadAllLinesAsync(manifest, ct);
                var operation = Array.IndexOf(lines, "    - operation: list");
                Assert.IsGreaterThanOrEqualTo(0, operation);
                await File.WriteAllLinesAsync(manifest, lines.Take(operation).Concat(lines.Skip(operation + 3)), ct);
            }
            else if (fault == "projection-lifecycle")
            {
                var projectionPath = Path.Combine(directory.FullName, profile, "44-projection.yaml");
                var projection = await File.ReadAllTextAsync(projectionPath, ct);
                await File.WriteAllTextAsync(projectionPath, projection.Replace("  dataSources:",
                    "  lifecycle: { timeToLive: '01:00:00' }\n  dataSources:", StringComparison.Ordinal), ct);
            }
            else
            {
                var knowledgePath = Path.Combine(directory.FullName, profile, "30-knowledge.yaml");
                var bindingPath = Path.Combine(directory.FullName, profile, "40-knowledge-binding.yaml");
                var binding = await File.ReadAllTextAsync(bindingPath, ct);
                if (fault == "profile-capability")
                {
                    const string operation = "operations: [{ operation: read_blob, profile: asc.content/1, profileVersion: 1.0.0 }]";
                    var knowledge = await File.ReadAllTextAsync(knowledgePath, ct);
                    await File.WriteAllTextAsync(knowledgePath, knowledge.Replace("operations: []", operation, StringComparison.Ordinal), ct);
                    binding = binding.Replace("operations: []", operation, StringComparison.Ordinal);
                }
                else if (fault == "borrow-isolation")
                    binding = binding.Replace("isolation: none", "isolation: perInitiatorRun", StringComparison.Ordinal);
                else if (fault == "query-without-tool")
                {
                    var knowledge = await File.ReadAllTextAsync(knowledgePath, ct);
                    await File.WriteAllTextAsync(knowledgePath, knowledge.Replace("operation: acquire", "operation: query", StringComparison.Ordinal), ct);
                    binding = binding.Replace("operation: acquire", "operation: query", StringComparison.Ordinal).Replace("  toolOffers:",
                        "  toolOffers:\n    - unit: reference-feed\n      operation: { operation: query }", StringComparison.Ordinal);
                }
                else if (fault == "direct-isolation")
                {
                    var knowledge = await File.ReadAllTextAsync(knowledgePath, ct);
                    await File.WriteAllTextAsync(knowledgePath, knowledge.Replace("          operations: [{ operation: acquire }]",
                        "          operations: [{ operation: acquire }]\n          requiredIsolation: perInitiatorRun", StringComparison.Ordinal), ct);
                }
                else
                {
                    var folder = Path.Combine(directory.FullName, profile);
                    if (fault == "direct-disabled")
                    {
                        var path = Path.Combine(folder, "26-reference-source.yaml");
                        await File.AppendAllTextAsync(path, "\n  enabled: false\n", ct);
                    }
                    else if (fault == "direct-discovery")
                    {
                        var flow = await File.ReadAllTextAsync(Path.Combine(folder, "22-reference-flow.yaml"), ct);
                        await File.WriteAllTextAsync(Path.Combine(folder, "23-discovery.yaml"), flow
                            .Replace("acquisition", "discovery", StringComparison.Ordinal)
                            .Replace("artifacts", "choices", StringComparison.Ordinal), ct);
                        await File.AppendAllTextAsync(Path.Combine(folder, "24-reference-profile.yaml"),
                            "\n  discoveryFlow: { name: investigation-reference-discovery, version: 1.0.0, useActiveVersion: false }\n", ct);
                    }
                    else
                        binding = binding.Replace("operations: [{ operation: acquire }]", "operations: []", StringComparison.Ordinal);
                    binding = binding.Replace("  toolOffers:", "  toolOffers:\n    - unit: reference-feed\n      operation: { operation: acquire }", StringComparison.Ordinal);
                }
                await File.WriteAllTextAsync(bindingPath, binding, ct);
            }
            if (inline)
            {
                var storage = Path.Combine(directory.FullName, profile, "05-storage.yaml");
                var storageManifest = await File.ReadAllTextAsync(storage, ct);
                await File.WriteAllTextAsync(storage, storageManifest.Replace("list: true", "list: false", StringComparison.Ordinal), ct);
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, profile, "20-common-store.yaml"), """
                    apiVersion: agentstration.io/v1
                    kind: Store
                    metadata:
                      name: common-documentation
                    definition:
                      displayName: Common documentation
                      storage: { name: investigation-storage }
                      storeType: { id: local-content, version: 1.0.0 }
                    """, ct);
            }
            const string storeProfile = "borrowed-store-only";
            if (alreadyProvisioned)
            {
                var storeDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, storeProfile));
                foreach (var name in new[] { "05-storage.yaml", "10-store-profile.yaml", "20-common-store.yaml" })
                    File.Move(Path.Combine(directory.FullName, profile, name), Path.Combine(storeDirectory.FullName, name));
                var profileDefinition = await File.ReadAllTextAsync(Path.Combine(directory.FullName, profile, "profile.yaml"), ct);
                await File.WriteAllTextAsync(Path.Combine(storeDirectory.FullName, "profile.yaml"),
                    profileDefinition.Replace(profile, storeProfile, StringComparison.Ordinal), ct);
            }
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("Agentstration:Bootstrap:Path", directory.FullName);
            });
            var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
            await using var scope = factory.Services.CreateAsyncScope();
            var identities = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
            if (!await identities.IsPlatformAdministratorAsync(actor.PrincipalId, ct))
                await identities.AddPlatformAdministratorAsync(new(actor.PrincipalId, scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow()), ct);
            var bootstrap = scope.ServiceProvider.GetRequiredService<IBootstrapProfileApiService>();
            if (alreadyProvisioned)
            {
                var selection = new BootstrapProfileSelection([storeProfile]);
                var initial = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
                Assert.IsTrue(initial.CanApply, string.Join("\n", initial.Resources.Select(item => item.Message)));
                var applied = await bootstrap.ApplyAsync(selection, initial.Digest, actor.PrincipalId, ct);
                Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Definition.Status, applied.Definition.Error);
            }

            var preview = await bootstrap.PreviewAsync(new([profile]), actor.PrincipalId, ct);

            Assert.IsFalse(preview.CanApply);
            if (!alreadyProvisioned)
                Assert.AreEqual(BootstrapResourceDisposition.Create, preview.Resources.Single(item => item.Kind == "Store").Disposition);
            if (fault is "direct-disabled" or "direct-discovery")
                Assert.AreEqual(BootstrapResourceDisposition.Create, preview.Resources.Single(item => item.Kind == DataSourceResourceKinds.DataSource).Disposition);
            var invalidKind = fault == "projection-lifecycle" ? ProjectionKinds.Projection : KnowledgeKinds.Binding;
            Assert.AreEqual(BootstrapResourceDisposition.Invalid, preview.Resources.Single(item => item.Kind == invalidKind).Disposition);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void CopyProfile(string source, string destination, string name)
    {
        var target = Directory.CreateDirectory(Path.Combine(destination, name));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(source, name)))
            File.Copy(file, Path.Combine(target.FullName, Path.GetFileName(file)));
    }

    private sealed class LostAllocationReply(IStoreAllocation inner) : IStoreAllocation
    {
        private int dropped;
        private int droppedUnit;

        public async Task<StoreAllocationObservation> EnsureAsync(InstallationUid installation, StoreResource store,
            StoreProfileSnapshot profile, CancellationToken ct)
        {
            var result = await inner.EnsureAsync(installation, store, profile, ct);
            if (store.Provisioning?.ResolutionKey?.FunctionalOwner.Kind == KnowledgeKinds.Binding
                && result == StoreAllocationObservation.Ready && Interlocked.Exchange(ref droppedUnit, 1) == 0)
                return StoreAllocationObservation.Uncertain;
            return store.Name == "common-documentation" && result == StoreAllocationObservation.Ready
                && Interlocked.Exchange(ref dropped, 1) == 0 ? StoreAllocationObservation.Uncertain : result;
        }

        public Task<StoreAllocationObservation> InspectAsync(InstallationUid installation, StoreResource store,
            StoreProfileSnapshot profile, CancellationToken ct) => inner.InspectAsync(installation, store, profile, ct);

        public Task<StoreAllocationObservation> DeleteAsync(InstallationUid installation, StoreResource store,
            StoreProfileSnapshot profile, CancellationToken ct) => inner.DeleteAsync(installation, store, profile, ct);
    }

    private static string FindCatalog()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var catalog = Path.Combine(directory.FullName, "deploy", "bootstrap", "profiles");
            if (Directory.Exists(catalog)) return catalog;
        }
        throw new DirectoryNotFoundException("The repository Bootstrap catalog is unavailable.");
    }
}
