using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Sources.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using static Agentstration.TestFixtures.PackArchiveFixtures;
using CatalogueOperation = Agentstration.ResourceManagement.Contracts.ResourceLifecycleOperation;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class PackImportPersistenceTests
{
    [TestMethod]
    public async Task CatalogueReadsTheExactRetainedVersionAndItsProfileAfterRestart()
    {
        await using var fixture = new Fixture();
        await fixture.Resources.InitializeAsync(default);
        foreach (var version in new[] { "1.0.0", "1.1.0" })
        {
            using var archive = Archive(version);
            await fixture.ImportAsync(archive, await fixture.PreviewAsync(archive));
        }
        await fixture.ReopenAsync();
        var reader = fixture.Service();
        var identity = new PackIdentity("fixture", "example");
        var latest = await reader.ListRetainedVersionsAsync(identity, 1, null, default);
        var versionPin = latest.Items.Single();
        Assert.AreEqual("1.1.0", versionPin.Archive.Version);
        Assert.IsNotNull(versionPin.ImportCatalogueUid);
        Assert.IsNotNull(latest.Next);
        var previous = await reader.ListRetainedVersionsAsync(identity, 1, latest.Next, default);
        Assert.AreEqual("1.0.0", previous.Items.Single().Archive.Version);
        Assert.IsNull(previous.Next);
        var profile = versionPin.Profiles.Single();
        var selection = new PackProfileSelection(versionPin.Archive, profile.Identity, profile.Path);

        var selected = await reader.ReadRetainedProfileAsync(versionPin.ImportCatalogueUid.Value, selection, default);

        Assert.IsNotNull(selected);
        Assert.AreEqual("fr-FR", selected.Content.Pin.Identity.Locale);
        Assert.AreEqual(profile.Digest, PackProfileCatalog.ProfileDigest(selected.Content.Pin));
        Assert.IsNull(await reader.ReadRetainedProfileAsync(Guid.NewGuid(), selection, default));
        Assert.IsNull(await reader.ReadRetainedProfileAsync(versionPin.ImportCatalogueUid.Value,
            selection with { Archive = selection.Archive with { ArchiveDigest = previous.Items.Single().Archive.ArchiveDigest } }, default));
        Assert.AreEqual(2, fixture.ArtifactCount);
    }

    [TestMethod]
    public async Task UnlistedArchiveKeepsExactProfilesAcrossRestartAndCanBeRelisted()
    {
        await using var fixture = new Fixture();
        await fixture.Resources.InitializeAsync(default);
        using var owner = fixture.EnterInstance();
        using var first = Archive("1.0.0");
        using var latest = Archive("1.1.0");
        await fixture.ImportAsync(first, await fixture.PreviewAsync(first));
        await fixture.ImportAsync(latest, await fixture.PreviewAsync(latest));

        var identity = new PackIdentity("fixture", "example");
        var reader = fixture.Service();
        var normal = await reader.ListRetainedVersionsAsync(identity, 1, null, default);
        var version = normal.Items.Single();
        var catalogueUid = version.ImportCatalogueUid!.Value;
        var lifecycle = fixture.LifecycleService();
        var initial = await lifecycle.GetAsync(catalogueUid, "1.1.0", default);
        var target = initial.State.Target;
        Assert.AreEqual(ResourceLifecycleKinds.PackArchiveVersion, target.Address.Kind);
        Assert.AreEqual(ResourceScopeRef.Instance, target.Address.ScopeRef);
        Assert.AreEqual("1.1.0", target.Version);
        var withdrawn = await lifecycle.ChangeAsync(new(target, CatalogueOperation.Unlist), initial.ETag, default);

        await fixture.ReopenAsync();
        reader = fixture.Service();
        var catalogue = await reader.ListRetainedVersionsAsync(identity, 1, null, default);
        Assert.AreEqual("1.0.0", catalogue.Items.Single().Archive.Version);
        Assert.IsNull(catalogue.Next);
        Assert.IsEmpty((await reader.ListRetainedVersionsAsync(identity, 1, null, default, "1.1.0")).Items);
        var pinned = await reader.ReadRetainedVersionAsync(version.Archive, default);
        Assert.AreEqual(version.Archive, pinned?.Archive);
        Assert.IsNull(await reader.ReadRetainedVersionAsync(version.Archive with { ArchiveDigest = catalogue.Items.Single().Archive.ArchiveDigest }, default));

        var profile = version.Profiles.Single();
        var selected = await reader.ReadRetainedProfileAsync(catalogueUid, new(version.Archive, profile.Identity, profile.Path), default);
        Assert.IsNotNull(selected);
        Assert.AreEqual(profile.Digest, PackProfileCatalog.ProfileDigest(selected.Content.Pin));
        Assert.AreEqual(2, fixture.ArtifactCount);

        lifecycle = fixture.LifecycleService();
        await lifecycle.ChangeAsync(new(target, CatalogueOperation.List), withdrawn.ETag, default);
        var restored = await reader.ListRetainedVersionsAsync(identity, 1, null, default);
        Assert.AreEqual(version.Archive, restored.Items.Single().Archive);
    }

    [TestMethod]
    public async Task AvailableVersionPageSkipsWithdrawnArchivesAcrossPackHistories()
    {
        await using var fixture = new Fixture();
        await fixture.Resources.InitializeAsync(default);
        using var owner = fixture.EnterInstance();
        using var first = Archive("1.0.0", packName: "first");
        using var second = Archive("1.0.0", packName: "second");
        using var third = Archive("1.0.0", packName: "third");
        await fixture.ImportAsync(first, await fixture.PreviewAsync(first));
        await fixture.ImportAsync(second, await fixture.PreviewAsync(second));
        await fixture.ImportAsync(third, await fixture.PreviewAsync(third));
        var reader = fixture.Service();
        var catalogue = await reader.ListRetainedVersionsAsync(null, 1, null, default);
        var withdrawn = catalogue.Items.Single();
        Assert.AreEqual("first", withdrawn.Archive.Identity.Name);
        var lifecycle = fixture.LifecycleService();
        var state = await lifecycle.GetAsync(withdrawn.ImportCatalogueUid!.Value, withdrawn.Archive.Version, default);
        await lifecycle.ChangeAsync(new(state.State.Target, CatalogueOperation.Unlist), state.ETag, default);

        var page = await reader.ListRetainedVersionsAsync(null, 1, null, default);
        Assert.AreEqual("second", page.Items.Single().Archive.Identity.Name);
        Assert.IsNotNull(page.Next);
        var continuation = await reader.ListRetainedVersionsAsync(null, 1, page.Next, default);
        Assert.AreEqual("third", continuation.Items.Single().Archive.Identity.Name);
        Assert.IsNull(continuation.Next);
    }

    [TestMethod]
    public async Task ReviewAndReplayPreserveArtifactsAndActiveVersionsAcrossTwoWorkspacesAndRestart()
    {
        await using var fixture = new Fixture();
        await fixture.Resources.InitializeAsync(default);
        var active = await fixture.SeedActiveWorkspacesAsync();
        using var first = Archive("1.0.0");
        using var next = Archive("1.1.0");
        using var divergentArchive = Archive("1.0.0", attachment: "new bytes");
        using var divergentProfile = Archive("1.2.0", descriptorName: "Changed profile");
        var preview = await fixture.PreviewAsync(first);
        Assert.AreEqual(PackImportValidation.Ready, preview.Validation);
        Assert.AreEqual("fixture", preview.Metadata.Publisher);
        Assert.AreEqual("fr-FR", preview.Profiles.Single().Identity.Locale);
        Assert.AreEqual("distribution.zip", preview.LocalFileName);
        Assert.IsNull(preview.Proof.Source);
        Assert.AreEqual(0, fixture.ArtifactCount);

        var stale = await Assert.ThrowsExactlyAsync<PackValidationException>(() => fixture.ImportAsync(divergentArchive, preview));
        Assert.AreEqual("pack_import_preview_changed", stale.Code);
        Assert.AreEqual(0, fixture.ArtifactCount);
        var saved = await fixture.ImportAsync(first, preview);
        Assert.IsFalse(saved.AlreadyImported);
        Assert.AreEqual(preview.Proof, saved.Proof);
        Assert.AreEqual(1, fixture.ArtifactCount);

        await fixture.ReopenAsync();
        Assert.AreEqual(PackImportValidation.AlreadyImported, (await fixture.PreviewAsync(first)).Validation);
        var replay = await fixture.ImportAsync(first, preview);
        Assert.AreEqual(saved with { AlreadyImported = true }, replay);
        var archiveConflict = await fixture.PreviewAsync(divergentArchive);
        Assert.AreEqual(PackImportValidation.ArchiveConflict, archiveConflict.Validation);
        Assert.AreEqual("pack_import_archive_conflict", (await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            fixture.ImportAsync(divergentArchive, archiveConflict))).Code);
        var profileConflict = await fixture.PreviewAsync(divergentProfile);
        Assert.AreEqual(PackImportValidation.ProfileConflict, profileConflict.Validation);
        Assert.AreEqual("pack_import_profile_conflict", (await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            fixture.ImportAsync(divergentProfile, profileConflict))).Code);
        Assert.AreEqual(1, fixture.ArtifactCount);

        var nextPreview = await fixture.PreviewAsync(next);
        Assert.AreEqual(PackImportValidation.Ready, nextPreview.Validation);
        Assert.AreEqual("1.1.0", (await fixture.ImportAsync(next, nextPreview)).Proof.Archive.Version);
        Assert.AreEqual(2, fixture.ArtifactCount);
        foreach (var deployment in active)
        {
            var actual = await fixture.ReadActiveAsync(deployment.Value);
            Assert.AreEqual(deployment.ETag, actual?.ETag);
            Assert.AreEqual(deployment.Value.Uid, actual?.Value.Uid);
            Assert.AreEqual(deployment.Value.Definition.Version, actual?.Value.Definition.Version);
            Assert.AreEqual(InstalledPackState.Installed, actual?.Value.Definition.State);
        }
    }

    [TestMethod]
    public async Task LegacyArchiveWithAnInvalidPackCoordinateCreatesNoArtifact()
    {
        await using var fixture = new Fixture();
        using var archive = CreateZip(new Dictionary<string, string>
        {
            ["pack.yaml"] = """
                apiVersion: agentstration.io/v1
                kind: Pack
                metadata: { name: example, publisher: Fixture, version: 1.0.0 }
                definition: { resources: [] }
                """
        });
        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() => fixture.PreviewAsync(archive));
        Assert.AreEqual("pack_project_identity_invalid", error.Code);
        Assert.AreEqual(0, fixture.ArtifactCount);
    }

    [TestMethod]
    [DataRow("identical")]
    [DataRow("same-version-divergent")]
    [DataRow("new-version-profile-divergent")]
    public async Task CompetingPublicationsConvergeOrRefuseDivergentPins(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var fixture = new Fixture();
        await fixture.Resources.InitializeAsync(token);
        using var first = Archive("1.0.0");
        using var second = scenario switch
        {
            "identical" => new MemoryStream(first.ToArray()),
            "same-version-divergent" => Archive("1.0.0", attachment: "divergent archive"),
            "new-version-profile-divergent" => Archive("1.1.0", descriptorName: "Divergent profile"),
            _ => throw new AssertFailedException("Unknown publication fixture.")
        };
        var firstReview = await fixture.PreviewAsync(first);
        var secondReview = await fixture.PreviewAsync(second);
        var synchronized = new Mock<IPackArtifactStore>(MockBehavior.Strict);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        synchronized.Setup(store => store.SaveAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (ReadOnlyMemory<byte> bytes, string name, CancellationToken cancellationToken) =>
            {
                if (Interlocked.Increment(ref arrivals) == 2) gate.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
                return await fixture.Artifacts.SaveAsync(bytes, name, cancellationToken);
            });
        synchronized.Setup(store => store.OpenReadAsync(It.IsAny<PackArtifactReference>(), It.IsAny<CancellationToken>()))
            .Returns((PackArtifactReference reference, CancellationToken cancellationToken) => fixture.Artifacts.OpenReadAsync(reference, cancellationToken));
        var service = fixture.Service(synchronized.Object);

        async Task<(PackImportResult? Saved, string? Error)> ImportAsync(Stream archive, PackImportPreview preview)
        {
            archive.Position = 0;
            try { return (await service.ImportArchiveAsync(archive, "distribution.zip", preview.Proof.Archive.ArchiveDigest, token), null); }
            catch (PackValidationException exception) { return (null, exception.Code); }
        }

        var results = await Task.WhenAll(ImportAsync(first, firstReview), ImportAsync(second, secondReview));
        Assert.AreEqual(2, arrivals);
        Assert.HasCount(1, results.Where(result => result.Saved is { AlreadyImported: false }));
        if (scenario == "identical")
        {
            Assert.HasCount(1, results.Where(result => result.Saved is { AlreadyImported: true }));
            Assert.AreEqual(results[0].Saved!.Proof, results[1].Saved!.Proof);
            Assert.AreEqual(1, fixture.ArtifactCount);
        }
        else
        {
            Assert.AreEqual(scenario == "same-version-divergent" ? "pack_import_archive_conflict" : "pack_import_profile_conflict",
                results.Single(result => result.Saved is null).Error);
        }
    }

    private static MemoryStream Archive(string packVersion, string attachment = "unclaimed", string descriptorName = "Example",
        string packName = "example") => CreateZip(
        new Dictionary<string, string>
        {
            ["pack.yaml"] = $$"""
                apiVersion: agentstration.io/v1
                kind: Pack
                metadata: { name: {{packName}}, publisher: fixture, version: {{packVersion}} }
                definition:
                  profiles:
                    - { name: service, namespace: fixture.service, version: 2.0.0, locale: fr-FR, path: profile.yaml, resources: [] }
                """,
            ["profile.yaml"] = $$"""
                apiVersion: agentstration.io/v1
                kind: BootstrapProfile
                metadata: { name: service, namespace: fixture.service }
                definition: { version: 2.0.0, displayName: '{{descriptorName}}', targetScope: workspace }
                """,
            ["unclaimed.txt"] = attachment
        });

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("pack-import-");
        private readonly CurrentRequestContext context = new();
        private readonly ZipPackArchiveReader archiveReader = new();
        private ServiceProvider? provider;
        internal IResourceStore Resources => (provider ??= CreateProvider()).GetRequiredService<IResourceStore>();
        internal IPackArtifactStore Artifacts => new FileSystemPackArtifactStore(Path.Combine(root.FullName, "archives"));
        internal int ArtifactCount => Directory.Exists(Path.Combine(root.FullName, "archives"))
            ? Directory.EnumerateFiles(Path.Combine(root.FullName, "archives"), "*.pack.zip").Count() : 0;

        internal PackImportService Service(IPackArtifactStore? artifacts = null) => new(archiveReader,
            new(archiveReader, Mock.Of<ISourceCatalogContentResolver>(), new PackSourceCatalogHandler()),
            artifacts ?? Artifacts, Resources, context, TimeProvider.System, provider!.GetRequiredService<IResourceLifecycleStore>());

        internal IDisposable EnterInstance() => context.PushSystem();

        internal ResourceLifecycleService LifecycleService()
        {
            var scope = new Mock<IResourceScopeOperations>();
            scope.SetupGet(value => value.IsSystemContext).Returns(true);
            scope.Setup(value => value.CanWriteAsync(ResourceScopeRef.Instance, "resources/write", It.IsAny<CancellationToken>())).ReturnsAsync(true);
            scope.Setup(value => value.WriteAsync(ResourceLifecycleKinds.PackArchiveVersion, ResourceScopeRef.Instance, "resources/write",
                It.IsAny<Func<CancellationToken, Task<ResourceLifecycleSnapshot>>>(), It.IsAny<CancellationToken>()))
                .Returns((string _, ResourceScopeRef _, string _, Func<CancellationToken, Task<ResourceLifecycleSnapshot>> operation,
                    CancellationToken ct) =>
                {
                    ResourceScopePolicy.EnsureAllowed(ResourceLifecycleKinds.PackArchiveVersion, ResourceScopeKind.Instance);
                    return operation(ct);
                });
            var identities = provider!.GetRequiredService<IResourceIdentityCatalog>();
            return new(identities, provider!.GetRequiredService<IResourceLifecycleStore>(),
                scope.Object, Mock.Of<IResourceAccessPolicyService>(), new ResourceGovernanceContext(), Mock.Of<ISecurityAuditWriter>());
        }

        internal async Task<PackImportPreview> PreviewAsync(Stream archive)
        {
            archive.Position = 0;
            return await Service().PreviewArchiveAsync(archive, "distribution.zip", default);
        }

        internal async Task<PackImportResult> ImportAsync(Stream archive, PackImportPreview preview)
        {
            archive.Position = 0;
            return await Service().ImportArchiveAsync(archive, "distribution.zip", preview.Proof.Archive.ArchiveDigest, default);
        }

        internal async Task<StoredResource<InstalledPackResource>[]> SeedActiveWorkspacesAsync()
        {
            using var system = context.PushSystem();
            var identities = provider!.GetRequiredService<IIdentityStore>();
            var tenant = Guid.NewGuid();
            await identities.AddTenantAsync(new(tenant, "pack-import", "Pack import", TenantStatus.Active, DateTimeOffset.UnixEpoch), default);
            var active = new List<StoredResource<InstalledPackResource>>();
            foreach (var workspace in new[] { (Name: "first", Version: "1.0.0"), (Name: "second", Version: "0.9.0") })
            {
                var uid = Guid.NewGuid();
                await identities.AddWorkspaceAsync(new(uid, tenant, workspace.Name, workspace.Name, WorkspaceStatus.Active, DateTimeOffset.UnixEpoch), default);
                var scope = ResourceScopeRef.Workspace(uid);
                active.Add(await Resources.PutExactAsync(scope, new InstalledPackResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    ScopeRef = scope,
                    Kind = PackKinds.InstalledPack,
                    Metadata = new() { Name = new PackIdentity("fixture", "example").ResourceName },
                    Definition = new()
                    {
                        Publisher = "fixture",
                        PackName = "example",
                        Version = workspace.Version,
                        Source = "fixture",
                        InstalledAt = DateTimeOffset.UnixEpoch,
                        State = InstalledPackState.Installed
                    }
                }, null, true, default));
            }
            return [.. active];
        }

        internal async Task ReopenAsync()
        {
            await provider!.DisposeAsync();
            provider = CreateProvider();
            await Resources.InitializeAsync(default);
        }

        internal async Task<StoredResource<InstalledPackResource>?> ReadActiveAsync(InstalledPackResource deployment)
        {
            using var system = context.PushSystem();
            return await Resources.GetExactAsync<InstalledPackResource>(new(deployment.ScopeRef!.Value, deployment.Namespace,
                deployment.Kind, deployment.Name), default);
        }

        private ServiceProvider CreateProvider()
        {
            var services = new ServiceCollection();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<ICurrentRequestContext>(context);
            services.AddSqliteResourceManagement($"Data Source={Path.Combine(root.FullName, "catalogue.db")};Pooling=False");
            services.AddSingleton<IResourceIdentityContributor, PackImportService.ArchiveIdentityContributor>();
            services.AddSingleton<IResourceIdentityCatalog, ResourceIdentityCatalog>();
            return services.BuildServiceProvider();
        }

        public async ValueTask DisposeAsync()
        {
            if (provider is not null) await provider.DisposeAsync();
            root.Delete(recursive: true);
        }
    }
}
