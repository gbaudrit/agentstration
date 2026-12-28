using Agentstration.Reconciliation.Contracts;
using Agentstration.ResourcePlanning.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourcePlanning.Tests;

[TestClass]
public sealed class ReconciliationExecutionStorageTests
{
    [TestMethod]
    public async Task PersistsTheFirstPlanAndOnlyUpdatesTheCurrentActorAndScopeCheckpoint()
    {
        var directory = Directory.CreateTempSubdirectory("agentstration-reconciliation-ledger-");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory.FullName, "planning.sqlite"),
            Pooling = false
        }.ToString();
        try
        {
            var factory = CreateFactory(connectionString);
            var planning = new SqliteResourcePlanRepository(factory);
            await planning.InitializeAsync(default);
            await using (var context = factory.CreateDbContext())
            {
                // Simulate a Resource Planning database created before the ledger table was introduced.
                await context.Database.ExecuteSqlRawAsync("DROP TABLE ReconciliationExecutionOperations");
            }
            await planning.InitializeAsync(default);

            var store = new SqliteReconciliationExecutionStore(factory);
            var key = new ReconciliationExecutionKey(Guid.NewGuid(), $"workspace:{Guid.NewGuid():D}", Guid.NewGuid());
            const string plan = """{"choices":["agent","flow"]}""";
            var initial = await store.GetOrCreateAsync(key, plan, """{"step":0}""", default);
            Assert.AreEqual(1L, initial.Version);
            Assert.AreEqual(initial, await store.GetOrCreateAsync(key, """{"choices":[]}""", "{}", default));

            const string checkpoint = """{"step":1,"receipt":"agent-published"}""";
            var updated = await store.TryUpdateAsync(key, initial.Version, checkpoint, default);
            Assert.IsNotNull(updated);
            Assert.AreEqual(2L, updated.Version);
            Assert.AreEqual(plan, updated.PlanJson);
            Assert.AreEqual(checkpoint, updated.StateJson);
            Assert.IsNull(await store.TryUpdateAsync(key, initial.Version, """{"step":2}""", default));

            var restarted = new SqliteReconciliationExecutionStore(CreateFactory(connectionString));
            Assert.AreEqual(updated, await restarted.GetAsync(key, default));
            Assert.IsNull(await restarted.GetAsync(key with { ActorId = Guid.NewGuid() }, default));
            var differentScope = key with { Scope = $"workspace:{Guid.NewGuid():D}" };
            Assert.IsNull(await restarted.GetAsync(differentScope, default));
            Assert.IsNull(await restarted.TryUpdateAsync(differentScope, updated.Version, "{}", default));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static ContextFactory CreateFactory(string connectionString) =>
        new(new DbContextOptionsBuilder<ResourcePlanningDbContext>().UseSqlite(connectionString).Options);

    private sealed class ContextFactory(DbContextOptions<ResourcePlanningDbContext> options) : IDbContextFactory<ResourcePlanningDbContext>
    {
        public ResourcePlanningDbContext CreateDbContext() => new(options);
    }
}
