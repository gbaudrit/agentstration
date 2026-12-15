using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Infrastructure.Packs;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class PortableInformationPackApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task SamePackPublishesExactContractsAgainstDifferentLocalStorages()
    {
        PackArchive archive;
        StorageRevisionReference storageA;
        (StoreProfileVersionResource Store, KnowledgeVersionResource Knowledge) firstPublications;
        await using (var first = Factory())
        {
            using var client = first.CreateClient();
            storageA = await ConfigureStorageAsync(client, "documentation-a");
            var profile = await SelectTypeAsync(client, storageA);
            archive = Archive(profile.Type);
            firstPublications = await InstallAsync(first.Services, archive, storageA);
            using var system = first.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var packs = first.Services.GetRequiredService<PackManagementService>();
            var identity = new PackIdentity(archive.Manifest.Metadata.Publisher, archive.Manifest.Metadata.Name);
            await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.UninstallAsync(identity, default));
            var installed = await packs.GetAsync(identity, default);
            Assert.AreEqual(InstalledPackState.Installed, installed!.Value.Definition.State);
            Assert.HasCount(2, installed.Value.Definition.ManagedResources);
            var catalog = first.Services.GetRequiredService<WorkspacePackResourceCatalog>();
            var bindings = new Dictionary<ResourceAddress, string> { [storageA.Storage.Address] = "documentation-storage" };
            var exported = new List<PackResourceDocument>();
            foreach (var document in archive.Resources)
            {
                var content = await catalog.ExportAsync(new(document.Kind, document.Name, identity.Namespace), bindings, default);
                Assert.AreEqual("1.0.0", content.GetProperty("publication").GetString());
                exported.Add(document with { Manifest = content });
            }
            archive = archive with { Resources = exported };
        }

        await using var second = Factory();
        using var secondClient = second.CreateClient();
        var storageB = await ConfigureStorageAsync(secondClient, "documentation-b");
        var secondPublications = await InstallAsync(second.Services, archive, storageB);

        Assert.AreEqual(storageA.StorageUid, firstPublications.Store.Snapshot.Storage.StorageUid);
        Assert.AreEqual(storageB.StorageUid, secondPublications.Store.Snapshot.Storage.StorageUid);
        Assert.AreNotEqual(firstPublications.Store.Uid, secondPublications.Store.Uid);
        Assert.AreNotEqual(firstPublications.Knowledge.Uid, secondPublications.Knowledge.Uid);
        Assert.AreEqual(firstPublications.Knowledge.Units.Single().Definition.Key, secondPublications.Knowledge.Units.Single().Definition.Key);
        Assert.IsFalse(archive.Resources.Any(document => document.Manifest.GetRawText().Contains(storageA.StorageUid.ToString(), StringComparison.Ordinal)));
    }

    private static async Task<(StoreProfileVersionResource Store, KnowledgeVersionResource Knowledge)> InstallAsync(
        IServiceProvider services, PackArchive archive, StorageRevisionReference storage)
    {
        var identity = new PackIdentity(archive.Manifest.Metadata.Publisher, archive.Manifest.Metadata.Name);
        using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var packs = services.GetRequiredService<PackManagementService>();
        var preview = await packs.PreviewAsync(archive, default);
        Assert.IsFalse(preview.Bindings.Single().IsResolved);
        var address = storage.Storage;
        var selections = new PackBindingSelection[] { new("documentation-storage", new(address.Name, address.ScopeRef, address.Namespace)) };
        await packs.InstallAsync(archive, selections, default);
        var profiles = services.GetRequiredService<StoreProfileManagementService>();
        var knowledge = services.GetRequiredService<KnowledgeDefinitionService>();
        var version = (await profiles.GetVersionAsync(ResourceScopeRef.Instance, identity.Namespace, "documentation", "1.0.0", default)).Value;
        var definition = new ScopedResourceAddress(ResourceScopeRef.Instance, identity.Namespace, KnowledgeKinds.Knowledge, "project-notes");
        var publication = (await knowledge.GetVersionAsync(definition, "1.0.0", default)).Value;
        return (version, publication);
    }

    private static PackArchive Archive(StoreTypeVersionReference storeType)
    {
        const string profilePath = "storeprofiles/documentation.json";
        const string knowledgePath = "knowledge/project-notes.json";
        var manifest = new PackManifest
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackKinds.Pack,
            Metadata = new() { Publisher = "tests", Name = "portable-information", Version = "1.0.0" },
            Definition = new()
            {
                TargetScope = ResourceScopeKind.Instance,
                Resources = [profilePath, knowledgePath],
                Bindings = [new() { Name = "documentation-storage", TargetKind = PackBindingTargetKind.Storage }]
            }
        };
        var definition = JsonSerializer.SerializeToElement(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = StoreProfileKinds.Definition,
            metadata = new { name = "documentation" },
            definition = new
            {
                displayName = "Documentation",
                storage = new { binding = "documentation-storage" },
                storeType,
                options = new { },
                operations = Array.Empty<StoreOperationRequirement>()
            },
            publication = "1.0.0"
        }, JsonSerializerOptions.Web);
        var knowledge = JsonSerializer.SerializeToElement(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = KnowledgeKinds.Knowledge,
            metadata = new { name = "project-notes" },
            definition = new KnowledgeDefinition("Project notes", [new("reference", "Reference material", true, new([]))]),
            publication = "1.0.0"
        }, JsonSerializerOptions.Web);
        return new(manifest,
            [new(profilePath, ResourceApiVersions.CoreV1, StoreProfileKinds.Definition, "documentation", definition),
             new(knowledgePath, ResourceApiVersions.CoreV1, KnowledgeKinds.Knowledge, "project-notes", knowledge)], "fixture");
    }

    private static async Task<StorageRevisionReference> ConfigureStorageAsync(HttpClient client, string name)
    {
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var all = (await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types"))!;
        var type = all.Value.Single(item => item.Name == StoragePlatformResourceProvisioner.LocalTypeName);
        var version = type.Definition.Versions.Single(item => item.Version == "1.0.0");
        var settings = new StorageProperties
        {
            DisplayName = name,
            Configuration = JsonSerializer.SerializeToElement(new { }),
            Envelope = JsonSerializer.SerializeToElement(new { write = true }),
            Type = new()
            {
                Type = new(type.Name, type.ScopeRef, type.Namespace),
                TypeUid = type.Uid,
                Version = version.Version,
                SchemaDigest = version.SchemaDigest,
                ContractDigest = StorageDigests.Version(version)
            }
        };
        using var response = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest(name, settings, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var storage = (await response.Content.ReadFromJsonAsync<StorageResource>())!;
        return new(new(ResourceScopeRef.Instance, storage.Namespace, storage.Kind, storage.Name), storage.Uid, storage.Generation,
            StorageDigests.Binding(storage.Definition));
    }

    private static async Task<StoreProfileTypeOption> SelectTypeAsync(HttpClient client, StorageRevisionReference storage)
    {
        using var response = await client.PostAsJsonAsync("/api/store-profiles/compatible-types?scopeRef=%2Finstance", storage);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StoreProfileTypeOption[]>())!.Single(item => item.Type.Version == "1.0.0");
    }
}
