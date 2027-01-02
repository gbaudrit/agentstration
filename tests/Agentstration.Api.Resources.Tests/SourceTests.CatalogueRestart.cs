using System.Text;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Api;
using Agentstration.Infrastructure.Sources;
using Agentstration.Parameters;
using Agentstration.Sources;
using Microsoft.Data.Sqlite;

using static Agentstration.TestFixtures.SourceManifestFixtures;

namespace Agentstration.Management.Tests;

public sealed partial class SourceTests
{
    [TestMethod]
    public async Task LocalAndSourceCataloguePinsRemainExactAndReadOnlyAfterRestartAsync()
    {
        var root = Directory.CreateTempSubdirectory("agentstration-catalogue-restart-");
        var database = Path.Combine(root.FullName, "control-plane.db");
        var archives = Path.Combine(root.FullName, "archives");
        var local = root.CreateSubdirectory("local");
        local.CreateSubdirectory("definitions");
        var homeTenant = Guid.Parse("00000000-0000-0000-0000-000000000240");
        var otherTenant = Guid.Parse("00000000-0000-0000-0000-000000000241");
        var homeActor = Guid.Parse("00000000-0000-0000-0000-000000000242");
        var otherActor = Guid.Parse("00000000-0000-0000-0000-000000000243");
        var home = ResourceScopeRef.Tenant(homeTenant);
        var foreign = ResourceScopeRef.Tenant(otherTenant);
        var epoch = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(epoch);
        var localPublication = UnitManifestPublication("local caption");

        try
        {
            await File.WriteAllTextAsync(Path.Combine(local.FullName, "catalog.yaml"), localPublication.Catalog);
            await File.WriteAllTextAsync(Path.Combine(local.FullName, "definitions", "caption.json"), localPublication.Manifest);
            var localIndex = await OpenLocalCatalog(local.FullName).BrowseAsync(default);
            var localEntry = localIndex.Entries.Single();

            RetainedFixturePublication original;
            RetainedFixturePublication latest;
            RetainedFixturePublication other;
            await using (var first = await Fixture.CreateAsync(database, clock, new FileSystemSourceSnapshotArtifactStore(archives)))
            {
                using var system = first.Context.PushSystem();
                await first.Identities.AddTenantAsync(new(homeTenant, "catalogue-home", "Home", TenantStatus.Active, epoch), default);
                await first.Identities.AddTenantAsync(new(otherTenant, "catalogue-other", "Other", TenantStatus.Active, epoch), default);
                await first.Identities.AddPrincipalAsync(new(homeActor, PrincipalKind.Human, "Home reader", null, PrincipalStatus.Active, epoch), default);
                await first.Identities.AddPrincipalAsync(new(otherActor, PrincipalKind.Human, "Other reader", null, PrincipalStatus.Active, epoch), default);
                await first.CreateSourceProviderAsync();
                var homeVersion = await SeedFixtureSourceAsync(first, home);
                var otherVersion = await SeedFixtureSourceAsync(first, foreign);
                original = await PublishFixtureUnitAsync(first, home, homeVersion, "source-old", "1.0.0", "original caption", epoch);
                latest = await PublishFixtureUnitAsync(first, home, homeVersion, "source-new", "2.0.0", "updated caption", epoch);
                other = await PublishFixtureUnitAsync(first, foreign, otherVersion, "source-other", "1.0.0", "other caption", epoch);
            }

            await using var reopened = await Fixture.CreateAsync(database, clock, new FileSystemSourceSnapshotArtifactStore(archives));
            using var systemAfterRestart = reopened.Context.PushSystem();
            ResourceScopeRef[] scopes = [ResourceScopeRef.Instance, home, foreign];
            var recordsBefore = await ReadFixtureInventoryAsync(reopened.Store, scopes);
            Assert.IsFalse(recordsBefore.Any(identity => identity.Kind == ParameterResourceKinds.Parameter));
            string[] ArchiveNames() => Directory.GetFiles(archives).Order(StringComparer.Ordinal).ToArray();
            var archiveNames = ArchiveNames();
            Assert.HasCount(3, archiveNames);

            var retainedLocal = await OpenLocalCatalog(local.FullName).GetAsync(localIndex.Pin, localEntry.Identity, default);
            Assert.AreEqual(localIndex.Pin, retainedLocal.Catalog);
            Assert.AreEqual(original.Entry.Identity, retainedLocal.Entry.Identity);
            Assert.AreNotEqual(original.Catalog.Identity, retainedLocal.Catalog.Identity);
            Assert.AreEqual("local caption", retainedLocal.Manifest.GetProperty("definition").GetProperty("value").GetString());
            Assert.AreEqual(ResourceManifestCatalogReader.Digest(Encoding.UTF8.GetBytes(localPublication.Manifest)), retainedLocal.Entry.ContentDigest);

            using (reopened.Context.PushTenant(homeActor, homeTenant))
            {
                await AssertRetainedFixtureUnitAsync(reopened, original, archives);
                await AssertRetainedFixtureUnitAsync(reopened, latest, archives);
                var observed = await reopened.Snapshots.GetObservedAsync(home, "agentstration", "official-samples",
                    latest.Selection.SourceVersionUid, "stable", default);
                Assert.AreEqual(latest.Selection.SnapshotUid, observed?.Definition.CurrentSnapshotUid);

                var wrongLocale = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() => reopened.ResourceManifests.GetAsync(
                    original.Selection, original.Catalog.IndexDigest, original.Entry.Identity with { Locale = "en-US" }, default));
                Assert.AreEqual("manifest_version_missing", wrongLocale.Issues.Single().Code);
                var wrongVersion = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() => reopened.ResourceManifests.GetAsync(
                    original.Selection, original.Catalog.IndexDigest, latest.Entry.Identity, default));
                Assert.AreEqual("manifest_version_missing", wrongVersion.Issues.Single().Code);
                var staleIndex = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => reopened.ResourceManifests.GetAsync(
                    original.Selection, latest.Catalog.IndexDigest, original.Entry.Identity, default));
                Assert.AreEqual("manifest_catalog_pin_mismatch", staleIndex.Code);
                await Assert.ThrowsExactlyAsync<ResourceNotFoundException>(() => reopened.ResourceManifests.GetAsync(
                    original.Selection with { SnapshotUid = other.Selection.SnapshotUid },
                    original.Catalog.IndexDigest, original.Entry.Identity, default));
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => reopened.ResourceManifests.GetAsync(
                    other.Selection, other.Catalog.IndexDigest, other.Entry.Identity, default));
            }

            using (reopened.Context.PushTenant(otherActor, otherTenant))
                await AssertRetainedFixtureUnitAsync(reopened, other, archives);

            Assert.AreEqual(0, reopened.Materializer.MaterializeCount);
            CollectionAssert.AreEqual(archiveNames, ArchiveNames());
            CollectionAssert.AreEqual(recordsBefore, await ReadFixtureInventoryAsync(reopened.Store, scopes));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private const string FixtureCatalogPath = "catalogs/resources.yaml";

    private static IResourceManifestCatalog OpenLocalCatalog(string directory) =>
        new LocalResourceManifestCatalog(new([new ParameterManifestDefinitionValidator()]), directory, "catalog.yaml");

    private static async Task<Guid> SeedFixtureSourceAsync(Fixture fixture, ResourceScopeRef scope)
    {
        var imported = await fixture.Service.ImportYamlAsync(
            ManifestWithCatalog("1", SourceCatalogKinds.ResourceManifest, FixtureCatalogPath), scope, default);
        var selection = Selection() with { Target = new("git-local", ResourceScopeRef.Instance, ResourceNamespace.Default) };
        _ = await fixture.Bindings.ConfigureExactAsync(scope, "agentstration", "official-samples", imported.Version.Uid,
            [selection], imported.Source.Configuration.ETag!, default);
        return imported.Version.Uid;
    }

    private static async Task<RetainedFixturePublication> PublishFixtureUnitAsync(Fixture fixture, ResourceScopeRef scope,
        Guid sourceVersionUid, string revision, string manifestVersion, string value, DateTimeOffset timestamp)
    {
        var (catalog, manifest) = UnitManifestPublication(value, version: manifestVersion);
        var archive = CatalogArchive(
            [(FixtureCatalogPath, catalog), ("catalogs/definitions/caption.json", manifest)], symbolicLink: false, lastWriteTime: timestamp);
        fixture.Materializer.Content = archive;
        fixture.Materializer.Revision = revision;
        var published = await fixture.Snapshots.RefreshExactAsync(scope, "agentstration", "official-samples", sourceVersionUid, "stable", default);
        var frozen = published.Snapshot.Definition.ResourceManifestCatalogs!.Single();
        var entry = frozen.Entries.Single();
        Assert.AreEqual(Digest(archive), published.Pin.Digest);
        Assert.AreEqual(ResourceManifestCatalogReader.Digest(Encoding.UTF8.GetBytes(catalog)), frozen.Pin.IndexDigest);
        Assert.AreEqual(ResourceManifestCatalogReader.Digest(Encoding.UTF8.GetBytes(manifest)), entry.ContentDigest);
        using var native = JsonDocument.Parse(manifest);
        Assert.AreEqual(ResourceManifestCatalogReader.CanonicalDigest(native.RootElement), entry.CanonicalDigest);
        var selection = new SourceCatalogContentSelection(scope, "agentstration", "official-samples", sourceVersionUid,
            "stable", published.Snapshot.Uid, SourceCatalogKinds.ResourceManifest, "unit-resources");
        return new(selection, published.Snapshot.Definition.SourceUid, frozen.Pin, entry, published.Snapshot.Definition.Artifact, value);
    }

    private static async Task AssertRetainedFixtureUnitAsync(Fixture fixture, RetainedFixturePublication expected, string archives)
    {
        var request = expected.Selection;
        var snapshot = await fixture.Snapshots.GetAsync(request.ScopeRef, request.SourcePublisher, request.SourceName,
            request.SourceVersionUid, request.Channel, request.SnapshotUid, default);
        Assert.IsNotNull(snapshot);
        Assert.AreEqual(request.ScopeRef, snapshot.ScopeRef);
        Assert.AreEqual(expected.Artifact, snapshot.Definition.Artifact);
        Assert.AreEqual(expected.Artifact.Sha256, Digest(await File.ReadAllBytesAsync(Path.Combine(archives, expected.Artifact.StorageKey))));
        var reopened = await fixture.ResourceManifests.GetAsync(request, expected.Catalog.IndexDigest, expected.Entry.Identity, default);
        Assert.AreEqual(new SourceCatalogProvenance(expected.SourceUid, request.SourceVersionUid, "1", request.Channel, request.SnapshotUid,
            expected.Artifact.Sha256, request.CatalogKind, request.CatalogName, FixtureCatalogPath), reopened.Provenance);
        Assert.AreEqual(expected.Catalog, reopened.Resource.Catalog);
        Assert.AreEqual(expected.Entry.Identity, reopened.Resource.Entry.Identity);
        Assert.AreEqual(expected.Entry.ContentDigest, reopened.Resource.Entry.ContentDigest);
        Assert.AreEqual(expected.Entry.CanonicalDigest, reopened.Resource.Entry.CanonicalDigest);
        Assert.AreEqual(expected.Value, reopened.Resource.Manifest.GetProperty("definition").GetProperty("value").GetString());
    }

    private static async Task<ResourceIdentitySnapshot[]> ReadFixtureInventoryAsync(IResourceStore store, ResourceScopeRef[] scopes)
    {
        var entries = new List<ResourceIdentitySnapshot>();
        foreach (var scope in scopes)
        {
            foreach (var resource in await store.ListExactInventoryAsync(scope, 0, 100, default))
            {
                var identity = await store.GetIdentityByUidAsync(resource.Uid, default);
                Assert.IsNotNull(identity);
                entries.Add(identity);
            }
        }
        return entries.OrderBy(item => item.Uid).ToArray();
    }

    private sealed record RetainedFixturePublication(SourceCatalogContentSelection Selection, Guid SourceUid,
        ResourceManifestCatalogPin Catalog, ResourceManifestCatalogEntry Entry, SourceSnapshotArtifactReference Artifact, string Value);
}
