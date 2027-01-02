using System.Net;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;

namespace Agentstration.Extensions.OpenDal.Tests;

public sealed partial class OpenDalMcpTests
{
    [TestMethod]
    public async Task HostedCataloguePinsTheThreeNativeTypesToTheAuthenticatedRuntimeContracts()
    {
        var cancellationToken = TestContext.CancellationToken;
        using var anonymous = factory.CreateClient();
        using var denied = await anonymous.GetAsync(AepDeclarativeCatalogueProtocol.Path, cancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var http = factory.Authenticated();
        var client = new AepClient(http, new StaticAepAccessTokenProvider(Credential), expectedExtensionId: OpenDalStorageTypes.ExtensionId);
        var technical = await client.DiscoverAsync(cancellationToken);
        Assert.IsEmpty(AepStorageDescriptorValidator.Validate(technical));
        Assert.AreEqual(AepProtocol.BoundValuesCapabilityVersion, technical.Capabilities[AepCapabilityNames.BoundValues].Version);
        Assert.AreEqual(AepProtocol.SecretAccessVersion, technical.Capabilities[AepCapabilityNames.SecretAccess].Version);
        Assert.AreEqual("/mcp", technical.Mcp!.Servers.Single(server => server.Id == "content").Endpoint);

        var inventory = await client.GetDeclarativeCataloguesAsync(cancellationToken);
        Assert.IsNotNull(inventory);
        Assert.AreEqual(technical.Extension.Version, inventory.ExtensionVersion);
        var release = inventory.Catalogues.Single(value => value.Version == "1.0.0");
        Assert.HasCount(2, inventory.Catalogues.Single(value => value.Version == "1.1.0").Profiles);
        Assert.AreEqual("opendal", release.Namespace);
        Assert.AreEqual("1.0.0", release.Version);
        Assert.HasCount(4, release.ManifestFiles);
        Assert.IsNotNull(release.ManifestIndex);

        var reader = new ResourceManifestCatalogReader([new StorageTypeManifestDefinitionValidator()]);
        var catalogue = new ResourceManifestCatalog(reader, $"aep.{OpenDalStorageTypes.ExtensionId}", release.ManifestIndex.Path,
            (path, _, token) => client.ReadDeclarativeManifestFileAsync(release,
                release.ManifestFiles.Single(file => file.Path == path), token));
        var index = await catalogue.BrowseAsync(cancellationToken);
        Assert.AreEqual("opendal", index.Pin.Identity.Name);
        Assert.AreEqual(release.ManifestIndex.Digest, index.Pin.IndexDigest);
        CollectionAssert.AreEquivalent(new[] { "opendal.fs", "opendal.s3", "opendal.azblob" },
            index.Entries.Select(entry => entry.Identity.Name).ToArray());
        var contributions = technical.Contributions.StorageTypes!;
        Assert.HasCount(3, contributions);

        foreach (var entry in index.Entries)
        {
            Assert.AreEqual(StorageResourceKinds.StorageType, entry.Identity.Kind);
            Assert.AreEqual(OpenDalStorageTypes.ExtensionId, entry.Identity.Namespace.Value);
            Assert.AreEqual(OpenDalStorageTypes.Version, entry.Identity.Version);
            Assert.AreEqual("neutral", entry.Identity.Locale);
            Assert.AreEqual(ResourceManifestManagementIntent.ExtensionManaged, entry.ManagementIntent);
            var unit = await catalogue.GetAsync(index.Pin, entry.Identity, cancellationToken);
            Assert.IsEmpty(unit.BindingUses);
            var definition = ResourceManifestSerializer.FromJsonStrict<StorageTypeProperties>(
                unit.Manifest.GetProperty("definition").GetRawText());
            AssertStorageTypeContract(contributions.Single(contribution => contribution.Id == entry.Identity.Name), definition);
        }

        var profile = release.Profiles.Single();
        Assert.AreEqual("opendal-types", profile.Name);
        Assert.AreEqual("1.0.0", profile.Version);
        Assert.AreEqual("neutral", profile.Locale);
        var profileFile = profile.Files.Single();
        var document = ResourceManifestCatalogReader.ReadIndexDocument(
            await client.ReadDeclarativeProfileFileAsync(release, profile, profileFile, cancellationToken), profileFile.Path);
        Assert.AreEqual(profile.Name, document.GetProperty("metadata").GetProperty("name").GetString());
        var profileDefinition = document.GetProperty("definition");
        Assert.AreEqual("instance", profileDefinition.GetProperty("targetScope").GetString());
        var roots = profileDefinition.GetProperty("unitRoots").EnumerateArray().Select(root => root.GetProperty("pin")).ToArray();
        Assert.HasCount(index.Entries.Count, roots);
        foreach (var entry in index.Entries)
        {
            var pin = roots.Single(root => root.GetProperty("reference").GetProperty("manifest").GetProperty("name").GetString() == entry.Identity.Name);
            var reference = ResourceManifestSerializer.FromJsonStrict<ResourceCatalogReference>(pin.GetProperty("reference").GetRawText());
            Assert.AreEqual(index.Pin.Identity, reference.Catalog);
            Assert.AreEqual(entry.Identity, reference.Manifest);
            Assert.AreEqual(index.Pin.IndexDigest, pin.GetProperty("indexDigest").GetString());
            Assert.AreEqual(entry.ContentDigest, pin.GetProperty("contentDigest").GetString());
            Assert.AreEqual(entry.CanonicalDigest, pin.GetProperty("canonicalDigest").GetString());
        }
    }

    private static void AssertStorageTypeContract(AepStorageTypeContribution contribution, StorageTypeProperties definition)
    {
        Assert.AreEqual(contribution.DisplayName, definition.DisplayName);
        Assert.AreEqual(contribution.Description, definition.Description);
        Assert.AreEqual(contribution.PreferredVersion, definition.PreferredVersion);
        var expected = contribution.Versions.Single();
        var actual = definition.Versions.Single();
        Assert.AreEqual(expected.Version, actual.Version);
        Assert.AreEqual(expected.Deprecated, actual.Deprecated);
        Assert.AreEqual(expected.SchemaDigest, actual.SchemaDigest);
        Assert.AreEqual(expected.EnvelopeSchemaDigest, actual.EnvelopeSchemaDigest);
        Assert.AreEqual(expected.SchemaDigest, StorageDigests.Schema(actual.ConfigurationSchema));
        Assert.AreEqual(expected.EnvelopeSchemaDigest, StorageDigests.Schema(actual.EnvelopeSchema));
        Assert.IsTrue(JsonElement.DeepEquals(expected.ConfigurationSchema, actual.ConfigurationSchema));
        Assert.IsTrue(JsonElement.DeepEquals(expected.EnvelopeSchema, actual.EnvelopeSchema));
        Assert.AreEqual(expected.RequiresConnectedService, actual.RequiresConnectedService);
        CollectionAssert.AreEqual(
            expected.Requirements.Select(requirement => (requirement.Id, requirement.Required, requirement.Type.ToString(), requirement.Protection.ToString(), requirement.Format)).ToArray(),
            actual.Requirements.Select(requirement => (requirement.Id, requirement.Required, requirement.Type.ToString(), requirement.Protection.ToString(), requirement.Format)).ToArray());
        var protectedValues = contribution.Id switch
        {
            "opendal.s3" => new[] { "secret-key" },
            "opendal.azblob" => new[] { "account-key" },
            _ => Array.Empty<string>()
        };
        CollectionAssert.AreEqual(protectedValues, actual.Requirements
            .Where(requirement => requirement.Protection == ConnectedServiceValueProtection.Secured)
            .Select(requirement => requirement.Id).ToArray());
        Assert.IsTrue(JsonElement.DeepEquals(
            JsonSerializer.SerializeToElement(expected.Capabilities, AepProtocol.JsonOptions),
            JsonSerializer.SerializeToElement(actual.Capabilities, AepProtocol.JsonOptions)));
        Assert.AreEqual(new StorageLimits(expected.Limits.MaximumPageSize, expected.Limits.MaximumReadBytes, expected.Limits.MaximumWriteBytes), actual.Limits);
        Assert.IsNull(actual.Contribution);
        Assert.IsNotNull(expected.Asc);
        Assert.AreEqual(new StorageAscBindingDescriptor(expected.Asc.Profile, expected.Asc.McpServer, expected.Asc.ToolPrefix,
            expected.Asc.ProviderId, expected.Asc.ProviderVersion, expected.Asc.BindingPath)
        {
            Contract = expected.Asc.Contract,
            Revision = expected.Asc.Revision,
            McpProtocolVersion = expected.Asc.McpProtocolVersion
        }, actual.Asc);
    }

    public TestContext TestContext { get; set; } = null!;
}
