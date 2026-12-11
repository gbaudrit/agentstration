using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Extensions;
using Agentstration.Extensions.Aep;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Runtime.Core;
using Agentstration.Schemas.Contracts;
using Agentstration.Security.Contracts;
using Agentstration.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ManagementPlaneTests
{
    [TestMethod]
    public async Task SqliteStoreGeneratesAndPreservesImmutableUid()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var created = await fixture.Store.PutAsync(Agent("assistant"), null, true, default);
        var updated = await fixture.Store.PutAsync(
            created.Value with { Definition = created.Value.Definition with { Description = "updated" } },
            created.ETag,
            false,
            default);

        Assert.AreNotEqual(Guid.Empty, created.Value.Uid);
        Assert.AreEqual(created.Value.Uid, updated.Value.Uid);
        var error = await Assert.ThrowsAsync<ResourceConcurrencyException>(() => fixture.Store.PutAsync(
            updated.Value with { Uid = Guid.NewGuid() }, updated.ETag, false, default));
        StringAssert.Contains(error.Message, "immutable");
    }

    [TestMethod]
    public async Task SqliteStoreEnforcesLogicalIdentityAndRoundTripsMetadata()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var desired = Agent("assistant") with
        {
            Metadata = new ResourceMetadata
            {
                Name = "assistant",
                Tags = new Dictionary<string, string> { ["environment"] = "test" },
                Annotations = new Dictionary<string, string> { ["note"] = "preserve-me" }
            }
        };

        var created = await fixture.Store.PutAsync(desired, null, true, default);
        await Assert.ThrowsAsync<ResourceConcurrencyException>(() => fixture.Store.PutAsync(Agent("assistant"), null, true, default));
        var key = new ResourceKey(AgentResourceKinds.Agent, "assistant");
        var loaded = await fixture.Store.GetAsync<AgentResource>(key, default);

        Assert.IsNotNull(loaded);
        Assert.AreEqual(created.Value.Uid, loaded.Value.Uid);
        Assert.AreEqual("test", loaded.Value.Metadata.Tags["environment"]);
        Assert.AreEqual("preserve-me", loaded.Value.Metadata.Annotations["note"]);
    }

    [TestMethod]
    public async Task SqliteStoreIsolatesHomonymousResourcesByNamespace()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var firstNamespace = new ResourceNamespace("team-a");
        var secondNamespace = new ResourceNamespace("team-b");
        var first = Agent("assistant") with { Metadata = new ResourceMetadata { Namespace = firstNamespace, Name = "assistant" } };
        var second = Agent("assistant") with { Metadata = new ResourceMetadata { Namespace = secondNamespace, Name = "assistant" } };

        await fixture.Store.PutAsync(first, null, true, default);
        await fixture.Store.PutAsync(second, null, true, default);

        var loadedFirst = await fixture.Store.GetAsync<AgentResource>(new ResourceKey(AgentResourceKinds.Agent, "assistant", firstNamespace), default);
        var loadedSecond = await fixture.Store.GetAsync<AgentResource>(new ResourceKey(AgentResourceKinds.Agent, "assistant", secondNamespace), default);
        Assert.AreEqual(firstNamespace, loadedFirst?.Value.Namespace);
        Assert.AreEqual(secondNamespace, loadedSecond?.Value.Namespace);
        Assert.IsNull(await fixture.Store.GetAsync<AgentResource>(new ResourceKey(AgentResourceKinds.Agent, "assistant"), default));

        await fixture.Store.DeleteAsync(new ResourceKey(AgentResourceKinds.Agent, "assistant", firstNamespace), loadedFirst!.ETag, default);
        Assert.IsNull(await fixture.Store.GetAsync<AgentResource>(new ResourceKey(AgentResourceKinds.Agent, "assistant", firstNamespace), default));
        Assert.IsNotNull(await fixture.Store.GetAsync<AgentResource>(new ResourceKey(AgentResourceKinds.Agent, "assistant", secondNamespace), default));
    }

    [TestMethod]
    public async Task SqliteStoreRejectsCallerSuppliedManagedGovernance()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var exception = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => fixture.Store.PutAsync(
            Agent("forged") with { Governance = ResourceGovernance.Core("agentstration.core") },
            null,
            true,
            default));

        StringAssert.Contains(exception.Message, "resource_governance_reserved");
    }

    [TestMethod]
    public async Task SqliteStoreAllowsOnlyExactManagerToMutateManagedResource()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var v1 = ResourceGovernance.Pack("/instances/local/InstalledPack/sample", "publisher/sample", "1.0.0");
        StoredResource<AgentResource> created;
        using (fixture.Governance.Push(v1))
            created = await fixture.Store.PutAsync(Agent("managed"), null, true, default);

        Assert.AreEqual(v1, created.Value.Governance);
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => fixture.Store.PutAsync(
            created.Value with { Definition = created.Value.Definition with { Description = "forbidden" } },
            created.ETag,
            false,
            default));
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => fixture.Store.DeleteAsync(
            new(AgentResourceKinds.Agent, "managed"), created.ETag, default));

        var wrong = ResourceGovernance.Pack("/instances/local/InstalledPack/other", "publisher/other", "1.0.0");
        using (fixture.Governance.Push(wrong))
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => fixture.Store.PutAsync(created.Value, created.ETag, false, default));

        var v2 = ResourceGovernance.Pack("/instances/local/InstalledPack/sample", "publisher/sample", "2.0.0");
        StoredResource<AgentResource> updated;
        using (fixture.Governance.Push(v2))
            updated = await fixture.Store.PutAsync(
                created.Value with { Definition = created.Value.Definition with { Description = "reconciled" } },
                created.ETag,
                false,
                default);

        Assert.AreEqual("2.0.0", updated.Value.Governance.Origin.Version);
        using (fixture.Governance.Push(v2))
            await fixture.Store.DeleteAsync(new(AgentResourceKinds.Agent, "managed"), updated.ETag, default);

        Assert.IsTrue(fixture.Audit.Events.Any(value => value.Action == SecurityAuditActions.ManagedResourceMutationDenied
            && value.Outcome == SecurityAuditOutcome.Failed
            && value.ReasonCode == "resource_managed"));
        Assert.IsTrue(fixture.Audit.Events.Count(value => value.Action == SecurityAuditActions.ManagedResourceReconciled) >= 3);
    }

    private static AgentResource Agent(string name) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = AgentResourceKinds.Agent,
        Metadata = new ResourceMetadata { Name = name },
        Definition = new AgentProperties
        {
            DisplayName = name,
            Description = "A test agent",
            Instructions = "Answer carefully.",
            ModelProfile = new ResourceReference("reasoning-default")
        }
    };

    private sealed class StoreFixture : IAsyncDisposable
    {
        private readonly string directory;
        private readonly ServiceProvider services;
        public IResourceStore Store { get; }
        public IResourceGovernanceContext Governance { get; }
        public RecordingAuditWriter Audit { get; }

        private StoreFixture(string directory, ServiceProvider services, IResourceStore store, IResourceGovernanceContext governance, RecordingAuditWriter audit)
        {
            this.directory = directory;
            this.services = services;
            Store = store;
            Governance = governance;
            Audit = audit;
        }

        public static async Task<StoreFixture> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"agentstration-resource-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var audit = new RecordingAuditWriter();
            var services = new ServiceCollection()
                .AddSingleton(TimeProvider.System)
                .AddSingleton<ICurrentRequestContext, SystemOperationRequestContext>()
                .AddSingleton<ISecurityAuditWriter>(audit)
                .AddSqliteControlPlane($"Data Source={Path.Combine(directory, "control-plane.db")};Pooling=False")
                .BuildServiceProvider();
            var store = services.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            return new StoreFixture(directory, services, store, services.GetRequiredService<IResourceGovernanceContext>(), audit);
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class RecordingAuditWriter : ISecurityAuditWriter
    {
        public List<SecurityAuditWrite> Events { get; } = [];

        public Task WriteAsync(SecurityAuditWrite entry, CancellationToken cancellationToken)
        {
            Events.Add(entry);
            return Task.CompletedTask;
        }
    }
}
