using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class StoreProfileManifestDefinitionTests
{
    [TestMethod]
    public void HindsightCatalogueLoadsTheNativeStoreProfileDraft()
    {
        var unit = Read(File.ReadAllBytes(FixturePath));
        Assert.AreEqual(ResourceManifestManagementIntent.Editable, unit.Entry.ManagementIntent);
        var definition = unit.Manifest.GetProperty("definition");
        Assert.AreEqual("hindsight-bank-memory", definition.GetProperty("storeType").GetString());
        Assert.AreEqual("1.0.0", definition.GetProperty("storeTypeVersion").GetString());
        Assert.AreEqual("hindsight-development", definition.GetProperty("storage").GetProperty("name").GetString());
        Assert.IsFalse(definition.TryGetProperty("publish", out _));
    }

    [TestMethod]
    [DataRow("publish", "bootstrap_store_profile_publication_requires_separate_action")]
    [DataRow("duplicate", "store_profile_invalid")]
    [DataRow("dangling protocol", "store_profile_invalid")]
    [DataRow("bad storage address", "store_profile_definition_invalid")]
    [DataRow("forged publication uid", "store_profile_definition_invalid")]
    public void CatalogueRefusesInvalidOrEffectfulStoreProfiles(string change, string code)
    {
        var manifest = JsonNode.Parse(File.ReadAllBytes(FixturePath))!.AsObject();
        var definition = manifest["definition"]!.AsObject();
        switch (change)
        {
            case "publish": definition["publish"] = "1.0.0"; break;
            case "duplicate": definition["operations"]!.AsArray().Add(definition["operations"]![0]!.DeepClone()); break;
            case "dangling protocol": definition["operations"]![0]!.AsObject().Remove("profileVersion"); break;
            case "bad storage address": definition["storage"]!["name"] = ""; break;
            case "forged publication uid": definition["publicationUid"] = "1cbe77a3-3dc2-407f-819b-29ba1dca049c"; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }

        var exception = Assert.ThrowsExactly<ResourceValidationException>(() => Read(JsonSerializer.SerializeToUtf8Bytes(manifest)));
        Assert.AreEqual(code, exception.Issues.Single().Code);
    }

    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "HindsightCatalogue", "store-profile.json");

    private static CatalogResourceManifest Read(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var reader = new ResourceManifestCatalogReader([new StoreProfileManifestDefinitionValidator()]);
        return reader.ReadManifest(new(new("fixture", "hindsight"), ResourceManifestCatalogReader.Digest("catalogue"u8)), new()
        {
            Identity = new(StoreProfileKinds.Definition, ResourceNamespace.Default, "hindsight-memory", "1.0.0"),
            Path = "manifests/store-profile.json",
            ManagementIntent = ResourceManifestManagementIntent.Editable,
            ContentDigest = ResourceManifestCatalogReader.Digest(bytes),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(document.RootElement)
        }, bytes);
    }
}
