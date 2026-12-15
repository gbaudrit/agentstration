using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class PackInformationResourceTests
{
    private static readonly PackIdentity Identity = new("tests", "information");
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Instance;

    [TestMethod]
    [DataRow("""{"binding":"local","name":"override","scopeRef":"/instance"}""", PackBindingTargetKind.Storage, true)]
    [DataRow("""{"binding":"local"}""", PackBindingTargetKind.DataSource, true)]
    [DataRow("""{"binding":"local"}""", PackBindingTargetKind.Storage, false)]
    [DataRow("""{"binding":"other"}""", PackBindingTargetKind.Storage, true)]
    public async Task StoreProfileRequiresOneOperatorSelectedStorage(string selector, PackBindingTargetKind kind, bool required)
    {
        var resources = new Mock<IResourceStore>(MockBehavior.Strict);
        var packs = new PackManagementService(resources.Object, [], TimeProvider.System);
        var archive = Archive(StoreProfileKinds.Definition, "profile", new
        {
            definition = new { storage = JsonSerializer.Deserialize<JsonElement>(selector) }
        }, [new() { Name = "local", TargetKind = kind, Required = required }]);

        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.PreviewAsync(archive, default));
        Assert.AreEqual("pack_store_profile_invalid", error.Code);
        await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.InstallAsync(archive, default));
        resources.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task DisabledDefinitionsCannotRequestPublicationDuringPackPreparation()
    {
        var resources = new Mock<IResourceStore>();
        var handlers = new IPackResourceHandler[]
        {
            new KnowledgePackResourceHandler(null!, resources.Object, null!),
            new StoreProfilePackResourceHandler(null!, null!, null!, resources.Object)
        };
        var packs = new PackManagementService(resources.Object, handlers, TimeProvider.System);
        var knowledge = await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            packs.PreviewAsync(KnowledgeArchive("notes", enabled: false), default));
        Assert.AreEqual("knowledge_definition_disabled", knowledge.Code);

        var failure = await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.PreviewAsync(ProfileArchive(enabled: false), default));
        Assert.AreEqual("pack_store_profile_invalid", failure.Code);
        resources.Verify(store => store.PutAsync(It.IsAny<InstalledPackResource>(), null, true, default), Times.Never());
    }

    [TestMethod]
    public async Task AReusedBindingNameCannotTurnADataSourceSelectionIntoAStorageSelection()
    {
        var resources = new Mock<IResourceStore>();
        var scopes = new Mock<IResourceScopeOperations>();
        scopes.Setup(value => value.DefaultScopeRef(StoreProfileKinds.Definition)).Returns(Scope);
        resources.Setup(store => store.GetAsync<PackConfigurationResource>(It.IsAny<ResourceKey>(), default))
            .ReturnsAsync(Stored(new PackConfigurationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = Scope,
                Kind = PackKinds.PackConfiguration,
                Metadata = new() { Name = Identity.ResourceName },
                Definition = new()
                {
                    Publisher = Identity.Publisher,
                    PackName = Identity.Name,
                    UpdatedAt = DateTimeOffset.UnixEpoch,
                    Bindings = [new("local", PackBindingTargetKind.DataSource, new("shared", Scope))]
                }
            }));
        var handler = new StoreProfilePackResourceHandler(null!, null!, scopes.Object, resources.Object);
        var packs = new PackManagementService(resources.Object, [handler], TimeProvider.System);

        var preview = await packs.PreviewAsync(ProfileArchive(enabled: true), default);
        Assert.IsTrue(preview.RequiresConfiguration);
        Assert.IsNull(preview.Bindings.Single().Target);
        resources.Verify(store => store.GetExactAsync<StorageResource>(It.IsAny<ScopedResourceAddress>(), default), Times.Never());
    }

    [TestMethod]
    public async Task FailedPublicationCompensatesTheRecordedDraftAndAllowsRetry()
    {
        var fixture = new KnowledgeFixture();
        var archive = KnowledgeArchive("notes");
        fixture.FailPublication = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Packs.InstallAsync(archive, default));

        Assert.AreEqual(InstalledPackState.Failed, fixture.Installation!.Value.Definition.State);
        Assert.IsEmpty(fixture.Installation.Value.Definition.ManagedResources);
        Assert.IsNull(fixture.Draft);
        Assert.IsNull(fixture.Publication);

        fixture.FailPublication = false;
        var retry = await fixture.Packs.InstallAsync(archive, true, [], default);
        Assert.AreEqual(InstalledPackState.Installed, retry.Value.Definition.State);
        Assert.AreEqual(fixture.Draft!.Value.Uid, fixture.Publication!.Value.KnowledgeUid);
        Assert.AreEqual(fixture.Draft.ETag, retry.Value.Definition.ManagedResources.Single().VersionToken);
    }

    [TestMethod]
    public async Task ReplacementChecksProtectedRemovalsBeforeAnyIncomingWrite()
    {
        var fixture = new KnowledgeFixture();
        var installed = await fixture.Packs.InstallAsync(KnowledgeArchive("notes"), default);
        var publication = fixture.Publication;
        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            fixture.Packs.InstallAsync(KnowledgeArchive("other"), true, [], default));
        Assert.AreEqual("knowledge_definition_retained", error.Code);
        Assert.AreSame(installed, fixture.Installation);
        Assert.AreSame(publication, fixture.Publication);
        Assert.AreEqual("notes", fixture.Draft!.Value.Name);
    }

    [TestMethod]
    public async Task CompositionKeepsHomonymousStorageBindingsDistinctAndPortable()
    {
        var context = new CurrentRequestContext();
        var workspace = Guid.NewGuid();
        using var request = context.Push(new(Guid.NewGuid(), Guid.NewGuid(), workspace));
        var owner = ResourceScopeRef.Workspace(workspace);
        var sources = new MemoryResourceStore(context);
        var first = AddProfile("global-docs", Scope);
        var second = AddProfile("team-docs", owner);
        var third = AddProfile("more-team-docs", owner);
        var catalog = new WorkspacePackResourceCatalog(sources, null!, null!, null!);
        var projects = new Mock<IResourceStore>();
        projects.Setup(store => store.ListAllAsync<PackProjectResource>(PackAuthoringKinds.PackProject, default)).ReturnsAsync([]);
        projects.Setup(store => store.PutAsync(It.IsAny<PackProjectResource>(), null, true, default))
            .ReturnsAsync((PackProjectResource project, string? _, bool _, CancellationToken _) => Stored(project));
        var artifacts = new Mock<IPackArtifactStore>();
        ReadOnlyMemory<byte> archived = default;
        artifacts.Setup(store => store.SaveAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<string>(), default))
            .ReturnsAsync((ReadOnlyMemory<byte> bytes, string name, CancellationToken _) =>
            {
                archived = bytes;
                return new PackArtifactReference("source", "digest", bytes.Length, name);
            });
        var reader = new ZipPackArchiveReader();
        var composer = new PackCompositionService(projects.Object, artifacts.Object, reader, catalog, TimeProvider.System);
        var preview = await composer.PreviewAsync(new([second, third, first]), default);
        Assert.IsTrue(preview.CanCreate);
        Assert.HasCount(2, preview.Bindings);
        var team = preview.Bindings.Single(binding => binding.WorkspaceResource.BindingScope == owner);
        var global = preview.Bindings.Single(binding => binding.WorkspaceResource.BindingScope == Scope);
        Assert.HasCount(2, team.UsedBy);
        Assert.AreNotEqual(global.Name, team.Name);

        await composer.CreateProjectAsync(new() { Publisher = "tests", Name = "profiles", Version = "1.0.0", Resources = [first, second, third] }, default);
        await using var stream = new MemoryStream(archived.ToArray());
        var archive = await reader.ReadAsync(stream, "profiles.zip", default);
        Assert.HasCount(2, archive.Manifest.Definition.Bindings);
        foreach (var resource in archive.Resources)
        {
            var storage = resource.Manifest.GetProperty("definition").GetProperty("storage");
            Assert.AreEqual(resource.Name == first.Name ? global.Name : team.Name, storage.GetProperty("binding").GetString());
            Assert.AreEqual(1, storage.EnumerateObject().Count());
        }

        PackCompositionResourceKey AddProfile(string name, ResourceScopeRef storageScope)
        {
            var target = new ScopedResourceAddress(storageScope, ResourceNamespace.Default, StorageResourceKinds.Storage, "docs");
            var storage = new StorageResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = storageScope,
                Kind = StorageResourceKinds.Storage,
                Uid = storageScope == Scope ? Guid.NewGuid() : workspace,
                Metadata = new() { Name = "docs" }
            };
            sources.Add(storage);
            sources.Add(new StoreProfileDefinitionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = owner,
                Kind = StoreProfileKinds.Definition,
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = name },
                Definition = new(name, new(target, storage.Uid, 1, "digest"),
                    new("local", "1.0.0", "sha256:type"), JsonSerializer.SerializeToElement(new { }), [])
            });
            return new(StoreProfileKinds.Definition, name);
        }
    }

    private static PackArchive ProfileArchive(bool enabled) => Archive(StoreProfileKinds.Definition, "profile", new
    {
        definition = new
        {
            displayName = "Documentation",
            enabled,
            storage = new { binding = "local" },
            storeType = new StoreTypeVersionReference("local", "1.0.0", "sha256:type"),
            options = new { },
            operations = Array.Empty<StoreOperationRequirement>()
        },
        publication = "1.0.0"
    }, [new() { Name = "local", TargetKind = PackBindingTargetKind.Storage }]);

    private static PackArchive KnowledgeArchive(string name, bool enabled = true) => Archive(KnowledgeKinds.Knowledge, name, new
    {
        definition = new KnowledgeDefinition("Documentation", [new("docs", "Documentation", true, new([]))], Enabled: enabled),
        publication = "1.0.0"
    }, []);

    private static PackArchive Archive(string kind, string name, object manifest, IReadOnlyList<PackBindingRequirement> bindings)
    {
        var path = $"resources/{name}.json";
        return new(new PackManifest
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackKinds.Pack,
            Metadata = new() { Publisher = Identity.Publisher, Name = Identity.Name, Version = "1.0.0" },
            Definition = new() { Resources = [path], Bindings = bindings, TargetScope = ResourceScopeKind.Instance }
        }, [new(path, ResourceApiVersions.CoreV1, kind, name, JsonSerializer.SerializeToElement(manifest, JsonSerializerOptions.Web))], "fixture");
    }

    private static StoredResource<T> Stored<T>(T value) where T : Resource => new(value, "revision", DateTimeOffset.UnixEpoch);

    private sealed class KnowledgeFixture
    {
        public PackManagementService Packs { get; }
        public bool FailPublication { get; set; }
        public StoredResource<KnowledgeResource>? Draft { get; private set; }
        public StoredResource<KnowledgeVersionResource>? Publication { get; private set; }
        public StoredResource<InstalledPackResource>? Installation { get; private set; }

        public KnowledgeFixture()
        {
            var scopes = new Mock<IResourceScopeOperations>();
            scopes.Setup(value => value.DefaultScopeRef(KnowledgeKinds.Knowledge)).Returns(Scope);
            AllowWrites<KnowledgeResource>();
            AllowWrites<KnowledgeVersionResource>();
            var resources = new Mock<IResourceStore>();
            resources.Setup(value => value.GetAsync<InstalledPackResource>(It.IsAny<ResourceKey>(), default)).ReturnsAsync(() => Installation);
            resources.Setup(value => value.PutAsync(It.IsAny<InstalledPackResource>(), It.IsAny<string?>(), It.IsAny<bool>(), default))
                .ReturnsAsync((InstalledPackResource pack, string? _, bool _, CancellationToken _) => Installation = Stored(pack));
            resources.Setup(value => value.GetExactAsync<KnowledgeResource>(It.IsAny<ScopedResourceAddress>(), default))
                .ReturnsAsync((ScopedResourceAddress address, CancellationToken _) => address.Name == Draft?.Value.Name ? Draft : null);
            resources.Setup(value => value.PutExactAsync(Scope, It.IsAny<KnowledgeResource>(), null, true, default))
                .ReturnsAsync((ResourceScopeRef _, KnowledgeResource draft, string? _, bool _, CancellationToken _) =>
                    Draft = Stored(draft with { Uid = Guid.NewGuid() }));
            resources.Setup(value => value.CreateImmutableAsync(It.IsAny<KnowledgeVersionResource>(), default))
                .ReturnsAsync((KnowledgeVersionResource publication, CancellationToken _) =>
                {
                    Assert.AreEqual(Draft!.ETag, Installation!.Value.Definition.ManagedResources.Single().VersionToken);
                    if (FailPublication) throw new IOException("Publication unavailable.");
                    return Publication = Stored(publication);
                });
            resources.Setup(value => value.ListExactAsync<KnowledgeVersionResource>(Scope, KnowledgeKinds.Version, 0, 100, default))
                .ReturnsAsync(() => Publication is null ? [] : new[] { Publication });
            resources.Setup(value => value.DeleteExactAsync(It.IsAny<ScopedResourceAddress>(), "revision", default))
                .Callback(() => Draft = null).Returns(Task.CompletedTask);
            var definitions = new KnowledgeDefinitionService(resources.Object, scopes.Object, null!, TimeProvider.System);
            Packs = new PackManagementService(resources.Object, [new KnowledgePackResourceHandler(definitions, resources.Object, scopes.Object)], TimeProvider.System);

            void AllowWrites<T>() where T : Resource =>
                scopes.Setup(value => value.WriteAsync(It.IsAny<Resource>(), Scope, AuthorizationPermissions.ResourcesWrite,
                    It.IsAny<Func<CancellationToken, Task<StoredResource<T>>>>(), default))
                    .Returns((Resource _, ResourceScopeRef _, string _, Func<CancellationToken, Task<StoredResource<T>>> operation,
                        CancellationToken token) => operation(token));
        }
    }
}
