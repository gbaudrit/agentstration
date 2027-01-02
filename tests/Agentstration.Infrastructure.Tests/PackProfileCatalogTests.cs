using System.IO.Compression;
using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Infrastructure.Sources;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Hosting;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using static Agentstration.TestFixtures.PackArchiveFixtures;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class PackProfileCatalogTests
{
    [TestMethod]
    public async Task PackImportKeepsTheFirstVerifiedSourceProofWhenTheSameArchiveIsUploadedAgain()
    {
        using var pack = ExplicitPack();
        var fixture = new Fixture(pack.ToArray());
        var context = new CurrentRequestContext();
        var history = new MemoryResourceStore(context);
        var folder = Directory.CreateTempSubdirectory("pack-source-import-");
        try
        {
            var import = new PackImportService(new ZipPackArchiveReader(), fixture.Catalog,
                new FileSystemPackArtifactStore(folder.FullName), history, context, TimeProvider.System);
            var source = await import.PreviewSourceAsync(fixture.Selection, default);
            Assert.AreEqual(PackImportValidation.Ready, source.Validation);
            Assert.AreEqual(fixture.SnapshotDigest, source.Proof.Source?.SnapshotDigest);
            Assert.IsNull(source.LocalFileName);
            Assert.AreEqual(0, history.Writes);
            var badProof = source.Proof with { Source = source.Proof.Source! with { SnapshotDigest = new string('b', 64) } };
            var stale = await Assert.ThrowsExactlyAsync<PackValidationException>(() => import.ImportSourceAsync(badProof, default));
            Assert.AreEqual("pack_import_preview_changed", stale.Code);
            Assert.AreEqual(0, history.Writes);
            Assert.AreEqual(0, folder.GetFiles().Length);

            var imported = await import.ImportSourceAsync(source.Proof, default);
            Assert.AreEqual(source.Proof, imported.Proof);
            var upload = await import.PreviewArchiveAsync(pack, "local.zip", default);
            Assert.AreEqual(PackImportValidation.AlreadyImported, upload.Validation);
            Assert.IsNull(upload.Proof.Source);
            Assert.AreEqual("local.zip", upload.LocalFileName);
            pack.Position = 0;
            var replay = await import.ImportArchiveAsync(pack, "local.zip", upload.Proof.Archive.ArchiveDigest, default);
            Assert.AreEqual(imported with { AlreadyImported = true }, replay);
            Assert.AreEqual(1, history.Writes);
            Assert.AreEqual(1, folder.GetFiles().Length);
            fixture.VerifyReadOnly();
        }
        finally { folder.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task PackAuthorityReopensTheApprovedSourceClaimAndUsesTheSelectedDeploymentProfile()
    {
        using var pack = ExplicitPack();
        var target = ResourceScopeRef.Workspace(Guid.Parse("680d03b4-24a4-4df3-99cb-ac7543f139ae"));
        var fixture = new Fixture(pack.ToArray(), owner: target);
        var view = await fixture.Catalog.BrowseSourceAsync(fixture.Selection, default);
        var french = view.Index.Profiles.Single(value => value.Identity.Locale == "fr-FR");
        var archive = ArchivePin(view);
        var pin = new BootstrapPackProfilePin(new(archive, french.Identity, french.Descriptor.Path, view.Source));
        var address = new ScopedResourceAddress(target, archive.Identity.Namespace, "Parameter", "zeta");
        var application = new ResourceBootstrapApplication("service-revision", french.Identity.Name, french.Identity.Version,
            Guid.Parse("d7d44e64-acd2-4328-916d-45913d4c940f"), target, "pack/service/zeta.yaml");
        var deploymentUid = Guid.Parse("c7bcdfa9-16a5-4db4-b4b0-965673e9ed79");
        var profile = new PackProfileDeployment(Guid.Parse("635c8772-fe86-41a2-97d8-903d6649cc61"), application.Profile);
        var context = new CurrentRequestContext();
        var resources = new MemoryResourceStore(context);
        resources.Add(new PackDeploymentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = target,
            Kind = PackDeploymentResource.ResourceKind,
            Uid = deploymentUid,
            Metadata = new() { Name = archive.Identity.ResourceName },
            Governance = ResourceGovernance.Core("packs.deployment"),
            Definition = new(archive.Identity, [profile], null,
                new(application.ApplicationId, new(archive.Version, archive.ArchiveDigest["sha256:".Length..]), [profile],
                    DateTimeOffset.UnixEpoch, PackDeploymentAttemptStatus.Running, null, []))
        });
        var operations = new Mock<IResourceScopeOperations>(MockBehavior.Strict);
        operations.Setup(scopes => scopes.WriteAsync(PackDeploymentResource.ResourceKind, target, AuthorizationPermissions.ResourcesWrite,
                It.IsAny<Func<CancellationToken, Task<BootstrapResourceSource>>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ResourceScopeRef _, string _, Func<CancellationToken, Task<BootstrapResourceSource>> write, CancellationToken token) => write(token));
        var scopes = new DescendantResourceUseAuthorizer(Mock.Of<IResourceScopeResolver>());
        var governance = new ResourceGovernanceContext();
        var tracker = new PackDeploymentService(resources, operations.Object, scopes, governance, TimeProvider.System);
        var authority = new BootstrapPackResourceAuthority(new(fixture.Catalog, null!, operations.Object, scopes), tracker);

        var chosen = await authority.ReconcileAsync(pin, application, address, null, null, (resource, _) =>
        {
            Assert.AreEqual($"{target.Value}/PackDeployment/{deploymentUid:N}/{profile.Uid:N}", governance.CurrentFor(address)?.ManagedBy?.Reference);
            Assert.AreEqual(application, governance.GetBootstrapApplication(address));
            var unrelated = address with { ScopeRef = ResourceScopeRef.Workspace(Guid.Parse("0198509d-63eb-7441-8634-553921fcc991")) };
            Assert.IsNull(governance.CurrentFor(unrelated));
            Assert.IsNull(governance.GetBootstrapApplication(unrelated));
            return Task.FromResult(resource);
        }, default);
        Assert.AreEqual(application.Location, chosen.Location);
        Assert.AreEqual(address.Namespace, chosen.Resource.Metadata.Namespace);
        Assert.IsNull(governance.Current);
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => authority.ReconcileAsync(pin,
            application with { Location = "pack/service/french.yaml" }, address, null, null,
            (resource, _) => Task.FromResult(resource), default));
        foreach (var command in new[] { "ConnectedServiceOperationDiscovery", "DataSourceQueryExposure" })
        {
            var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => authority.ReconcileAsync(pin,
                application, address with { Kind = command }, null, null, (resource, _) => Task.FromResult(resource), default));
            Assert.AreEqual("This Pack command requires an exact receipt from its native resource family.", failure.Message);
        }
        operations.Verify(scopes => scopes.WriteAsync(PackDeploymentResource.ResourceKind, target, AuthorizationPermissions.ResourcesWrite,
            It.IsAny<Func<CancellationToken, Task<BootstrapResourceSource>>>(), It.IsAny<CancellationToken>()), Times.Once());
        fixture.VerifyReadOnly();
    }

    [TestMethod]
    public async Task BootstrapResolvesAnAuthorizedExactBuildAndThePublishedSourceWithoutChangingResources()
    {
        using var pack = ExplicitPack();
        var fixture = new Fixture(pack.ToArray());
        var view = await fixture.Catalog.BrowseSourceAsync(fixture.Selection, default);
        var french = view.Index.Profiles.Single(value => value.Identity.Locale == "fr-FR");
        var archive = ArchivePin(view);
        var target = new BootstrapApplicationTarget(TenantId: Guid.Parse("ccad0170-c1c5-434c-88a7-6e904c99bfed"),
            WorkspaceId: Guid.Parse("cb375413-44ce-4314-9a65-26bea708b4eb"));
        var owner = ResourceScopeRef.Workspace(target.WorkspaceId!.Value);
        var origin = new BootstrapPackBuildOrigin(owner, Guid.Parse("a6bc30bb-5f5f-4f4d-bca2-03b31d147213"),
            Guid.Parse("79856994-ce81-4a2e-8dcc-355311bb8e58"));
        var artifact = new PackArtifactReference("fixture", archive.ArchiveDigest["sha256:".Length..], pack.Length, "fixture.zip");
        var resources = SetUpExactBuild(origin, archive, artifact);
        var artifacts = new Mock<IPackArtifactStore>(MockBehavior.Strict);
        artifacts.Setup(store => store.OpenReadAsync(artifact, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(pack.ToArray(), writable: false));
        var operations = new Mock<IResourceScopeOperations>(MockBehavior.Strict);
        operations.Setup(scopes => scopes.WriteAsync(PackAuthoringKinds.PackProject, owner, AuthorizationPermissions.ResourcesRead,
                It.IsAny<Func<CancellationToken, Task<ResolvedPackProfile>>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ResourceScopeRef _, string _, Func<CancellationToken, Task<ResolvedPackProfile>> read, CancellationToken token) => read(token));
        var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Strict);
        var instance = new ResourceScope(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, "instance", null);
        scopes.Setup(resolver => resolver.ResolveAsync(ResourceScopeRef.Instance, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedResourceScope(instance, []));
        scopes.Setup(resolver => resolver.ResolveAsync(owner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedResourceScope(new(2, owner, ResourceScopeKind.Workspace, owner.ToString(), 1), [instance]));
        var authoring = new PackAuthoringService(resources.Object, artifacts.Object, new ZipPackArchiveReader(), null!, TimeProvider.System);
        var catalog = new BootstrapProfileCatalog(new ConfigurationBuilder().Build(), Mock.Of<IHostEnvironment>());
        BootstrapCompositionLoader Loader(PackProfileCatalog packs)
        {
            var reader = new BootstrapPackCompositionReader(packs, authoring, operations.Object, new(scopes.Object));
            return new(catalog, (_, _, _) => throw new AssertFailedException("The raw Source profile reader must remain unused."),
                (_, _, _) => throw new AssertFailedException("This fixture has no catalogue roots."),
                new(new ResourceManifestCatalogReader()), reader.ReadAsync);
        }
        var loader = Loader(fixture.Catalog);
        var local = new BootstrapPackProfilePin(new(archive, french.Identity, french.Descriptor.Path), origin);
        var source = new BootstrapPackProfilePin(local.Selection with { Source = view.Source });
        var digest = PackProfileCatalog.ProfileDigest(french);

        BootstrapVersionedComposition Composition(BootstrapPackProfilePin pin, string? localName = null) => new(
            BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace,
            [new(french.Identity.Version, digest, LocalProfile: localName) { Pack = pin }], []);

        await using var exactBuild = await loader.LoadAsync(Composition(local), target, default);
        await using var exactSource = await loader.LoadAsync(Composition(source), target, default);
        Assert.AreEqual(local, exactBuild.Composition!.Profiles.Single().Pack);
        Assert.AreEqual(source, exactSource.Composition!.Profiles.Single().Pack);
        Assert.AreEqual(BootstrapPackDistributionIntent.PackDeployment, exactBuild.Composition.Profiles.Single().PackIntent);
        Assert.AreEqual(BootstrapPackDistributionIntent.PackDeployment, exactSource.Composition.Profiles.Single().PackIntent);
        Assert.AreNotEqual(exactBuild.Composition.Digest, exactSource.Composition.Digest);
        Assert.AreEqual(digest, exactBuild.Composition.Profiles.Single().ContentDigest);
        Assert.AreEqual(digest, exactSource.Composition.Profiles.Single().ContentDigest);
        foreach (var loaded in new[] { exactBuild, exactSource })
        {
            Assert.AreEqual("Service français", loaded.Profiles.Single().Summary.DisplayName);
            CollectionAssert.AreEqual(new[] { "zeta", "french" }, loaded.Composition!.Roots.Select(root => root.Target.Name).ToArray());
            Assert.IsTrue(loaded.Composition.Roots.All(root => root.Target.Namespace == archive.Identity.Namespace));
        }

        await using var registerBuild = await loader.LoadAsync(Composition(local), target, default, prepareResources: false);
        await using var registerSource = await loader.LoadAsync(Composition(source), target, default, prepareResources: false);
        var context = new CurrentRequestContext();
        var history = new BootstrapVersionHistory(new MemoryResourceStore(context), context, catalog,
            new EphemeralDataProtectionProvider(), TimeProvider.System, new(), scopes.Object, Mock.Of<IResourceIdentityCatalog>(),
            Mock.Of<IWorkplaceRepository>());
        var buildVersion = (await history.RegisterAsync(registerBuild.Profiles, null, default)).Single();
        var sourceVersion = (await history.RegisterAsync(registerSource.Profiles, null, default)).Single();
        Assert.AreNotEqual(buildVersion.ProfileId, sourceVersion.ProfileId);

        var successor = new Fixture(pack.ToArray(), snapshotUid: Guid.Parse("e8e87bf5-6dca-49ab-a8bb-4126e629253a"),
            attachment: "new snapshot attachment");
        var newer = await successor.Catalog.BrowseSourceAsync(successor.Selection, default);
        var successorPin = new BootstrapPackProfilePin(source.Selection with { Source = newer.Source });
        Assert.AreNotEqual(fixture.SnapshotDigest, successor.SnapshotDigest);
        await using var registerSuccessor = await Loader(successor.Catalog).LoadAsync(Composition(successorPin), target, default, prepareResources: false);
        await history.ValidateAsync(registerSuccessor.Profiles, null, default);
        var successorVersion = (await history.RegisterAsync(registerSuccessor.Profiles, null, default)).Single();
        Assert.AreNotEqual(sourceVersion.ProfileId, successorVersion.ProfileId);
        Assert.AreEqual(sourceVersion.Version, successorVersion.Version);
        Assert.AreEqual(sourceVersion.Digest, successorVersion.Digest);
        Assert.AreEqual(successorPin, (await history.ListVersionsAsync(successorVersion.ProfileId, default)).Single().Composition?.Pack);
        Assert.AreEqual(local, (await history.ListVersionsAsync(buildVersion.ProfileId, default)).Single().Composition?.Pack);
        Assert.AreEqual(source, (await history.ListVersionsAsync(sourceVersion.ProfileId, default)).Single().Composition?.Pack);
        Assert.AreEqual(buildVersion, (await history.RegisterAsync(registerBuild.Profiles, null, default)).Single());
        successor.VerifyReadOnly();

        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => loader.LoadAsync(Composition(local, "another"), target, default));
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => loader.LoadAsync(Composition(source with { Build = origin }), target, default));
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => loader.LoadAsync(Composition(local),
            target with { WorkspaceId = Guid.Parse("4154d0de-650f-4a5d-b7a1-2be2aba3fd07") }, default));
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => loader.LoadAsync(Composition(local with
        {
            Selection = local.Selection with { Archive = archive with { ArchiveDigest = ResourceManifestCatalogReader.Digest("other ZIP"u8) } }
        }), target, default));
        fixture.VerifyReadOnly();
        artifacts.Verify(store => store.OpenReadAsync(artifact, It.IsAny<CancellationToken>()), Times.Exactly(2));
        artifacts.VerifyNoOtherCalls();
        resources.VerifyAll();
    }

    [TestMethod]
    public async Task PackAndSourceReturnIdenticalProfileContentAtTheExactLocaleAndPath()
    {
        using var pack = ExplicitPack();
        var fixture = new Fixture(pack.ToArray());
        var local = await fixture.Catalog.BrowseAsync(pack, default);
        var source = await fixture.Catalog.BrowseSourceAsync(fixture.Selection, default);
        var french = source.Index.Profiles.Single(value => value.Identity.Locale == "fr-FR");
        var selection = new PackProfileSelection(ArchivePin(source), french.Identity, french.Descriptor.Path, source.Source);
        pack.Position = 0;
        var localProfile = await fixture.Catalog.GetAsync(pack, selection with { Source = null }, default);
        var sourceProfile = await fixture.Catalog.GetSourceAsync(selection, default);

        Assert.AreEqual(local.Index.ArchiveDigest, source.Index.ArchiveDigest);
        Assert.AreEqual(JsonSerializer.Serialize(localProfile.Content), JsonSerializer.Serialize(sourceProfile.Content));
        CollectionAssert.AreEqual(new[] { "zeta.yaml", "french.yaml" }, sourceProfile.Content.Resources.Select(resource => resource.Path).ToArray());
        Assert.AreEqual(fixture.Selection, sourceProfile.Selection.Source?.Selection);
        Assert.AreEqual(fixture.SnapshotDigest, sourceProfile.Selection.Source?.SnapshotDigest);
        Assert.AreEqual("published/packs/fixture.zip", sourceProfile.Selection.Source?.EntryPath);
        await HasIssueAsync("pack_profile_missing", () => fixture.Catalog.GetSourceAsync(selection with
        {
            Identity = selection.Identity with { Locale = "fr-CA" }
        }, default));
        await HasIssueAsync("pack_profile_missing", () => fixture.Catalog.GetSourceAsync(selection with { Path = "en/profile.yaml" }, default));
        await HasIssueAsync("pack_profile_pin_mismatch", () => fixture.Catalog.GetSourceAsync(selection with
        {
            Archive = selection.Archive with { ArchiveDigest = ResourceManifestCatalogReader.Digest("another ZIP"u8) }
        }, default));
        await HasIssueAsync("pack_profile_pin_mismatch", () => fixture.Catalog.GetSourceAsync(selection with
        {
            Source = source.Source! with { SnapshotDigest = new string('b', 64) }
        }, default));
        fixture.VerifyReadOnly();
    }

    [TestMethod]
    public async Task CorruptUnselectedSnapshotContentCannotRetainTheOuterPin()
    {
        using var pack = ExplicitPack();
        var fixture = new Fixture(pack.ToArray());
        var view = await fixture.Catalog.BrowseSourceAsync(fixture.Selection, default);
        var profile = view.Index.Profiles[0];
        var selection = new PackProfileSelection(ArchivePin(view), profile.Identity, profile.Descriptor.Path, view.Source);
        var changed = fixture.BuildSnapshot("modified outside Pack");
        Assert.AreEqual(fixture.SnapshotBytes.Length, changed.Length);
        fixture.SnapshotBytes = changed;
        var error = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.Catalog.GetSourceAsync(selection, default));
        Assert.AreEqual("source_snapshot_integrity_mismatch", error.Code);
        fixture.VerifyReadOnly();
    }

    [TestMethod]
    public async Task LegacyPackExposesOneDeterministicNeutralSelectionWithoutReadingAttachments()
    {
        using var pack = CreateZip(new Dictionary<string, string>
        {
            ["pack.yaml"] = Manifest("zeta.yaml", "alpha.yaml"),
            ["alpha.yaml"] = Resource("Parameter", "alpha"),
            ["zeta.yaml"] = Resource("Parameter", "zeta"),
            ["unlisted.yaml"] = "This is not a manifest"
        });
        var fixture = new Fixture(pack.ToArray(), "agentstration", "test-pack");
        var view = await fixture.Catalog.BrowseSourceAsync(fixture.Selection, default);
        var profile = view.Index.Profiles.Single();
        Assert.AreEqual(new PackProfileIdentity(new("agentstration.test-pack"), "test-pack", "1.0.0"), profile.Identity);
        Assert.AreEqual("pack.yaml", profile.Descriptor.Path);
        var result = await fixture.Catalog.GetSourceAsync(new(ArchivePin(view), profile.Identity, profile.Descriptor.Path, view.Source), default);
        Assert.IsNull(result.Content.Descriptor);
        Assert.IsNotNull(result.LegacyDefinition);
        CollectionAssert.AreEqual(new[] { "zeta", "alpha" }, result.Content.Resources.Select(resource => resource.Name).ToArray());
        fixture.VerifyReadOnly();
    }

    [TestMethod]
    [DataRow("other-publisher", false, "source_pack_publisher_mismatch")]
    [DataRow("fixture", true, "source_pack_catalog_missing")]
    public async Task SourceCannotRewritePublisherOrUseAnotherCatalogueKind(string publisher, bool raw, string code)
    {
        using var pack = ExplicitPack();
        var fixture = new Fixture(pack.ToArray(), publisher, rawSource: raw);
        var error = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.Catalog.BrowseSourceAsync(fixture.Selection, default));
        Assert.AreEqual(code, error.Code);
    }

    private static async Task HasIssueAsync(string code, Func<Task> read)
    {
        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(read);
        Assert.AreEqual(code, error.Code);
    }

    private static PackArchivePin ArchivePin(PackProfileCatalogView view) => new(view.Index.Identity, view.Index.Version, view.Index.ArchiveDigest);

    private static Mock<IResourceStore> SetUpExactBuild(BootstrapPackBuildOrigin origin, PackArchivePin archive, PackArtifactReference artifact)
    {
        var project = new PackProjectResource
        {
            Uid = origin.ProjectUid,
            ScopeRef = origin.Owner,
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackAuthoringKinds.PackProject,
            Metadata = new() { Name = Guid.Parse("c8897481-1c71-4e1c-b2b8-a1e1dc34f6f7").ToString("N") },
            Definition = new()
            {
                Publisher = archive.Identity.Publisher,
                PackName = archive.Identity.Name,
                Version = archive.Version,
                SourceArtifact = artifact
            }
        };
        var build = new PackProjectBuildResource
        {
            Uid = origin.BuildUid,
            ScopeRef = origin.Owner,
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackAuthoringKinds.PackProjectBuild,
            Metadata = new() { Name = Guid.Parse("ae1cf49d-89d0-4142-bdb3-7ffa2baceb03").ToString("N") },
            Definition = new()
            {
                ProjectId = origin.ProjectUid,
                ProjectRevision = 1,
                Publisher = archive.Identity.Publisher,
                PackName = archive.Identity.Name,
                Version = archive.Version,
                Artifact = artifact,
                CreatedAt = DateTimeOffset.UnixEpoch
            }
        };
        var resources = new Mock<IResourceStore>(MockBehavior.Strict);
        resources.Setup(store => store.GetIdentityByUidAsync(project.Uid, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceIdentitySnapshot(project.Uid, origin.Owner, project.Namespace, project.Kind, project.Name,
                project.Generation, null, "project"));
        resources.Setup(store => store.GetIdentityByUidAsync(build.Uid, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceIdentitySnapshot(build.Uid, origin.Owner, build.Namespace, build.Kind, build.Name,
                build.Generation, null, "build"));
        resources.Setup(store => store.GetExactAsync<PackProjectResource>(new(origin.Owner, ResourceNamespace.Default,
                PackAuthoringKinds.PackProject, project.Name), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredResource<PackProjectResource>(project, "project", DateTimeOffset.UnixEpoch));
        resources.Setup(store => store.GetExactAsync<PackProjectBuildResource>(new(origin.Owner, ResourceNamespace.Default,
                PackAuthoringKinds.PackProjectBuild, build.Name), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredResource<PackProjectBuildResource>(build, "build", DateTimeOffset.UnixEpoch));
        return resources;
    }

    private static MemoryStream ExplicitPack() => CreateZip(new Dictionary<string, string>
    {
        ["pack.yaml"] = """
            apiVersion: agentstration.io/v1
            kind: Pack
            metadata: { name: fixture, publisher: fixture, version: 3.0.0 }
            definition:
              profiles:
                - { name: service, namespace: fixture.service, version: 2.0.0, locale: fr-FR, path: fr/profile.yaml, resources: [zeta.yaml, french.yaml] }
                - { name: service, namespace: fixture.service, version: 2.0.0, locale: en-US, path: en/profile.yaml, resources: [english.yaml] }
            """,
        ["fr/profile.yaml"] = Descriptor("Service français"),
        ["en/profile.yaml"] = Descriptor("English service"),
        ["zeta.yaml"] = Resource("Parameter", "zeta"),
        ["french.yaml"] = Resource("Parameter", "french"),
        ["english.yaml"] = Resource("Parameter", "english")
    });

    private static string Descriptor(string displayName) => $$"""
        apiVersion: agentstration.io/v1
        kind: BootstrapProfile
        metadata: { name: service, namespace: fixture.service }
        definition: { version: 2.0.0, displayName: '{{displayName}}', targetScope: workspace }
        """;

    private sealed class Fixture : ISourceCatalogContentResolver
    {
        private const string CatalogPath = "published/catalog.json";
        private const string PackPath = "published/packs/fixture.zip";
        private readonly byte[] pack;
        private readonly byte[] catalog;
        private readonly bool rawSource;
        private readonly Mock<ISourceSnapshotArtifactStore> artifacts = new(MockBehavior.Strict);
        private readonly SourceResource source;
        private readonly SourceVersionResource version;
        private readonly SourceChannelSnapshotResource snapshot;
        internal PackProfileCatalog Catalog { get; }
        internal SourcePackSelection Selection { get; }
        internal string SnapshotDigest => snapshot.Definition.Artifact.Sha256;
        internal byte[] SnapshotBytes { get; set; }

        internal Fixture(byte[] pack, string publisher = "fixture", string packName = "fixture", bool rawSource = false,
            Guid? snapshotUid = null, string attachment = "original outside Pack", ResourceScopeRef? owner = null)
        {
            this.pack = pack;
            this.rawSource = rawSource;
            var scope = owner ?? ResourceScopeRef.Instance;
            source = new()
            {
                Uid = Guid.Parse("c5ffcfb4-9a58-498f-bec0-b30648015fec"),
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = scope,
                Metadata = new() { Name = "distribution" },
                Definition = new() { Publisher = publisher }
            };
            version = new()
            {
                Uid = Guid.Parse("3da565ea-b42d-4c33-84cf-c88cd046eea9"),
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = scope,
                Definition = new()
                {
                    SourceUid = source.Uid,
                    SourceName = source.Name,
                    Publisher = publisher,
                    Version = "4.1.0",
                    ManifestDigest = ResourceManifestCatalogReader.Digest("fixture manifest"u8),
                    RawManifest = "fixture",
                    ImportedAt = DateTimeOffset.UnixEpoch,
                    PublishedDefinition = new() { Publisher = new() { Name = publisher }, Version = "4.1.0" }
                }
            };
            catalog = JsonSerializer.SerializeToUtf8Bytes(new
            {
                apiVersion = ResourceApiVersions.CoreV1,
                kind = PackCatalogKinds.Pack,
                metadata = new { name = "published" },
                definition = new { displayName = "Fixture Packs", entries = new[] { new { name = packName, path = "packs/fixture.zip" } } }
            });
            SnapshotBytes = BuildSnapshot(attachment);
            var digest = ResourceManifestCatalogReader.Digest(SnapshotBytes)["sha256:".Length..];
            snapshot = new()
            {
                Uid = snapshotUid ?? Guid.Parse("60f08569-5de0-4553-a34f-26b8c5a197f4"),
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = scope,
                Definition = new()
                {
                    SourceUid = source.Uid,
                    SourceVersionUid = version.Uid,
                    SourceVersion = "4.1.0",
                    Channel = "stable",
                    ResolvedRevision = "fixture-revision",
                    ResolvedIntegrity = new("sha256", digest),
                    RequestedConfiguration = new() { OptionSet = "fixture", Version = "1.0.0", SchemaDigest = "fixture" },
                    Provider = new()
                    {
                        Uid = Guid.Parse("4e2eb64c-5513-4f82-9926-29a73df45d66"),
                        ScopeRef = scope,
                        Namespace = ResourceNamespace.Default,
                        Name = "fixture",
                        Generation = 1,
                        ContributionId = "fixture"
                    },
                    Artifact = new("fixture", "application/zip", digest, SnapshotBytes.Length,
                        catalog.Length + pack.Length + System.Text.Encoding.UTF8.GetByteCount(attachment), 3),
                    MaterializedAt = DateTimeOffset.UnixEpoch
                }
            };
            artifacts.Setup(store => store.OpenReadAsync(snapshot.Definition.Artifact, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new MemoryStream(SnapshotBytes, writable: false));
            Selection = new(scope, publisher, source.Name, version.Uid, "stable", snapshot.Uid, "published", packName);
            Catalog = new(new ZipPackArchiveReader(), this, new PackSourceCatalogHandler());
        }

        internal byte[] BuildSnapshot(string attachment)
        {
            using var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write(CatalogPath, catalog);
                Write(PackPath, pack);
                Write("unselected.txt", System.Text.Encoding.UTF8.GetBytes(attachment));

                void Write(string path, byte[] bytes)
                {
                    var entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
                    entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var output = entry.Open();
                    output.Write(bytes);
                }
            }
            return zip.ToArray();
        }

        public async Task<IResolvedSourceCatalogContent> ResolveAsync(SourceCatalogContentSelection selection, CancellationToken cancellationToken)
        {
            Assert.AreEqual(new SourceCatalogContentSelection(Selection.ScopeRef, Selection.SourcePublisher, Selection.SourceName,
                Selection.SourceVersionUid, Selection.Channel, Selection.SnapshotUid, PackCatalogKinds.Pack, Selection.CatalogName)
            { VerifySnapshotArtifact = true }, selection);
            if (rawSource) throw new SourceValidationException("source_catalog_missing", "The exact Pack catalogue was not declared.");
            var content = await new ZipSourceSnapshotContentReader(artifacts.Object).OpenVerifiedAsync(snapshot.Definition.Artifact, cancellationToken);
            try
            {
                var raw = await content.ReadTextAsync(CatalogPath, 1024, cancellationToken);
                var selectedCatalog = new SourceCatalogManifestReader().ReadCatalog(raw, selection.CatalogKind, CatalogPath);
                var origin = new SourceCatalogProvenance(source.Uid, version.Uid, version.Definition.Version, selection.Channel,
                    snapshot.Uid, SnapshotDigest, selection.CatalogKind, selection.CatalogName, CatalogPath);
                return new ResolvedSnapshot(source, version, snapshot, selectedCatalog, origin, content);
            }
            catch
            {
                await content.DisposeAsync();
                throw;
            }
        }

        internal void VerifyReadOnly()
        {
            artifacts.Verify(store => store.OpenReadAsync(snapshot.Definition.Artifact, It.IsAny<CancellationToken>()), Times.AtLeastOnce());
            artifacts.VerifyNoOtherCalls();
        }
    }

    private sealed record ResolvedSnapshot(SourceResource Source, SourceVersionResource Version, SourceChannelSnapshotResource Snapshot,
        SourceCatalogDocument Catalog, SourceCatalogProvenance Provenance, ISourceSnapshotContent Content) : IResolvedSourceCatalogContent
    {
        public IReadOnlyCollection<string> Paths => Content.Paths;
        public Task<byte[]> ReadBytesAsync(string normalizedPath, int maximumBytes, CancellationToken cancellationToken) =>
            Content.ReadBytesAsync(normalizedPath, maximumBytes, cancellationToken);
        public ValueTask DisposeAsync() => Content.DisposeAsync();
    }
}
