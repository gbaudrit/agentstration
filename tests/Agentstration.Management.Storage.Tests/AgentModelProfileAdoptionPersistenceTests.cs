using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class AgentModelProfileAdoptionPersistenceTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;

    [TestMethod]
    public async Task AdoptionAndReceiptSurviveRestartAndRejectAChangedReadSet()
    {
        var directory = Directory.CreateTempSubdirectory("agentstration-agent-adoption-");
        var connection = $"Data Source={Path.Combine(directory.FullName, "management.db")}";
        try
        {
            AgentModelProfileAdoptionWrite write;
            AgentModelProfileAdoptionResult result;
            StoredResource<AgentRevision> originalRevision;
            StoredResource<ModelProfileResource> adoptedProfile;
            StoredResource<RuntimeProfileResource> runtime;
            await using (var provider = Open(connection))
            {
                var store = provider.GetRequiredService<IResourceStore>();
                await store.InitializeAsync(default);
                var adoptions = provider.GetRequiredService<IAgentModelProfileAdoptionStore>();
                var profile = await store.PutExactAsync(Owner, new ModelProfileResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ModelResourceKinds.ModelProfile,
                    Metadata = new() { Name = "offline-model" },
                    ScopeRef = Owner,
                    Generation = 1,
                    Definition = new()
                    {
                        DisplayName = "Offline Model",
                        Provider = new("offline", Owner),
                        Model = new() { Name = "deterministic" },
                        Generation = new() { MaxOutputTokens = 512 }
                    }
                }, null, true, default);
                runtime = await store.PutExactAsync(Owner, new RuntimeProfileResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = RuntimeProfileResourceKinds.RuntimeProfile,
                    Metadata = new() { Name = "offline-runtime" },
                    ScopeRef = Owner,
                    Generation = 1,
                    Definition = new() { DisplayName = "Offline Runtime", RuntimeType = "microsoft-agent-framework" }
                }, null, true, default);
                var agent = await store.PutExactAsync(Owner, new AgentResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = AgentResourceKinds.Agent,
                    Metadata = new() { Name = "adopting-agent" },
                    ScopeRef = Owner,
                    Generation = 1,
                    Definition = new()
                    {
                        DisplayName = "Adopting Agent",
                        Instructions = "Use the published profile.",
                        ModelProfile = new(profile.Value.Name, Owner),
                        RuntimeProfile = new(runtime.Value.Name, Owner)
                    }
                }, null, true, default);
                originalRevision = await store.CreateImmutableAsync(Revision(agent.Value, Pin(profile.Value), Pin(runtime.Value)), default);
                adoptedProfile = await AdvanceProfileAsync(store, profile, 1024);
                write = Adoption(agent, originalRevision, adoptedProfile, runtime);

                var committed = await adoptions.CommitAsync(write, default);
                Assert.IsTrue(committed.FirstCommit);
                result = committed.Receipt.Result;
                Assert.AreEqual(AgentModelProfileAdoptionStatus.Published, result.Status, result.Reason);
                Assert.IsNotNull(result.Publication);
            }

            await using (var restarted = Open(connection))
            {
                var store = restarted.GetRequiredService<IResourceStore>();
                await store.InitializeAsync(default);
                var adoptions = restarted.GetRequiredService<IAgentModelProfileAdoptionStore>();
                var queries = restarted.GetRequiredService<IAgentResourceQueries>();
                var receipt = await adoptions.FindReceiptAsync(Owner, write.ActionId, default);
                Assert.IsNotNull(receipt);
                Assert.IsTrue(receipt.Evidence.Matches(write.Evidence));
                Assert.IsNull(receipt.Evidence.OtherDependencyUseProofs);
                Assert.AreEqual(result, receipt.Result);
                var replay = await adoptions.CommitAsync(write, default);
                Assert.IsFalse(replay.FirstCommit);
                Assert.AreEqual(result, replay.Receipt.Result);

                var published = result.Publication!;
                var agent = await store.GetExactAsync<AgentResource>(published.Agent.Address, default);
                Assert.IsNotNull(agent);
                Assert.AreEqual(write.Evidence.Agent.Uid, agent.Value.Uid);
                Assert.AreEqual(write.Evidence.Agent.Generation + 1, agent.Value.Generation);
                Assert.AreEqual(published.Agent.ETag, agent.ETag);
                Assert.AreEqual(JsonSerializer.Serialize(write.Agent!.Definition), JsonSerializer.Serialize(agent.Value.Definition));
                var revision = await queries.FindRevisionAsync(agent.Value.Uid, agent.Value.Generation, default);
                Assert.IsNotNull(revision);
                Assert.AreEqual(published.Revision.Uid, revision.Value.Uid);
                Assert.AreEqual(published.Revision.ETag, revision.ETag);
                Assert.AreEqual(Pin(adoptedProfile.Value), revision.Value.Definition.ModelProfilePin);
                Assert.AreEqual(Pin(runtime.Value), revision.Value.Definition.RuntimeProfilePin);
                var historical = await queries.FindRevisionAsync(agent.Value.Uid, originalRevision.Value.AgentVersion, default);
                Assert.IsNotNull(historical);
                Assert.AreEqual(originalRevision.ETag, historical.ETag);
                Assert.AreEqual(JsonSerializer.Serialize(originalRevision.Value), JsonSerializer.Serialize(historical.Value));

                var nextProfile = await AdvanceProfileAsync(store, adoptedProfile, 2048);
                var staleWrite = Adoption(agent, revision, nextProfile, runtime);
                _ = await store.PutExactAsync(Owner, runtime.Value with
                {
                    Generation = runtime.Value.Generation + 1,
                    Definition = runtime.Value.Definition with { DisplayName = "Concurrently updated Runtime" }
                }, runtime.ETag, false, default);

                var rejected = await adoptions.CommitAsync(staleWrite, default);
                Assert.IsFalse(rejected.FirstCommit);
                Assert.AreEqual(AgentModelProfileAdoptionStatus.Conflict, rejected.Receipt.Result.Status);
                Assert.IsNull(rejected.Receipt.Result.Publication);
                Assert.IsNull(await adoptions.FindReceiptAsync(Owner, staleWrite.ActionId, default));
                Assert.AreEqual(agent.ETag, (await store.GetExactAsync<AgentResource>(published.Agent.Address, default))?.ETag);
                Assert.IsNull(await queries.FindRevisionAsync(agent.Value.Uid, agent.Value.Generation + 1, default));
                Assert.HasCount(2, await store.ListExactAsync<AgentRevision>(Owner, AgentResourceKinds.AgentRevision, 0, 10, default));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task AdoptionRejectsRetainedUseChangesBeforeWritingEvenWhenTheResourceStampIsCurrent()
    {
        var directory = Directory.CreateTempSubdirectory("agentstration-agent-retained-use-");
        var connection = $"Data Source={Path.Combine(directory.FullName, "management.db")}";
        try
        {
            await using var provider = Open(connection);
            var store = provider.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            var tenant = Guid.NewGuid();
            var workspace = Guid.NewGuid();
            var owner = ResourceScopeRef.Workspace(workspace);
            var identity = provider.GetRequiredService<IIdentityStore>();
            await identity.AddTenantAsync(new(tenant, "adoption", "Adoption", TenantStatus.Active, DateTimeOffset.UnixEpoch), default);
            await identity.AddWorkspaceAsync(new(workspace, tenant, "adoption", "Adoption", WorkspaceStatus.Active, DateTimeOffset.UnixEpoch), default);
            var profile = await store.PutExactAsync(owner, new ModelProfileResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ModelResourceKinds.ModelProfile,
                Metadata = new() { Name = "offline-model" },
                ScopeRef = owner,
                Generation = 1,
                Definition = new() { DisplayName = "Offline Model", Provider = new("offline"), Model = new() { Name = "deterministic" } }
            }, null, true, default);
            var runtime = await store.PutExactAsync(Owner, new RuntimeProfileResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = RuntimeProfileResourceKinds.RuntimeProfile,
                Metadata = new() { Name = "offline-runtime" },
                ScopeRef = Owner,
                Generation = 1,
                Definition = new() { DisplayName = "Offline Runtime", RuntimeType = "microsoft-agent-framework" }
            }, null, true, default);
            var agent = await store.PutExactAsync(owner, new AgentResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = AgentResourceKinds.Agent,
                Metadata = new() { Name = "adopting-agent" },
                ScopeRef = owner,
                Generation = 1,
                Definition = new()
                {
                    DisplayName = "Adopting Agent",
                    Instructions = "Use the published profile.",
                    ModelProfile = new(profile.Value.Name, owner),
                    RuntimeProfile = new(runtime.Value.Name, Owner)
                }
            }, null, true, default);
            var policies = provider.GetRequiredService<IResourceAccessPolicyStore>();
            var allow = new ResourceAccessPolicy(new(runtime.Value.Uid, Owner, runtime.Value.Namespace, runtime.Value.Kind),
                [new(owner, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]);
            var policy = await policies.PutAsync(allow, null, default);
            var source = await store.CreateImmutableAsync(Revision(agent.Value, Pin(profile.Value), Pin(runtime.Value)), default);
            var target = await AdvanceProfileAsync(store, profile, 1024);
            var previousReview = Adoption(agent, source, target, runtime);
            var adoptions = provider.GetRequiredService<IAgentModelProfileAdoptionStore>();
            await AssertRejectedAsync(previousReview, AgentModelProfileAdoptionStatus.Conflict);
            var approved = WithPolicy(previousReview, policy.ETag);

            await policies.DeleteAsync(runtime.Value.Uid, Owner, policy.ETag, default);
            await AssertRejectedAsync(approved, AgentModelProfileAdoptionStatus.Denied);

            var restored = await policies.PutAsync(allow, null, default);
            await AssertRejectedAsync(approved, AgentModelProfileAdoptionStatus.Denied);
            var refreshed = WithPolicy(approved, restored.ETag);
            var committed = await adoptions.CommitAsync(refreshed, default);
            Assert.IsTrue(committed.FirstCommit);
            Assert.AreEqual(AgentModelProfileAdoptionStatus.Published, committed.Receipt.Result.Status);
            await policies.DeleteAsync(runtime.Value.Uid, Owner, restored.ETag, default);
            var replay = await adoptions.CommitAsync(refreshed, default);
            Assert.IsFalse(replay.FirstCommit);
            Assert.AreEqual(committed.Receipt.Result, replay.Receipt.Result);

            AgentModelProfileAdoptionWrite WithPolicy(AgentModelProfileAdoptionWrite write, string etag) => write with
            {
                Evidence = write.Evidence with { OtherDependencyUseProofs = [new(Version(runtime), Version(runtime), etag)] }
            };

            async Task AssertRejectedAsync(AgentModelProfileAdoptionWrite write, AgentModelProfileAdoptionStatus status)
            {
                var result = await adoptions.CommitAsync(write, default);
                Assert.IsFalse(result.FirstCommit);
                Assert.AreEqual(status, result.Receipt.Result.Status);
                Assert.IsNull(await adoptions.FindReceiptAsync(owner, write.ActionId, default));
                Assert.AreEqual(agent.ETag, (await store.GetExactAsync<AgentResource>(Version(agent).Address, default))?.ETag);
                Assert.HasCount(1, await store.ListExactAsync<AgentRevision>(owner, AgentResourceKinds.AgentRevision, 0, 10, default));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static AgentModelProfileAdoptionWrite Adoption(StoredResource<AgentResource> agent,
        StoredResource<AgentRevision> source, StoredResource<ModelProfileResource> profile, StoredResource<RuntimeProfileResource> runtime)
    {
        var next = agent.Value with { Generation = agent.Value.Generation + 1 };
        var evidence = new AgentModelProfileAdoptionEvidence(Version(agent), Version(source), source.Value.DefinitionHash,
            source.Value.Definition.ModelProfilePin!, Version(profile), [Version(runtime)]);
        return new(Guid.NewGuid(), evidence, next, Revision(next, Pin(profile.Value), Pin(runtime.Value)));
    }

    private static AgentRevision Revision(AgentResource agent, ResolvedResourceDependency profile, ResolvedResourceDependency runtime)
    {
        var definition = new AgentDefinitionCompiler().Compile(agent, new AgentDeploymentSpec
        {
            Environment = "test",
            RuntimeProfileName = runtime.Name,
            HostingMode = AgentHostingMode.InProcess
        }, modelProfilePin: profile, runtimeProfilePin: runtime);
        return new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentRevision,
            Metadata = new() { Name = AgentRevision.NameFor(agent.Name, agent.Generation), Namespace = agent.Namespace },
            ScopeRef = agent.ScopeRef,
            AgentUid = agent.Uid,
            AgentName = agent.Name,
            AgentNamespace = agent.Namespace,
            AgentVersion = agent.Generation,
            Definition = definition,
            DefinitionHash = definition.DefinitionHash,
            CreatedAt = DateTimeOffset.UnixEpoch,
            ProvisioningState = ProvisioningState.Succeeded
        };
    }

    private static Task<StoredResource<ModelProfileResource>> AdvanceProfileAsync(IResourceStore store,
        StoredResource<ModelProfileResource> profile, int maxTokens) =>
        store.PutExactAsync(profile.Value.ScopeRef!.Value, profile.Value with
        {
            Generation = profile.Value.Generation + 1,
            Definition = profile.Value.Definition with
            {
                Generation = profile.Value.Definition.Generation with { MaxOutputTokens = maxTokens }
            }
        }, profile.ETag, false, default);

    private static AgentAdoptionResourceVersion Version<T>(StoredResource<T> stored) where T : Resource =>
        new(stored.Value.ScopeRef!.Value, stored.Value.Namespace, stored.Value.Kind, stored.Value.Name, stored.Value.Uid, stored.Value.Generation, stored.ETag);

    private static ResolvedResourceDependency Pin(Resource resource) =>
        new(resource.Uid, resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Name, resource.Generation);

    private static ServiceProvider Open(string connection)
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ICurrentRequestContext, SystemOperationRequestContext>();
        services.AddSqliteResourceManagement(connection);
        return services.BuildServiceProvider();
    }
}
