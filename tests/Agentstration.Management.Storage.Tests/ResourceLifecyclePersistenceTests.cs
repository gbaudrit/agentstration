using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.PostgreSql;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;
using SqliteContext = Agentstration.ResourceManagement.Storage.Sqlite.ResourceManagementDbContext;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ResourceLifecyclePersistenceTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Lifecycle persistence on SQLite")]
    [DataRow(true, DisplayName = "Lifecycle persistence on PostgreSQL")]
    public async Task LifecycleUsesExactIdentitySurvivesRestartAndKeepsVersionVisibilityIndependent(bool postgres)
    {
        var root = Directory.CreateTempSubdirectory("agentstration-lifecycle-");
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection)) Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL lifecycle persistence.");
            var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
            var foreign = ResourceScopeRef.Workspace(Guid.NewGuid());
            var flow = new ResourceLifecycleTarget(Guid.NewGuid(), new(owner, ResourceNamespace.Default, "Flow", "published"));
            var firstVersion = new ResourceLifecycleTarget(flow.Uid, flow.Address with { Kind = "FlowVersion" }, "1.0.0");
            var secondVersion = firstVersion with { Version = "2.0.0" };
            var wrongAddress = firstVersion with { Address = firstVersion.Address with { ScopeRef = foreign } };
            var nativeVersion = new ResourceLifecycleTarget(Guid.NewGuid(), new(owner, ResourceNamespace.Default, "ToolSetVersion", "native"), "1.0.0");
            var embeddedVersion = new ResourceLifecycleTarget(Guid.NewGuid(), new(owner, ResourceNamespace.Default, ResourceLifecycleKinds.StorageTypeVersion, "storage-type"), "1.0.0");
            var modelRevision = new ResourceLifecycleTarget(Guid.NewGuid(), new(owner, ResourceNamespace.Default,
                ResourceLifecycleKinds.StoreModelRevision, "store"), "1.0.0");
            var mappingVersion = new ResourceLifecycleTarget(Guid.NewGuid(), new(owner, ResourceNamespace.Default,
                ResourceLifecycleKinds.DataMaterializationVersion, "mapping"), "1.0.0");
            ResourceLifecycleSnapshot written;

            await using (var host = Open(connection!, postgres))
            {
                if (postgres)
                {
                    await using var db = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync();
                    await db.Database.MigrateAsync();
                    await db.Database.MigrateAsync();
                }
                else
                {
                    await host.GetRequiredService<IResourceStore>().InitializeAsync(default);
                    // Reopen a schema created before the lifecycle table was present.
                    await using var db = await host.GetRequiredService<IDbContextFactory<SqliteContext>>().CreateDbContextAsync();
                    await db.Database.ExecuteSqlRawAsync("DROP TABLE ResourceLifecycles");
                }
                await host.GetRequiredService<IResourceStore>().InitializeAsync(default);
                var store = host.GetRequiredService<IResourceLifecycleStore>();
                Assert.IsNull(await store.GetAsync(flow, default));
                await store.PutAsync(new(flow), null, default);
                await store.PutAsync(new(secondVersion), null, default);
                await store.PutAsync(new(nativeVersion, IsListed: false), null, default);
                await store.PutAsync(new(embeddedVersion, IsListed: false), null, default);
                await store.PutAsync(new(modelRevision, IsListed: false), null, default);
                await store.PutAsync(new(mappingVersion, IsListed: false), null, default);
                ResourceLifecycleState hidden = new(firstVersion, IsListed: false, IsDeprecated: true, Replacement: secondVersion);
                var writes = await Task.WhenAll(TryWriteAsync(store, hidden, null), TryWriteAsync(store, hidden, null));
                written = writes.OfType<ResourceLifecycleSnapshot>().Single();
                Assert.IsNull(await store.GetAsync(wrongAddress, default));
                await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => store.PutAsync(hidden with { Target = wrongAddress }, written.ETag, default));
                await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => store.PutAsync(hidden with { Target = wrongAddress }, null, default));
            }

            await using var reopened = Open(connection!, postgres);
            await reopened.GetRequiredService<IResourceStore>().InitializeAsync(default);
            var persisted = reopened.GetRequiredService<IResourceLifecycleStore>();
            Assert.AreEqual(written, await persisted.GetAsync(firstVersion, default));
            Assert.IsFalse((await persisted.GetAsync(secondVersion, default))!.State.IsDeprecated);
            Assert.IsEmpty(await persisted.FindUnlistedAsync([flow.Uid, embeddedVersion.Uid, modelRevision.Uid, mappingVersion.Uid], default));
            Assert.IsTrue((await persisted.FindUnlistedAsync([flow.Uid, nativeVersion.Uid], default)).SetEquals([nativeVersion.Uid]));
            Assert.IsTrue((await persisted.FindUnlistedTargetsAsync([flow, firstVersion, secondVersion, wrongAddress, embeddedVersion, modelRevision, mappingVersion], default))
                .SetEquals([firstVersion, embeddedVersion, modelRevision, mappingVersion]));
            Assert.IsEmpty(await persisted.ListAsync(foreign, 0, 100, default));
            Assert.HasCount(7, await persisted.ListAsync(owner, 0, 100, default));
            Assert.HasCount(1, await persisted.ListAsync(owner, 1, 1, default));

            var proposed = written.State with { IsListed = true };
            var updates = await Task.WhenAll(TryWriteAsync(persisted, proposed, written.ETag), TryWriteAsync(persisted, proposed, written.ETag));
            var updated = updates.OfType<ResourceLifecycleSnapshot>().Single();
            Assert.AreNotEqual(written.ETag, updated.ETag);
            Assert.AreEqual(updated, await persisted.GetAsync(firstVersion, default));
            Assert.IsEmpty(await persisted.FindUnlistedTargetsAsync([firstVersion], default));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void PostgreSqlIdempotentScriptAddsTheLifecycleTableAndItsExactVersionKey()
    {
        var options = new DbContextOptionsBuilder<PostgreSqlContext>().UseNpgsql("Host=localhost;Database=script_only").Options;
        using var db = new PostgreSqlContext(options);
        var script = db.GetService<IMigrator>().GenerateScript("20261227140000_AddAgentToolSetAdoptions",
            "20261227150000_AddResourceLifecycles", MigrationsSqlGenerationOptions.Idempotent);
        StringAssert.Contains(script, "CREATE TABLE management.\"ResourceLifecycles\"");
        StringAssert.Contains(script, "PRIMARY KEY (\"Uid\", \"Kind\", \"Version\")");
        StringAssert.Contains(script, "IF NOT EXISTS");
    }

    private static async Task<ResourceLifecycleSnapshot?> TryWriteAsync(IResourceLifecycleStore store, ResourceLifecycleState state, string? etag)
    {
        try { return await store.PutAsync(state, etag, default); }
        catch (ResourceConcurrencyException) { return null; }
    }

    private static ServiceProvider Open(string connection, bool postgres)
    {
        var services = new ServiceCollection().AddSingleton(TimeProvider.System);
        if (postgres) services.AddPostgreSqlResourceManagement(connection);
        else services.AddSqliteResourceManagement(connection);
        return services.BuildServiceProvider();
    }
}
