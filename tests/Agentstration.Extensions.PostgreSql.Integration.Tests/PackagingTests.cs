using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Asc.Abstractions;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelContextProtocol.Client;

namespace Agentstration.Extensions.PostgreSql.Tests;

[TestClass]
public sealed class PackagingTests
{
    [TestMethod]
    public async Task IndependentVersionAndDocumentDiscoveryNeedNoDatabase()
    {
        var keyFile = Path.Combine(Path.GetTempPath(), "postgresql-packaging-" + Guid.NewGuid().ToString("N"));
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        await File.WriteAllTextAsync(keyFile, key);
        try
        {
            await using var host = new WebApplicationFactory<PostgreSqlOptions>().WithWebHostBuilder(builder => builder
                .UseSetting("Aep:EnrollmentMode", "SharedKeyFile")
                .UseSetting("Aep:SharedKeyFile:Path", keyFile)
                .UseSetting("PostgreSqlDocuments:AllowedClients:0", "agentstration-development"));
            using var client = host.CreateClient();
            Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(AepProtocol.DiscoveryPath)).StatusCode);
            using var anonymousCatalogue = await client.GetAsync(AepDeclarativeCatalogueProtocol.Path, TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousCatalogue.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-proof");
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(AepProtocol.DiscoveryPath)).StatusCode);
            using var invalidCatalogue = await client.GetAsync(AepDeclarativeCatalogueProtocol.Path, TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Unauthorized, invalidCatalogue.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            var manifest = await client.GetFromJsonAsync<AepManifest>(AepProtocol.DiscoveryPath, AepProtocol.JsonOptions);
            Assert.IsNotNull(manifest);
            Assert.AreEqual("agentstration.extensions.postgresql", manifest.Extension.Id);
            Assert.AreEqual("0.1.0", manifest.Extension.Version);
            Assert.AreEqual(typeof(PostgreSqlProgram).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
                .InformationalVersion.Split('+')[0], manifest.Extension.Version);
            Assert.AreEqual(new Version(0, 1, 0, 0), typeof(PostgreSqlProgram).Assembly.GetName().Version);
            Assert.AreEqual(AepProtocol.Version, manifest.ProtocolVersion);
            var storage = manifest.Contributions.StorageTypes!.Single();
            Assert.AreEqual("postgresql.jsonb", storage.Id);
            Assert.AreEqual("1.1.0", storage.PreferredVersion);
            var version = storage.Versions.Single(v => v.Version == storage.PreferredVersion);
            var legacy = storage.Versions.Single(v => v.Version == "1.0.0");
            var legacyProperties = legacy.EnvelopeSchema.GetProperty("properties");
            var properties = version.EnvelopeSchema.GetProperty("properties");
            foreach (var name in new[] { "maximumPageSize", "maximumDocumentBytes", "maximumResultBytes" })
            {
                Assert.IsTrue(legacyProperties.GetProperty(name).TryGetProperty("maximum", out _));
                Assert.IsFalse(properties.GetProperty(name).TryGetProperty("maximum", out _));
            }
            Assert.IsNotNull(version.Asc);
            Assert.AreEqual(AscDocuments.Profile, version.Asc.Profile);
            Assert.AreEqual(AscContract.Identity, version.Asc.Contract);
            Assert.AreEqual(AscContract.Version, version.Asc.Revision);
            Assert.AreEqual(AscContract.McpProtocolVersion, version.Asc.McpProtocolVersion);
            Assert.AreEqual("1.0.0", version.Asc.ProviderVersion);
            Assert.AreEqual(AepValueProtection.Secured, version.Requirements.Single(value => value.Id == "password").Protection);
            Assert.AreEqual("postgresql", manifest.Contributions.ConnectedServiceTypes!.Single().Id);
            Assert.AreEqual("1.0.0", manifest.Contributions.ConnectedServiceTypes!.Single().PreferredVersion);
            await VerifyCatalogueAsync(new(client, new StaticAepAccessTokenProvider(key), expectedExtensionId: manifest.Extension.Id),
                manifest, TestContext.CancellationToken);
            Assert.AreEqual("/mcp", manifest.Mcp!.Servers.Single().Endpoint);
            await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new("http://localhost/mcp") }, client));
            var tools = await mcp.ListToolsAsync();
            Assert.IsTrue(tools.Any(tool => tool.Name == "ascdoc_get"));
            Assert.IsTrue(tools.Any(tool => tool.Name == "ascdoc_query"));
        }
        finally
        {
            File.Delete(keyFile);
        }
    }

    public TestContext TestContext { get; set; } = null!;

    private static async Task VerifyCatalogueAsync(AepClient client, AepManifest manifest, CancellationToken token)
    {
        var inventory = await client.GetDeclarativeCataloguesAsync(token);
        Assert.IsNotNull(inventory);
        Assert.AreEqual(manifest.Extension.Version, inventory.ExtensionVersion);
        var release = inventory.Catalogues.Single(value => value.Version == "1.0.0");
        Assert.HasCount(2, inventory.Catalogues.Single(value => value.Version == "1.1.0").Profiles);
        Assert.AreEqual("postgresql", release.Namespace);
        Assert.AreEqual("1.0.0", release.Version);
        var indexFile = release.ManifestIndex;
        Assert.IsNotNull(indexFile);
        var reader = new ResourceManifestCatalogReader([new ConnectedServiceTypeManifestDefinitionValidator(), new StorageTypeManifestDefinitionValidator()]);
        var index = reader.ReadIndex(await client.ReadDeclarativeManifestFileAsync(release, indexFile, token),
            indexFile.Path, $"aep.{manifest.Extension.Id}");
        Assert.AreEqual(release.Namespace, index.Pin.Identity.Name);
        Assert.AreEqual(indexFile.Digest, index.Pin.IndexDigest);

        var serviceType = manifest.Contributions.ConnectedServiceTypes!.Single();
        var storageType = manifest.Contributions.StorageTypes!.Single();
        var owner = ResourceNamespace.Parse(manifest.Extension.Id);
        var serviceIdentity = new ResourceManifestIdentity(ConnectedServiceResourceKinds.ConnectedServiceType, owner, serviceType.Id, serviceType.PreferredVersion);
        var storageIdentity = new ResourceManifestIdentity(StorageResourceKinds.StorageType, owner, storageType.Id, storageType.PreferredVersion);
        CollectionAssert.AreEquivalent(new[] { serviceIdentity, storageIdentity }, index.Entries.Select(entry => entry.Identity).ToArray());

        var definitions = new Dictionary<ResourceManifestIdentity, JsonElement>();
        foreach (var entry in index.Entries)
        {
            Assert.AreEqual(ResourceManifestManagementIntent.ExtensionManaged, entry.ManagementIntent);
            var file = release.ManifestFiles.Single(file => file.Path == entry.Path);
            var native = reader.ReadManifest(index.Pin, entry, await client.ReadDeclarativeManifestFileAsync(release, file, token));
            Assert.IsEmpty(native.BindingUses);
            definitions.Add(entry.Identity, native.Manifest.GetProperty("definition"));
        }

        var service = definitions[serviceIdentity];
        Assert.AreEqual(serviceType.DisplayName, service.GetProperty("displayName").GetString());
        Assert.AreEqual(serviceType.PreferredVersion, service.GetProperty("preferredVersion").GetString());
        var serviceVersions = service.GetProperty("versions").Deserialize<AepConnectedServiceTypeVersionDescriptor[]>(AepProtocol.JsonOptions);
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(serviceType.Versions, AepProtocol.JsonOptions),
            JsonSerializer.SerializeToElement(serviceVersions, AepProtocol.JsonOptions)));

        var storage = definitions[storageIdentity];
        Assert.AreEqual(storageType.DisplayName, storage.GetProperty("displayName").GetString());
        Assert.AreEqual(storageType.PreferredVersion, storage.GetProperty("preferredVersion").GetString());
        var nativeVersions = ResourceManifestSerializer.FromJsonStrict<StorageTypeProperties>(storage.GetRawText()).Versions;
        Assert.IsTrue(nativeVersions.All(version => version.Contribution is null));
        var storageVersions = storage.GetProperty("versions").Deserialize<AepStorageTypeVersion[]>(AepProtocol.JsonOptions)!;
        var manifestPins = storageVersions.Select(version => new AepStorageTypePin(storageType.Id, version.Version, AepStorageProtocol.Digest(version))).ToArray();
        CollectionAssert.AreEqual(storageType.Versions.Select(version => new AepStorageTypePin(storageType.Id, version.Version,
            AepStorageProtocol.Digest(version))).ToArray(), manifestPins);
        var storeType = manifest.Contributions.StoreTypes!.Single();
        Assert.AreEqual(PostgreSqlStorageTypes.StoreTypeId, storeType.Id);
        CollectionAssert.AreEquivalent(manifestPins, storeType.Versions.Single().CompatibleStorageTypes.ToArray());

        var profile = release.Profiles.Single();
        Assert.AreEqual("postgresql-types", profile.Name);
        Assert.AreEqual("1.0.0", profile.Version);
        Assert.AreEqual("neutral", profile.Locale);
        var descriptor = profile.Files.Single();
        var document = ResourceManifestCatalogReader.ReadIndexDocument(
            await client.ReadDeclarativeProfileFileAsync(release, profile, descriptor, token), descriptor.Path);
        Assert.AreEqual(profile.Name, document.GetProperty("metadata").GetProperty("name").GetString());
        var profileDefinition = document.GetProperty("definition");
        Assert.AreEqual("instance", profileDefinition.GetProperty("targetScope").GetString());
        Assert.AreEqual(profile.Version, profileDefinition.GetProperty("version").GetString());
        var roots = profileDefinition.GetProperty("unitRoots").EnumerateArray().Select(root => root.GetProperty("pin")).ToArray();
        var profilePins = roots.Select(pin => (Reference: ResourceManifestSerializer.FromJsonStrict<ResourceCatalogReference>(pin.GetProperty("reference").GetRawText()),
            Index: pin.GetProperty("indexDigest").GetString(), Content: pin.GetProperty("contentDigest").GetString(),
            Canonical: pin.GetProperty("canonicalDigest").GetString())).ToArray();
        CollectionAssert.AreEquivalent(index.Entries.Select(entry => (Reference: new ResourceCatalogReference(index.Pin.Identity, entry.Identity),
            Index: index.Pin.IndexDigest, Content: entry.ContentDigest, Canonical: entry.CanonicalDigest)).ToArray(), profilePins);
    }
}
