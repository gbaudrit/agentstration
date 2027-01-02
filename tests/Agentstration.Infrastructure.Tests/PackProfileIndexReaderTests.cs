using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Moq;
using static Agentstration.TestFixtures.PackArchiveFixtures;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class PackProfileIndexReaderTests
{
    private const string AlphaDescriptor = "profiles/alpha/profile.yaml";
    private const string BetaDescriptor = "profiles/beta/profile.json";
    private const string ZetaResource = "resources/zeta.yaml";
    private const string AlphaResource = "resources/alpha.yaml";
    private const string Attachment = "docs/unclaimed.yaml";

    [TestMethod]
    public async Task IndexPinsIndependentProfilesAndOrderedClaimsWithAttachmentsRemainingInert()
    {
        var files = FixtureFiles();
        await using var zip = CreateZip(files);
        var archive = await new ZipPackArchiveReader().ReadAsync(zip, "distribution.zip", default);

        var index = archive.ProfileIndex;
        Assert.IsNotNull(index);
        Assert.AreEqual(new PackIdentity("fixture", "profile-pack"), index.Identity);
        Assert.AreEqual("1.0.0", index.Version);
        Assert.AreEqual(ResourceManifestCatalogReader.Digest(zip.ToArray()), index.ArchiveDigest);
        var alpha = index.Profiles[0];
        var beta = index.Profiles[1];
        Assert.AreEqual(new PackProfileIdentity(new("fixture.profiles"), "alpha", "2.0.0"), alpha.Identity);
        Assert.AreEqual(new PackProfileIdentity(new("fixture.profiles"), "beta", "1.1.0"), beta.Identity);
        Assert.AreEqual(new PackProfileFilePin(AlphaDescriptor, Digest(files[AlphaDescriptor])), alpha.Descriptor);
        Assert.AreEqual(new PackProfileFilePin(BetaDescriptor, Digest(files[BetaDescriptor])), beta.Descriptor);
        CollectionAssert.AreEqual(new[] { ZetaResource, AlphaResource }, alpha.Resources.Select(resource => resource.File.Path).ToArray());
        Assert.AreEqual(new ResourceAddress(ResourceNamespace.Default, "Parameter", "zeta"), alpha.Resources[0].Identity);
        Assert.AreEqual(Digest(files[ZetaResource]), alpha.Resources[0].File.ContentDigest);
        Assert.AreEqual(alpha.Resources[1], beta.Resources.Single());
        Assert.AreEqual("legacy.yaml", archive.Resources.Single().Path);
        var legacy = new PackManagementService(Mock.Of<IResourceStore>(), [], TimeProvider.System);
        var redirect = await Assert.ThrowsExactlyAsync<PackValidationException>(() => legacy.PreviewAsync(archive, [], default));
        Assert.AreEqual("pack_profile_bootstrap_approval_required", redirect.Code);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnAddressCanBeClaimedByMutuallyExclusiveFilesOnly(bool overlap)
    {
        var files = FixtureFiles();
        files[ZetaResource] = Resource("Parameter", "alpha");
        files[AlphaDescriptor] = JsonSerializer.Serialize(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = "BootstrapProfile",
            metadata = new { name = "alpha", @namespace = "fixture.profiles" },
            definition = new
            {
                version = "2.0.0",
                targetScope = "workspace",
                infrastructure = new
                {
                    variants = new[]
                    {
                        new { name = "ollama", resourceFiles = overlap ? new[] { ZetaResource, AlphaResource } : [ZetaResource], modelRoles = Array.Empty<object>() },
                        new { name = "foundry", resourceFiles = new[] { AlphaResource }, modelRoles = Array.Empty<object>() }
                    }
                }
            }
        });
        if (overlap)
        {
            var failure = await Assert.ThrowsExactlyAsync<PackValidationException>(() => ReadIndexAsync(files));
            Assert.AreEqual("pack_profile_claim_duplicate", failure.Code);
            return;
        }

        var index = await ReadIndexAsync(files);
        var alternatives = index.Profiles[0].Resources;
        CollectionAssert.AreEqual(new[] { ZetaResource, AlphaResource }, alternatives.Select(resource => resource.File.Path).ToArray());
        Assert.AreEqual(alternatives[0].Identity, alternatives[1].Identity);
    }

    [TestMethod]
    public async Task PriorVerifiedIndexRejectsArchiveDriftAndAllowsIndependentlyVersionedProfiles()
    {
        var files = FixtureFiles();
        await using var zip = CreateZip(files);
        var original = (await new ZipPackArchiveReader().ReadAsync(zip, "original.zip", default)).ProfileIndex!;
        zip.Position = 0;
        var sameBytes = (await new ZipPackArchiveReader().ReadAsync(zip, "another-name.zip", default)).ProfileIndex!;
        Assert.AreEqual(PackProfileVersionConflict.None, sameBytes.FindVersionConflict(original));

        files[Attachment] += " a changed attachment";
        Assert.AreEqual(PackProfileVersionConflict.PackArchive, (await ReadIndexAsync(files)).FindVersionConflict(original));

        var next = FixtureFiles(packVersion: "1.0.1");
        Assert.AreEqual(PackProfileVersionConflict.None, (await ReadIndexAsync(next)).FindVersionConflict(original));
        next[ZetaResource] += "\n";
        Assert.AreEqual(PackProfileVersionConflict.ProfileContent, (await ReadIndexAsync(next)).FindVersionConflict(original));

        var reordered = FixtureFiles(packVersion: "1.0.1", alphaResources: [AlphaResource, ZetaResource]);
        Assert.AreEqual(PackProfileVersionConflict.ProfileContent, (await ReadIndexAsync(reordered)).FindVersionConflict(original));

        var bumped = FixtureFiles(packVersion: "1.0.1", alphaVersion: "2.0.1");
        bumped[ZetaResource] += "\n";
        Assert.AreEqual(PackProfileVersionConflict.None, (await ReadIndexAsync(bumped)).FindVersionConflict(original));
    }

    [TestMethod]
    [DataRow("duplicate profile", "pack_profile_duplicate")]
    [DataRow("duplicate file", "pack_profile_claim_duplicate")]
    [DataRow("duplicate resource", "pack_profile_claim_duplicate")]
    [DataRow("missing file", "pack_profile_file_missing")]
    [DataRow("different path casing", "pack_profile_file_missing")]
    [DataRow("unsafe claim", "pack_profile_path_invalid")]
    [DataRow("other namespace", "pack_profile_identity_mismatch")]
    [DataRow("other profile version", "pack_profile_identity_mismatch")]
    [DataRow("nested installation", "pack_profile_resource_invalid")]
    [DataRow("authored governance", "pack_profile_document_invalid")]
    [DataRow("authored scope", "pack_profile_document_invalid")]
    [DataRow("unsupported target scope", "pack_profile_document_invalid")]
    [DataRow("claim count", "pack_profile_claim_limit")]
    public async Task RejectsInvalidProfileClaims(string invalid, string code)
    {
        var files = FixtureFiles();
        var manifest = JsonNode.Parse(files["pack.json"])!;
        var profiles = manifest["definition"]!["profiles"]!.AsArray();
        var alpha = profiles[0]!;
        var resources = alpha["resources"]!.AsArray();
        switch (invalid)
        {
            case "duplicate profile": profiles.Add(alpha.DeepClone()); break;
            case "duplicate file": resources.Add(ZetaResource); break;
            case "duplicate resource": files[ZetaResource] = files[AlphaResource]; break;
            case "missing file": files.Remove(ZetaResource); break;
            case "different path casing": resources[0] = "resources/Zeta.yaml"; break;
            case "unsafe claim": resources[0] = "../zeta.yaml"; break;
            case "other namespace": alpha["namespace"] = "fixture.other"; break;
            case "other profile version": alpha["version"] = "2.1.0"; break;
            case "nested installation": files[ZetaResource] = Resource(PackBootstrapKinds.PackInstallation, "nested"); break;
            case "authored governance": files[ZetaResource] += "\ngovernance: {}"; break;
            case "authored scope": files[ZetaResource] += "\nscopeRef: /instance"; break;
            case "unsupported target scope": files[AlphaDescriptor] = files[AlphaDescriptor].Replace("targetScope: workspace", "targetScope: '99'", StringComparison.Ordinal); break;
            case "claim count": alpha["resources"] = new JsonArray(Enumerable.Repeat(ZetaResource, 257).Select(path => (JsonNode?)JsonValue.Create(path)).ToArray()); break;
            default: throw new ArgumentOutOfRangeException(nameof(invalid));
        }
        files["pack.json"] = manifest.ToJsonString();

        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() => ReadIndexAsync(files));
        Assert.AreEqual(code, error.Code);
    }

    [TestMethod]
    public async Task ExpansionBudgetIncludesUnclaimedAttachments()
    {
        var files = FixtureFiles();
        var block = new string('a', 4 * 1024 * 1024);
        for (var index = 0; index < 5; index++) files[$"attachments/{index}.txt"] = block;

        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() => ReadIndexAsync(files));
        Assert.AreEqual("pack_archive_size_limit", error.Code);
    }

    [TestMethod]
    public async Task ReaderStopsAtTheCompressedByteBudgetBeforeParsing()
    {
        await using var input = new MemoryStream(new byte[18 * 1024 * 1024]);
        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            new ZipPackArchiveReader().ReadAsync(input, "oversized.zip", default));

        Assert.AreEqual("pack_archive_size_limit", error.Code);
        Assert.IsLessThan(input.Length, input.Position);
    }

    private static async Task<PackProfileIndex> ReadIndexAsync(Dictionary<string, string> files)
    {
        await using var zip = CreateZip(files);
        return (await new ZipPackArchiveReader().ReadAsync(zip, "fixture.zip", default)).ProfileIndex!;
    }

    private static Dictionary<string, string> FixtureFiles(string packVersion = "1.0.0", string alphaVersion = "2.0.0",
        string[]? alphaResources = null) => new()
        {
            ["pack.json"] = JsonSerializer.Serialize(new
            {
                apiVersion = ResourceApiVersions.CoreV1,
                kind = PackKinds.Pack,
                metadata = new { name = "profile-pack", publisher = "fixture", version = packVersion },
                definition = new
                {
                    resources = new[] { "legacy.yaml" },
                    profiles = new[]
                {
                    new { name = "alpha", @namespace = "fixture.profiles", version = alphaVersion, path = AlphaDescriptor, resources = alphaResources ?? [ZetaResource, AlphaResource] },
                    new { name = "beta", @namespace = "fixture.profiles", version = "1.1.0", path = BetaDescriptor, resources = new[] { AlphaResource } }
                }
                }
            }),
            [AlphaDescriptor] = $$"""
            apiVersion: agentstration.io/v1
            kind: BootstrapProfile
            metadata: { name: alpha, namespace: fixture.profiles }
            definition: { version: '{{alphaVersion}}', targetScope: workspace }
            """,
            [BetaDescriptor] = """
            {"apiVersion":"agentstration.io/v1","kind":"BootstrapProfile","metadata":{"name":"beta","namespace":"fixture.profiles"},"definition":{"version":"1.1.0","targetScope":"workspace"}}
            """,
            ["legacy.yaml"] = Resource("Parameter", "legacy"),
            [ZetaResource] = Resource("Parameter", "zeta"),
            [AlphaResource] = Resource("Parameter", "alpha"),
            [Attachment] = "This file is intentionally not a manifest"
        };

    private static string Digest(string text) => ResourceManifestCatalogReader.Digest(Encoding.UTF8.GetBytes(text));
}
