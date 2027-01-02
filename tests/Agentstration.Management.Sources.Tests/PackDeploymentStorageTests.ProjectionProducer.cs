using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Projection and producer rebind atomically on SQLite")]
    [DataRow(true, DisplayName = "Projection and producer rebind atomically on PostgreSQL")]
    public async Task PackProjectionRebindPreservesStoreProducerPublications(bool postgres)
    {
        using var root = new TemporaryPackDirectory();
        var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
            : $"Data Source={Path.Combine(root.Path, "management.db")};Pooling=False";
        if (string.IsNullOrWhiteSpace(connection))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
        var token = TestContext.CancellationToken;
        var actor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var owner = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var ns = new ResourceNamespace("fixtures.variant");
        var projectionAddress = new ScopedResourceAddress(owner, ns, ProjectionKinds.Projection, "projection");
        var storeAddress = new ScopedResourceAddress(owner, ns, StoreResourceKinds.Store, "evidence");
        var clock = new TestClock();
        await using var host = CreateHost(connection, postgres, actor, actor, clock);
        if (postgres)
        {
            await using var db = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
        }
        var resources = host.GetRequiredService<IResourceStore>();
        await resources.InitializeAsync(token);
        await SeedWorkspaceAsync(host.GetRequiredService<IIdentityStore>(), actor, token);
        using var caller = host.GetRequiredService<CurrentRequestContext>().Push(actor);
        var management = host.GetRequiredService<IResourceGovernanceContext>();
        var governance = ResourceGovernance.Pack("nantes-profile", "fixtures.variant", "1.0.1");
        var model = new StoreModelRevision(Guid.NewGuid(), "1.0.0",
            new("$", "csdl", null, JsonSerializer.SerializeToElement(new { }), "model"), [new(Guid.NewGuid(), "Rows")], clock.GetUtcNow());
        StoredResource<StoreResource> store;
        using (management.PushExact(governance, storeAddress))
            store = await resources.PutExactAsync(owner, new StoreResource
            {
                ApiVersion = "agentstration.io/v1",
                Kind = storeAddress.Kind,
                Metadata = new() { Name = storeAddress.Name, Namespace = ns },
                Generation = 1,
                ModelRevisions = [model],
                Definition = new("Evidence", new(new(owner, ns, "Storage", "retained"), Guid.NewGuid(), 1, "storage"))
            }, null, true, token);
        var destination = new StructuredIngestionDesign(new(storeAddress, store.Value.Uid, model.Uid), model.EntitySets.Single().Uid)
        { Materialization = new(new(owner, ns, DataMaterializationKinds.DataMaterialization, "evidence"), Guid.NewGuid(), "1.0.0", "mapping") };
        StoredResource<ProjectionResource> projection;
        using (management.PushExact(governance, projectionAddress))
            projection = await resources.PutExactAsync(owner, new ProjectionResource
            {
                ApiVersion = "agentstration.io/v1",
                Kind = projectionAddress.Kind,
                Metadata = new() { Name = projectionAddress.Name, Namespace = ns },
                Generation = 1,
                Definition = new()
                {
                    DisplayName = "Projection",
                    StructuredOutput = destination,
                    ProjectionFlow = new() { Name = "workflow", Version = "1.0.0", UseActiveVersion = false }
                }
            }, null, true, token);
        var time = clock.GetUtcNow();
        var publication = new StoreProducerPublication(Guid.NewGuid(), "retained/run", "digest", time, time)
        { AdditionalReceipts = [new("retained/secondary", "secondary-digest")] };
        var binding = new StoreProducerBinding(Guid.NewGuid(),
            new(new(projectionAddress, projection.Value.Uid, projection.Value.Generation), new(destination.EntitySetUid),
                new(TimeSpan.FromMinutes(10), true), destination.Materialization), publication, "transient", time.AddMinutes(2));
        var refreshing = await SaveProducerAsync(binding with { RefreshUid = Guid.NewGuid() }, store.ETag);
        var application = new ResourceBootstrapApplication("variant", "business", "1.0.0", Guid.NewGuid(), owner, "projection.yaml");
        var successor = projection.Value with
        {
            Generation = 2,
            Definition = projection.Value.Definition with { ProjectionFlow = projection.Value.Definition.ProjectionFlow! with { Version = "1.0.1" } },
            PackVariantReceipt = new(application.ApplicationId, "approved-rebind", projection.ETag, Guid.NewGuid(), "1.0.1", "version-etag", "workflow-hash")
        };
        var atomic = (IProjectionStoreProducerRebindStore)resources;
        using (management.PushExact(governance, projectionAddress))
        using (management.PushBootstrap(application, (_, _, name, _) => name == projectionAddress.Name, (_, _, _, _, _) => { }))
        {
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => atomic.RebindProducerAsync(projectionAddress, projection,
                successor, new(storeAddress, store.Value.Uid, 1, refreshing.ETag, binding.Uid), token));
        }
        Assert.AreEqual(projection.ETag, (await resources.GetExactAsync<ProjectionResource>(projectionAddress, token))?.ETag);
        Assert.AreEqual(refreshing.ETag, (await resources.GetExactAsync<StoreResource>(storeAddress, token))?.ETag);
        var ready = await SaveProducerAsync(binding, refreshing.ETag);
        StoredResource<ProjectionResource> rebound;
        using (management.PushExact(governance, projectionAddress))
        using (management.PushBootstrap(application, (_, _, name, _) => name == projectionAddress.Name, (_, _, _, _, _) => { }))
        {
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => atomic.RebindProducerAsync(projectionAddress, projection,
                successor, new(storeAddress, store.Value.Uid, 1, refreshing.ETag, binding.Uid), token));
            rebound = await atomic.RebindProducerAsync(projectionAddress, projection, successor,
                new(storeAddress, store.Value.Uid, 1, ready.ETag, binding.Uid), token);
        }
        var after = (await resources.GetExactAsync<StoreResource>(storeAddress, token))!;
        var afterBinding = after.Value.Producers.Single();
        Assert.AreEqual(rebound.Value.PackVariantReceipt?.StoreProducer?.ETag, after.ETag);
        Assert.AreEqual(rebound.ETag, (await resources.GetExactAsync<ProjectionResource>(projectionAddress, token))?.ETag);
        Assert.AreEqual(projection.Value.Uid, rebound.Value.Uid);
        Assert.AreEqual(store.Value.Uid, after.Value.Uid);
        Assert.AreEqual(store.Value.Generation, after.Value.Generation);
        Assert.AreEqual(model.Uid, after.Value.ModelRevisions.Single().Uid);
        Assert.AreEqual(binding.Uid, afterBinding.Uid);
        Assert.AreEqual(rebound.Value.Generation, afterBinding.Configuration.Producer.Generation);
        Assert.AreEqual(binding.Failure, afterBinding.Failure);
        Assert.AreEqual(binding.RetryAfter, afterBinding.RetryAfter);
        Assert.AreEqual(publication.ExecutionUid, afterBinding.Publication?.ExecutionUid);
        Assert.IsTrue(afterBinding.Publication?.References(publication.Reference, publication.Digest) == true);
        Assert.IsTrue(afterBinding.Publication?.References("retained/secondary", "secondary-digest") == true);

        async Task<StoredResource<StoreResource>> SaveProducerAsync(StoreProducerBinding producer, string etag)
        {
            using var authority = management.PushExact(governance, storeAddress);
            return await resources.PutExactAsync(owner, store.Value with { Producers = [producer] }, etag, false, token);
        }
    }

    private sealed class TemporaryPackDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("agentstration-pack-producer-");
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }
}
