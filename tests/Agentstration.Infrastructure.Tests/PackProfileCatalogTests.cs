using System.IO.Compression;
using System.Text.Json;
using Agentstration.Infrastructure.Packs;
using Agentstration.Infrastructure.Sources;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using Moq;
using static Agentstration.TestFixtures.PackArchiveFixtures;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class PackProfileCatalogTests
{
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

        internal Fixture(byte[] pack, string publisher = "fixture", string packName = "fixture", bool rawSource = false)
        {
            this.pack = pack;
            this.rawSource = rawSource;
            var scope = ResourceScopeRef.Instance;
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
            SnapshotBytes = BuildSnapshot("original outside Pack");
            var digest = ResourceManifestCatalogReader.Digest(SnapshotBytes)["sha256:".Length..];
            snapshot = new()
            {
                Uid = Guid.Parse("60f08569-5de0-4553-a34f-26b8c5a197f4"),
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
                    Artifact = new("fixture", "application/zip", digest, SnapshotBytes.Length, catalog.Length + pack.Length + 21, 3),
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
