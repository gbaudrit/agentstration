using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class AepBundleInventoryStorageTests
{
    [TestMethod]
    [DataRow("Changed display name", "1.0.0")]
    [DataRow("Crawl tools", "2.0.0")]
    public async Task PersistedToolSetDraftChangesInvalidateTheRecordedInventory(string displayName, string version)
    {
        var directory = Directory.CreateTempSubdirectory("aep-bundle-inventory-");
        try
        {
            await using var provider = new ServiceCollection()
                .AddSingleton(TimeProvider.System)
                .AddSingleton<ICurrentRequestContext, SystemOperationRequestContext>()
                .AddSqliteControlPlane($"Data Source={Path.Combine(directory.FullName, "management.db")};Pooling=False")
                .BuildServiceProvider();
            var store = provider.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            var scope = await CreateWorkspaceAsync(provider.GetRequiredService<IIdentityStore>());
            var governance = ResourceGovernance.Extension("crawl-bundle", "crawl", "1.0.0");
            using var owner = provider.GetRequiredService<IResourceGovernanceContext>().Push(governance);
            var original = await store.PutExactAsync(scope, new ToolSetResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolSet,
                Metadata = new() { Name = "crawl-tools" },
                Generation = 1,
                Definition = new() { DisplayName = "Crawl tools", Version = "1.0.0" }
            }, null, true, default);
            var evidence = AepBundleInventory.Describe(original.Value, scope);
            var installation = await store.PutExactAsync(scope, Installation(scope, evidence), null, true, default);
            var changedDefinition = original.Value.Definition with { DisplayName = displayName, Version = version };

            await store.PutExactAsync(scope, original.Value with { Definition = changedDefinition }, original.ETag, false, default);
            var draft = await store.GetExactAsync<ToolSetResource>(
                ScopedResourceAddress.Create(scope, evidence.Namespace, evidence.Kind, evidence.Name), default);
            var recorded = await store.GetExactAsync<ExtensionBundleInstallationResource>(
                ScopedResourceAddress.Create(scope, installation.Value.Namespace, installation.Value.Kind, installation.Value.Name), default);

            Assert.IsNotNull(draft);
            Assert.IsNotNull(recorded);
            Assert.AreEqual(evidence, recorded.Value.Definition.ManagedResources.Single());
            Assert.AreEqual(governance, draft.Value.Governance);
            Assert.AreEqual(displayName, draft.Value.Definition.DisplayName);
            Assert.AreEqual(version, draft.Value.Definition.Version);
            var observed = AepBundleInventory.Describe(draft.Value, scope);
            var definitionBytes = JsonSerializer.SerializeToUtf8Bytes(changedDefinition, AepProtocol.JsonOptions);
            Assert.AreEqual(evidence.Uid, observed.Uid);
            Assert.AreEqual(evidence.Generation, observed.Generation);
            Assert.AreEqual(version, observed.Version);
            Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(definitionBytes)), observed.DefinitionHash);
            Assert.AreNotEqual(evidence.DefinitionHash, observed.DefinitionHash);
            var error = Assert.ThrowsExactly<AepBundleConflictException>(() =>
                AepBundleInventory.VerifyRecordedResources(recorded.Value.Definition.ManagedResources, [observed]));
            Assert.AreEqual("extension_bundle_resource_drift", error.Code);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<ResourceScopeRef> CreateWorkspaceAsync(IIdentityStore identities)
    {
        var tenantId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        await identities.AddTenantAsync(new(tenantId, "tenant", "Tenant", TenantStatus.Active, DateTimeOffset.UnixEpoch), default);
        await identities.AddWorkspaceAsync(new(workspaceId, tenantId, "workspace", "Workspace", WorkspaceStatus.Active, DateTimeOffset.UnixEpoch), default);
        return ResourceScopeRef.Workspace(workspaceId);
    }

    private static ExtensionBundleInstallationResource Installation(ResourceScopeRef scope, ExtensionManagedResource evidence) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ExtensionKinds.ExtensionBundleInstallation,
        Metadata = new() { Name = "crawl-bundle" },
        ScopeRef = scope,
        Definition = new()
        {
            Registration = new("paired-crawl", scope),
            ExtensionId = "crawl",
            ExtensionVersion = "1.0.0",
            BundleId = "crawl-tools",
            BundleVersion = "1.0.0",
            BundleDigest = "test-digest",
            State = ExtensionBundleInstallationState.Installed,
            ManagedResources = [evidence]
        }
    };
}
