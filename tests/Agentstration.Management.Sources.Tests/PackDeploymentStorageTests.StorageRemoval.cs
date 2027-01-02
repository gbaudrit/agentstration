using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Ordered native Pack definition removal on SQLite")]
    [DataRow(true, DisplayName = "Ordered native Pack definition removal on PostgreSQL")]
    public async Task PackStoreProfileRemovalMustPrecedeItsStorage(bool postgres)
    {
        var token = TestContext.CancellationToken;
        using var root = new UpgradeDirectory();
        var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
            : $"Data Source={Path.Combine(root.Path, "pack-removal.db")};Pooling=False";
        if (string.IsNullOrEmpty(connection)) Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
        var actor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var scope = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var clock = new TestClock();
        await using var host = CreateHost(connection, postgres, actor, actor, clock);
        if (postgres)
        {
            await using var database = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync(token);
            await database.Database.MigrateAsync(token);
        }
        var context = host.GetRequiredService<CurrentRequestContext>();
        var store = host.GetRequiredService<IResourceStore>();
        var profiles = (IStoreProfilePersistence)store;
        var impact = (IPackDefinitionRemovalImpactStore)store;
        await store.InitializeAsync(token);
        await SeedWorkspaceAsync(host.GetRequiredService<IIdentityStore>(), actor, token);
        var empty = JsonSerializer.SerializeToElement(new { });
        var typeAddress = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default, StorageResourceKinds.StorageType, "local");
        StoredResource<StorageTypeResource> type;
        using (context.PushSystem())
        {
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            using var authority = governance.PushExact(ResourceGovernance.Core("storage.local", "1.0.0"), typeAddress);
            type = await store.GetExactAsync<StorageTypeResource>(typeAddress, token)
                ?? await store.PutExactAsync(typeAddress.ScopeRef, new StorageTypeResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    ScopeRef = typeAddress.ScopeRef,
                    Kind = typeAddress.Kind,
                    Generation = 1,
                    Metadata = new() { Name = typeAddress.Name },
                    Definition = new()
                    {
                        DisplayName = "Local Storage",
                        PreferredVersion = "1.0.0",
                        Versions = [new()
                        {
                            Version = "1.0.0", ConfigurationSchema = empty, SchemaDigest = StorageDigests.Schema(empty),
                            EnvelopeSchema = empty, EnvelopeSchemaDigest = StorageDigests.Schema(empty)
                        }]
                    }
                }, null, true, token);
        }

        using var caller = context.Push(actor);
        var tracker = host.GetRequiredService<PackDeploymentService>();
        var pack = new PackIdentity("fixture", "store-removal");
        var application = Guid.NewGuid();
        var release = new PackDeploymentRelease("1.0.0", new string('a', 64));
        var archive = new PackArchivePin(pack, release.Version, $"sha256:{release.ArchiveSha256}");
        var admitted = await tracker.BeginAsync(scope, pack, new(application, release, ["drafts"]), null, token);
        var profile = admitted.Value.Definition.LatestAttempt.Profiles.Single();
        var backendAddress = new ScopedResourceAddress(scope, pack.Namespace, StorageResourceKinds.Storage, "backend");
        var draftAddress = new ScopedResourceAddress(scope, pack.Namespace, StoreProfileKinds.Definition, "profile");
        var local = type.Value.Definition.Versions.Single(version => version.Version == "1.0.0");
        var backend = await tracker.ReconcileVerifiedProfileResourceAsync(archive, Provenance("backend.json"), backendAddress, null, null,
            ct => store.PutExactAsync(scope, new StorageResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = scope,
                Kind = backendAddress.Kind,
                Generation = 1,
                Metadata = new() { Name = backendAddress.Name, Namespace = pack.Namespace },
                Definition = new()
                {
                    DisplayName = "Content disabled",
                    Type = new()
                    {
                        Type = new(typeAddress.Name, typeAddress.ScopeRef, typeAddress.Namespace),
                        TypeUid = type.Value.Uid,
                        Version = local.Version,
                        SchemaDigest = local.SchemaDigest,
                        ContractDigest = local.ContractDigest
                    },
                    Configuration = empty,
                    Envelope = JsonSerializer.SerializeToElement(new { list = false, stat = false, read = false, write = false })
                }
            }, null, true, ct), token);
        var draft = await tracker.ReconcileVerifiedProfileResourceAsync(archive, Provenance("profile.json"), draftAddress, null, null,
            ct => profiles.PutStoreProfileDefinitionAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = scope,
                Kind = draftAddress.Kind,
                Generation = 1,
                Metadata = new() { Name = draftAddress.Name, Namespace = pack.Namespace },
                Definition = new("Unpublished Store profile", new(backendAddress, backend.Value.Uid, 1, StorageDigests.Binding(backend.Value.Definition)),
                    new("local-content", "1.0.0", "fixture"), empty, [new("ensure", "asc.store/1", "1.0.0")])
            }, null, ct), token);

        var backendRevision = Snapshot(backendAddress, backend.Value, backend.ETag);
        var draftRevision = Snapshot(draftAddress, draft.Value, draft.ETag);
        foreach (var revision in new[] { backendRevision, draftRevision })
            admitted = await tracker.RecordEffectAsync(scope, pack, application,
                new(Guid.NewGuid(), profile.Uid, PackDeploymentEffectKind.Managed, new(revision)), admitted.ETag, token);
        var active = await tracker.FinishAsync(scope, pack, application, PackDeploymentAttemptStatus.Succeeded, admitted.ETag, token);
        var removalApplication = Guid.NewGuid();
        var backendRemoval = Receipt("backend", backendRevision);
        var draftRemoval = Receipt("profile", draftRevision);
        var observed = await impact.ReadDefinitionRemovalImpactAsync(backendRevision, token);
        Assert.IsTrue(observed.NativeProofComplete);
        Assert.IsFalse(observed.InUse);
        Assert.AreEqual(draftRevision, observed.Consumers.Single());
        var unknown = await impact.ReadDefinitionRemovalImpactAsync(backendRevision with { ETag = "stale" }, token);
        Assert.IsFalse(unknown.NativeProofComplete);
        await Assert.ThrowsExactlyAsync<PackDefinitionInUseException>(() =>
            tracker.RemoveDefinitionAsync(pack, backendRemoval, backend.Value.Governance, token));

        await tracker.RemoveDefinitionAsync(pack, draftRemoval, draft.Value.Governance, token);
        var afterDraft = (await tracker.GetAsync(scope, pack, token))!;
        var predecessor = afterDraft.Value.Definition.GetRemovalReceipts().Single();
        Assert.IsTrue(predecessor.MatchesApproval(draftRemoval));
        Assert.AreEqual(afterDraft.ETag, predecessor.ResultingDeploymentETag);
        Assert.IsNull(await store.GetExactAsync<StoreProfileDefinitionResource>(draftAddress, token));
        await tracker.RemoveDefinitionAsync(pack, draftRemoval, draft.Value.Governance, token);
        Assert.AreEqual(afterDraft.ETag, (await tracker.GetAsync(scope, pack, token))?.ETag);

        var publication = new StoreProfileVersionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreProfileKinds.Version,
            ScopeRef = scope,
            Metadata = new() { Name = "profile-v1", Namespace = pack.Namespace },
            Definition = draftAddress,
            DefinitionUid = draft.Value.Uid,
            Version = "1.0.0",
            Digest = "fixture",
            Snapshot = new(draft.Value.Definition.Storage, draft.Value.Definition.StoreType, empty,
                new(backend.Value.Definition.Type, null, "fixture", []), null, StoreDeletionGuarantee.None),
            PublishedAt = clock.GetUtcNow()
        };
        var latePublication = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            profiles.CreateStoreProfileVersionAsync(draft, publication, token));
        Assert.AreEqual("The Store profile draft changed before publication.", latePublication.Message);

        Assert.IsEmpty((await impact.ReadDefinitionRemovalImpactAsync(backendRevision, token)).Consumers);
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            tracker.RemoveDefinitionAsync(pack, backendRemoval, backend.Value.Governance, token));
        Assert.AreEqual(backend.ETag, (await store.GetExactAsync<StorageResource>(backendAddress, token))?.ETag);
        backendRemoval = backendRemoval with { PreviousActionKey = draftRemoval.ActionKey };
        await tracker.RemoveDefinitionAsync(pack, backendRemoval, backend.Value.Governance, token);
        var afterBackend = (await tracker.GetAsync(scope, pack, token))!;
        Assert.IsNull(await store.GetExactAsync<StorageResource>(backendAddress, token));
        Assert.IsEmpty(afterBackend.Value.Definition.Active!.Profiles.Single().ManagedInventory);
        Assert.AreEqual(release, afterBackend.Value.Definition.Active.Release);
        var receipts = afterBackend.Value.Definition.GetRemovalReceipts().ToArray();
        Assert.HasCount(2, receipts);
        Assert.IsTrue(receipts[1].MatchesApproval(backendRemoval));
        Assert.AreEqual(afterBackend.ETag, receipts[1].ResultingDeploymentETag);

        var lateDraft = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => profiles.PutStoreProfileDefinitionAsync(
            draft.Value with { Uid = Guid.Empty, Metadata = draft.Value.Metadata with { Name = "late-profile" } },
            null, token));
        Assert.AreEqual("The Storage revision changed before the Store profile was written.", lateDraft.Message);

        ResourceBootstrapApplication Provenance(string location) => new("drafts", "drafts", "1.0.0", application, scope, location);
        PackDefinitionRemovalReceipt Receipt(string action, ResourceIdentitySnapshot target) =>
            new(removalApplication, action, active.Value.Uid, profile.Uid, application, active.ETag, target);
    }

    private static ResourceIdentitySnapshot Snapshot(ScopedResourceAddress address, Resource value, string etag) =>
        new(value.Uid, address.ScopeRef, address.Namespace, address.Kind, address.Name, value.Generation, null, etag);
}
