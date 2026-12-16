using System.Net;
using System.Net.Http.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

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
    public async Task BootstrapPinsNamedAgentOperationsAndDefersContextualStoresUntilAdmission()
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
        string commonMarker;
        Guid commonUid;
        try
        {
            var selection = new BootstrapProfileSelection(["knowledge-memory-offline", "knowledge-memory-agent"]);
            Guid uid;
            Guid memory;
            string offer;
            await using (var factory = CreateFactory(loseAllocationReply: true))
            {
                using var client = CreateClient(factory);
                await using var scope = factory.Services.CreateAsyncScope();
                var actor = await GetActorAsync(factory, ct);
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
                Assert.AreEqual(commonUid, (await GetCommonStoreAsync(factory, actor)).Uid);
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
                Assert.AreEqual("1.0.0", projection.Composition.ProjectionFlow.Version);
            }

            await using (var restarted = CreateFactory())
            {
                using var client = CreateClient(restarted);
                await using var scope = restarted.Services.CreateAsyncScope();
                var actor = await GetActorAsync(restarted, ct);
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
                await CheckStoresAsync(restarted, actor, 1);

                await using var worker = await AwpTestWorker.StartAsync(restarted);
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
                using (restarted.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor))
                {
                    var stores = await restarted.Services.GetRequiredService<IResourceStore>().ListExactAsync<StoreResource>(owner, StoreResourceKinds.Store, 0, 100, ct);
                    var privateStore = stores.Select(item => item.Value).Single(item => item.Provisioning?.Policy?.Visibility == StoreVisibility.Private);
                    Assert.AreEqual(memory, privateStore.Provisioning?.ResolutionKey?.BindingUid);
                    Assert.AreEqual(agent.Definition.PrivateStores.Single().Target.Profile, privateStore.Definition.ProfileVersion);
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
            builder.UseSetting("Agentstration:Bootstrap:Path", FindCatalog());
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

    private sealed class LostAllocationReply(IStoreAllocation inner) : IStoreAllocation
    {
        private int dropped;

        public async Task<StoreAllocationObservation> EnsureAsync(InstallationUid installation, StoreResource store,
            StoreProfileSnapshot profile, CancellationToken ct)
        {
            var result = await inner.EnsureAsync(installation, store, profile, ct);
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
