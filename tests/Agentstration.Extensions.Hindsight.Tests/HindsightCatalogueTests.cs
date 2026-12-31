using System.Net;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Agentstration.Extensions.Hindsight.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class HindsightCatalogueTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task HostedCatalogueOffersTheExactNativeTypeContracts(bool reflectEnabled, bool retainEnabled)
    {
        var credentials = AepStaticBearerCredentials.Generate("catalogue-test");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration["Aep:EnrollmentMode"] = nameof(AepEnrollmentMode.Disabled);
        builder.Configuration["Hindsight:AllowedClients:0"] = credentials.ClientId;
        builder.Configuration["Hindsight:AllowedHosts:0"] = "hindsight.example.test";
        builder.Configuration["Hindsight:BankIdentityKey"] = Convert.ToBase64String(new byte[32]);
        builder.Configuration["Hindsight:ReflectEnabled"] = reflectEnabled.ToString();
        builder.Configuration["Hindsight:RetainEnabled"] = retainEnabled.ToString();
        builder.Services.AddAepStaticBearerAuthentication(options => options.AddToken(credentials.TokenId, credentials.ClientId, credentials.AccessToken));
        await using var application = HindsightProgram.BuildApplication(builder);
        var cancellationToken = TestContext.CancellationToken;
        await application.StartAsync(cancellationToken);

        using var http = application.GetTestClient();
        using var anonymous = await http.GetAsync(AepDeclarativeCatalogueProtocol.Path, cancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var client = new AepClient(http, new StaticAepAccessTokenProvider(credentials.AccessToken), expectedExtensionId: HindsightContracts.Id);
        var technical = await client.DiscoverAsync(cancellationToken);
        var expected = HindsightContracts.CreateManifest(reflectEnabled, retainEnabled);
        CollectionAssert.AreEqual(expected.Contributions.Tools!.Select(tool => tool.Id).ToArray(),
            technical.Contributions.Tools!.Select(tool => tool.Id).ToArray());
        CollectionAssert.AreEqual(expected.Contributions.StoreTypes!.Select(type => AepStoreTypeProtocol.Digest(type.Versions.Single())).ToArray(),
            technical.Contributions.StoreTypes!.Select(type => AepStoreTypeProtocol.Digest(type.Versions.Single())).ToArray());

        var inventory = await client.GetDeclarativeCataloguesAsync(cancellationToken);
        Assert.IsNotNull(inventory);
        Assert.AreEqual(technical.Extension.Version, inventory.ExtensionVersion);
        CollectionAssert.AreEquivalent(retainEnabled ? new[] { "1.0.0", "1.1.0", "1.2.0" } : ["1.0.0", "1.1.0"],
            inventory.Catalogues.Select(catalogue => catalogue.Version).ToArray());
        var release = inventory.Catalogues.Single(catalogue => catalogue.Version == "1.0.0");
        Assert.AreEqual("hindsight", release.Namespace);
        Assert.AreEqual("1.0.0", release.Version);
        var indexPin = release.ManifestIndex;
        Assert.IsNotNull(indexPin);

        var reader = new ResourceManifestCatalogReader([new ConnectedServiceTypeManifestDefinitionValidator(), new StorageTypeManifestDefinitionValidator()]);
        var index = reader.ReadIndex(await client.ReadDeclarativeManifestFileAsync(release, indexPin, cancellationToken), indexPin.Path, $"aep.{HindsightContracts.Id}");
        Assert.AreEqual(release.Namespace, index.Pin.Identity.Name);
        Assert.AreEqual(indexPin.Digest, index.Pin.IndexDigest);
        Assert.HasCount(3, release.ManifestFiles);
        CollectionAssert.AreEquivalent(new[] { ConnectedServiceResourceKinds.ConnectedServiceType, StorageResourceKinds.StorageType },
            index.Entries.Select(entry => entry.Identity.Kind).ToArray());

        foreach (var entry in index.Entries)
        {
            Assert.AreEqual(ResourceManifestManagementIntent.ExtensionManaged, entry.ManagementIntent);
            Assert.AreEqual(HindsightContracts.Id, entry.Identity.Namespace.Value);
            Assert.AreEqual("hindsight", entry.Identity.Name);
            Assert.AreEqual(HindsightContracts.ContributionVersion, entry.Identity.Version);
            Assert.AreEqual("neutral", entry.Identity.Locale);
            var file = release.ManifestFiles.Single(file => file.Path == entry.Path);
            Assert.AreEqual(entry.ContentDigest, file.Digest);
            var unit = reader.ReadManifest(index.Pin, entry, await client.ReadDeclarativeManifestFileAsync(release, file, cancellationToken));
            VerifyTechnicalContract(entry.Identity.Kind, unit.Manifest.GetProperty("definition"), technical.Contributions);
        }

        await VerifyProfileAsync(client, release, index, "hindsight-types", cancellationToken);
        foreach (var consumers in inventory.Catalogues.Where(catalogue => catalogue.Version != "1.0.0"))
            await VerifyConsumerReleaseAsync(client, consumers, index, cancellationToken);
    }

    public TestContext TestContext { get; set; } = null!;

    private static async Task VerifyConsumerReleaseAsync(AepClient client, AepDeclarativeCatalogueRelease release,
        ResourceManifestCatalogIndex typesIndex, CancellationToken cancellationToken)
    {
        var indexPin = release.ManifestIndex;
        Assert.IsNotNull(indexPin);
        var reader = new ResourceManifestCatalogReader([new ConnectedServiceTypeManifestDefinitionValidator(), new StorageTypeManifestDefinitionValidator(),
            new ConnectedServiceManifestDefinitionValidator(), new StorageManifestDefinitionValidator()]);
        var index = reader.ReadIndex(await client.ReadDeclarativeManifestFileAsync(release, indexPin, cancellationToken), indexPin.Path, typesIndex.Pin.Identity.Provider);
        var memory = release.Version == "1.2.0";
        Assert.HasCount(memory ? 5 : 4, index.Entries);
        Assert.HasCount(index.Entries.Count + 1, release.ManifestFiles);
        foreach (var old in typesIndex.Entries)
        {
            var entry = index.Entries.Single(candidate => candidate.Identity == old.Identity);
            Assert.AreEqual(old.ContentDigest, entry.ContentDigest);
            Assert.AreEqual(old.CanonicalDigest, entry.CanonicalDigest);
        }

        var units = new Dictionary<string, CatalogResourceManifest>(StringComparer.Ordinal);
        foreach (var entry in index.Entries)
        {
            var file = release.ManifestFiles.Single(file => file.Path == entry.Path);
            var bytes = await client.ReadDeclarativeManifestFileAsync(release, file, cancellationToken);
            Assert.AreEqual(entry.ContentDigest, file.Digest);
            if (entry.Identity.Kind == "StoreProfileDefinition")
            {
                using var draft = JsonDocument.Parse(bytes);
                Assert.AreEqual(entry.CanonicalDigest, ResourceManifestCatalogReader.CanonicalDigest(draft.RootElement));
                Assert.AreEqual("hindsight-memory", draft.RootElement.GetProperty("metadata").GetProperty("name").GetString());
                Assert.IsFalse(draft.RootElement.GetProperty("definition").TryGetProperty("publish", out _));
            }
            else units.Add(entry.Identity.Kind, reader.ReadManifest(index.Pin, entry, bytes));
        }

        var connection = units[ConnectedServiceResourceKinds.ConnectedService];
        var connectionType = ResourceManifestSerializer.FromJsonStrict<ConnectedServiceTypeProperties>(
            units[ConnectedServiceResourceKinds.ConnectedServiceType].Manifest.GetProperty("definition").GetRawText()).Versions.Single();
        Assert.AreEqual(ConnectedServiceTypeResourceGraphFamily.PortablePin(connectionType), ResourceGraphNativeReference.ReadPortableType(
            connection.Manifest.GetProperty("definition").GetProperty("type"), ConnectedServiceResourceKinds.ConnectedServiceType)!.TypePin);
        CollectionAssert.AreEquivalent(new[] { ("endpoint", ResourceManifestBindingKind.Text), ("token", ResourceManifestBindingKind.SecretReference) },
            connection.BindingUses.Select(use => (use.Slot.Name, use.Slot.Kind)).ToArray());
        Assert.IsTrue(connection.BindingUses.All(use => use.Slot.Required && use.Slot.Default is null));

        var storage = units[StorageResourceKinds.Storage].Manifest.GetProperty("definition");
        var storageType = ResourceManifestSerializer.FromJsonStrict<StorageTypeProperties>(
            units[StorageResourceKinds.StorageType].Manifest.GetProperty("definition").GetRawText()).Versions.Single();
        Assert.AreEqual(StorageTypeResourceGraphFamily.PortablePin(storageType), ResourceGraphNativeReference.ReadPortableType(
            storage.GetProperty("type"), StorageResourceKinds.StorageType)!.TypePin);
        Assert.AreEqual(connection.Entry.Identity.Name, ResourceGraphNativeReference.ReadPortableResource(
            storage.GetProperty("connectedService"), ConnectedServiceResourceKinds.ConnectedService)!.Resource.Name);
        await VerifyProfileAsync(client, release, index, memory ? "hindsight-memory" : "hindsight-connection", cancellationToken);
    }

    private static async Task VerifyProfileAsync(AepClient client, AepDeclarativeCatalogueRelease release,
        ResourceManifestCatalogIndex index, string name, CancellationToken cancellationToken)
    {
        var profile = release.Profiles.Single();
        Assert.AreEqual(name, profile.Name);
        Assert.AreEqual("1.0.0", profile.Version);
        Assert.AreEqual("neutral", profile.Locale);
        var descriptor = profile.Files.Single();
        Assert.AreEqual("profile.yaml", descriptor.Path);
        var profileDocument = ResourceManifestCatalogReader.ReadIndexDocument(
            await client.ReadDeclarativeProfileFileAsync(release, profile, descriptor, cancellationToken), descriptor.Path);
        Assert.AreEqual(profile.Name, profileDocument.GetProperty("metadata").GetProperty("name").GetString());
        var profileDefinition = profileDocument.GetProperty("definition");
        Assert.AreEqual("instance", profileDefinition.GetProperty("targetScope").GetString());
        Assert.AreEqual(profile.Version, profileDefinition.GetProperty("version").GetString());
        var roots = profileDefinition.GetProperty("unitRoots").EnumerateArray().Select(root => root.GetProperty("pin")).ToArray();
        Assert.HasCount(index.Entries.Count, roots);
        foreach (var entry in index.Entries)
        {
            var pin = roots.Single(root => root.GetProperty("reference").GetProperty("manifest").GetProperty("kind").GetString() == entry.Identity.Kind);
            var reference = pin.GetProperty("reference");
            var manifest = reference.GetProperty("manifest");
            Assert.AreEqual(index.Pin.IndexDigest, pin.GetProperty("indexDigest").GetString());
            Assert.AreEqual(entry.ContentDigest, pin.GetProperty("contentDigest").GetString());
            Assert.AreEqual(entry.CanonicalDigest, pin.GetProperty("canonicalDigest").GetString());
            Assert.AreEqual(index.Pin.Identity.Provider, reference.GetProperty("catalog").GetProperty("provider").GetString());
            Assert.AreEqual(index.Pin.Identity.Name, reference.GetProperty("catalog").GetProperty("name").GetString());
            Assert.AreEqual(entry.Identity.Namespace.Value, manifest.GetProperty("namespace").GetString());
            Assert.AreEqual(entry.Identity.Name, manifest.GetProperty("name").GetString());
            Assert.AreEqual(entry.Identity.Version, manifest.GetProperty("version").GetString());
            Assert.AreEqual(entry.Identity.Locale, manifest.GetProperty("locale").GetString());
        }
    }

    private static void VerifyTechnicalContract(string kind, JsonElement definition, AepContributions published)
    {
        if (kind == ConnectedServiceResourceKinds.ConnectedServiceType)
        {
            var native = ResourceManifestSerializer.FromJsonStrict<ConnectedServiceTypeProperties>(definition.GetRawText());
            var source = published.ConnectedServiceTypes!.Single();
            var version = native.Versions.Single();
            var expected = source.Versions.Single();
            Assert.AreEqual(source.DisplayName, native.DisplayName);
            Assert.AreEqual(source.PreferredVersion, native.PreferredVersion);
            Assert.AreEqual(expected.Version, version.Version);
            Assert.AreEqual(expected.Deprecated, version.Deprecated);
            Assert.AreEqual(expected.SchemaDigest, version.SchemaDigest);
            Assert.IsTrue(JsonElement.DeepEquals(expected.Schema, version.Schema));
            CollectionAssert.AreEqual(expected.Inputs.Select(input => (input.Id, input.Required, input.Type.ToString(), input.Protection.ToString())).ToArray(),
                version.Inputs.Select(input => (input.Id, input.Required, input.Type.ToString(), input.Protection.ToString())).ToArray());
            CollectionAssert.AreEqual(expected.Exports.Select(export => (export.Id, export.SourceInputId, export.Type.ToString(), export.Protection.ToString())).ToArray(),
                version.Exports.Select(export => (export.Id, export.SourceInputId, export.Type.ToString(), export.Protection.ToString())).ToArray());
            return;
        }

        var storage = ResourceManifestSerializer.FromJsonStrict<StorageTypeProperties>(definition.GetRawText());
        var storageSource = published.StorageTypes!.Single();
        var actual = storage.Versions.Single();
        var storageVersion = storageSource.Versions.Single();
        Assert.AreEqual(storageSource.DisplayName, storage.DisplayName);
        Assert.AreEqual(storageSource.PreferredVersion, storage.PreferredVersion);
        Assert.AreEqual(storageVersion.Version, actual.Version);
        Assert.AreEqual(storageVersion.Deprecated, actual.Deprecated);
        Assert.AreEqual(storageVersion.SchemaDigest, actual.SchemaDigest);
        Assert.AreEqual(storageVersion.EnvelopeSchemaDigest, actual.EnvelopeSchemaDigest);
        Assert.IsTrue(JsonElement.DeepEquals(storageVersion.ConfigurationSchema, actual.ConfigurationSchema));
        Assert.IsTrue(JsonElement.DeepEquals(storageVersion.EnvelopeSchema, actual.EnvelopeSchema));
        Assert.AreEqual(storageVersion.RequiresConnectedService, actual.RequiresConnectedService);
        CollectionAssert.AreEqual(storageVersion.Requirements.Select(requirement => (requirement.Id, requirement.Required, requirement.Type.ToString(), requirement.Protection.ToString())).ToArray(),
            actual.Requirements.Select(requirement => (requirement.Id, requirement.Required, requirement.Type.ToString(), requirement.Protection.ToString())).ToArray());
        Assert.AreEqual(new StorageLimits(storageVersion.Limits.MaximumPageSize, storageVersion.Limits.MaximumReadBytes,
            storageVersion.Limits.MaximumWriteBytes), actual.Limits);
        Assert.AreEqual(new StorageCapabilities
        {
            List = storageVersion.Capabilities.List,
            Stat = storageVersion.Capabilities.Stat,
            Read = storageVersion.Capabilities.Read,
            Write = storageVersion.Capabilities.Write,
            Delete = storageVersion.Capabilities.Delete,
            StableVersions = storageVersion.Capabilities.StableVersions,
            DurableRetention = storageVersion.Capabilities.DurableRetention
        }, actual.Capabilities);
        Assert.IsNull(actual.Contribution);
        Assert.IsNull(actual.Asc);
    }
}
