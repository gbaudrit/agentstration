using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class ResourceManifestCatalogTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly ResourceManifestIdentity Example = new("ExampleFamily", new("portable"), "one", "2.0.0");
    private const string IndexPath = "distributions/index.json";
    private const string ManifestPath = "families/one.json";
    private const string Manifest = """
        {"apiVersion":"agentstration.io/v1","kind":"ExampleFamily","metadata":{"name":"one","namespace":"portable"},"definition":{"values":[true,null,3.00]}}
        """;

    [TestMethod]
    public async Task DiscoveryReadsOnlyIndexAndRetrievalVerifiesExactNativeContent()
    {
        var fixture = new Fixture(new ExampleDefinitionValidator());
        var index = await fixture.Catalog.BrowseAsync(TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { IndexPath }, fixture.ReadPaths.ToArray());
        var entry = index.Entries.Single();
        Assert.AreEqual(Example, entry.Identity);
        Assert.AreEqual(ResourceManifestManagementIntent.ExtensionManaged, entry.ManagementIntent);
        CollectionAssert.AreEqual(new[] { "documents", "queries" }, entry.RequiredCapabilities.ToArray());

        var result = await fixture.Catalog.GetAsync(index.Pin, Example, TestContext.CancellationToken);
        Assert.AreEqual(ResourceManifestCatalogContract.CanonicalFormat, result.CanonicalFormat);
        Assert.AreEqual("ExampleFamily", result.Manifest.GetProperty("kind").GetString());
        Assert.AreEqual(index.Pin, result.Catalog);
        CollectionAssert.AreEqual(new[] { IndexPath, IndexPath, "distributions/" + ManifestPath }, fixture.ReadPaths.ToArray());
    }

    [TestMethod]
    public async Task QualifiedReferenceRejectsWrongProvidersAndCoordinatesBeforeContentRead()
    {
        var fixture = new Fixture(new ExampleDefinitionValidator());
        var token = TestContext.CancellationToken;
        var index = await fixture.Catalog.BrowseAsync(token);
        var reference = new ResourceCatalogReference(index.Pin.Identity, Example);
        foreach (var (candidate, digest, failure) in new[]
        {
            (reference with { Catalog = index.Pin.Identity with { Provider = "pack.publisher.example" } }, index.Pin.IndexDigest, "manifest_catalog_pin_mismatch"),
            (reference with { Catalog = index.Pin.Identity with { Name = "other" } }, index.Pin.IndexDigest, "manifest_catalog_pin_mismatch"),
            (reference, index.Entries.Single().ContentDigest, "manifest_catalog_pin_mismatch"),
            (reference with { Manifest = Example with { Kind = "OtherKind" } }, index.Pin.IndexDigest, "manifest_version_missing"),
            (reference with { Manifest = Example with { Namespace = new("other") } }, index.Pin.IndexDigest, "manifest_version_missing"),
            (reference with { Manifest = Example with { Name = "other" } }, index.Pin.IndexDigest, "manifest_version_missing"),
            (reference with { Manifest = Example with { Version = "2.0.1" } }, index.Pin.IndexDigest, "manifest_version_missing"),
            (reference with { Manifest = Example with { Locale = "fr-FR" } }, index.Pin.IndexDigest, "manifest_version_missing")
        })
        {
            var error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() => fixture.Catalog.GetAsync(candidate, digest, token));
            Assert.AreEqual(failure, error.Issues.Single().Code);
        }
        Assert.IsTrue(fixture.ReadPaths.All(path => path == IndexPath));

        var resolved = await fixture.Catalog.GetAsync(reference, index.Pin.IndexDigest, token);
        Assert.AreEqual(reference.Catalog, resolved.Catalog.Identity);
        Assert.AreEqual(reference.Manifest, resolved.Entry.Identity);
        Assert.AreEqual(index.Entries.Single().ContentDigest, resolved.Entry.ContentDigest);
        Assert.AreEqual(index.Entries.Single().CanonicalDigest, resolved.Entry.CanonicalDigest);
    }

    [TestMethod]
    public async Task SameVersionSubstitutionFailsForChangedIndexOrBytes()
    {
        var fixture = new Fixture();
        var old = await fixture.Catalog.BrowseAsync(TestContext.CancellationToken);
        var changed = Manifest.Replace("3.00", "4", StringComparison.Ordinal);
        fixture.Content = Encoding.UTF8.GetBytes(changed);
        var error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(
            () => fixture.Catalog.GetAsync(old.Pin, Example, TestContext.CancellationToken));
        Assert.AreEqual("manifest_content_mismatch", error.Issues.Single().Code);

        fixture.Index = Index(Entry(changed));
        var next = await fixture.Catalog.BrowseAsync(TestContext.CancellationToken);
        error = Assert.ThrowsExactly<ResourceValidationException>(() => ResourceManifestCatalogReader.ValidateRevision(old, next));
        Assert.AreEqual("manifest_version_conflict", error.Issues.Single().Code);
        error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(
            () => fixture.Catalog.GetAsync(old.Pin, Example, TestContext.CancellationToken));
        Assert.AreEqual("manifest_catalog_pin_mismatch", error.Issues.Single().Code);

        var nextVersion = Example with { Version = "2.1.0" };
        fixture.Index = Index(Entry(Manifest), Entry(changed) with { Identity = nextVersion, Path = "families/two.json" });
        var compatible = await fixture.Catalog.BrowseAsync(TestContext.CancellationToken);
        ResourceManifestCatalogReader.ValidateRevision(old, compatible);
        Assert.HasCount(2, compatible.Entries);
    }

    [TestMethod]
    public async Task MissingLocaleOrVersionDoesNotFallBackOrReadManifest()
    {
        var fixture = new Fixture();
        var index = await fixture.Catalog.BrowseAsync(TestContext.CancellationToken);
        foreach (var missing in new[] { Example with { Locale = "fr-FR" }, Example with { Version = "3.0.0" } })
        {
            var failure = await Assert.ThrowsExactlyAsync<ResourceValidationException>(
                () => fixture.Catalog.GetAsync(index.Pin, missing, TestContext.CancellationToken));
            Assert.AreEqual("manifest_version_missing", failure.Issues.Single().Code);
        }
        Assert.IsTrue(fixture.ReadPaths.All(path => path == IndexPath));
    }

    [TestMethod]
    public async Task ExactReadRequiresARegisteredNativeDefinitionValidator()
    {
        var fixture = new Fixture();
        var index = await fixture.Catalog.BrowseAsync(TestContext.CancellationToken);
        Assert.AreEqual(Example, index.Entries.Single().Identity);
        CollectionAssert.AreEqual(new[] { IndexPath }, fixture.ReadPaths.ToArray());

        var error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(
            () => fixture.Catalog.GetAsync(index.Pin, Example, TestContext.CancellationToken));
        Assert.AreEqual("manifest_definition_schema_unavailable", error.Issues.Single().Code);
    }

    [TestMethod]
    public async Task PackOriginUsesTheSameExactReadContractWithoutGrantingAuthority()
    {
        var indexBytes = Index(Entry(Manifest));
        var archive = CreatePackArchive(indexBytes, Encoding.UTF8.GetBytes(Manifest));
        var archiveDigest = ResourceManifestCatalogReader.Digest(archive);
        var packaged = OpenPinnedPackArchive(archive, archiveDigest);
        var index = await packaged.BrowseAsync(TestContext.CancellationToken);
        Assert.AreEqual("pack.publisher.example", index.Pin.Identity.Provider);
        Assert.AreEqual(ResourceManifestCatalogReader.Digest(indexBytes), index.Pin.IndexDigest);
        var result = await packaged.GetAsync(index.Pin, Example, TestContext.CancellationToken);
        Assert.AreEqual(index.Pin, result.Catalog);
        foreach (var wrongPin in new[]
        {
            index.Pin with { Identity = index.Pin.Identity with { Provider = "local" } },
            index.Pin with { IndexDigest = ResourceManifestCatalogReader.Digest("another index"u8) }
        })
        {
            var mismatch = await Assert.ThrowsExactlyAsync<ResourceValidationException>(
                () => packaged.GetAsync(wrongPin, Example, TestContext.CancellationToken));
            Assert.AreEqual("manifest_catalog_pin_mismatch", mismatch.Issues.Single().Code);
        }
        Assert.IsFalse(result.Manifest.TryGetProperty("governance", out _));

        var changedManifest = Manifest.Replace("3.00", "4", StringComparison.Ordinal);
        var changedArchive = CreatePackArchive(indexBytes, Encoding.UTF8.GetBytes(changedManifest));
        Assert.ThrowsExactly<InvalidDataException>(() => OpenPinnedPackArchive(changedArchive, archiveDigest));

        var independentlyPinnedArchive = OpenPinnedPackArchive(changedArchive, ResourceManifestCatalogReader.Digest(changedArchive));
        var error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(
            () => independentlyPinnedArchive.GetAsync(index.Pin, Example, TestContext.CancellationToken));
        Assert.AreEqual("manifest_content_mismatch", error.Issues.Single().Code);
    }

    [TestMethod]
    public void DigestNormalizesObjectOrderAndNumbersAndRetainsNullAndArrayOrder()
    {
        using var a = JsonDocument.Parse("""{"array":[1.00,-0,12e+3],"a":null}""");
        using var b = JsonDocument.Parse("""{"a":null,"array":[1,0,12000]}""");
        using var withoutNull = JsonDocument.Parse("""{"array":[1,0,12000]}""");
        using var swapped = JsonDocument.Parse("""{"a":null,"array":[0,1,12000]}""");
        var first = ResourceManifestCatalogReader.CanonicalDigest(a.RootElement);
        Assert.AreEqual(first, ResourceManifestCatalogReader.CanonicalDigest(b.RootElement));
        Assert.AreNotEqual(first, ResourceManifestCatalogReader.CanonicalDigest(withoutNull.RootElement));
        Assert.AreNotEqual(first, ResourceManifestCatalogReader.CanonicalDigest(swapped.RootElement));
    }

    [TestMethod]
    public void IndexRejectsConflictingExactIdentitiesAndExcessiveEntriesBeforeReads()
    {
        var reader = new ResourceManifestCatalogReader();
        var duplicate = Assert.ThrowsExactly<ResourceValidationException>(
            () => reader.ReadIndex(Index(Entry(Manifest), Entry(Manifest) with { Path = "other.json" }), IndexPath, "local"));
        Assert.AreEqual("manifest_version_conflict", duplicate.Issues.Single().Code);
        var oversized = Enumerable.Range(0, ResourceManifestCatalogContract.MaximumEntries + 1)
            .Select(i => Entry(Manifest) with { Identity = Example with { Name = $"manifest-{i}" }, Path = $"manifest-{i}.json" })
            .ToArray();
        var limit = Assert.ThrowsExactly<ResourceValidationException>(() => reader.ReadIndex(Index(oversized), IndexPath, "local"));
        Assert.AreEqual("manifest_catalog_entry_limit", limit.Issues.Single().Code);
    }

    [TestMethod]
    [DataRow("../manifest.yaml")]
    [DataRow("C:/manifest.yaml")]
    [DataRow("nested/AUX.json")]
    [DataRow("nested\\manifest.yaml")]
    [DataRow("nested /manifest.yaml")]
    public void IndexRefusesUnsafePaths(string path)
    {
        var reader = new ResourceManifestCatalogReader();
        var failure = Assert.ThrowsExactly<ResourceValidationException>(
            () => reader.ReadIndex(Index(Entry(Manifest) with { Path = path }), IndexPath, "local"));
        Assert.AreEqual("manifest_catalog_path_invalid", failure.Issues.Single().Code);
    }

    [TestMethod]
    public async Task NativeEnvelopeRejectsDuplicateKeysAndFamilyValidatorRejectsBadDefinition()
    {
        var fixture = new Fixture(new ExampleDefinitionValidator());
        var malformed = Manifest.Replace("\"values\":[", "\"values\":null,\"values\":[", StringComparison.Ordinal);
        fixture.Index = Index(Entry(Manifest) with { ContentDigest = ResourceManifestCatalogReader.Digest(Encoding.UTF8.GetBytes(malformed)) });
        fixture.Content = Encoding.UTF8.GetBytes(malformed);
        var index = await fixture.Catalog.BrowseAsync(TestContext.CancellationToken);
        var error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(
            () => fixture.Catalog.GetAsync(index.Pin, Example, TestContext.CancellationToken));
        Assert.AreEqual("manifest_document_invalid", error.Issues.Single().Code);

        var wrongDefinition = Manifest.Replace("\"values\":[true,null,3.00]", "\"values\":false", StringComparison.Ordinal);
        fixture.Index = Index(Entry(wrongDefinition));
        fixture.Content = Encoding.UTF8.GetBytes(wrongDefinition);
        index = await fixture.Catalog.BrowseAsync(TestContext.CancellationToken);
        error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(
            () => fixture.Catalog.GetAsync(index.Pin, Example, TestContext.CancellationToken));
        Assert.AreEqual("example_values_invalid", error.Issues.Single().Code);
    }

    private static ResourceManifestCatalogEntry Entry(string manifest)
    {
        using var document = JsonDocument.Parse(manifest);
        return new()
        {
            Identity = Example,
            Path = ManifestPath,
            ContentDigest = ResourceManifestCatalogReader.Digest(Encoding.UTF8.GetBytes(manifest)),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(document.RootElement),
            MinimumAgentstrationVersion = "1.0",
            RequiredCapabilities = ["queries", "documents"],
            ManagementIntent = ResourceManifestManagementIntent.ExtensionManaged
        };
    }

    private static byte[] Index(params ResourceManifestCatalogEntry[] entries) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        apiVersion = ResourceApiVersions.CoreV1,
        kind = ResourceManifestCatalogContract.Kind,
        metadata = new { name = "fixture" },
        definition = new { entries }
    }, JsonOptions);

    private static byte[] CreatePackArchive(byte[] index, byte[] manifest)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("pack.yaml", """
                apiVersion: agentstration.io/v1
                kind: Pack
                metadata: { publisher: publisher, name: example, version: 1.0.0 }
                definition:
                  resources: [distributions/families/one.json]
                """u8);
            Write(IndexPath, index);
            Write("distributions/" + ManifestPath, manifest);

            void Write(string path, ReadOnlySpan<byte> content)
            {
                using var output = zip.CreateEntry(path).Open();
                output.Write(content);
            }
        }
        return buffer.ToArray();
    }

    private static IResourceManifestCatalog OpenPinnedPackArchive(byte[] archive, string expectedDigest)
    {
        if (ResourceManifestCatalogReader.Digest(archive) != expectedDigest)
            throw new InvalidDataException("The Pack archive no longer matches its pin.");
        return new ResourceManifestCatalog(new([new ExampleDefinitionValidator()]), "pack.publisher.example", IndexPath, ReadEntryAsync);

        async Task<byte[]> ReadEntryAsync(string path, int maximumBytes, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream(archive, writable: false);
            using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);
            var entry = zip.GetEntry(path) ?? throw new InvalidDataException($"Missing archive entry '{path}'.");
            if (entry.Length > maximumBytes) throw new InvalidDataException($"Archive entry '{path}' exceeds its byte limit.");
            await using var input = entry.Open();
            using var result = new MemoryStream();
            await input.CopyToAsync(result, cancellationToken);
            return result.ToArray();
        }
    }

    private sealed class Fixture(params IResourceManifestDefinitionValidator[] validators)
    {
        public byte[] Index { get; set; } = ResourceManifestCatalogTests.Index(Entry(Manifest));
        public byte[] Content { get; set; } = Encoding.UTF8.GetBytes(Manifest);
        public List<string> ReadPaths { get; } = [];
        public IResourceManifestCatalog Catalog => new ResourceManifestCatalog(new(validators), "local", IndexPath, ReadBytes);

        private Task<byte[]> ReadBytes(string path, int maximumBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadPaths.Add(path);
            return Task.FromResult(path == IndexPath ? Index : Content);
        }
    }

    private sealed class ExampleDefinitionValidator : IResourceManifestDefinitionValidator
    {
        public string Kind => "ExampleFamily";

        public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition) =>
            definition.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array
                ? []
                : [new("example_values_invalid", "The values property must be an array.")];
    }

    public TestContext TestContext { get; set; } = null!;
}
