using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class ConnectedServiceTypeManifestTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Parse("provider");

    [TestMethod]
    public async Task VerifiedDefinitionPreservesProviderContractAndStillRequiresManagedAuthorityAsync()
    {
        var definition = ValidDefinition();
        var verified = Read(definition);
        Assert.AreEqual(ResourceManifestManagementIntent.ExtensionManaged, verified.Entry.ManagementIntent);
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(definition, Json), verified.Manifest.GetProperty("definition")));

        var contract = ResourceManifestSerializer.FromJsonStrict<ConnectedServiceTypeProperties>(verified.Manifest.GetProperty("definition").GetRawText());
        var version = contract.Versions.Single();
        Assert.AreEqual("1.0.0", version.Version);
        Assert.AreEqual(ConnectedServiceValueProtection.Secured, version.Exports.Single().Protection);
        Assert.AreEqual("token", version.Exports.Single().SourceInputId);
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        var service = new ConnectedServiceTypeManagementService(store.Object, null!, null!, new ResourceGovernanceContext());
        var denied = await Assert.ThrowsExactlyAsync<ResourceGovernanceViolationException>(() => service.SynchronizeManagedAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceType,
            Metadata = new() { Name = "fixture-service", Namespace = Namespace },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = contract
        }, default));
        Assert.AreEqual("resource_governance_authority_required", denied.Code);
        store.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("digest")]
    [DataRow("preferred")]
    [DataRow("duplicate")]
    [DataRow("export")]
    [DataRow("provider-evidence")]
    [DataRow("discovery")]
    public void CatalogueRefusesInvalidNativeDefinitions(string reason)
    {
        var definition = ValidDefinition();
        var versions = definition["versions"]!.AsArray();
        var version = versions[0]!.AsObject();
        switch (reason)
        {
            case "digest": version["schemaDigest"] = "sha256:wrong"; break;
            case "preferred": definition["preferredVersion"] = "2.0.0"; break;
            case "duplicate": versions.Add(version.DeepClone()); break;
            case "export": version["exports"]![0]!["sourceInputId"] = "unknown"; break;
            case "provider-evidence": version["providerUid"] = Guid.NewGuid(); break;
            case "discovery": version["operationDiscovery"] = JsonNode.Parse("""
                {"flow":{"flow":null,"flowUid":"5ece2162-0330-4bfc-ac93-41412c45e30f","version":"1.0.0","definitionHash":"hash","contract":"fixture"}}
                """); break;
            default: throw new ArgumentOutOfRangeException(nameof(reason));
        }

        var error = Assert.ThrowsExactly<ResourceValidationException>(() => Read(definition));
        Assert.AreEqual("connected_service_type_definition_invalid", error.Issues.Single().Code);
    }

    private static JsonObject ValidDefinition()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object" }, Json);
        var digest = ResourceManifestCatalogReader.Digest(JsonSerializer.SerializeToUtf8Bytes(schema, Json));
        var definition = new ConnectedServiceTypeProperties
        {
            DisplayName = "Fixture service",
            PreferredVersion = "1.0.0",
            Versions = [new("1.0.0", digest, schema,
                [new("token", true, ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Secured)],
                [new("token", ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Secured, SourceInputId: "token")])]
        };
        return JsonSerializer.SerializeToNode(definition, Json)!.AsObject();
    }

    private static CatalogResourceManifest Read(JsonObject definition)
    {
        const string kind = ConnectedServiceResourceKinds.ConnectedServiceType;
        const string name = "fixture-service";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind,
            metadata = new { name, @namespace = Namespace.Value },
            definition
        }, Json);
        using var document = JsonDocument.Parse(bytes);
        var reader = new ResourceManifestCatalogReader([new ConnectedServiceTypeManifestDefinitionValidator()]);
        var entry = new ResourceManifestCatalogEntry
        {
            Identity = new(kind, Namespace, name, "1.0.0"),
            ManagementIntent = ResourceManifestManagementIntent.ExtensionManaged,
            Path = "fixture-service.json",
            ContentDigest = ResourceManifestCatalogReader.Digest(bytes),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(document.RootElement)
        };
        return reader.ReadManifest(new(new("fixture", "types"), ResourceManifestCatalogReader.Digest("catalogue"u8)), entry, bytes);
    }
}
