using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Storage.PostgreSql;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.TestFixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed partial class SourceParameterMaterializationStorageTests
{
    [TestMethod]
    public async Task SqliteCommitsAndReplaysScopedParameterEvidence()
    {
        var directory = Directory.CreateTempSubdirectory("agentstration-parameter-materialization-");
        try
        {
            await ExerciseAsync($"Data Source={Path.Combine(directory.FullName, "management.db")};Pooling=False", postgres: false);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [TestCategory("PostgreSql")]
    public async Task PostgreSqlCommitsAndReplaysScopedParameterEvidence()
    {
        var connection = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connection))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
        await ExerciseAsync(connection, postgres: true);
    }

    private async Task ExerciseAsync(string connection, bool postgres)
    {
        var token = TestContext.CancellationToken;
        var source = new PinnedParameterSourceFixture();
        var firstActor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var secondActor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var firstWorkspace = ResourceScopeRef.Workspace(firstActor.WorkspaceId);
        var secondWorkspace = ResourceScopeRef.Workspace(secondActor.WorkspaceId);
        ResourceCatalogMaterializationReceipt first;
        ResourceCatalogMaterializationReceipt second;
        await using (var host = CreateHost(connection, postgres, firstActor, secondActor))
        {
            await InitializeStorageAsync(host, postgres, token);
            var store = host.GetRequiredService<IResourceStore>();
            var identityStore = host.GetRequiredService<IIdentityStore>();
            await SeedWorkspaceAsync(identityStore, firstActor, token);
            await SeedWorkspaceAsync(identityStore, secondActor, token);

            var actorContext = host.GetRequiredService<CurrentRequestContext>();
            var receiptStore = new ConcurrentReceiptGate(host.GetRequiredService<IResourceCatalogMaterializationStore>(), firstWorkspace);
            var (provisioning, _) = Services(host, source, receiptStore);
            using (actorContext.Push(firstActor))
            {
                var attempts = await Task.WhenAll(
                    provisioning.MaterializeAsync(source.Selector, firstWorkspace, token),
                    provisioning.MaterializeAsync(source.Selector, firstWorkspace, token));
                Assert.AreEqual(1, attempts.Count(attempt => attempt.Created));
                Assert.AreEqual(2, receiptStore.InitialLookups);
                first = attempts[0].Receipt;
                Assert.AreEqual(first.Native, attempts[1].Receipt.Native);
                Assert.AreEqual(first.Proof.Fingerprint(), attempts[1].Receipt.Proof.Fingerprint());
                Assert.AreEqual(first.Native.Uid, (await store.ListExactAsync<ParameterResource>(
                    firstWorkspace, ParameterResourceKinds.Parameter, 0, 10, token)).Single().Value.Uid);
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
                    provisioning.MaterializeAsync(source.Selector, secondWorkspace, token));
            }

            using (actorContext.Push(secondActor))
            {
                var fingerprint = first.Proof.Fingerprint();
                var missing = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() =>
                    provisioning.VerifyNativeReferenceAsync(fingerprint, secondWorkspace, token));
                Assert.AreEqual("catalog_materialization_receipt_missing", missing.Issues.Single().Code);

                var created = await provisioning.MaterializeAsync(source.Selector, secondWorkspace, token);
                Assert.IsTrue(created.Created);
                second = created.Receipt;
                Assert.AreEqual(fingerprint, second.Proof.Fingerprint());
                Assert.AreNotEqual(first.Native.Uid, second.Native.Uid);
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
                    provisioning.VerifyNativeReferenceAsync(fingerprint, firstWorkspace, token));
            }

            using (actorContext.Push(firstActor with { PrincipalId = Guid.NewGuid() }))
            {
                await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() =>
                    provisioning.VerifyNativeReferenceAsync(first.Proof.Fingerprint(), firstWorkspace, token));
            }
        }

        await using var restarted = CreateHost(connection, postgres, firstActor, secondActor);
        var restartedContext = restarted.GetRequiredService<CurrentRequestContext>();
        var restartedReceipts = restarted.GetRequiredService<IResourceCatalogMaterializationStore>();
        var (restartedProvisioning, parameters) = Services(restarted, source, restartedReceipts);
        var stoppedSourceReads = source.Reads;
        source.Available = false;
        using (restartedContext.Push(secondActor))
        {
            var exact = await restartedProvisioning.VerifyNativeReferenceAsync(second.Proof.Fingerprint(), secondWorkspace, token);
            Assert.AreEqual(second.Native.Uid, exact.Uid);
            Assert.AreEqual(stoppedSourceReads, source.Reads);
        }

        using (restartedContext.Push(firstActor))
        {
            var fingerprint = first.Proof.Fingerprint();
            var storedReceipt = await restartedReceipts.FindCatalogMaterializationAsync(firstWorkspace, fingerprint, token);
            Assert.IsNotNull(storedReceipt);
            Assert.AreEqual(first.Native, storedReceipt.Native);
            Assert.AreEqual(SourceParameterProvisioning.SourceOriginFormat, storedReceipt.Proof.Origin.Format);
            Assert.AreEqual("caption.json", storedReceipt.Proof.ManifestPath);
            var firstProof = JsonSerializer.Serialize(storedReceipt.Proof, JsonSerializerOptions.Web);
            Assert.IsFalse(firstProof.Contains(PinnedParameterSourceFixture.Caption, StringComparison.Ordinal));
            Assert.IsFalse(firstProof.Contains("\"definition\"", StringComparison.Ordinal));

            var original = await parameters.GetExactAsync(firstWorkspace, first.Native.Name, token);
            Assert.IsNotNull(original);
            var resourceJson = JsonSerializer.Serialize(original.Value, JsonSerializerOptions.Web);
            Assert.IsFalse(resourceJson.Contains("source.acme.official", StringComparison.Ordinal));
            Assert.IsFalse(resourceJson.Contains(first.Proof.IndexDigest, StringComparison.Ordinal));
            Assert.AreEqual(ResourceGovernance.User, original.Value.Governance);
            var edited = await parameters.PutExactAsync(firstWorkspace, original.Value.Name,
                original.Value.Definition with { Value = JsonSerializer.SerializeToElement("edited") }, original.ETag, token);
            Assert.AreEqual(2L, edited.Value.Generation);
            var stale = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() =>
                restartedProvisioning.VerifyNativeReferenceAsync(fingerprint, firstWorkspace, token));
            Assert.AreEqual("catalog_native_reference_stale", stale.Issues.Single().Code);
            Assert.AreEqual(first.Native, (await restartedReceipts.FindCatalogMaterializationAsync(firstWorkspace, fingerprint, token))?.Native);

            // A duplicate receipt fails after the resource insert has been staged. The transaction must roll it back.
            await parameters.DeleteExactAsync(firstWorkspace, original.Value.Name, edited.ETag, token);
            var invalid = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() =>
                restartedReceipts.CreateWithCatalogMaterializationAsync(firstWorkspace, original.Value with { Uid = Guid.Empty },
                    first.Proof with { ContentDigest = "malformed" }, token));
            Assert.AreEqual("catalog_materialization_digest_invalid", invalid.Issues.Single().Code);
            Assert.IsNull(await parameters.GetExactAsync(firstWorkspace, original.Value.Name, token));
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
                restartedReceipts.CreateWithCatalogMaterializationAsync(firstWorkspace,
                    original.Value with { Uid = Guid.Empty }, first.Proof, token));
            Assert.IsNull(await parameters.GetExactAsync(firstWorkspace, original.Value.Name, token));
            Assert.AreEqual(first.Native, (await restartedReceipts.FindCatalogMaterializationAsync(firstWorkspace, fingerprint, token))?.Native);
        }
    }

    private static ServiceProvider CreateHost(string connection, bool postgres, RequestContext first, RequestContext second)
    {
        var services = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<CurrentRequestContext>()
            .AddSingleton<ICurrentRequestContext>(provider => provider.GetRequiredService<CurrentRequestContext>())
            .AddSingleton<IRequestContextScopeFactory>(provider => provider.GetRequiredService<CurrentRequestContext>())
            .AddSingleton<IAuthorizationService>(new FixtureAuthorization(first.PrincipalId, second.PrincipalId))
            .AddSingleton<IPlatformAuthorizationService, PlatformAuthorizationService>()
            .AddSingleton<IResourceScopeOperations, ResourceScopeOperationService>()
            .AddSingleton<DescendantResourceUseAuthorizer>()
            .AddSingleton<IResourceIdentityCatalog, ResourceIdentityCatalog>();
        if (postgres) services.AddPostgreSqlResourceManagement(connection);
        else services.AddSqliteResourceManagement(connection);
        return services.BuildServiceProvider();
    }

    private static (SourceParameterProvisioning Provisioning, ParameterManagementService Parameters) Services(
        ServiceProvider host, PinnedParameterSourceFixture source, IResourceCatalogMaterializationStore receipts)
    {
        var scopeAccess = host.GetRequiredService<DescendantResourceUseAuthorizer>();
        var (materializer, parameters) = Materializer(host, receipts);
        return (new(source.Catalog, scopeAccess, materializer), parameters);
    }

    private static (EditableParameterMaterializer Materializer, ParameterManagementService Parameters) Materializer(
        ServiceProvider host, IResourceCatalogMaterializationStore receipts)
    {
        var scopeOperations = host.GetRequiredService<IResourceScopeOperations>();
        var scopeAccess = host.GetRequiredService<DescendantResourceUseAuthorizer>();
        var parameters = new ParameterManagementService(host.GetRequiredService<IResourceStore>(), scopeOperations, scopeAccess, [], receipts);
        return (new(parameters, scopeOperations, host.GetRequiredService<IResourceIdentityCatalog>(),
            receipts, host.GetRequiredService<IResourceGovernanceContext>(), new FixtureVersion()), parameters);
    }

    private static async Task InitializeStorageAsync(ServiceProvider host, bool postgres, CancellationToken token)
    {
        if (postgres)
        {
            var factory = host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>();
            await using var db = await factory.CreateDbContextAsync(token);
            Assert.IsFalse(db.Database.HasPendingModelChanges());
            await db.Database.MigrateAsync(token);
        }
        await host.GetRequiredService<IResourceStore>().InitializeAsync(token);
    }

    private static async Task SeedWorkspaceAsync(IIdentityStore identity, RequestContext actor, CancellationToken token)
    {
        await identity.AddTenantAsync(new(actor.TenantId, $"t-{actor.TenantId:N}", "Materialization Tenant", TenantStatus.Active, DateTimeOffset.UnixEpoch), token);
        await identity.AddWorkspaceAsync(new(actor.WorkspaceId, actor.TenantId, $"w-{actor.WorkspaceId:N}",
            "Materialization Workspace", WorkspaceStatus.Active, DateTimeOffset.UnixEpoch), token);
    }

    private sealed class FixtureAuthorization(Guid first, Guid second) : IAuthorizationService
    {
        private static readonly IReadOnlySet<string> Permissions = new HashSet<string>(StringComparer.Ordinal)
        {
            AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesWrite, AuthorizationPermissions.ResourcesDelete
        };

        public Task<IReadOnlySet<string>> GetPermissionsAsync(RequestContext context, CancellationToken cancellationToken) =>
            Task.FromResult(context.PrincipalId == first || context.PrincipalId == second ? Permissions : new HashSet<string>());

        public async Task<bool> HasPermissionAsync(RequestContext context, string permission, CancellationToken cancellationToken) =>
            (await GetPermissionsAsync(context, cancellationToken)).Contains(permission);

        public async Task EnsurePermissionAsync(RequestContext context, string permission, CancellationToken cancellationToken)
        {
            if (!await HasPermissionAsync(context, permission, cancellationToken)) throw new AuthorizationDeniedException(permission);
        }
    }

    private sealed class FixtureVersion : IAgentstrationVersionProvider
    {
        public string CurrentVersion => "1.2.3";
    }

    private sealed class ConcurrentReceiptGate(IResourceCatalogMaterializationStore store, ResourceScopeRef first)
        : IResourceCatalogMaterializationStore
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int initialLookups;

        public int InitialLookups => Volatile.Read(ref initialLookups);

        public async Task<ResourceCatalogMaterializationReceipt?> FindCatalogMaterializationAsync(
            ResourceScopeRef owner, string fingerprint, CancellationToken cancellationToken)
        {
            var receipt = await store.FindCatalogMaterializationAsync(owner, fingerprint, cancellationToken);
            if (owner == first && receipt is null && !release.Task.IsCompleted)
            {
                if (Interlocked.Increment(ref initialLookups) == 2) release.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            return receipt;
        }

        public Task<ResourceCatalogMaterializationReceipt> CreateWithCatalogMaterializationAsync<T>(
            ResourceScopeRef owner, T resource, ResourceCatalogMaterializationProof proof, CancellationToken cancellationToken) where T : Resource =>
            store.CreateWithCatalogMaterializationAsync(owner, resource, proof, cancellationToken);
    }

    public TestContext TestContext { get; set; } = null!;
}
