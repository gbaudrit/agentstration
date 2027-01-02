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
    [DataRow(false, true)]
    [DataRow(true, false)]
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
        var offers = new Dictionary<string, ExpectedOffer>(StringComparer.Ordinal)
        {
            ["1.0.0"] = new("hindsight-types"),
            ["1.1.0"] = new("hindsight-connection"),
            ["1.3.0"] = new("hindsight-recall", HindsightContracts.RecallStoreTypeId)
        };
        if (retainEnabled) offers.Add("1.2.0", new("hindsight-memory", HindsightContracts.MemoryStoreTypeId));
        if (reflectEnabled) offers.Add("1.4.0", new("hindsight-reflect", HindsightContracts.StoreTypeId));
        CollectionAssert.AreEquivalent(offers.Keys.Append("1.5.0").ToArray(), inventory.Catalogues.Select(catalogue => catalogue.Version).ToArray());
        var release = inventory.Catalogues.Single(catalogue => catalogue.Version == "1.0.0");
        Assert.AreEqual("hindsight", release.Namespace);
        Assert.AreEqual("1.0.0", release.Version);
        var indexPin = release.ManifestIndex;
        Assert.IsNotNull(indexPin);

        var reader = new ResourceManifestCatalogReader([new ConnectedServiceTypeManifestDefinitionValidator(), new StorageTypeManifestDefinitionValidator()]);
        var catalogue = OpenCatalogue(client, release, indexPin, reader, $"aep.{HindsightContracts.Id}");
        var index = await catalogue.BrowseAsync(cancellationToken);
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
            var unit = await catalogue.GetAsync(index.Pin, entry.Identity, cancellationToken);
            VerifyTechnicalContract(entry.Identity.Kind, unit.Manifest.GetProperty("definition"), technical.Contributions);
        }

        await VerifyProfileAsync(client, release, index, offers[release.Version].Profile, cancellationToken);
        var connection = inventory.Catalogues.Single(catalogue => catalogue.Version == "1.1.0");
        var connectionIndex = await VerifyConsumerReleaseAsync(client, connection, index, offers[connection.Version], technical.Contributions,
            cancellationToken);
        Assert.HasCount(2, inventory.Catalogues.Single(value => value.Version == "1.5.0").Profiles);
        foreach (var consumers in inventory.Catalogues.Where(catalogue => catalogue.Version is "1.2.0" or "1.3.0" or "1.4.0"))
            await VerifyConsumerReleaseAsync(client, consumers, connectionIndex, offers[consumers.Version], technical.Contributions, cancellationToken);
    }

    public TestContext TestContext { get; set; } = null!;

    private static async Task<ResourceManifestCatalogIndex> VerifyConsumerReleaseAsync(AepClient client, AepDeclarativeCatalogueRelease release,
        ResourceManifestCatalogIndex shared, ExpectedOffer offer, AepContributions published, CancellationToken cancellationToken)
    {
        var indexPin = release.ManifestIndex;
        Assert.IsNotNull(indexPin);
        var reader = new ResourceManifestCatalogReader([new ConnectedServiceTypeManifestDefinitionValidator(), new StorageTypeManifestDefinitionValidator(),
            new ConnectedServiceManifestDefinitionValidator(), new StorageManifestDefinitionValidator()]);
        var catalogue = OpenCatalogue(client, release, indexPin, reader, shared.Pin.Identity.Provider);
        var index = await catalogue.BrowseAsync(cancellationToken);
        Assert.HasCount(offer.StoreType is null ? 4 : 5, index.Entries);
        Assert.HasCount(index.Entries.Count + 1, release.ManifestFiles);
        foreach (var old in shared.Entries)
        {
            var entry = index.Entries.Single(candidate => candidate.Identity == old.Identity);
            Assert.AreEqual(old.ContentDigest, entry.ContentDigest);
            Assert.AreEqual(old.CanonicalDigest, entry.CanonicalDigest);
        }

        var units = new Dictionary<string, CatalogResourceManifest>(StringComparer.Ordinal);
        foreach (var entry in index.Entries)
        {
            if (entry.Identity.Kind == "StoreProfileDefinition")
            {
                var file = release.ManifestFiles.Single(file => file.Path == entry.Path);
                Assert.AreEqual(entry.ContentDigest, file.Digest);
                using var draft = JsonDocument.Parse(await client.ReadDeclarativeManifestFileAsync(release, file, cancellationToken));
                Assert.AreEqual(entry.CanonicalDigest, ResourceManifestCatalogReader.CanonicalDigest(draft.RootElement));
                VerifyDraft(entry, draft.RootElement, offer, published);
            }
            else units.Add(entry.Identity.Kind, await catalogue.GetAsync(index.Pin, entry.Identity, cancellationToken));
        }

        var connection = units[ConnectedServiceResourceKinds.ConnectedService];
        var connectionType = ResourceManifestSerializer.FromJsonStrict<ConnectedServiceTypeProperties>(
            units[ConnectedServiceResourceKinds.ConnectedServiceType].Manifest.GetProperty("definition").GetRawText()).Versions.Single();
        AssertTypeReference(connection.Manifest.GetProperty("definition").GetProperty("type"),
            units[ConnectedServiceResourceKinds.ConnectedServiceType].Entry.Identity, ConnectedServiceTypeResourceGraphFamily.PortablePin(connectionType));
        CollectionAssert.AreEquivalent(new[] { ("endpoint", ResourceManifestBindingKind.Text), ("token", ResourceManifestBindingKind.SecretReference) },
            connection.BindingUses.Select(use => (use.Slot.Name, use.Slot.Kind)).ToArray());
        Assert.IsTrue(connection.BindingUses.All(use => use.Slot.Required && use.Slot.Default is null));

        var storage = units[StorageResourceKinds.Storage].Manifest.GetProperty("definition");
        var storageType = ResourceManifestSerializer.FromJsonStrict<StorageTypeProperties>(
            units[StorageResourceKinds.StorageType].Manifest.GetProperty("definition").GetRawText()).Versions.Single();
        AssertTypeReference(storage.GetProperty("type"), units[StorageResourceKinds.StorageType].Entry.Identity,
            StorageTypeResourceGraphFamily.PortablePin(storageType));
        var service = ResourceGraphNativeReference.ReadPortableResource(storage.GetProperty("connectedService"), ConnectedServiceResourceKinds.ConnectedService);
        Assert.IsNotNull(service);
        Assert.AreEqual(connection.Entry.Identity.Name, service.Resource.Name);
        Assert.AreEqual(connection.Entry.Identity.Namespace, service.Resource.Namespace);
        Assert.IsTrue(service.InConsumerScope);
        Assert.IsNull(service.Resource.ScopeRef);
        await VerifyProfileAsync(client, release, index, offer.Profile, cancellationToken);
        return index;
    }

    private static ResourceManifestCatalog OpenCatalogue(AepClient client, AepDeclarativeCatalogueRelease release,
        AepCatalogueFilePin index, ResourceManifestCatalogReader reader, string provider) =>
        new(reader, provider, index.Path, (path, _, token) =>
            client.ReadDeclarativeManifestFileAsync(release, release.ManifestFiles.Single(file => file.Path == path), token));

    private static void AssertTypeReference(JsonElement type, ResourceManifestIdentity identity, ResourceGraphTypePin expected)
    {
        var reference = ResourceGraphNativeReference.ReadPortableType(type, identity.Kind);
        Assert.IsNotNull(reference);
        Assert.AreEqual(identity.Namespace, reference.Resource.Namespace);
        Assert.AreEqual(identity.Name, reference.Resource.Name);
        Assert.AreEqual(identity.Version, reference.Version);
        Assert.AreEqual(expected, reference.TypePin);
        Assert.IsTrue(reference.InConsumerScope);
        Assert.IsNull(reference.Resource.ScopeRef);
    }

    private static void VerifyDraft(ResourceManifestCatalogEntry entry, JsonElement document, ExpectedOffer offer, AepContributions published)
    {
        Assert.AreEqual(ResourceManifestManagementIntent.Editable, entry.ManagementIntent);
        Assert.AreEqual("default", entry.Identity.Namespace.Value);
        Assert.AreEqual(offer.Profile, entry.Identity.Name);
        Assert.AreEqual("1.0.0", entry.Identity.Version);
        Assert.AreEqual(entry.Identity.Kind, document.GetProperty("kind").GetString());
        Assert.AreEqual(entry.Identity.Name, document.GetProperty("metadata").GetProperty("name").GetString());
        Assert.AreEqual(entry.Identity.Namespace.Value, document.GetProperty("metadata").GetProperty("namespace").GetString());
        var draft = document.GetProperty("definition");
        Assert.IsFalse(draft.TryGetProperty("publish", out _));
        var storage = draft.GetProperty("storage");
        Assert.AreEqual("hindsight-development", storage.GetProperty("name").GetString());
        Assert.AreEqual("default", storage.GetProperty("namespace").GetString());
        Assert.IsFalse(storage.TryGetProperty("scopeRef", out _));

        var storeType = published.StoreTypes!.Single(type => type.Id == offer.StoreType);
        Assert.AreEqual(storeType.Id, draft.GetProperty("storeType").GetString());
        var version = storeType.Versions.Single(type => type.Version == draft.GetProperty("storeTypeVersion").GetString());
        Assert.AreEqual("1.0.0", version.Version);
        Assert.IsEmpty(AepOptionSchemaValidator.Validate(draft.GetProperty("options"), version.OptionSchema));
        var storageType = published.StorageTypes!.Single(type => type.Id == HindsightContracts.StorageTypeId).Versions.Single();
        Assert.IsTrue(version.Supports(new(HindsightContracts.StorageTypeId, storageType.Version, AepStorageProtocol.Digest(storageType))));
        var technicalOperations = version.Profiles
            .SelectMany(profile => profile.Operations.Select(operation => (operation.Operation, Profile: (string?)profile.Profile, Version: (string?)profile.Version)))
            .Concat(version.NativeOperations.Select(operation => (operation.Operation, Profile: (string?)null, Version: (string?)null)));
        var draftOperations = draft.GetProperty("operations").EnumerateArray().Select(operation => (operation.GetProperty("operation").GetString()!,
            Profile: operation.TryGetProperty("profile", out var profile) ? profile.GetString() : null,
            Version: operation.TryGetProperty("profileVersion", out var release) ? release.GetString() : null));
        CollectionAssert.AreEquivalent(technicalOperations.ToArray(), draftOperations.ToArray());
    }

    private sealed record ExpectedOffer(string Profile, string? StoreType = null);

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
