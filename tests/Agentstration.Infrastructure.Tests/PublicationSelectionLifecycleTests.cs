using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Infrastructure.Packs;
using Agentstration.Infrastructure.Storage;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class PublicationSelectionLifecycleTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Default;
    private static readonly string Digest = "sha256:" + new string('a', 64);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task PackExportSelectsListedPublicationsAndKeepsExistingExactVersions()
    {
        await WithStoreAsync(async (store, lifecycle, context, token) =>
        {
            var catalogue = new WorkspacePackResourceCatalog(store, null!, null!, null!, context, lifecycle);
            var knowledge = (await store.PutExactAsync(Owner, new KnowledgeResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeKinds.Knowledge,
                ScopeRef = Owner,
                Metadata = new() { Name = "catalogue-knowledge" },
                Definition = new("Catalogue knowledge", [])
            }, null, true, token)).Value;
            var knowledgeAddress = Address(knowledge);
            var backend = Backend();
            var profile = (await store.PutExactAsync(Owner, new StoreProfileDefinitionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StoreProfileKinds.Definition,
                ScopeRef = Owner,
                Metadata = new() { Name = "catalogue-profile" },
                Definition = new("Catalogue profile", backend, new("fixture", "1.0.0", Digest), JsonSerializer.SerializeToElement(new { }), [])
            }, null, true, token)).Value;
            var profileAddress = Address(profile);
            var implementation = new StoreProfileImplementation(new()
            {
                Type = new("fixture", Owner, Namespace),
                TypeUid = Guid.NewGuid(),
                Version = "1.0.0",
                SchemaDigest = Digest,
                ContractDigest = Digest
            }, null, Digest, []);
            foreach (var (version, timestamp) in new[] { ("1.0.0", DateTimeOffset.UnixEpoch), ("2.0.0", DateTimeOffset.UnixEpoch.AddDays(1)) })
            {
                var knowledgeVersion = (await store.CreateImmutableAsync(new KnowledgeVersionResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = KnowledgeKinds.Version,
                    ScopeRef = Owner,
                    Metadata = new() { Name = $"knowledge-{version}" },
                    Knowledge = knowledgeAddress,
                    KnowledgeUid = knowledge.Uid,
                    Version = version,
                    Digest = Digest,
                    DisplayName = knowledge.Definition.DisplayName,
                    Units = [],
                    PublishedAt = timestamp
                }, token)).Value;
                var profileVersion = (await store.CreateImmutableAsync(new StoreProfileVersionResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = StoreProfileKinds.Version,
                    ScopeRef = Owner,
                    Metadata = new() { Name = $"profile-{version}" },
                    Definition = profileAddress,
                    DefinitionUid = profile.Uid,
                    Version = version,
                    Digest = Digest,
                    Snapshot = new(backend, profile.Definition.StoreType, profile.Definition.Options, implementation, null, StoreDeletionGuarantee.None),
                    PublishedAt = timestamp
                }, token)).Value;
                if (version != "2.0.0") continue;
                await UnlistAsync(lifecycle, knowledgeVersion, version, token);
                await UnlistAsync(lifecycle, profileVersion, version, token);

                var bindings = new Dictionary<PackCompositionResourceKey, string>
                {
                    [new(StorageResourceKinds.Storage, backend.Storage.Name) { BindingScope = Owner }] = "backend"
                };
                var selectedKnowledge = await catalogue.ExportAsync(new(knowledge.Kind, knowledge.Name) { BindingScope = Owner }, bindings, token);
                var selectedProfile = await catalogue.ExportAsync(new(profile.Kind, profile.Name) { BindingScope = Owner }, bindings, token);
                Assert.AreEqual("1.0.0", selectedKnowledge.GetProperty("publication").GetString());
                Assert.AreEqual("1.0.0", selectedProfile.GetProperty("publication").GetString());
                Assert.AreEqual(knowledgeVersion.Uid, (await store.GetExactAsync<KnowledgeVersionResource>(Address(knowledgeVersion), token))?.Value.Uid);
                Assert.AreEqual(profileVersion.Uid, (await store.GetExactAsync<StoreProfileVersionResource>(Address(profileVersion), token))?.Value.Uid);
            }
        });
    }

    [TestMethod]
    public async Task StoreProducerChoicesExcludeUnlistedProjections()
    {
        await WithStoreAsync(async (store, lifecycle, _, token) =>
        {
            var destination = new StoreResource
            {
                Uid = Guid.NewGuid(),
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StoreResourceKinds.Store,
                ScopeRef = Owner,
                Metadata = new() { Name = "catalogue-store" },
                Definition = new("Catalogue store", Backend())
            };
            var design = new StructuredIngestionDesign(new(Address(destination), destination.Uid, Guid.NewGuid()), Guid.NewGuid());
            ProjectionResource? retired = null;
            foreach (var name in new[] { "catalogue-listed", "catalogue-retired" })
            {
                var saved = (await store.PutExactAsync(Owner, new ProjectionResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ProjectionKinds.Projection,
                    ScopeRef = Owner,
                    Metadata = new() { Name = name },
                    Definition = new() { DisplayName = name, StructuredOutput = design }
                }, null, true, token)).Value;
                if (name == "catalogue-retired")
                {
                    retired = saved;
                    await UnlistAsync(lifecycle, saved, null, token);
                }
            }

            var producers = new StoreProducerExecution(store, null!, null!, null!, null!, TimeProvider.System, lifecycle);
            var choices = await producers.ListCandidatesAsync(destination, token);
            Assert.AreEqual("catalogue-listed", choices.Single().DisplayName);
            Assert.IsNotNull(retired);
            Assert.AreEqual(retired.Uid, (await store.GetExactAsync<ProjectionResource>(Address(retired), token))?.Value.Uid);
        });
    }

    [TestMethod]
    public async Task StoreAndMaterializationCataloguesKeepEmbeddedVersionsIndependent()
    {
        await WithStoreAsync(async (resources, lifecycle, _, token) =>
        {
            var scopes = new Mock<IResourceScopeOperations>();
            scopes.Setup(value => value.DefaultScopeRef(It.IsAny<string>())).Returns(Owner);
            var stores = new StoreService(resources, scopes.Object, null!, null!, null!, null!, [], TimeProvider.System,
                lifecycle: lifecycle);
            var materializations = new DataMaterializationService(resources, scopes.Object, null!, null!, TimeProvider.System, lifecycle);
            var model = new SchemaBindingSnapshot("/target", "csdl-json", null, JsonSerializer.SerializeToElement(new { }), Digest);
            var firstRevision = new StoreModelRevision(Guid.NewGuid(), "1.0.0", model, [], DateTimeOffset.UnixEpoch);
            var secondRevision = firstRevision with { Uid = Guid.NewGuid(), Version = "2.0.0" };
            var firstPublication = new DataMaterializationVersion("1.0.0", Digest, model, model, null!,
                new("", "Records", [], new("Id", KeySupplyKind.GeneratedGuid, null)), "1", "fixture", "1",
                null!, [], DateTimeOffset.UnixEpoch, Digest);
            var secondPublication = firstPublication with { Version = "2.0.0", Fingerprint = "sha256:" + new string('b', 64) };
            var store = (await resources.PutExactAsync(Owner, new StoreResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StoreResourceKinds.Store,
                ScopeRef = Owner,
                Metadata = new() { Name = "revision-catalogue-store" },
                Definition = new("A Store", Backend()),
                ModelRevisions = [firstRevision, secondRevision]
            }, null, true, token)).Value;
            var materialization = (await resources.PutExactAsync(Owner, new DataMaterializationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataMaterializationKinds.DataMaterialization,
                ScopeRef = Owner,
                Metadata = new() { Name = "revision-catalogue-mapping" },
                DisplayName = "A mapping",
                Versions = [firstPublication, secondPublication]
            }, null, true, token)).Value;

            var storeVersion = await resources.GetLifecycleIdentityByUidAsync(store.Uid, secondRevision.Version, token);
            var mappingVersion = await resources.GetLifecycleIdentityByUidAsync(materialization.Uid, secondPublication.Version, token);
            Assert.AreEqual(ResourceLifecycleKinds.StoreModelRevision, storeVersion?.Identity.Kind);
            Assert.AreEqual(ResourceLifecycleKinds.DataMaterializationVersion, mappingVersion?.Identity.Kind);
            Assert.AreEqual(store.Uid, storeVersion!.Identity.AccessPolicySource?.Uid);
            Assert.AreEqual(materialization.Uid, mappingVersion!.Identity.AccessPolicySource?.Uid);
            Assert.IsNull(await resources.GetLifecycleIdentityByUidAsync(store.Uid, "3.0.0", token));
            await lifecycle.PutAsync(new(new(store.Uid, Address(store) with { Kind = storeVersion.Identity.Kind },
                secondRevision.Version), IsListed: false), null, token);
            await lifecycle.PutAsync(new(new(materialization.Uid, Address(materialization) with { Kind = mappingVersion.Identity.Kind },
                secondPublication.Version), IsListed: false), null, token);

            var choices = await stores.ListAsync(0, 100, true, token);
            var publications = await materializations.ListAsync(0, 100, token);
            Assert.AreEqual(firstRevision.Uid, choices.Single(entry => entry.Value.Uid == store.Uid).Value.ModelRevisions.Single().Uid);
            Assert.AreEqual(firstPublication.Version, publications.Single(entry => entry.Value.Uid == materialization.Uid).Value.Versions.Single().Version);
            Assert.AreEqual(secondRevision.Uid, (await stores.GetAsync(Owner, store.Namespace, store.Name, token)).Value.ModelRevisions.Last().Uid);
            Assert.AreEqual(secondPublication.Fingerprint, (await materializations.FindAsync(Owner, materialization.Namespace,
                materialization.Name, token))?.Value.Versions.Last().Fingerprint);

            await UnlistAsync(lifecycle, store, null, token);
            await UnlistAsync(lifecycle, materialization, null, token);
            Assert.IsFalse((await stores.ListAsync(0, 100, true, token)).Any(entry => entry.Value.Uid == store.Uid));
            Assert.IsFalse((await materializations.ListAsync(0, 100, token)).Any(entry => entry.Value.Uid == materialization.Uid));
        });
    }

    private async Task WithStoreAsync(Func<IResourceStore, IResourceLifecycleStore, CurrentRequestContext, CancellationToken, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("publication-selection-");
        var token = TestContext.CancellationToken;
        try
        {
            var connection = $"Data Source={Path.Combine(directory.FullName, "catalogue.db")};Pooling=False";
            await using var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, TimeProvider.System);
            var store = host.GetRequiredService<IResourceStore>();
            var lifecycle = host.GetRequiredService<IResourceLifecycleStore>();
            var context = host.GetRequiredService<CurrentRequestContext>();
            await store.InitializeAsync(token);
            using var system = context.PushSystem();
            await test(store, lifecycle, context, token);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Task<ResourceLifecycleSnapshot> UnlistAsync(IResourceLifecycleStore lifecycle, Resource resource, string? version,
        CancellationToken token) => lifecycle.PutAsync(new(new(resource.Uid, Address(resource), version), IsListed: false), null, token);

    private static ScopedResourceAddress Address(Resource resource) => new(Owner, resource.Namespace, resource.Kind, resource.Name);

    private static StorageRevisionReference Backend() =>
        new(new(Owner, Namespace, StorageResourceKinds.Storage, "catalogue-backend"), Guid.NewGuid(), 1, Digest);
}
