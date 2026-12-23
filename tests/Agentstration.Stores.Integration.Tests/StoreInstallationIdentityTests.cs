using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class StoreInstallationIdentityTests
{
    [TestMethod]
    public async Task ConcurrentInitializationCommitsOneNamespaceAndWillNotRepairDamagedIdentity()
    {
        var root = Directory.CreateTempSubdirectory("store-identity-");
        try
        {
            var database = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            var context = new CurrentRequestContext();
            var services = new ServiceCollection()
                .AddSingleton(TimeProvider.System)
                .AddSingleton<ICurrentRequestContext>(context)
                .AddSqliteControlPlane(database);
            await using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            var governance = provider.GetRequiredService<IResourceGovernanceContext>();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starters = Enumerable.Range(0, 4).Select(async _ =>
            {
                var bootstrap = new InstallationMetadata(store, context, governance);
                await start.Task;
                await bootstrap.InitializeAsync(default);
                return await bootstrap.ReadAsync(default);
            }).ToArray();
            start.SetResult();
            var identities = await Task.WhenAll(starters);
            Assert.AreNotEqual(Guid.Empty, identities.Distinct().Single().Value);

            var restarted = new InstallationMetadata(store, context, governance);
            await restarted.InitializeAsync(default);
            Assert.AreEqual(identities[0], await restarted.ReadAsync(default));
            using (context.PushSystem())
                await store.PutExactAsync(ResourceScopeRef.Instance, new FixtureResource
                {
                    ApiVersion = "agentstration.io/v1",
                    Kind = "IdentityProbe",
                    ScopeRef = ResourceScopeRef.Instance,
                    Metadata = new() { Name = "existing" }
                }, null, true, default);

            // Simulate a conflicting record, then a lost record, on the same populated disposable database.
            await using var connection = new SqliteConnection(database);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE ControlPlaneResources SET Payload = json_set(Payload, '$.generation', 2) WHERE Kind = 'InstallationMetadata'";
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => restarted.InitializeAsync(default));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => restarted.ReadAsync(default));
            command.CommandText = "DELETE FROM ControlPlaneResources WHERE Kind = 'InstallationMetadata'";
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => restarted.InitializeAsync(default));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => restarted.ReadAsync(default));
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed record FixtureResource : Resource;
}
