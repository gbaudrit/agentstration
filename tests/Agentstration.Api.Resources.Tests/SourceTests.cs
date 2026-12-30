using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Api;
using Agentstration.Infrastructure.Packs;
using Agentstration.Infrastructure.Sources;
using Agentstration.ModelProviders;
using Agentstration.Packs;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.Contracts;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using Agentstration.Tools.SourceRegistry;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

using static Agentstration.TestFixtures.SourceManifestFixtures;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed partial class SourceTests
{
    [TestMethod]
    public async Task ExactDefinitionDigestIsVerifiedForYamlAndUrlImportsWithoutBecomingRequiredAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        var manifest = Manifest("1", "Published name", includeChannel: false);
        var parsed = new SourceManifestReader().Read(manifest);
        fixture.VerificationIndex.Index = VerificationIndex("1", parsed.Digest);

        var yaml = await fixture.Service.ImportYamlAsync(manifest, default);
        fixture.Retriever.Content = manifest;
        var url = await fixture.Service.ImportUrlAsync(new Uri("https://registry.example/source.yaml"), default);

        Assert.AreEqual(SourceVerificationStatus.Verified, yaml.Verification.Status);
        Assert.AreEqual(SourceVerificationStatus.Verified, url.Verification.Status);
        Assert.AreEqual(SourceImportOutcome.Unchanged, url.Outcome);

        fixture.VerificationIndex.Index = VerificationIndex("2", parsed.Digest);
        var unlisted = await fixture.Service.ImportYamlAsync(Manifest("2", "Changed", includeChannel: false), default);
        Assert.AreEqual(SourceVerificationStatus.Unverified, unlisted.Verification.Status);

        fixture.VerificationIndex.Failure = new HttpRequestException("offline");
        var unavailable = await fixture.Verification.VerifyDefinitionAsync(yaml.Version, default);
        Assert.AreEqual(SourceVerificationStatus.Unavailable, unavailable.Status);
        Assert.IsNotNull(await fixture.Service.GetVersionExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", yaml.Version.Uid, default));
    }

    [TestMethod]
    public async Task SnapshotVerificationRequiresItsExactChannelRevisionAndContentDigestAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var refreshed = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        var evidence = new SourceVerificationEvidence { Type = "official-snapshot", Authority = "agentstration" };
        var exactChannel = new VerifiedSourceChannelDefinition
        {
            Name = "stable",
            Revision = refreshed.Snapshot.Definition.ResolvedRevision,
            SnapshotDigest = refreshed.Snapshot.Definition.Artifact.Sha256,
            Evidence = evidence
        };
        fixture.VerificationIndex.Index = VerificationIndex(
            imported.Version.Definition.Version,
            imported.Version.Definition.ManifestDigest,
            [exactChannel]);

        var verified = await fixture.Verification.VerifySnapshotAsync(imported.Version, refreshed.Snapshot, default);
        Assert.AreEqual(SourceVerificationStatus.Verified, verified.Status);
        Assert.AreEqual(evidence, verified.Evidence);

        fixture.VerificationIndex.Index = VerificationIndex(
            imported.Version.Definition.Version,
            imported.Version.Definition.ManifestDigest,
            [exactChannel with { SnapshotDigest = $"sha256:{new string('0', 64)}" }]);
        var changed = await fixture.Verification.VerifySnapshotAsync(imported.Version, refreshed.Snapshot, default);
        Assert.AreEqual(SourceVerificationStatus.Unverified, changed.Status);
        Assert.IsNull(changed.Evidence);
    }

    [TestMethod]
    public async Task CompatibilityIsRecalculatedAndBlocksRefreshAndCatalogConsumptionAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        fixture.Materializer.Content = CatalogArchive(
            ("catalog.yaml", BootstrapCatalog()),
            ("profiles/solution-discovery/fr-FR/profile.yaml", BootstrapProfile("workspace")),
            ("profiles/solution-discovery/en-US/profile.yaml", BootstrapProfile("workspace")));
        fixture.Versions.CurrentVersion = "0.1.0";
        var manifest = ManifestWithCatalog("1").Replace(
            "minVersion: 0.2.0-alpha.1", "minVersion: 0.2.0-alpha.1\n          maxVersionExclusive: 0.3.0", StringComparison.Ordinal);
        var imported = await fixture.Service.ImportYamlAsync(manifest, default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);

        var refreshError = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default));
        Assert.AreEqual("source_channel_incompatible", refreshError.Code);
        Assert.AreEqual(0, fixture.Materializer.MaterializeCount);

        fixture.Versions.CurrentVersion = "0.2.0";
        var refreshed = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        fixture.Versions.CurrentVersion = "0.3.0";
        var status = await fixture.Snapshots.GetStatusAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        var browseError = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.Catalogs.BrowseAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid,
            "stable", refreshed.Snapshot.Uid, null, default));

        Assert.AreEqual(SourceChannelCompatibilityStatus.Incompatible, status.Compatibility.Status);
        Assert.AreEqual("source_running_version_at_or_above_maximum", status.Compatibility.ReasonCode);
        Assert.AreEqual(refreshed.Snapshot.Uid, status.Refresh?.Definition.CurrentSnapshotUid);
        Assert.AreEqual("source_channel_incompatible", browseError.Code);
        Assert.IsNotNull(await fixture.Snapshots.GetAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid,
            "stable", refreshed.Snapshot.Uid, default));
    }

    [TestMethod]
    public async Task CatalogDiscoveryMatchesRegistryContractAndPinsLocaleAndProvenanceAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        fixture.Materializer.Content = CatalogArchive(
            ("catalog.yaml", BootstrapCatalog()),
            ("profiles/solution-discovery/fr-FR/profile.yaml", BootstrapProfile("workspace")),
            ("profiles/solution-discovery/en-US/profile.yaml", BootstrapProfile("workspace")),
            ("unreferenced/catalog.yaml", "not: a catalog"));
        var imported = await fixture.Service.ImportYamlAsync(ManifestWithCatalog("1"), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var refreshed = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        var exact = await fixture.Catalogs.BrowseAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid,
            "stable", refreshed.Snapshot.Uid, "en-US", default);
        var fallback = await fixture.Catalogs.BrowseAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid,
            "stable", refreshed.Snapshot.Uid, "fr-CA", default);

        var catalog = exact.Single();
        var entry = catalog.BootstrapEntries.Single();
        Assert.AreEqual("en-US", entry.ResolvedLocale);
        Assert.AreEqual("profiles/solution-discovery/en-US", entry.ResolvedPath);
        CollectionAssert.AreEquivalent(new[] { "en-US", "fr-FR" }, entry.Variants.Select(value => value.Locale).ToArray());
        Assert.AreEqual("fr-FR", fallback.Single().BootstrapEntries.Single().ResolvedLocale);
        Assert.AreEqual(refreshed.Snapshot.Uid, catalog.Provenance.SnapshotUid);
        Assert.AreEqual(refreshed.Snapshot.Definition.Artifact.Sha256, catalog.Provenance.SnapshotDigest);
        Assert.AreEqual("catalog.yaml", catalog.Provenance.CatalogPath);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnitManifestCatalogPinsSourceSnapshotAndRejectsSameVersionSubstitutionAsync(bool json)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var catalogPath = json ? "catalogs/resources.json" : "catalogs/resources.yaml";
        var (index, manifest) = UnitManifestPublication("initial", json);
        fixture.Materializer.Content = CatalogArchive(
            (catalogPath, index), ("catalogs/definitions/caption.json", manifest),
            ("unreferenced/invalid.yaml", "not: a resource"));
        var sourceManifest = ManifestWithCatalog("1", SourceCatalogKinds.ResourceManifest, catalogPath);
        var imported = await fixture.Service.ImportYamlAsync(sourceManifest, default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var published = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        var entries = await fixture.Catalogs.BrowseAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid,
            "stable", published.Snapshot.Uid, "en-US", default);
        var catalog = entries.Single();
        Assert.IsNotNull(catalog.ManifestIndex);
        var entry = catalog.ManifestIndex.Entries.Single();
        Assert.AreEqual("fr-FR", entry.Identity.Locale);
        var selection = new SourceCatalogContentSelection(ResourceScopeRef.Instance, "agentstration", "official-samples",
            imported.Version.Uid, "stable", published.Snapshot.Uid, SourceCatalogKinds.ResourceManifest, "unit-resources");
        var pinned = await fixture.ResourceManifests.GetAsync(selection, catalog.ManifestIndex.Pin.IndexDigest, entry.Identity, default);
        Assert.AreEqual("initial", pinned.Resource.Manifest.GetProperty("definition").GetProperty("value").GetString());
        Assert.AreEqual(catalogPath, pinned.Provenance.CatalogPath);
        Assert.AreEqual(imported.Version.Uid, pinned.Provenance.SourceVersionUid);
        Assert.AreEqual(published.Snapshot.Uid, pinned.Provenance.SnapshotUid);
        Assert.AreEqual(published.Snapshot.Definition.Artifact.Sha256, pinned.Provenance.SnapshotDigest);

        foreach (var (kind, valueType, expectedCode) in new[]
        {
            ("UnregisteredFamily", "string", "manifest_definition_schema_unavailable"),
            (ParameterResourceKinds.Parameter, "integer", "parameter_definition_invalid")
        })
        {
            var (candidateIndex, candidateManifest) = UnitManifestPublication("initial", json, kind, valueType);
            fixture.Materializer.Revision = expectedCode;
            fixture.Materializer.Content = CatalogArchive(
                (catalogPath, candidateIndex), ("catalogs/definitions/caption.json", candidateManifest));
            var rejected = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.Snapshots.RefreshExactAsync(
                ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default));
            Assert.AreEqual(expectedCode, rejected.Code);
        }

        var (changedIndex, changedManifest) = UnitManifestPublication("changed", json);
        fixture.Materializer.Revision = "changed";
        fixture.Materializer.Content = CatalogArchive(
            (catalogPath, changedIndex), ("catalogs/definitions/caption.json", changedManifest));
        var conflict = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default));
        Assert.AreEqual("manifest_version_conflict", conflict.Code);
        var unchanged = await fixture.ResourceManifests.GetAsync(selection, catalog.ManifestIndex.Pin.IndexDigest, entry.Identity, default);
        Assert.AreEqual("initial", unchanged.Resource.Manifest.GetProperty("definition").GetProperty("value").GetString());
        Assert.HasCount(1, await fixture.Snapshots.ListAsync(ResourceScopeRef.Instance, "agentstration", "official-samples",
            imported.Version.Uid, "stable", default));
    }

    [TestMethod]
    public async Task UnitManifestReplayPreservesThePublishedArchiveAndRejectsChangedPinsAsync()
    {
        var directory = Directory.CreateTempSubdirectory("agentstration-source-publication-");
        try
        {
            await using var fixture = await Fixture.CreateAsync(artifacts: new FileSystemSourceSnapshotArtifactStore(directory.FullName));
            using var system = fixture.Context.PushSystem();
            await fixture.CreateSourceProviderAsync();
            const string catalogPath = "catalogs/resources.yaml";
            const string manifestPath = "catalogs/definitions/caption.json";
            var (index, manifest) = UnitManifestPublication("initial");
            var originalTimestamp = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
            (string Path, string Content)[] archiveEntries = [(catalogPath, index), (manifestPath, manifest)];
            var originalArchive = CatalogArchive(archiveEntries, symbolicLink: false, lastWriteTime: originalTimestamp);
            fixture.Materializer.Content = originalArchive;
            var originalRevision = fixture.Materializer.Revision;
            var imported = await fixture.Service.ImportYamlAsync(
                ManifestWithCatalog("1", SourceCatalogKinds.ResourceManifest, catalogPath), default);
            var version = imported.Version.Uid;
            _ = await fixture.Bindings.ConfigureAsync(
                "agentstration", "official-samples", version, [Selection()], imported.Source.Configuration.ETag!, default);
            Task<SourceChannelRefreshResult> RefreshAsync() => fixture.Snapshots.RefreshExactAsync(
                ResourceScopeRef.Instance, "agentstration", "official-samples", version, "stable", default);

            var first = await RefreshAsync();
            string[] PublishedArchiveNames() => directory.GetFiles().Select(file => file.Name).ToArray();
            string[] expectedArchives = [first.Snapshot.Definition.Artifact.StorageKey];
            CollectionAssert.AreEqual(expectedArchives, PublishedArchiveNames());

            var (changedIndex, changedManifest) = UnitManifestPublication("changed");
            fixture.Materializer.Revision = "next-revision";
            fixture.Materializer.Content = CatalogArchive((catalogPath, changedIndex), (manifestPath, changedManifest));
            var changedVersionError = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => RefreshAsync());
            Assert.AreEqual("manifest_version_conflict", changedVersionError.Code);
            CollectionAssert.AreEqual(expectedArchives, PublishedArchiveNames());

            fixture.Materializer.Content = originalArchive;
            var next = await RefreshAsync();
            Assert.AreNotEqual(first.Snapshot.Uid, next.Snapshot.Uid);

            fixture.Materializer.Revision = originalRevision;
            foreach (var conflictingIndex in new[]
            {
                index + "\n# Revised index metadata",
                index.Replace("name: unit-resources", "name: renamed-resources", StringComparison.Ordinal)
            })
            {
                fixture.Materializer.Content = CatalogArchive((catalogPath, conflictingIndex), (manifestPath, manifest));
                var existingRevisionError = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => RefreshAsync());
                Assert.AreEqual("source_revision_conflict", existingRevisionError.Code);
                CollectionAssert.AreEqual(expectedArchives, PublishedArchiveNames());

                var observed = await fixture.Snapshots.GetObservedAsync(
                    ResourceScopeRef.Instance, "agentstration", "official-samples", version, "stable", default);
                Assert.AreEqual(next.Snapshot.Uid, observed?.Definition.CurrentSnapshotUid);
            }

            var repacked = CatalogArchive(archiveEntries, symbolicLink: false, lastWriteTime: originalTimestamp.AddDays(1));
            Assert.AreNotEqual(first.Snapshot.Definition.Artifact.Sha256, Digest(repacked));
            fixture.Materializer.Content = repacked;
            var replayed = await RefreshAsync();
            Assert.AreEqual(first.Snapshot.Uid, replayed.Snapshot.Uid);
            Assert.AreEqual(first.Snapshot.Definition.Artifact.Sha256, replayed.Snapshot.Definition.Artifact.Sha256);
            Assert.AreEqual(first.Snapshot.Uid, replayed.Observed.Definition.CurrentSnapshotUid);
            CollectionAssert.AreEqual(expectedArchives, PublishedArchiveNames());
            Assert.HasCount(2, await fixture.Snapshots.ListAsync(
                ResourceScopeRef.Instance, "agentstration", "official-samples", version, "stable", default));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task LocalUnitManifestCatalogReadsAnExplicitIndexAndRejectsSameVersionReplacementAsync()
    {
        var directory = Directory.CreateTempSubdirectory("agentstration-unit-manifests-");
        try
        {
            directory.CreateSubdirectory("definitions");
            var indexPath = Path.Combine(directory.FullName, "catalog.yaml");
            var manifestPath = Path.Combine(directory.FullName, "definitions", "caption.json");
            var (index, manifest) = UnitManifestPublication("initial");
            await File.WriteAllTextAsync(indexPath, index);
            await File.WriteAllTextAsync(manifestPath, manifest);
            var catalog = new LocalResourceManifestCatalog(new([new ParameterManifestDefinitionValidator()]), directory.FullName, "catalog.yaml");
            var listing = await catalog.BrowseAsync(default);
            var entry = listing.Entries.Single();
            var verified = await catalog.GetAsync(listing.Pin, entry.Identity, default);
            Assert.AreEqual("initial", verified.Manifest.GetProperty("definition").GetProperty("value").GetString());

            var (changedIndex, changedManifest) = UnitManifestPublication("changed");
            await File.WriteAllTextAsync(indexPath, changedIndex);
            await File.WriteAllTextAsync(manifestPath, changedManifest);
            var error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() => catalog.BrowseAsync(default));
            Assert.AreEqual("manifest_version_conflict", error.Issues.Single().Code);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static (string Catalog, string Manifest) UnitManifestPublication(string value, bool json = false,
        string kind = ParameterResourceKinds.Parameter, string valueType = "string", string version = "1.0.0")
    {
        var manifest = $$$"""
            {"apiVersion":"agentstration.io/v1","kind":"{{{kind}}}","metadata":{"name":"caption"},"definition":{"displayName":"Caption","valueType":"{{{valueType}}}","value":"{{{value}}}"}}
            """;
        using var document = JsonDocument.Parse(manifest);
        var contentDigest = ResourceManifestCatalogReader.Digest(Encoding.UTF8.GetBytes(manifest));
        var canonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(document.RootElement);
        if (json)
        {
            // YAML folds U+0085 to a space. JSON preserves it in the distinct annotation key.
            const char nextLine = '\u0085';
            var jsonCatalog = $$$"""
                {
                  "apiVersion": "agentstration.io/v1",
                  "kind": "ResourceManifestCatalog",
                  "metadata": {
                    "name": "unit-resources",
                    "annotations": {"release notes": "space", "release{{{nextLine}}}notes": "next line"}
                  },
                  "definition": {
                    "entries": [{
                      "identity": {
                        "kind": "{{{kind}}}", "namespace": "default", "name": "caption", "version": "{{{version}}}", "locale": "fr-FR"
                      },
                      "path": "definitions/caption.json",
                      "contentDigest": "{{{contentDigest}}}",
                      "canonicalDigest": "{{{canonicalDigest}}}",
                      "managementIntent": "editable"
                    }]
                  }
                }
                """;
            return (jsonCatalog, manifest);
        }

        var catalog = $$"""
            apiVersion: agentstration.io/v1
            kind: ResourceManifestCatalog
            metadata:
              name: unit-resources
            definition:
              entries:
                - identity:
                    kind: {{kind}}
                    namespace: default
                    name: caption
                    version: '{{version}}'
                    locale: fr-FR
                  path: definitions/caption.json
                  contentDigest: {{contentDigest}}
                  canonicalDigest: {{canonicalDigest}}
                  managementIntent: editable
            """;
        return (catalog, manifest);
    }

    [TestMethod]
    public async Task SourceBootstrapUsesPinnedLocaleAndPersistsCompleteProvenanceAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        static byte[] Archive(string epic) => CatalogArchive(
            ("catalog.yaml", BootstrapCatalog()),
            ("data/plans/example.yaml", $"epic: {epic}"),
            ("profiles/solution-discovery/fr-FR/profile.yaml", BootstrapProfileWithoutBindings("instance")),
            ("profiles/solution-discovery/fr-FR/10-recording.yaml", RecordingResource("accueil-fr")),
            ("profiles/solution-discovery/fr-FR/bootstrap/harness/10-recording.yaml", RecordingResource("harness-fr")),
            ("profiles/solution-discovery/fr-FR/connections/10-recording.yaml", RecordingResource("connection-fr")),
            ("profiles/solution-discovery/en-US/profile.yaml", BootstrapProfileWithoutBindings("instance")),
            ("profiles/solution-discovery/en-US/10-recording.yaml", RecordingResource("welcome-en")));
        fixture.Materializer.Content = Archive("initial");
        var manifest = ManifestWithCatalog("1");
        var imported = await fixture.Service.ImportRegistryAsync(
            manifest, RegistryProvenance(manifest), ResourceScopeRef.Instance, default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var refreshed = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        var configuration = new ConfigurationBuilder().Build();
        var localCatalog = new BootstrapProfileCatalog(configuration, new TestHostEnvironment());
        var sourceLoader = new SourceBootstrapProfileLoader(
            localCatalog, fixture.Catalogs, fixture.Service, fixture.Snapshots, fixture.ContentReader);
        var handler = new RecordingBootstrapHandler();
        var bootstrap = new DeclarativeBootstrapService(
            configuration, localCatalog, [handler], NullLogger<DeclarativeBootstrapService>.Instance, sourceLoader);
        var management = new BootstrapProfileManagementService(
            localCatalog, sourceLoader, bootstrap, null!, new AllowPlatformAdministrator(), fixture.Context,
            fixture.Store, new RecordingAuditWriter(), TimeProvider.System, new BootstrapApplicationLock());
        var french = new BootstrapSourceProfileSelection(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable",
            refreshed.Snapshot.Uid, "official-bootstrap-samples", "solution-discovery", "fr-FR",
            "profiles/solution-discovery/fr-FR");
        var selection = new BootstrapProfileSelection([], Source: french);
        var actor = Guid.NewGuid();

        var preview = await management.PreviewAsync(selection, actor, default);
        Assert.AreEqual("fr-FR", preview.SourceProvenance?.Locale);
        Assert.AreEqual("2.3.4", preview.Profiles.Single().Version);
        var names = new[] { "accueil-fr", "harness-fr", "connection-fr" };
        CollectionAssert.AreEqual(names, preview.Resources.Select(item => item.Name).ToArray());

        var englishSelection = selection with
        {
            Source = french with { Locale = "en-US", Path = "profiles/solution-discovery/en-US" }
        };
        var stale = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            management.ApplyAsync(englishSelection, preview.Digest, actor, default));
        StringAssert.Contains(stale.Message, "changed after preview");

        fixture.Materializer.Revision = "revision-2";
        fixture.Materializer.Content = CatalogArchive(
            ("catalog.yaml", BootstrapCatalog()),
            ("profiles/solution-discovery/fr-FR/profile.yaml", BootstrapProfileWithoutBindings("instance")),
            ("profiles/solution-discovery/fr-FR/10-recording.yaml", RecordingResource("newer-fr")),
            ("profiles/solution-discovery/en-US/profile.yaml", BootstrapProfileWithoutBindings("instance")),
            ("profiles/solution-discovery/en-US/10-recording.yaml", RecordingResource("newer-en")));
        var newer = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        Assert.AreNotEqual(refreshed.Snapshot.Uid, newer.Snapshot.Uid);

        var application = await management.ApplyAsync(selection, preview.Digest, actor, default);
        var provenance = application.Definition.SourceProvenance;
        Assert.IsNotNull(provenance);
        Assert.AreEqual(imported.Source.Source.Uid, provenance.SourceUid);
        Assert.AreEqual(imported.Version.Uid, provenance.SourceVersionUid);
        Assert.AreEqual(imported.Version.Definition.ManifestDigest, provenance.SourceVersionDigest);
        Assert.AreEqual(refreshed.Snapshot.Definition.ResolvedRevision, provenance.ProviderRevision);
        Assert.AreEqual(refreshed.Snapshot.Uid, provenance.SnapshotUid);
        Assert.AreEqual(refreshed.Snapshot.Definition.Artifact.Sha256, provenance.SnapshotDigest);
        Assert.AreEqual("official-bootstrap-samples", provenance.CatalogName);
        Assert.AreEqual("solution-discovery", provenance.EntryName);
        Assert.AreEqual("fr-FR", provenance.Locale);
        Assert.AreEqual("profiles/solution-discovery/fr-FR", provenance.Path);
        Assert.IsNotNull(provenance.Registry);
        Assert.AreEqual(imported.Version.Definition.Origin!.Registry!.Selection, provenance.Registry.Selection);
        CollectionAssert.AreEqual(names, handler.Applied.ToArray());
        var inspected = await management.GetFilesAsync(new("solution-discovery", "bootstrap/harness/10-recording.yaml",
            french, preview.Profiles.Single().Digest), actor, default);
        Assert.AreEqual(RecordingResource("harness-fr"), inspected.Yaml);

        fixture.Materializer.Revision = "revision-3";
        fixture.Materializer.Content = Archive("regrouped");
        var regrouped = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        var changed = await management.PreviewAsync(selection with { Source = french with { SnapshotUid = regrouped.Snapshot.Uid } }, actor, default);
        Assert.AreEqual("revision-3", changed.SourceProvenance!.ProviderRevision);
        Assert.AreNotEqual(provenance.SnapshotDigest, changed.SourceProvenance.SnapshotDigest);
        Assert.AreNotEqual(preview.Digest, changed.Digest);
        Assert.AreEqual(preview.Profiles.Single().Digest, changed.Profiles.Single().Digest);
        Assert.AreEqual("2.3.4", changed.Profiles.Single().Version);
        var original = (await fixture.Store.ListAllAsync<BootstrapApplicationResource>(BootstrapKinds.BootstrapApplication, default)).Single();
        Assert.AreEqual(application.Metadata.Name, original.Value.Metadata.Name);
        Assert.AreEqual(provenance.SnapshotUid, original.Value.Definition.SourceProvenance?.SnapshotUid);
        Assert.AreEqual(provenance.ProviderRevision, original.Value.Definition.SourceProvenance?.ProviderRevision);
        CollectionAssert.AreEqual(names, handler.Applied.ToArray());

        var mismatch = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            management.PreviewAsync(selection with { Source = french with { Publisher = "different-publisher" } }, actor, default));
        StringAssert.Contains(mismatch.Message, "publisher mismatch is not rewritten");
    }

    [TestMethod]
    public async Task BootstrapTranslationsMustKeepTheSameScopeAndBindingsAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        fixture.Materializer.Content = CatalogArchive(
            ("catalog.yaml", BootstrapCatalog()),
            ("profiles/solution-discovery/fr-FR/profile.yaml", BootstrapProfile("workspace")),
            ("profiles/solution-discovery/en-US/profile.yaml", BootstrapProfile("tenant")));
        var imported = await fixture.Service.ImportYamlAsync(ManifestWithCatalog("1"), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var refreshed = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        var error = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.Catalogs.BrowseAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid,
            "stable", refreshed.Snapshot.Uid, null, default));

        Assert.AreEqual("source_bootstrap_variant_contract_mismatch", error.Code);
    }

    [TestMethod]
    public async Task CatalogContentRejectsTraversalAndSymbolicLinksAsync()
    {
        var store = new MemorySourceSnapshotArtifactStore();
        var reader = new ZipSourceSnapshotContentReader(store);
        var traversal = CatalogArchive(("../catalog.yaml", "value"));
        var traversalReference = await store.SaveAsync(Materialized(traversal), default);
        var traversalError = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => reader.OpenAsync(traversalReference, default));
        Assert.AreEqual("source_path_invalid", traversalError.Code);

        var symbolicLink = CatalogArchive([("catalog.yaml", "target")], symbolicLink: true);
        var symbolicLinkReference = await store.SaveAsync(Materialized(symbolicLink), default);
        var linkError = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => reader.OpenAsync(symbolicLinkReference, default));
        Assert.AreEqual("source_snapshot_link_forbidden", linkError.Code);
    }

    [TestMethod]
    public async Task PackCatalogResolvesOnlyDeclaredSnapshotDescendantsAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        fixture.Materializer.Content = CatalogArchive(
            ("catalogs/packs.yaml", PackCatalog()),
            ("catalogs/packs/who-am-i.zip", "immutable pack bytes"));
        var imported = await fixture.Service.ImportYamlAsync(
            ManifestWithCatalog("1", PackCatalogKinds.Pack, "catalogs/packs.yaml"), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var refreshed = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        var result = await fixture.Catalogs.BrowseAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid,
            "stable", refreshed.Snapshot.Uid, null, default);

        Assert.AreEqual("catalogs/packs/who-am-i.zip", result.Single().PackEntries.Single().Path);
    }

    [TestMethod]
    public async Task SourcePackInstallationPinsSnapshotAndPersistsCompleteProvenanceAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var pack = PackArchive("agentstration", "who-am-i");
        fixture.Materializer.Content = CatalogArchiveBytes(
            ("catalogs/packs.yaml", Encoding.UTF8.GetBytes(PackCatalog())),
            ("catalogs/packs/who-am-i.zip", pack));
        var manifest = ManifestWithCatalog("1", PackCatalogKinds.Pack, "catalogs/packs.yaml");
        var imported = await fixture.Service.ImportRegistryAsync(
            manifest, RegistryProvenance(manifest), ResourceScopeRef.Instance, default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var first = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        var selection = new SourcePackSelection(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable",
            first.Snapshot.Uid, "official-packs", "who-am-i");

        var preview = await fixture.SourcePacks.PreviewAsync(selection, [], false, new PackRemovalOptions(), default);
        Assert.AreEqual("who-am-i", preview.Pack.Metadata.Name);
        Assert.AreEqual("welcome", preview.Pack.Resources.Single().Name);
        Assert.AreEqual(imported.Version.Uid, preview.Pin.SourceVersionUid);
        Assert.AreEqual(imported.Version.Definition.ManifestDigest, preview.Pin.ManifestDigest);
        Assert.AreEqual(first.Snapshot.Uid, preview.Pin.SnapshotUid);
        StringAssert.StartsWith(preview.Pin.PackArchiveDigest, "sha256:");
        Assert.IsNotNull(preview.Pin.Registry);
        StringAssert.StartsWith(preview.PreviewDigest, "sha256:");

        var replacementPreview = await fixture.SourcePacks.PreviewAsync(
            selection, [], true, new PackRemovalOptions(), default);
        Assert.AreNotEqual(preview.PreviewDigest, replacementPreview.PreviewDigest);

        fixture.Materializer.Revision = "revision-2";
        fixture.Materializer.Content = CatalogArchiveBytes(
            ("catalogs/packs.yaml", Encoding.UTF8.GetBytes(PackCatalog())),
            ("catalogs/packs/who-am-i.zip", PackArchive("agentstration", "who-am-i", "newer")));
        _ = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        var stale = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.SourcePacks.InstallAsync(
            selection, "sha256:stale", false, [], new PackRemovalOptions(), default));
        Assert.AreEqual("source_pack_preview_stale", stale.Code);

        var installed = await fixture.SourcePacks.InstallAsync(
            selection, preview.PreviewDigest, false, [], new PackRemovalOptions(), default);
        var provenance = installed.Value.Definition.SourceProvenance;
        Assert.IsNotNull(provenance);
        Assert.AreEqual(first.Snapshot.Uid, provenance.SnapshotUid);
        Assert.AreEqual(first.Snapshot.Definition.Artifact.Sha256, provenance.SnapshotDigest);
        Assert.AreEqual(imported.Version.Definition.ManifestDigest, provenance.ManifestDigest);
        Assert.AreEqual(first.Snapshot.Definition.ResolvedRevision, provenance.ProviderRevision);
        Assert.AreEqual("official-packs", provenance.CatalogName);
        Assert.AreEqual("who-am-i", provenance.EntryName);
        Assert.AreEqual("catalogs/packs/who-am-i.zip", provenance.EntryPath);
        Assert.AreEqual(imported.Version.Definition.Origin!.Registry!.Selection, provenance.Registry!.Selection);
        Assert.AreEqual("welcome", installed.Value.Definition.ManagedResources.Single().Name);

        await fixture.Service.DeleteExactAsync(
            ResourceScopeRef.Instance,
            "agentstration",
            "official-samples",
            imported.Source.Source.ETag!,
            default);
        var retained = (await fixture.Store.ListExactAsync<InstalledPackResource>(
            ResourceScopeRef.Instance, PackKinds.InstalledPack, 0, int.MaxValue, default)).Single();
        Assert.AreEqual(installed.Value.Uid, retained.Value.Uid);
        Assert.AreEqual(imported.Source.Source.Uid, retained.Value.Definition.SourceProvenance?.SourceUid);
    }

    [TestMethod]
    public async Task SourcePackInstallationRejectsPublisherMismatchAndMissingEntryAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        fixture.Materializer.Content = CatalogArchiveBytes(
            ("catalogs/packs.yaml", Encoding.UTF8.GetBytes(PackCatalog())),
            ("catalogs/packs/who-am-i.zip", PackArchive("other", "who-am-i")));
        var imported = await fixture.Service.ImportYamlAsync(
            ManifestWithCatalog("1", PackCatalogKinds.Pack, "catalogs/packs.yaml"), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var refreshed = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        var selection = new SourcePackSelection(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable",
            refreshed.Snapshot.Uid, "official-packs", "who-am-i");

        var publisher = await Assert.ThrowsExactlyAsync<SourceValidationException>(() =>
            fixture.SourcePacks.PreviewAsync(selection, [], false, new PackRemovalOptions(), default));
        Assert.AreEqual("source_pack_publisher_mismatch", publisher.Code);
        var missing = await Assert.ThrowsExactlyAsync<SourceValidationException>(() =>
            fixture.SourcePacks.PreviewAsync(selection with { EntryName = "other" }, [], false, new PackRemovalOptions(), default));
        Assert.AreEqual("source_pack_entry_missing", missing.Code);
    }

    [TestMethod]
    public async Task ImportIsIdempotentAndRejectsSameVersionWithAnotherDigestAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        var first = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        var repeated = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);

        Assert.AreEqual(SourceImportOutcome.Created, first.Outcome);
        Assert.AreEqual(SourceImportOutcome.Unchanged, repeated.Outcome);
        Assert.AreEqual(first.Source.Source.Uid, repeated.Source.Source.Uid);
        Assert.AreEqual(first.Version.Uid, repeated.Version.Uid);
        Assert.AreEqual(1, repeated.Source.VersionCount);

        var conflict = await Assert.ThrowsExactlyAsync<SourceVersionConflictException>(() =>
            fixture.Service.ImportYamlAsync(Manifest("1", "Changed without a version change", includeChannel: false), default));
        StringAssert.Contains(conflict.Message, "different manifest digest");
        Assert.HasCount(1, await fixture.Service.ListVersionsAsync("agentstration", "official-samples", default));

        var records = await fixture.Store.ListAllAsync<SourceImportRecordResource>(SourceResourceKinds.SourceImportRecord, default);
        CollectionAssert.AreEquivalent(
            new[] { SourceImportOutcome.Created, SourceImportOutcome.Unchanged, SourceImportOutcome.Rejected },
            records.Select(value => value.Value.Definition.Outcome).ToArray());
    }

    [TestMethod]
    public async Task NewVersionKeepsHistoryAndNeverOverwritesLocalDisplayNameAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("release-a", "Published name", includeChannel: true), default);
        var configured = await fixture.Service.UpdateDisplayNameAsync(
            "agentstration", "official-samples", "My local name", imported.Source.Configuration.ETag!, default);

        var next = await fixture.Service.ImportYamlAsync(Manifest("release-b", "New published name", includeChannel: false), default);
        Assert.AreEqual("My local name", next.Source.Configuration.Definition.DisplayName);
        Assert.AreEqual(configured.Value.Uid, next.Source.Configuration.Uid);
        Assert.AreEqual(2, next.Source.VersionCount);
        var versions = await fixture.Service.ListVersionsAsync("agentstration", "official-samples", default);
        Assert.IsTrue(versions.Single(value => value.Definition.Version == "release-a").Definition.PublishedDefinition.Channels.Any(value => value.Name == "stable"));
        Assert.IsEmpty(versions.Single(value => value.Definition.Version == "release-b").Definition.PublishedDefinition.Channels);
        Assert.IsFalse(typeof(SourceResource).GetProperties().Any(property => property.Name.Equals("ActiveVersion", StringComparison.OrdinalIgnoreCase)));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Store.PutAsync(next.Source.Source, next.Source.Source.ETag, false, default));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Store.PutAsync(next.Version, next.Version.ETag, false, default));
    }

    [TestMethod]
    public async Task DeleteRemovesTheSourceFamilyAndAllowsImportUnderAnotherIdentityAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        _ = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        await fixture.Service.DeleteExactAsync(
            ResourceScopeRef.Instance,
            "agentstration",
            "official-samples",
            imported.Source.Source.ETag!,
            default);

        Assert.IsNull(await fixture.Service.GetExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", default));
        Assert.IsEmpty(await fixture.Store.ListExactAsync<SourceVersionResource>(ResourceScopeRef.Instance, SourceResourceKinds.SourceVersion, 0, int.MaxValue, default));
        Assert.IsEmpty(await fixture.Store.ListExactAsync<SourceConfigurationResource>(ResourceScopeRef.Instance, SourceResourceKinds.SourceConfiguration, 0, int.MaxValue, default));
        Assert.IsEmpty(await fixture.Store.ListExactAsync<SourceObservedResource>(ResourceScopeRef.Instance, SourceResourceKinds.SourceObservedState, 0, int.MaxValue, default));
        Assert.IsEmpty(await fixture.Store.ListExactAsync<SourceImportRecordResource>(ResourceScopeRef.Instance, SourceResourceKinds.SourceImportRecord, 0, int.MaxValue, default));
        Assert.IsEmpty(await fixture.Store.ListExactAsync<SourceChannelSnapshotResource>(ResourceScopeRef.Instance, SourceResourceKinds.SourceChannelSnapshot, 0, int.MaxValue, default));
        Assert.IsEmpty(await fixture.Store.ListExactAsync<SourceChannelObservedResource>(ResourceScopeRef.Instance, SourceResourceKinds.SourceChannelObservedState, 0, int.MaxValue, default));
        Assert.IsEmpty(await fixture.Store.ListExactAsync<SourceChannelRefreshRecordResource>(ResourceScopeRef.Instance, SourceResourceKinds.SourceChannelRefreshRecord, 0, int.MaxValue, default));

        var reimported = await fixture.Service.ImportYamlAsync(
            Manifest("1", "Published name", includeChannel: true)
                .Replace("name: official-samples", "name: packs", StringComparison.Ordinal),
            default);
        Assert.AreNotEqual(imported.Source.Source.Uid, reimported.Source.Source.Uid);
        Assert.AreEqual("agentstration", reimported.Source.Source.Definition.Publisher);
        Assert.AreEqual("packs", reimported.Source.Source.Name);
    }

    [TestMethod]
    public async Task BindingSelectionIsExplicitReusableAndExcludedFromPublishedVersionsAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var first = await fixture.Service.ImportYamlAsync(Manifest("release-a", "Published name", includeChannel: true), default);

        var unresolved = await fixture.Bindings.GetStatusAsync("agentstration", "official-samples", first.Version.Uid, default);
        Assert.IsFalse(unresolved.Ready);
        Assert.AreEqual("unresolved", unresolved.Bindings.Single().Status);

        var configured = await fixture.Bindings.ConfigureAsync(
            "agentstration",
            "official-samples",
            first.Version.Uid,
            [Selection()],
            first.Source.Configuration.ETag!,
            default);
        Assert.IsTrue(configured.Status.Ready);
        Assert.AreEqual("ready", configured.Status.Bindings.Single().Status);
        Assert.AreEqual(ResourceScopeRef.Instance, configured.Configuration.Definition.Bindings.Single().Target.ScopeRef);
        Assert.IsFalse(first.Version.Definition.RawManifest.Contains("git-local", StringComparison.Ordinal));

        var second = await fixture.Service.ImportYamlAsync(Manifest("release-b", "Published name", includeChannel: true), default);
        var reused = await fixture.Bindings.GetStatusAsync("agentstration", "official-samples", second.Version.Uid, default);
        Assert.IsTrue(reused.Ready);
        Assert.AreEqual("git-local", reused.Bindings.Single().Target?.Name);

        var cleared = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", second.Version.Uid, [], second.Source.Configuration.ETag!, default);
        Assert.IsFalse(cleared.Status.Ready);
        Assert.AreEqual("unresolved", cleared.Status.Bindings.Single().Status);
        var restored = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", second.Version.Uid, [Selection()], cleared.Configuration.ETag!, default);
        Assert.IsTrue(restored.Status.Ready);

        var removed = await fixture.Service.ImportYamlAsync(Manifest("release-c", "Published name", includeChannel: false), default);
        var removedStatus = await fixture.Bindings.GetStatusAsync("agentstration", "official-samples", removed.Version.Uid, default);
        Assert.IsTrue(removedStatus.Ready);
        Assert.IsEmpty(removedStatus.Bindings);
        Assert.AreEqual("git-distribution", removedStatus.StaleSelections.Single().Name);
    }

    [TestMethod]
    public async Task SourceSecretBindingsStayLocalAndRequiredRequirementsGateReadinessAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        fixture.Inspector.ValueRequirements =
        [
            new(AepContributionKinds.SourceProvider, "git", "credential", true, Protection: AepValueProtection.Secured),
            new(AepContributionKinds.SourceProvider, "git", "proxy-auth", false)
        ];
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var binding = new SecretBinding("credential", new(new(ResourceNamespace.Default, "Secret", "company-a"), scope));

        var configured = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid,
            [Selection() with { SecretBindings = [binding] }], imported.Source.Configuration.ETag!, default);

        Assert.IsTrue(configured.Status.Ready);
        Assert.AreEqual(binding, configured.Configuration.Definition.Bindings.Single().SecretBindings.Single());
        Assert.IsFalse(imported.Version.Definition.RawManifest.Contains("company-a", StringComparison.Ordinal));
        var saved = await fixture.Store.GetExactAsync<SourceConfigurationResource>(
            ScopedResourceAddress.Create(configured.Configuration.ScopeRef!.Value, configured.Configuration.Namespace,
                SourceResourceKinds.SourceConfiguration, configured.Configuration.Name), default);
        Assert.IsNotNull(saved);
        Assert.AreEqual(scope, saved.Value.Definition.Bindings.Single().SecretBindings.Single().Secret.ScopeRef);

        var unknown = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid,
            [Selection() with { SecretBindings = [new("unknown", binding.Secret)] }], configured.Configuration.ETag!, default));
        Assert.AreEqual("secret_binding_unknown", unknown.Code);

        var unbound = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid,
            [Selection()], configured.Configuration.ETag!, default);
        Assert.IsFalse(unbound.Status.Ready);
        Assert.AreEqual("secret_binding_required", unbound.Status.Bindings.Single().Issues.Single().Code);
    }

    [TestMethod]
    public async Task BindingStatusReportsUnavailableContributionAndSchemaIncompatibilityAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        var configured = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        Assert.IsTrue(configured.Status.Ready);

        fixture.Inspector.Status = "unavailable";
        var unavailable = await fixture.Bindings.GetStatusAsync("agentstration", "official-samples", imported.Version.Uid, default);
        Assert.AreEqual("unavailable", unavailable.Bindings.Single().Status);
        Assert.AreEqual("source_binding_extension_unavailable", unavailable.Bindings.Single().Issues.Single().Code);

        fixture.Inspector.Status = "available";
        fixture.Inspector.IncludeContribution = false;
        var missingContribution = await fixture.Bindings.GetStatusAsync("agentstration", "official-samples", imported.Version.Uid, default);
        Assert.AreEqual("source_binding_contribution_missing", missingContribution.Bindings.Single().Issues.Single().Code);

        fixture.Inspector.IncludeContribution = true;
        fixture.Inspector.SchemaDigest = "sha256:changed";
        var incompatible = await fixture.Bindings.GetStatusAsync("agentstration", "official-samples", imported.Version.Uid, default);
        Assert.AreEqual("incompatible", incompatible.Bindings.Single().Status);
        Assert.AreEqual("source_channel_schema_digest_mismatch", incompatible.Bindings.Single().Issues.Single().Code);
    }

    [TestMethod]
    public async Task ChannelRefreshCreatesImmutableSnapshotAndReturnsStablePinWhenUnchangedAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);

        var first = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        var repeated = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        Assert.AreEqual(SourceChannelRefreshOutcome.Created, first.Outcome);
        Assert.AreEqual(SourceChannelRefreshOutcome.Unchanged, repeated.Outcome);
        Assert.AreEqual(first.Snapshot.Uid, repeated.Snapshot.Uid);
        Assert.AreEqual(first.Pin, repeated.Pin);
        Assert.AreEqual(1, fixture.Materializer.MaterializeCount);
        Assert.HasCount(1, await fixture.Snapshots.ListAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default));
        Assert.AreEqual("git", first.Snapshot.Definition.Provider.ContributionId);
        Assert.AreEqual("revision-1", first.Snapshot.Definition.ResolvedRevision);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            fixture.Store.PutExactAsync(ResourceScopeRef.Instance, first.Snapshot, first.Snapshot.ETag, false, default));
    }

    [TestMethod]
    public async Task SnapshotHistoryContinuesAfterAnEarlierUnrelatedSnapshotIsDeletedAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var scope = ResourceScopeRef.Instance;
        var publisher = new ResourceNamespace("agentstration");
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        await fixture.Bindings.ConfigureAsync(
            publisher.Value, "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var original = (await fixture.Snapshots.RefreshExactAsync(
            scope, publisher.Value, "official-samples", imported.Version.Uid, "stable", default)).Snapshot;
        var sourceUid = original.Definition.SourceUid;
        var unrelated = await AddSnapshotAsync("other-source", publisher, Guid.NewGuid());
        var second = await AddSnapshotAsync("snapshot-resources-01", publisher, sourceUid);
        var last = await AddSnapshotAsync("snapshot-resources-02", publisher, sourceUid);
        await AddSnapshotAsync("other-publisher", new ResourceNamespace("other"), sourceUid);

        var firstPage = await fixture.SnapshotHistory.ReadPageAsync(scope, publisher, sourceUid, null, 2, default);
        CollectionAssert.AreEqual(new[] { original.Uid, second.Value.Uid }, firstPage.Select(snapshot => snapshot.Uid).ToArray());
        await fixture.Store.DeleteExactAsync(
            ScopedResourceAddress.Create(scope, publisher, unrelated.Value.Kind, unrelated.Value.Name), unrelated.ETag, default);

        var nextPage = await fixture.SnapshotHistory.ReadPageAsync(scope, publisher, sourceUid, firstPage[^1].Name, 2, default);
        Assert.AreEqual(last.Value.Uid, nextPage.Single().Uid);

        Task<StoredResource<SourceChannelSnapshotResource>> AddSnapshotAsync(string name, ResourceNamespace owner, Guid uid) =>
            fixture.Store.CreateImmutableAsync(original with
            {
                Metadata = original.Metadata with { Name = name, Namespace = owner },
                Definition = original.Definition with { SourceUid = uid }
            }, default);
    }

    [TestMethod]
    public async Task MovedRevisionCreatesSnapshotAndFailureRetainsLastUsablePinAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var first = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        fixture.Materializer.Revision = "revision-2";
        var moved = await fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        fixture.Materializer.Failure = new SourceRetrievalException("provider_failed", "Provider failed.");
        var error = await Assert.ThrowsExactlyAsync<SourceRetrievalException>(() => fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default));
        var observed = await fixture.Snapshots.GetObservedAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default);

        Assert.AreEqual("provider_failed", error.Code);
        Assert.AreNotEqual(first.Snapshot.Uid, moved.Snapshot.Uid);
        Assert.HasCount(2, await fixture.Snapshots.ListAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default));
        Assert.IsNotNull(observed);
        Assert.AreEqual(SourceChannelRefreshOutcome.Failed, observed.Definition.LastOutcome);
        Assert.AreEqual(moved.Snapshot.Uid, observed.Definition.CurrentSnapshotUid);
        Assert.AreEqual("provider_failed", observed.Definition.ErrorCode);
    }

    [TestMethod]
    public async Task ConcurrentRefreshMaterializesOnlyOnceAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        fixture.Materializer.Delay = TimeSpan.FromMilliseconds(50);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default)));

        Assert.AreEqual(1, fixture.Materializer.MaterializeCount);
        Assert.AreEqual(1, results.Count(value => value.Outcome == SourceChannelRefreshOutcome.Created));
        Assert.AreEqual(3, results.Count(value => value.Outcome == SourceChannelRefreshOutcome.Unchanged));
        Assert.AreEqual(1, results.Select(value => value.Snapshot.Uid).Distinct().Count());
    }

    [TestMethod]
    public async Task CancelledRefreshPublishesNeitherFailureNorSnapshotAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        _ = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        fixture.Materializer.Delay = TimeSpan.FromSeconds(10);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));

        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Snapshots.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", cancellation.Token));

        Assert.IsNull(await fixture.Snapshots.GetObservedAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default));
        Assert.IsEmpty(await fixture.Snapshots.ListAsync(
            ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, "stable", default));
    }

    [TestMethod]
    public async Task SnapshotArtifactStoreIsContentAddressedAndRejectsInvalidIntegrityAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-source-artifacts-{Guid.NewGuid():N}");
        try
        {
            var store = new FileSystemSourceSnapshotArtifactStore(directory);
            var content = "archive"u8.ToArray();
            var materialized = new MaterializedSourceRevision(
                "revision", "application/zip", content, content.Length, 1, new("sha256", Digest(content)));
            var first = await store.SaveAsync(materialized, default);
            var repeated = await store.SaveAsync(materialized, default);
            await using var stream = await store.OpenReadAsync(first, default);
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);

            Assert.AreEqual(first, repeated);
            CollectionAssert.AreEqual(content, memory.ToArray());
            var invalid = materialized with { Integrity = new("sha256", new string('0', 64)) };
            var error = await Assert.ThrowsExactlyAsync<SourceRetrievalException>(() => store.SaveAsync(invalid, default));
            Assert.AreEqual("source_integrity_mismatch", error.Code);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotArtifactReuseRejectsCorruptBytesWithoutReplacingTheFileAsync()
    {
        var directory = Directory.CreateTempSubdirectory("agentstration-source-artifacts-");
        try
        {
            var store = new FileSystemSourceSnapshotArtifactStore(directory.FullName);
            var content = new byte[100_000];
            var materialized = new MaterializedSourceRevision(
                "revision", "application/zip", content, content.Length, 1, new("sha256", Digest(content)));
            var first = await store.SaveAsync(materialized, default);
            Assert.AreEqual(first, await store.SaveAsync(materialized, default));

            var storedPath = Path.Combine(directory.FullName, first.StorageKey);
            var corrupted = (byte[])content.Clone();
            corrupted[^1] = 1;
            await File.WriteAllBytesAsync(storedPath, corrupted);
            var error = await Assert.ThrowsExactlyAsync<SourceRetrievalException>(() => store.SaveAsync(materialized, default));
            Assert.AreEqual("source_artifact_collision", error.Code);
            CollectionAssert.AreEqual(corrupted, await File.ReadAllBytesAsync(storedPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task InvalidLaterDefinitionPreservesVersionsAndExposesObservedFailureAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        _ = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: false), default);
        var invalid = Manifest("2", "Published name", includeChannel: true)
            .Replace("binding: git-distribution", "binding: missing", StringComparison.Ordinal);

        var exception = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => fixture.Service.ImportYamlAsync(invalid, default));
        Assert.AreEqual("source_channel_binding_invalid", exception.Code);
        var source = await fixture.Service.GetAsync("agentstration", "official-samples", default);
        Assert.IsNotNull(source);
        Assert.AreEqual(1, source.VersionCount);
        Assert.AreEqual(SourceImportOutcome.Rejected, source.Observed.Definition.LastOutcome);
        Assert.AreEqual("source_channel_binding_invalid", source.Observed.Definition.ErrorCode);
        Assert.IsNotNull(source.Observed.Definition.LastSuccessfulVersionUid);
    }

    [TestMethod]
    public async Task ImportedVersionsSurviveAStoreRestartAsync()
    {
        var database = Path.Combine(Path.GetTempPath(), $"agentstration-source-{Guid.NewGuid():N}.db");
        try
        {
            await using (var first = await Fixture.CreateAsync(database))
            {
                using var system = first.Context.PushSystem();
                await first.CreateSourceProviderAsync();
                var imported = await first.Service.ImportYamlAsync(Manifest("2026-09", "Official samples", includeChannel: true), default);
                _ = await first.Bindings.ConfigureAsync(
                    "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
            }
            await using (var restarted = await Fixture.CreateAsync(database))
            {
                using var system = restarted.Context.PushSystem();
                var source = await restarted.Service.GetAsync("agentstration", "official-samples", default);
                Assert.IsNotNull(source);
                Assert.AreEqual(1, source.VersionCount);
                var version = (await restarted.Service.ListVersionsAsync("agentstration", "official-samples", default)).Single();
                Assert.AreEqual("2026-09", version.Definition.Version);
                Assert.IsTrue((await restarted.Bindings.GetStatusAsync("agentstration", "official-samples", version.Uid, default)).Ready);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(database);
        }
    }

    [TestMethod]
    public async Task SourceRegistryToolDigestMatchesTheImportedVersionAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        var manifest = Manifest("1", "Name", includeChannel: true);
        var imported = await fixture.Service.ImportYamlAsync(manifest, default);
        var directory = Path.Combine(Path.GetTempPath(), "agentstration source registry parity", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "source manifest.yaml");
            await File.WriteAllTextAsync(path, manifest, new UTF8Encoding(false));
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exitCode = await SourceRegistryCli.RunAsync(["source", "digest", path], output, error);

            Assert.AreEqual(SourceRegistryCli.SuccessExitCode, exitCode);
            Assert.AreEqual(imported.Version.Definition.ManifestDigest, output.ToString().Trim());
            Assert.AreEqual(string.Empty, error.ToString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task NotModifiedSourceRefreshRetainsVersionAndRecordsTheAttemptAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var system = fixture.Context.PushSystem();
        fixture.Retriever.Content = Manifest("1", "Published name", includeChannel: false);
        var imported = await fixture.Service.ImportUrlAsync(
            new Uri("https://sources.example/source.yaml"), ResourceScopeRef.Instance, default);
        fixture.Retriever.NotModified = true;

        var refreshed = await fixture.Service.RefreshExactAsync(ResourceScopeRef.Instance,
            "agentstration", "official-samples", SourceRefreshTrigger.Manual, default);

        Assert.AreEqual(SourceImportOutcome.Unchanged, refreshed.Outcome);
        Assert.AreEqual(imported.Version.Uid, refreshed.Version.Uid);
        Assert.AreEqual(SourceRefreshTrigger.Manual, refreshed.Source.Observed.Definition.LastTrigger);
        Assert.AreEqual(1, fixture.Retriever.RetrieveCount);
        var versions = await fixture.Store.ListExactAsync<SourceVersionResource>(ResourceScopeRef.Instance,
            SourceResourceKinds.SourceVersion, 0, int.MaxValue, default);
        Assert.HasCount(1, versions);
        var records = await fixture.Store.ListExactAsync<SourceImportRecordResource>(ResourceScopeRef.Instance,
            SourceResourceKinds.SourceImportRecord, 0, int.MaxValue, default);
        Assert.HasCount(2, records);
        Assert.HasCount(1, records.Where(value => value.Value.Definition.Trigger == SourceRefreshTrigger.Manual));
    }

    [TestMethod]
    public async Task RefreshPolicyIsValidatedAndScheduledSourceRefreshSurvivesRestartAsync()
    {
        var database = Path.Combine(Path.GetTempPath(), $"agentstration-source-schedule-{Guid.NewGuid():N}.db");
        var clock = new MutableTimeProvider(DateTimeOffset.Parse("2026-09-10T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            await using (var first = await Fixture.CreateAsync(database, clock))
            {
                using var system = first.Context.PushSystem();
                first.Retriever.Content = Manifest("1", "Published name", includeChannel: false);
                var imported = await first.Service.ImportUrlAsync(new Uri("https://sources.example/source.yaml"), ResourceScopeRef.Instance, default);
                var refresh = new SourceRefreshConfiguration
                {
                    Source = new() { Enabled = true, IntervalSeconds = 60, JitterSeconds = 0 },
                    Channels = new()
                };
                var updated = await first.Service.UpdateRefreshConfigurationExactAsync(ResourceScopeRef.Instance,
                    "agentstration", "official-samples", refresh, imported.Source.Configuration.ETag!, default);
                Assert.IsTrue(updated.Value.Definition.Refresh.Source.Enabled);

                var invalid = refresh with { Source = refresh.Source with { IntervalSeconds = 59 } };
                var error = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => first.Service.UpdateRefreshConfigurationExactAsync(
                    ResourceScopeRef.Instance, "agentstration", "official-samples", invalid, updated.ETag, default));
                Assert.AreEqual("source_refresh_interval_invalid", error.Code);
            }

            clock.Advance(TimeSpan.FromSeconds(60));
            await using (var restarted = await Fixture.CreateAsync(database, clock))
            {
                restarted.Retriever.Content = Manifest("1", "Published name", includeChannel: false);
                await restarted.Scheduler.RunDueAsync(default);
                var refreshed = await restarted.Service.GetExactAsync(
                    ResourceScopeRef.Instance, "agentstration", "official-samples", default);
                Assert.IsNotNull(refreshed);
                Assert.AreEqual(SourceRefreshTrigger.Scheduled, refreshed.Observed.Definition.LastTrigger);
                Assert.AreEqual(SourceImportOutcome.Unchanged, refreshed.Observed.Definition.LastOutcome);
                Assert.AreEqual(1, restarted.Retriever.RetrieveCount);
            }
        }
        finally
        {
            using var cleanup = new SqliteConnection($"Data Source={database}");
            SqliteConnection.ClearPool(cleanup);
            File.Delete(database);
        }
    }

    [TestMethod]
    public async Task ChannelOverrideSchedulesCompatibleChannelAndSkipRetainsSnapshotAsync()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.Parse("2026-09-10T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        await using var fixture = await Fixture.CreateAsync(timeProvider: clock);
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        var configured = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var policy = new SourceRefreshPolicy { Enabled = true, IntervalSeconds = 60, JitterSeconds = 0 };
        _ = await fixture.Service.UpdateRefreshConfigurationExactAsync(ResourceScopeRef.Instance,
            "agentstration", "official-samples", new SourceRefreshConfiguration
            {
                Source = new(),
                Channels = new(),
                ChannelOverrides = new Dictionary<string, SourceRefreshPolicy>(StringComparer.Ordinal) { ["stable"] = policy }
            }, configured.Configuration.ETag!, default);

        await fixture.Scheduler.RunDueAsync(default);
        var created = await fixture.Snapshots.GetObservedAsync(ResourceScopeRef.Instance,
            "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        Assert.IsNotNull(created);
        Assert.AreEqual(SourceChannelRefreshOutcome.Created, created.Definition.LastOutcome);
        Assert.AreEqual(SourceRefreshTrigger.Scheduled, created.Definition.LastTrigger);
        var snapshotUid = created.Definition.CurrentSnapshotUid;

        fixture.Versions.CurrentVersion = "0.1.0";
        clock.Advance(TimeSpan.FromSeconds(60));
        await fixture.Scheduler.RunDueAsync(default);
        var skipped = await fixture.Snapshots.GetObservedAsync(ResourceScopeRef.Instance,
            "agentstration", "official-samples", imported.Version.Uid, "stable", default);
        Assert.IsNotNull(skipped);
        Assert.AreEqual(SourceChannelRefreshOutcome.Skipped, skipped.Definition.LastOutcome);
        Assert.AreEqual("source_running_version_below_minimum", skipped.Definition.ErrorCode);
        Assert.AreEqual(snapshotUid, skipped.Definition.CurrentSnapshotUid);
        Assert.AreEqual(1, fixture.Materializer.MaterializeCount);
        var history = await fixture.Store.ListExactAsync<SourceChannelRefreshRecordResource>(
            ResourceScopeRef.Instance, SourceResourceKinds.SourceChannelRefreshRecord, 0, int.MaxValue, default);
        CollectionAssert.AreEqual(new[] { SourceChannelRefreshOutcome.Created, SourceChannelRefreshOutcome.Skipped },
            history.OrderBy(value => value.Value.Definition.AttemptedAt)
                .Select(value => value.Value.Definition.Outcome).ToArray());
    }

    [TestMethod]
    public async Task ScheduledFailuresUsePersistedBackoffAndPastedSourceIsNotFetchedAsync()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.Parse("2026-09-10T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        await using var fixture = await Fixture.CreateAsync(timeProvider: clock);
        using var system = fixture.Context.PushSystem();
        await fixture.CreateSourceProviderAsync();
        var imported = await fixture.Service.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        var configured = await fixture.Bindings.ConfigureAsync(
            "agentstration", "official-samples", imported.Version.Uid, [Selection()], imported.Source.Configuration.ETag!, default);
        var policy = new SourceRefreshPolicy
        {
            Enabled = true,
            IntervalSeconds = 600,
            InitialBackoffSeconds = 30,
            MaximumBackoffSeconds = 120,
            MaximumAttempts = 3,
            JitterSeconds = 0
        };
        _ = await fixture.Service.UpdateRefreshConfigurationExactAsync(ResourceScopeRef.Instance,
            "agentstration", "official-samples", new SourceRefreshConfiguration
            {
                Source = policy,
                Channels = policy
            }, configured.Configuration.ETag!, default);
        fixture.Materializer.Failure = new SourceRetrievalException("provider_failed", "Provider failed.");

        await fixture.Scheduler.RunDueAsync(default);
        clock.Advance(TimeSpan.FromSeconds(29));
        await fixture.Scheduler.RunDueAsync(default);
        var firstWindow = await fixture.Store.ListExactAsync<SourceChannelRefreshRecordResource>(
            ResourceScopeRef.Instance, SourceResourceKinds.SourceChannelRefreshRecord, 0, int.MaxValue, default);
        Assert.HasCount(1, firstWindow);

        clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Scheduler.RunDueAsync(default);
        var secondWindow = await fixture.Store.ListExactAsync<SourceChannelRefreshRecordResource>(
            ResourceScopeRef.Instance, SourceResourceKinds.SourceChannelRefreshRecord, 0, int.MaxValue, default);
        Assert.HasCount(2, secondWindow);
        var observed = await fixture.Snapshots.GetObservedAsync(ResourceScopeRef.Instance, "agentstration",
            "official-samples", imported.Version.Uid, "stable", default);
        Assert.IsNotNull(observed);
        Assert.AreEqual(2, observed.Definition.ConsecutiveFailures);
        Assert.AreEqual(0, fixture.Retriever.RetrieveCount);
    }

    [TestMethod]
    public async Task PlatformApiImportsListsAndUpdatesDisplayNameAsync()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Aep:Transport:AllowedHttpHosts:0", "source-extension.invalid");
        });
        using var client = factory.CreateClient();
        var context = await client.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(context);
        await factory.Services.GetRequiredService<IIdentityStore>().AddPlatformAdministratorAsync(
            new PlatformAdministrator(context.Context.PrincipalId, DateTimeOffset.UtcNow),
            default);
        var name = $"source-{Guid.NewGuid():N}"[..30];
        var manifest = Manifest("1", "Published name", true).Replace("official-samples", name, StringComparison.Ordinal);
        var response = await client.PostAsJsonAsync("/api/sources/imports/yaml", new ImportSourceYamlRequest(manifest));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var imported = await response.Content.ReadFromJsonAsync<SourceImportResult>();
        Assert.IsNotNull(imported);
        Assert.AreEqual("Published name", imported.Source.Configuration.Definition.DisplayName);
        var workspaceScope = ResourceScopeRef.Workspace(context.Context.WorkspaceId);
        Assert.AreEqual(workspaceScope, imported.Source.Source.ScopeRef);
        Assert.AreEqual(SourceVerificationStatus.Unverified, imported.Verification.Status);
        var verification = await client.GetFromJsonAsync<SourceDefinitionVerificationView>(
            $"/api/sources/agentstration/{name}/versions/{imported.Version.Uid:D}/verification?scopeRef={Uri.EscapeDataString(workspaceScope.ToString())}");
        Assert.IsNotNull(verification);
        Assert.AreEqual("agentstration", verification.DeclaredPublisher.Name);
        Assert.IsNull(verification.VerifiedPublisher);

        using var instanceRequest = new HttpRequestMessage(HttpMethod.Post, "/api/sources/imports/yaml")
        {
            Content = JsonContent.Create(new ImportSourceYamlRequest(manifest, ResourceScopeRef.Instance))
        };
        instanceRequest.Headers.TryAddWithoutValidation(
            RequestContextMiddleware.ConsoleContextHeader,
            ResourceScopeRef.Instance.Value);
        var instanceResponse = await client.SendAsync(instanceRequest);
        Assert.AreEqual(HttpStatusCode.Created, instanceResponse.StatusCode);
        var instance = await instanceResponse.Content.ReadFromJsonAsync<SourceImportResult>();
        Assert.IsNotNull(instance);
        Assert.AreEqual(ResourceScopeRef.Instance, instance.Source.Source.ScopeRef);
        Assert.AreNotEqual(imported.Source.Source.Uid, instance.Source.Source.Uid);

        using var update = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/sources/agentstration/{name}/display-name?scopeRef={Uri.EscapeDataString(workspaceScope.ToString())}")
        {
            Content = JsonContent.Create(new UpdateSourceDisplayNameRequest("Local name"))
        };
        update.Headers.TryAddWithoutValidation("If-Match", imported.Source.Configuration.ETag);
        var updatedResponse = await client.SendAsync(update);
        updatedResponse.EnsureSuccessStatusCode();
        var updated = await updatedResponse.Content.ReadFromJsonAsync<SourceConfigurationResource>();
        Assert.AreEqual("Local name", updated?.Definition.DisplayName);

        var refreshConfiguration = new SourceRefreshConfiguration
        {
            Source = new() { Enabled = true, IntervalSeconds = 300 },
            Channels = new() { Enabled = true, IntervalSeconds = 900 },
            ChannelOverrides = new Dictionary<string, SourceRefreshPolicy>(StringComparer.Ordinal)
            {
                ["stable"] = new() { Enabled = false, IntervalSeconds = 1800 }
            }
        };
        using var refreshPolicy = new HttpRequestMessage(HttpMethod.Put,
            $"/api/sources/agentstration/{name}/refresh-policy?scopeRef={Uri.EscapeDataString(workspaceScope.ToString())}")
        {
            Content = JsonContent.Create(new UpdateSourceRefreshConfigurationRequest(refreshConfiguration))
        };
        refreshPolicy.Headers.TryAddWithoutValidation("If-Match", updated!.ETag);
        var refreshPolicyResponse = await client.SendAsync(refreshPolicy);
        refreshPolicyResponse.EnsureSuccessStatusCode();
        var savedRefreshPolicy = await refreshPolicyResponse.Content.ReadFromJsonAsync<SourceConfigurationResource>();
        Assert.IsNotNull(savedRefreshPolicy);
        Assert.AreEqual(300, savedRefreshPolicy.Definition.Refresh.Source.IntervalSeconds);
        Assert.AreEqual(900, savedRefreshPolicy.Definition.Refresh.Channels.IntervalSeconds);
        Assert.IsFalse(savedRefreshPolicy.Definition.Refresh.ChannelOverrides["stable"].Enabled);

        var providerName = $"git-{name}";
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>().CreateAsync(new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Metadata = new ResourceMetadata { Name = providerName },
                ScopeRef = ResourceScopeRef.Instance,
                Definition = new ExtensionRegistrationProperties
                {
                    DisplayName = "Disabled test source extension",
                    Endpoint = new Uri("http://source-extension.invalid/"),
                    Enabled = false,
                    Source = ExtensionRegistrationSource.Configuration
                }
            }, default);
            var provider = await factory.Services.GetRequiredService<SourceProviderManagementService>().CreateAsync(new SourceProviderResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SourceResourceKinds.SourceProvider,
                Metadata = new ResourceMetadata { Name = providerName },
                ScopeRef = ResourceScopeRef.Instance,
                Definition = new SourceProviderProperties
                {
                    DisplayName = "Local Git",
                    Extension = new(providerName, ResourceScopeRef.Instance, ResourceNamespace.Default),
                    ContributionId = "git"
                }
            }, default);
            _ = await factory.Services.GetRequiredService<IResourceAccessPolicyService>().PutAsync(
                new ResourceAccessPolicy(
                    new(provider.Value.Uid, ResourceScopeRef.Instance, provider.Value.Namespace,
                        provider.Value.Kind, provider.Value.Generation),
                    [new(workspaceScope, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]),
                null,
                default);
        }

        using var configure = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/sources/agentstration/{name}/versions/{imported.Version.Uid:D}/bindings?scopeRef={Uri.EscapeDataString(workspaceScope.ToString())}")
        {
            Content = JsonContent.Create(new ConfigureSourceBindingsRequest([Selection() with
            {
                Target = new(providerName, ResourceScopeRef.Instance, ResourceNamespace.Default)
            }]))
        };
        configure.Headers.TryAddWithoutValidation("If-Match", savedRefreshPolicy.ETag);
        var configureResponse = await client.SendAsync(configure);
        Assert.AreEqual(HttpStatusCode.OK, configureResponse.StatusCode, await configureResponse.Content.ReadAsStringAsync());
        var bindingResult = await configureResponse.Content.ReadFromJsonAsync<SourceBindingConfigurationResult>();
        Assert.IsNotNull(bindingResult);
        Assert.AreEqual(workspaceScope, bindingResult.Configuration.ScopeRef);
        Assert.AreEqual("unavailable", bindingResult.Status.Bindings.Single().Status);

        using var delete = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/api/sources/agentstration/{name}?scopeRef={Uri.EscapeDataString(workspaceScope.ToString())}");
        delete.Headers.TryAddWithoutValidation("If-Match", imported.Source.Source.ETag);
        var deleteResponse = await client.SendAsync(delete);
        Assert.AreEqual(HttpStatusCode.NoContent, deleteResponse.StatusCode, await deleteResponse.Content.ReadAsStringAsync());
        Assert.IsNull(await factory.Services.GetRequiredService<SourceManagementService>().GetExactAsync(
            workspaceScope, "agentstration", name, default));
        Assert.IsNotNull(await factory.Services.GetRequiredService<SourceManagementService>().GetExactAsync(
            ResourceScopeRef.Instance, "agentstration", name, default));
    }

    [TestMethod]
    public async Task SourceBindingApiRequiresPlatformAdministratorAsync()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        SourceImportResult imported;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            imported = await factory.Services.GetRequiredService<SourceManagementService>().ImportYamlAsync(
                Manifest("1", "Published name", includeChannel: true),
                ResourceScopeRef.Instance,
                default);
        }

        var response = await client.GetAsync($"/api/sources/agentstration/official-samples/versions/{imported.Version.Uid:D}/bindings?scopeRef=%2Finstance");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static string ManifestWithCatalog(
        string version,
        string kind = SourceCatalogKinds.Bootstrap,
        string path = "catalog.yaml") => Manifest(version, "Published name", includeChannel: true)
        .Replace("catalogs: []", $"catalogs:\n    - kind: {kind}\n      path: {path}", StringComparison.Ordinal);

    private static SourceRegistryImportProvenance RegistryProvenance(string manifest)
    {
        var parsed = new SourceManifestReader().Read(manifest);
        var registrationUid = Guid.NewGuid();
        var observationId = Guid.NewGuid();
        var selection = new SourceRegistryObservationSelection(
            registrationUid, observationId, "agentstration-0.2", "agentstration", "official-samples", "1");
        var evidence = new SourceRegistryEvidence
        {
            EvidenceSource = "registry",
            RegistrationUid = registrationUid,
            RegistrationName = "trusted",
            ObservationId = observationId,
            IndexDigest = "sha256:index",
            CatalogName = selection.CatalogName,
            CatalogDigest = "sha256:catalog",
            ObservedAt = DateTimeOffset.UnixEpoch
        };
        var publisher = new SourceRegistryPublisher
        {
            Name = "agentstration",
            Status = SourceRegistryPublisherStatuses.Verified
        };
        var version = new SourceRegistryVersion
        {
            Version = "1",
            ManifestUrl = "sources/agentstration/official-samples/1/source.yaml",
            ManifestDigest = parsed.Digest
        };
        var source = new SourceRegistrySource
        {
            Publisher = "agentstration",
            Name = "official-samples",
            Latest = "1",
            Versions = [version]
        };
        var publisherTrust = new SourceRegistryPublisherTrustView(
            "agentstration", SourceRegistryPublisherStatus.Verified,
            "source_registry_publisher_verified", DateTimeOffset.UnixEpoch, []);
        return new SourceRegistryImportProvenance
        {
            Selection = selection,
            RegistrationName = "trusted",
            ConfiguredIndexUrl = new("https://registry.example/v1/index.json"),
            RequestedIndexUrl = new("https://registry.example/v1/index.json"),
            FinalIndexUrl = new("https://registry.example/v1/index.json"),
            IndexDigest = evidence.IndexDigest,
            CatalogDigest = evidence.CatalogDigest,
            CatalogRegistryUrl = "registry-agentstration-0.2.json",
            Catalog = new SourceRegistryCatalogObservation
            {
                Name = selection.CatalogName,
                Compatibility = new SourceRegistryCompatibility
                {
                    Agentstration = new SourceRegistryCompatibilityBounds { MinVersion = "0.2.0-alpha.1" }
                },
                RegistryUrl = "registry-agentstration-0.2.json",
                RegistryDigest = evidence.CatalogDigest,
                CachePath = "registry-agentstration-0.2.json"
            },
            FetchedAt = DateTimeOffset.UnixEpoch,
            Publisher = publisher,
            Source = source,
            Version = version,
            ManifestUrl = version.ManifestUrl,
            FinalManifestUrl = new("https://registry.example/v1/sources/agentstration/official-samples/1/source.yaml"),
            ExpectedManifestDigest = parsed.Digest,
            Trust = new SourceRegistrySourceTrustView(
                publisherTrust, SourceRegistryVerificationStatus.Verified, "source_definition_verified_by_registry",
                parsed.Digest, DateTimeOffset.UnixEpoch, [])
        };
    }

    private static string BootstrapProfile(string targetScope) => $$"""
        apiVersion: agentstration.io/v1
        kind: BootstrapProfile
        metadata:
          name: solution-discovery
        definition:
          targetScope: {{targetScope}}
          bindings:
            - name: agent-model
              targetKind: modelProfile
              required: true
        """;

    private static string RecordingResource(string name) => $$"""
        apiVersion: agentstration.io/v1
        kind: Recording
        metadata:
          name: {{name}}
        definition: {}
        """;

    private static string BootstrapProfileWithoutBindings(string targetScope) => $$"""
        apiVersion: agentstration.io/v1
        kind: BootstrapProfile
        metadata:
          name: solution-discovery
        definition:
          version: 2.3.4
          targetScope: {{targetScope}}
          bindings: []
        """;

    private static string PackCatalog() => """
        apiVersion: agentstration.io/v1
        kind: PackCatalog
        metadata:
          name: official-packs
        definition:
          displayName: Official Packs
          entries:
            - name: who-am-i
              displayName: Who am I
              path: packs/who-am-i.zip
        """;

    private static byte[] CatalogArchive(params (string Path, string Content)[] entries) => CatalogArchive(entries, symbolicLink: false);

    private static byte[] CatalogArchiveBytes(params (string Path, byte[] Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var item in entries)
            {
                var entry = archive.CreateEntry(item.Path);
                using var output = entry.Open();
                output.Write(item.Content);
            }
        }
        return stream.ToArray();
    }

    private static byte[] PackArchive(string publisher, string name, string resourceName = "welcome")
    {
        var manifest = $$"""
            apiVersion: agentstration.io/v1
            kind: Pack
            metadata:
              publisher: {{publisher}}
              name: {{name}}
              version: 1.0.0
            definition:
              targetScope: instance
              resources:
                - resources/welcome.yaml
            """;
        var resource = $$"""
            apiVersion: agentstration.io/v1
            kind: Recording
            metadata:
              name: {{resourceName}}
            definition: {}
            """;
        return CatalogArchive(("pack.yaml", manifest), ("resources/welcome.yaml", resource));
    }

    private static byte[] CatalogArchive(
        (string Path, string Content)[] entries, bool symbolicLink, DateTimeOffset? lastWriteTime = null)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var item in entries)
            {
                var entry = archive.CreateEntry(item.Path);
                if (symbolicLink) entry.ExternalAttributes = unchecked((int)0xA0000000);
                if (lastWriteTime is { } timestamp) entry.LastWriteTime = timestamp;
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(item.Content);
            }
        }
        return stream.ToArray();
    }

    private static MaterializedSourceRevision Materialized(byte[] content) => new(
        "revision", "application/zip", content, content.Length * 10L, 100, new("sha256", Digest(content)));

    private static SourceBindingSelection Selection() => new()
    {
        Name = "git-distribution",
        TargetKind = SourceKinds.SourceProvider,
        Target = new("git-local", @namespace: ResourceNamespace.Default)
    };

    private static VerifiedSourceIndexManifest VerificationIndex(
        string version,
        string manifestDigest,
        IReadOnlyList<VerifiedSourceChannelDefinition>? channels = null) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SourceVerificationKinds.VerifiedSourceIndex,
            Definition = new VerifiedSourceIndexDefinition
            {
                Sources = [new VerifiedSourceDefinition
                {
                    Source = new() { Publisher = "agentstration", Name = "official-samples" },
                    Version = version,
                    ManifestDigest = manifestDigest,
                    Publisher = new() { Name = "agentstration", DisplayName = "Agentstration" },
                    ManifestLocations = [new() { Url = "https://registry.example/source.yaml", Mutable = true }],
                    Evidence = new() { Type = "official-static-index", Authority = "agentstration" },
                    Channels = channels ?? []
                }]
            }
        };

    private sealed class StubRetriever : ISourceManifestRetriever
    {
        public string? Content { get; set; }
        public bool NotModified { get; set; }
        public int RetrieveCount { get; private set; }

        public Task<RetrievedSourceManifest> RetrieveAsync(Uri source, CancellationToken cancellationToken) =>
            Content is null
                ? throw new SourceRetrievalException("not_configured", "No test HTTP source is configured.")
                : Task.FromResult(new RetrievedSourceManifest(Content, new SourceManifestOrigin { Url = source.AbsoluteUri }));

        public Task<RetrievedSourceManifest> RetrieveAsync(
            Uri source,
            SourceManifestOrigin? previousOrigin,
            CancellationToken cancellationToken)
        {
            RetrieveCount++;
            if (Content is null)
                throw new SourceRetrievalException("not_configured", "No test HTTP source is configured.");
            return Task.FromResult(new RetrievedSourceManifest(NotModified ? string.Empty : Content,
                previousOrigin ?? new SourceManifestOrigin { Url = source.AbsoluteUri })
            { NotModified = NotModified });
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
        public void Advance(TimeSpan duration) => value += duration;
    }

    private sealed class FakeSourceVerificationIndexProvider : ISourceVerificationIndexProvider
    {
        public VerifiedSourceIndexManifest? Index { get; set; }
        public Exception? Failure { get; set; }

        public Task<VerifiedSourceIndexManifest?> GetAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure is null ? Task.FromResult(Index) : Task.FromException<VerifiedSourceIndexManifest?>(Failure);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly bool ownsDatabase;
        private readonly string database;
        public SourceManagementService Service => services.GetRequiredService<SourceManagementService>();
        public CurrentRequestContext Context => services.GetRequiredService<CurrentRequestContext>();
        public IResourceStore Store => services.GetRequiredService<IResourceStore>();
        public IIdentityStore Identities => services.GetRequiredService<IIdentityStore>();
        public SourceBindingManagementService Bindings => services.GetRequiredService<SourceBindingManagementService>();
        public SourceChannelSnapshotService Snapshots => services.GetRequiredService<SourceChannelSnapshotService>();
        public ISourceChannelSnapshotHistory SnapshotHistory => services.GetRequiredService<ISourceChannelSnapshotHistory>();
        public SourceRefreshScheduler Scheduler => services.GetRequiredService<SourceRefreshScheduler>();
        public SourceCatalogService Catalogs => services.GetRequiredService<SourceCatalogService>();
        public SourceResourceManifestCatalog ResourceManifests => services.GetRequiredService<SourceResourceManifestCatalog>();
        public PackSourceInstallationService SourcePacks => services.GetRequiredService<PackSourceInstallationService>();
        public ISourceSnapshotContentReader ContentReader => services.GetRequiredService<ISourceSnapshotContentReader>();
        public SourceVerificationService Verification => services.GetRequiredService<SourceVerificationService>();
        public FakeSourceVerificationIndexProvider VerificationIndex => services.GetRequiredService<FakeSourceVerificationIndexProvider>();
        public StubRetriever Retriever => services.GetRequiredService<StubRetriever>();
        public FakeSourceProviderMaterializer Materializer => services.GetRequiredService<FakeSourceProviderMaterializer>();
        public FakeAgentstrationVersionProvider Versions => services.GetRequiredService<FakeAgentstrationVersionProvider>();
        public FakeExtensionInspector Inspector => services.GetRequiredService<FakeExtensionInspector>();

        private Fixture(ServiceProvider services, string database, bool ownsDatabase)
        {
            this.services = services;
            this.database = database;
            this.ownsDatabase = ownsDatabase;
        }

        public static async Task<Fixture> CreateAsync(
            string? database = null, TimeProvider? timeProvider = null, ISourceSnapshotArtifactStore? artifacts = null)
        {
            var ownsDatabase = database is null;
            database ??= Path.Combine(Path.GetTempPath(), $"agentstration-source-{Guid.NewGuid():N}.db");
            var collection = new ServiceCollection();
            collection.AddSingleton(timeProvider ?? TimeProvider.System);
            collection.AddSingleton<CurrentRequestContext>();
            collection.AddSingleton<ICurrentRequestContext>(provider => provider.GetRequiredService<CurrentRequestContext>());
            collection.AddSingleton<IRequestContextScopeFactory>(provider => provider.GetRequiredService<CurrentRequestContext>());
            collection.AddSqliteControlPlane($"Data Source={database}");
            collection.AddSingleton(provider => new ResourceScopeOperationService(
                provider.GetRequiredService<CurrentRequestContext>(),
                provider.GetRequiredService<CurrentRequestContext>(),
                null!,
                null!,
                null!,
                provider.GetRequiredService<IResourceScopeResolver>()));
            collection.AddSingleton<IResourceReferenceResolver, ResourceReferenceResolver>();
            collection.AddSingleton<SourceManifestValidator>();
            collection.AddSingleton<ISourceManifestReader, SourceManifestReader>();
            collection.AddSingleton<StubRetriever>();
            collection.AddSingleton<ISourceManifestRetriever>(provider => provider.GetRequiredService<StubRetriever>());
            collection.AddSingleton<FakeSourceVerificationIndexProvider>();
            collection.AddSingleton<ISourceVerificationIndexProvider>(provider => provider.GetRequiredService<FakeSourceVerificationIndexProvider>());
            collection.AddSingleton<SourceVerificationService>();
            collection.AddSingleton<SourceManagementService>();
            collection.AddSingleton<ExtensionRegistrationManagementService>();
            collection.AddSingleton<SourceProviderManagementService>();
            collection.AddSingleton<FakeExtensionInspector>();
            collection.AddSingleton<IExtensionInspector>(provider => provider.GetRequiredService<FakeExtensionInspector>());
            collection.AddSingleton<SourceBindingManagementService>();
            collection.AddSingleton<FakeAgentstrationVersionProvider>();
            collection.AddSingleton<IAgentstrationVersionProvider>(provider => provider.GetRequiredService<FakeAgentstrationVersionProvider>());
            collection.AddSingleton<SourceChannelCompatibilityEvaluator>();
            collection.AddSingleton<FakeSourceProviderMaterializer>();
            collection.AddSingleton<ISourceProviderMaterializer>(provider => provider.GetRequiredService<FakeSourceProviderMaterializer>());
            if (artifacts is null)
                collection.AddSingleton<ISourceSnapshotArtifactStore, MemorySourceSnapshotArtifactStore>();
            else
                collection.AddSingleton(artifacts);
            collection.AddSingleton<ISourceSnapshotContentReader, ZipSourceSnapshotContentReader>();
            collection.AddSingleton<ISourceCatalogManifestReader, SourceCatalogManifestReader>();
            collection.AddSingleton(new SourceMaterializationLimits());
            collection.AddSingleton<SourceChannelSnapshotService>();
            collection.AddSingleton<SourceRefreshScheduler>();
            collection.AddSingleton<ISourceCatalogContentResolver, SourceCatalogContentResolver>();
            collection.AddSingleton<ResourceManifestCatalogReader>();
            collection.AddSingleton<IResourceManifestDefinitionValidator, ParameterManifestDefinitionValidator>();
            collection.AddSingleton<SourceResourceManifestPublication>();
            collection.AddSingleton<SourceResourceManifestCatalog>();
            collection.AddSingleton<ISourceCatalogHandler>(provider => provider.GetRequiredService<SourceResourceManifestCatalog>());
            collection.AddSingleton<PackSourceCatalogHandler>();
            collection.AddSingleton<ISourceCatalogHandler>(provider => provider.GetRequiredService<PackSourceCatalogHandler>());
            collection.AddSingleton<SourceCatalogService>();
            collection.AddSingleton<IPackArchiveReader, ZipPackArchiveReader>();
            collection.AddSingleton<IPackResourceHandler, SourcePackRecordingHandler>();
            collection.AddSingleton<PackManagementService>();
            collection.AddSingleton<PackSourceInstallationService>();
            var services = collection.BuildServiceProvider();
            var fixture = new Fixture(services, database, ownsDatabase);
            using (fixture.Context.PushSystem()) await fixture.Store.InitializeAsync(default);
            return fixture;
        }

        public async Task CreateSourceProviderAsync()
        {
            var registrations = services.GetRequiredService<ExtensionRegistrationManagementService>();
            await registrations.CreateAsync(new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Metadata = new ResourceMetadata { Name = "source-extension" },
                ScopeRef = ResourceScopeRef.Instance,
                Definition = new ExtensionRegistrationProperties
                {
                    DisplayName = "Source extension",
                    Endpoint = new Uri("http://source-extension/"),
                    Source = ExtensionRegistrationSource.Configuration
                }
            }, default);
            await services.GetRequiredService<SourceProviderManagementService>().CreateAsync(new SourceProviderResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SourceResourceKinds.SourceProvider,
                Metadata = new ResourceMetadata { Name = "git-local" },
                ScopeRef = ResourceScopeRef.Instance,
                Definition = new SourceProviderProperties
                {
                    DisplayName = "Local Git",
                    Extension = new("source-extension", ResourceScopeRef.Instance, ResourceNamespace.Default),
                    ContributionId = "git"
                }
            }, default);
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            if (!ownsDatabase) return;
            SqliteConnection.ClearAllPools();
            File.Delete(database);
        }
    }

    private sealed class SourcePackRecordingHandler : IPackResourceHandler
    {
        private readonly Dictionary<string, ManagedPackResource> resources = new(StringComparer.Ordinal);
        public string Kind => "Recording";
        public int InstallOrder => 0;
        public Task ValidateAsync(PackResourceDocument resource, PackResourcePlan plan, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => Task.FromResult(resources.ContainsKey(name));
        public Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
        {
            var managed = new ManagedPackResource { Namespace = @namespace, Kind = resource.Kind, Name = resource.Name, Path = resource.Path, VersionToken = packVersion };
            resources[resource.Name] = managed;
            return Task.FromResult(managed);
        }
        public Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack, string packVersion, CancellationToken cancellationToken) => InstallAsync(resource, pack, current.Namespace, packVersion, cancellationToken);
        public Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => Task.FromResult(resources.TryGetValue(name, out var value) ? value.VersionToken : null);
        public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) { resources.Remove(resource.Name); return Task.CompletedTask; }
    }

    private sealed class RecordingBootstrapHandler : IBootstrapResourceHandler
    {
        public string Kind => "Recording";
        public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
        public List<string> Applied { get; } = [];

        public Task<BootstrapResourcePlanResult> PlanAsync(
            BootstrapResourceDocument resource,
            BootstrapResourceOperationContext operation,
            BootstrapPlanningContext planning,
            CancellationToken cancellationToken) =>
            Task.FromResult(new BootstrapResourcePlanResult(BootstrapResourceDisposition.Create));

        public Task<BootstrapResourceApplyResult> ApplyAsync(
            BootstrapResourceDocument resource,
            BootstrapResourceOperationContext operation,
            CancellationToken cancellationToken)
        {
            Applied.Add(resource.Metadata.Name);
            return Task.FromResult(BootstrapResourceApplyResult.Created);
        }
    }

    private sealed class AllowPlatformAdministrator : IPlatformAuthorizationService
    {
        public Task<bool> IsPlatformAdministratorAsync(Guid principalId, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class RecordingAuditWriter : ISecurityAuditWriter
    {
        public Task WriteAsync(SecurityAuditWrite entry, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = nameof(SourceTests);
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FakeExtensionInspector : IExtensionInspector
    {
        private static readonly System.Text.Json.JsonElement Schema = System.Text.Json.JsonDocument.Parse("""
            { "type": "object", "additionalProperties": true }
            """).RootElement.Clone();

        public string Status { get; set; } = "available";
        public bool IncludeContribution { get; set; } = true;
        public string SchemaDigest { get; set; } = "sha256:test";
        public IReadOnlyList<AepValueRequirement>? ValueRequirements { get; set; }
        public bool CanHandle(string providerType) => true;
        public bool CanInspectEndpoint(Uri endpoint) => true;
        public ValueTask<ExtensionInspection> InspectAsync(ModelProviderConfiguration provider, CancellationToken cancellationToken = default) =>
            InspectAsync(provider.Name, provider.Endpoint, cancellationToken);
        public ValueTask<ExtensionInspection> InspectAsync(string registrationName, Uri endpoint, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ExtensionInspection(
                registrationName,
                endpoint,
                Status,
                new("source-extension", "Source extension", "1.0.0", null),
                IncludeContribution ? [new("source-provider", "git")] : [],
                [new("git/source-channel", "source-provider", "git", ExtensionOptionScopes.SourceChannel, "1.0", [new("1.0", SchemaDigest, Schema, false)])],
                Status == "available" ? null : "The extension is unavailable.",
                ValueRequirements: ValueRequirements));
    }

    private sealed class FakeSourceProviderMaterializer : ISourceProviderMaterializer
    {
        public byte[] Content { get; set; } = "source archive"u8.ToArray();
        public string Revision { get; set; } = "revision-1";
        public Exception? Failure { get; set; }
        public TimeSpan Delay { get; set; }
        public int MaterializeCount { get; private set; }

        public async Task<ResolvedSourceRevision> ResolveAsync(SourceProviderInvocation invocation, CancellationToken cancellationToken)
        {
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken);
            if (Failure is not null) throw Failure;
            return new(Revision, new("sha256", Digest(Encoding.UTF8.GetBytes(Revision))));
        }

        public Task<MaterializedSourceRevision> MaterializeAsync(SourceProviderInvocation invocation, string revision, SourceMaterializationLimits limits, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            MaterializeCount++;
            return Task.FromResult(new MaterializedSourceRevision(
                revision, "application/zip", Content, Content.Length * 10L, 100, new("sha256", Digest(Content))));
        }
    }

    private sealed class FakeAgentstrationVersionProvider : IAgentstrationVersionProvider
    {
        public string? CurrentVersion { get; set; } = "0.2.0-alpha.1";
    }

    private sealed class MemorySourceSnapshotArtifactStore : ISourceSnapshotArtifactStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);

        public Task<SourceSnapshotArtifactReference> SaveAsync(MaterializedSourceRevision content, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var digest = Digest(content.Content.Span);
            values.TryAdd(digest, content.Content.ToArray());
            return Task.FromResult(new SourceSnapshotArtifactReference(
                digest, content.MediaType, digest, content.Content.Length, content.ExpandedBytes, content.EntryCount));
        }

        public Task<Stream> OpenReadAsync(SourceSnapshotArtifactReference reference, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new MemoryStream(values[reference.StorageKey], writable: false));
        }
    }

    private static string Digest(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
