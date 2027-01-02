using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using static Agentstration.TestFixtures.PackArchiveFixtures;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapBundledPackTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LegacyWrapperExpandsBeforePreviewAndReopensOnlyItsExactArchive(bool prospective)
    {
        using var fixture = new Fixture();
        await fixture.WritePackAsync("Parameter", "caption");
        var pinned = await fixture.ReadProfileAsync();
        var composition = new BootstrapVersionedComposition(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace,
            [new(pinned.Summary.Version, pinned.Summary.Digest, LocalProfile: fixture.Profile)], []);
        await using var loaded = prospective
            ? await fixture.Loader.InspectWorkspacePlanAsync(composition, ResourceScopeRef.Tenant(fixture.Tenant), null, default)
            : await fixture.Loader.LoadAsync(composition, new(fixture.Tenant, fixture.Workspace), default);
        var resources = loaded.Profiles.SelectMany(profile => profile.Resources).ToArray();
        Assert.HasCount(1, resources);
        var root = resources.Single();
        Assert.AreEqual("Parameter", root.Resource.Kind);
        Assert.AreEqual(new PackIdentity("agentstration", "test-pack").Namespace, root.Resource.Metadata.Namespace);
        var bundled = loaded.Profiles.Single(value => value.CompositionRevision?.Pack is not null).CompositionRevision!.Pack!;
        Assert.AreEqual(fixture.Profile, bundled.Bundle?.Profile);
        Assert.AreEqual(pinned.Summary.Digest, bundled.Bundle?.Digest);
        if (prospective)
            Assert.AreEqual(bundled, loaded.ProspectiveRoots.Single().Publication.Pack);
        else
            Assert.AreEqual(bundled, loaded.Composition!.Profiles.Single(value => value.Pack is not null).Pack);

        var scope = ResourceScopeRef.Workspace(fixture.Workspace);
        Assert.AreEqual("caption", (await fixture.Reader.ReadAsync(bundled, scope, 1024 * 1024, default)).Resources.Single().Resource.Metadata.Name);
        await fixture.WritePackAsync("Parameter", "replaced");
        var stale = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            fixture.Reader.ReadAsync(bundled, scope, 1024 * 1024, default));
        Assert.AreEqual("The bundled Pack no longer matches the approved Bootstrap profile.", stale.Message);
    }

    [TestMethod]
    public async Task VerifiedLegacyWrapperRejectsNestedInstallationsBeforeAPlanExists()
    {
        using var fixture = new Fixture();
        await fixture.WritePackAsync(PackBootstrapKinds.PackInstallation, "nested");
        var pinned = await fixture.ReadProfileAsync();
        var composition = new BootstrapVersionedComposition(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace,
            [new(pinned.Summary.Version, pinned.Summary.Digest, LocalProfile: fixture.Profile)], []);
        var invalid = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            fixture.Loader.LoadAsync(composition, new(fixture.Tenant, fixture.Workspace), default));
        Assert.Contains("pack_profile_resource_invalid", invalid.Message);
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("bundled-pack-");
        internal BootstrapProfileCatalog Catalog { get; }
        private readonly string path;
        internal string Profile => "workspace-tools";
        internal Guid Tenant { get; }
        internal Guid Workspace { get; }
        internal BootstrapPackCompositionReader Reader { get; }
        internal BootstrapCompositionLoader Loader { get; }

        internal Fixture(Guid? tenant = null, Guid? workspace = null)
        {
            Tenant = tenant ?? Guid.NewGuid();
            Workspace = workspace ?? Guid.NewGuid();
            path = Directory.CreateDirectory(Path.Combine(root.FullName, Profile)).FullName;
            File.WriteAllText(Path.Combine(path, "profile.yaml"), """
                apiVersion: agentstration.io/v1
                kind: BootstrapProfile
                metadata: { name: workspace-tools }
                definition: { version: 1.0.0, targetScope: workspace }
                """);
            File.WriteAllText(Path.Combine(path, "pack.yaml"), """
                apiVersion: agentstration.io/v1
                kind: PackInstallation
                metadata: { name: tools }
                definition: { source: { path: tools.zip } }
                """);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agentstration:Bootstrap:Path"] = root.FullName
            }).Build();
            Catalog = new(configuration, Mock.Of<IHostEnvironment>());
            var archive = new ZipPackArchiveReader();
            var packs = new PackProfileCatalog(archive, Mock.Of<ISourceCatalogContentResolver>(), new PackSourceCatalogHandler());
            Reader = new(packs, null!, null!, null!, bundledProfiles: Catalog, bundledArchiveReader: archive);
            Loader = new(Catalog, (_, _, _) => throw new InvalidOperationException("The selected fixture has no Source."),
                (_, _, _) => throw new InvalidOperationException("The selected fixture has no catalogue units."),
                new(new ResourceManifestCatalogReader([])), Reader.ReadAsync, bundledPacks: Reader);
        }

        internal Task<LoadedBootstrapProfile> ReadProfileAsync() => Catalog.LoadPinnedAsync(Profile, 1024 * 1024, default);

        internal Task WritePackAsync(string kind, string name) => WritePackAsync(Resource(kind, name));

        internal async Task WritePackAsync(string resource)
        {
            var files = new Dictionary<string, string>
            {
                ["pack.yaml"] = Manifest("resources/one.yaml"),
                ["resources/one.yaml"] = resource
            };
            await using var bytes = CreateZip(files);
            await File.WriteAllBytesAsync(Path.Combine(path, "tools.zip"), bytes.ToArray());
        }

        public void Dispose() => root.Delete(recursive: true);
    }
}
